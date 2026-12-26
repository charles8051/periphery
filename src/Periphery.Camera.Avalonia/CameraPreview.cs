// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Periphery;

namespace Periphery.Camera.Avalonia;

/// <summary>
/// Avalonia control that hosts a live camera preview. Bind
/// <see cref="Device"/> to a picked <see cref="DeviceInfo"/> and the
/// control opens a session, runs the capture loop, decodes frames, and
/// renders them on a fixed 60 Hz cadence — no plumbing required.
/// </summary>
/// <remarks>
/// <para>
/// Thin imperative shell over three pure cores:
/// </para>
/// <list type="bullet">
/// <item><see cref="PreviewSurfaceSlots{TSurface}"/> owns the 4-slot frame
/// handoff, stream generation checks, and drop/render counters.</item>
/// <item><see cref="PreviewLifecycleCore"/> owns attach/detach/re-attach,
/// desired-device and <see cref="MaxResolution"/> coalescing, generation-tagged
/// status/error projection, format-error deduplication, and idle render-timer
/// gating.</item>
/// <item><see cref="PreviewLayout"/> owns uniform-aspect destination geometry.</item>
/// </list>
/// <para>
/// Internally owns a <see cref="DeviceSessionHost{TSession}"/> for reconnect
/// resilience, so unplug-replug cycles resume the preview automatically.
/// Disposes the host when detached from the visual tree and re-arms cleanly if
/// re-attached.
/// </para>
/// <para>
/// <b>Formats.</b> The session is opened on the best format the camera
/// advertises that the control can display, chosen by
/// <see cref="PreviewFormatChoice"/>: <c>Bgra32</c> and <c>Rgba32</c> go
/// straight into a reused <see cref="WriteableBitmap"/> as a strided row
/// copy, <c>Mjpeg</c> is decoded by Skia, and <c>Yuy2</c> and <c>Nv12</c>
/// are converted to BGRA in-process. A camera that offers none of those
/// fails at <c>OpenAsync</c> with a message naming what it does offer.
/// </para>
/// </remarks>
public sealed class CameraPreview : Control, ICameraFrameSink
{
    private static readonly IReadOnlyList<CameraFrameMemoryDomain> CpuOnly =
        new[] { CameraFrameMemoryDomain.Cpu };

    /// <summary>~60 Hz invalidation cadence. Matches frame-flow's <c>FrameFlowVideoView</c>.</summary>
    private static readonly TimeSpan RenderInterval = TimeSpan.FromMilliseconds(16);

    private sealed record HostEntry(
        DeviceSessionHost<CameraSession> Host,
        EventHandler<HostStatus<CameraSession>> Handler);

    // ── Dependency properties ─────────────────────────────────────────

    /// <summary>The camera to preview. Setting <see langword="null"/> disconnects.</summary>
    public static readonly StyledProperty<DeviceInfo?> DeviceProperty =
        AvaloniaProperty.Register<CameraPreview, DeviceInfo?>(nameof(Device));

    /// <summary>
    /// Maximum resolution to negotiate at session open. Defaults to 1280×720
    /// because larger MJPEG modes can take seconds to spin up on commodity
    /// USB webcams.
    /// </summary>
    public static readonly StyledProperty<PixelSize> MaxResolutionProperty =
        AvaloniaProperty.Register<CameraPreview, PixelSize>(
            nameof(MaxResolution),
            defaultValue: new PixelSize(1280, 720));

    /// <summary><see langword="true"/> when a session is active and frames are flowing.</summary>
    public static readonly DirectProperty<CameraPreview, bool> IsLiveProperty =
        AvaloniaProperty.RegisterDirect<CameraPreview, bool>(
            nameof(IsLive), o => o.IsLive);

    /// <summary>UI-friendly description of the current host status. Bind to a status TextBlock.</summary>
    public static readonly DirectProperty<CameraPreview, string> StatusDescriptionProperty =
        AvaloniaProperty.RegisterDirect<CameraPreview, string>(
            nameof(StatusDescription), o => o.StatusDescription);

    /// <summary>The most recent open-time or capture-loop error. Cleared on successful reconnect.</summary>
    public static readonly DirectProperty<CameraPreview, Exception?> LastErrorProperty =
        AvaloniaProperty.RegisterDirect<CameraPreview, Exception?>(
            nameof(LastError), o => o.LastError);

    /// <inheritdoc cref="DeviceProperty"/>
    public DeviceInfo? Device
    {
        get => GetValue(DeviceProperty);
        set => SetValue(DeviceProperty, value);
    }

    /// <inheritdoc cref="MaxResolutionProperty"/>
    public PixelSize MaxResolution
    {
        get => GetValue(MaxResolutionProperty);
        set => SetValue(MaxResolutionProperty, value);
    }

    private bool _isLive;
    /// <inheritdoc cref="IsLiveProperty"/>
    public bool IsLive
    {
        get => _isLive;
        private set => SetAndRaise(IsLiveProperty, ref _isLive, value);
    }

    private string _statusDescription = PreviewLifecycleCore.IdleDescription;
    /// <inheritdoc cref="StatusDescriptionProperty"/>
    public string StatusDescription
    {
        get => _statusDescription;
        private set => SetAndRaise(StatusDescriptionProperty, ref _statusDescription, value);
    }

    private Exception? _lastError;
    /// <inheritdoc cref="LastErrorProperty"/>
    public Exception? LastError
    {
        get => _lastError;
        private set => SetAndRaise(LastErrorProperty, ref _lastError, value);
    }

    // ── Internal shell state ──────────────────────────────────────────

    private readonly object _slotsLock = new();
    private PreviewSurfaceSlots<PreviewSurface> _slots = PreviewSurfaceSlots<PreviewSurface>.Empty;

    private readonly object _lifecycleLock = new();
    private PreviewLifecycleCore _lifecycle = PreviewLifecycleCore.Initial;
    private readonly Dictionary<long, HostEntry> _hosts = new();
    private readonly Dictionary<long, CancellationTokenSource> _openCts = new();

    private DispatcherTimer? _renderTimer;

    /// <summary>Number of frames superseded by a newer arrival before the render thread picked them up.</summary>
    public long DroppedFrameCount
    {
        get
        {
            lock (_slotsLock)
                return _slots.FramesDropped;
        }
    }

    /// <summary>
    /// Number of distinct frames the render thread has actually drawn. Increments
    /// only when a new pending frame is swapped into the front buffer — re-paints
    /// of the existing front frame (e.g. layout changes, idle invalidations) don't
    /// count. Use this for FPS measurement.
    /// </summary>
    public long RenderedFrameCount
    {
        get
        {
            lock (_slotsLock)
                return _slots.FramesRendered;
        }
    }

    static CameraPreview()
    {
        DeviceProperty.Changed.AddClassHandler<CameraPreview>((c, e) => c.OnDeviceChanged(e));
        MaxResolutionProperty.Changed.AddClassHandler<CameraPreview>((c, e) => c.OnMaxResolutionChanged(e));
    }

    // ── ICameraFrameSink ────────────────────────────────────────────

    /// <inheritdoc />
    public IReadOnlyList<CameraFrameMemoryDomain> SupportedMemoryDomains => CpuOnly;

    /// <inheritdoc />
    public ValueTask PresentAsync(ICameraFrame frame, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);

        long hostGeneration;
        lock (_lifecycleLock)
            hostGeneration = _lifecycle.ActiveHostGeneration;

        long streamGeneration;
        lock (_slotsLock)
            streamGeneration = _slots.StreamGeneration;

        PresentFrame(frame, hostGeneration, streamGeneration);
        return ValueTask.CompletedTask;
    }

    private void PresentFrame(ICameraFrame frame, long hostGeneration, long streamGeneration)
    {
        try
        {
            if (!PreviewPixelFormats.TryGetPath(
                    frame.PixelFormat, frame.Width, frame.Height, out var path))
            {
                var error = new CameraConfigurationException(
                    $"The camera switched to {frame.PixelFormat} at {frame.Width}x{frame.Height}, which "
                        + $"CameraPreview cannot display. Displayable formats, most preferred first: "
                        + $"{string.Join(", ", PreviewPixelFormats.Displayable)}.");
                Dispatch(new PreviewEvent.FormatRejected(hostGeneration, error, streamGeneration));
                return;
            }

            var surface = path == PreviewPixelPath.DecodeJpeg
                ? Decode(frame)
                : WritePixels(frame, path);

            Publish(streamGeneration, surface);
        }
        finally
        {
            // Sink owns the frame on PresentAsync per ICameraFrameSink contract.
            frame.Dispose();
        }
    }

    private static PreviewSurface Decode(ICameraFrame frame)
    {
        using var ms = new MemoryStream(frame.ContiguousBuffer.ToArray());
        return PreviewSurface.Decoded(new Bitmap(ms));
    }

    private PreviewSurface WritePixels(ICameraFrame frame, PreviewPixelPath path)
    {
        var key = PreviewSurfaceKey.For(frame.Width, frame.Height, path);
        var surface = Rent(key);
        try
        {
            surface.Write(frame, path);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
        return surface;
    }

    private PreviewSurface Rent(PreviewSurfaceKey key)
    {
        PreviewRecycleResult<PreviewSurface> result;
        lock (_slotsLock)
        {
            result = _slots.TakeRecycle(s => s.CanReuseFor(key));
            _slots = result.State;
        }

        DisposeAll(result.SurfacesToDispose);
        return result.Surface ?? PreviewSurface.Create(key);
    }

    private void Publish(long streamGeneration, PreviewSurface surface)
    {
        bool wasPendingEmpty;
        bool nowHasPending;
        PreviewSlotTransition<PreviewSurface> result;
        lock (_slotsLock)
        {
            wasPendingEmpty = !_slots.HasPending;
            result = _slots.Publish(streamGeneration, surface, reusable: surface.Writeable is not null);
            _slots = result.State;
            nowHasPending = _slots.HasPending;
        }

        DisposeAll(result.SurfacesToDispose);

        if (wasPendingEmpty && nowHasPending)
            SyncRenderTimer();
    }

    /// <inheritdoc />
    public ValueTask OnFormatChangedAsync(CameraFormatInfo format, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(format);

        PreviewSlotTransition<PreviewSurface> result;
        lock (_slotsLock)
        {
            result = _slots.ClearRecycleSlots();
            _slots = result.State;
        }

        DisposeAll(result.SurfacesToDispose);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        PostToUi(DisposeFrameSlots);
        return ValueTask.CompletedTask;
    }

    private long BeginStream()
    {
        lock (_slotsLock)
        {
            _slots = _slots.BeginStream();
            return _slots.StreamGeneration;
        }
    }

    private void DisposeFrameSlots()
    {
        PreviewSlotTransition<PreviewSurface> result;
        lock (_slotsLock)
        {
            result = _slots.Dispose();
            _slots = result.State;
        }

        DisposeAll(result.SurfacesToDispose);
    }

    private void DisposeFrameSlotsIfCurrent(long streamGeneration)
    {
        PreviewSlotTransition<PreviewSurface> result;
        lock (_slotsLock)
        {
            result = _slots.EndStream(streamGeneration);
            _slots = result.State;
        }

        DisposeAll(result.SurfacesToDispose);
    }

    private static void DisposeAll(IReadOnlyList<PreviewSurface> surfaces)
    {
        for (int i = 0; i < surfaces.Count; i++)
            surfaces[i].Dispose();
    }

    // ── Render pass ──────────────────────────────────────────────────

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        base.Render(context);

        bool claimedNew;
        PreviewSurface? front;
        PreviewSlotTransition<PreviewSurface> result;
        lock (_slotsLock)
        {
            result = _slots.ClaimForRender();
            claimedNew = _slots.HasPending;
            _slots = result.State;
            front = _slots.Front;
        }

        DisposeAll(result.SurfacesToDispose);

        if (claimedNew)
            SyncRenderTimerIfIdle();

        if (front is null) return;

        var bounds = Bounds;
        var dest = PreviewLayout.ComputeUniformDestination(
            front.Image.Size, new Size(bounds.Width, bounds.Height));
        if (dest.Width <= 0 || dest.Height <= 0) return;

        context.DrawImage(front.Image, dest);
    }

    // ── Visual-tree & property lifecycle ─────────────────────────────

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var max = MaxResolution;
        Dispatch(new PreviewEvent.MaxResolutionChanged(new PreviewResolution(max.Width, max.Height)));
        Dispatch(new PreviewEvent.DeviceChanged(Device));
        Dispatch(new PreviewEvent.Attached());
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Dispatch(new PreviewEvent.Detached());
        _renderTimer?.Stop();
        _renderTimer = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDeviceChanged(AvaloniaPropertyChangedEventArgs e) =>
        Dispatch(new PreviewEvent.DeviceChanged((DeviceInfo?)e.NewValue));

    private void OnMaxResolutionChanged(AvaloniaPropertyChangedEventArgs e)
    {
        var max = e.NewValue is PixelSize ps ? ps : MaxResolution;
        Dispatch(new PreviewEvent.MaxResolutionChanged(new PreviewResolution(max.Width, max.Height)));
    }

    // ── Lifecycle effect interpreter ─────────────────────────────────

    private void Dispatch(PreviewEvent evt)
    {
        IReadOnlyList<PreviewEffect> effects;
        lock (_lifecycleLock)
        {
            var step = _lifecycle.Transition(evt);
            _lifecycle = step.State;
            effects = step.Effects;
        }

        for (int i = 0; i < effects.Count; i++)
            ExecuteEffect(effects[i]);

        SyncRenderTimer();
    }

    private void ExecuteEffect(PreviewEffect effect)
    {
        switch (effect)
        {
            case PreviewEffect.OpenHost open:
                StartHostOpen(open.Device, open.MaxResolution, open.Generation);
                break;

            case PreviewEffect.CancelHostOpen cancel:
                CancelHostOpen(cancel.Generation);
                break;

            case PreviewEffect.DisposeHost dispose:
                StartHostDispose(dispose.Generation);
                break;

            case PreviewEffect.ClearFrameSlots:
                PostToUi(DisposeFrameSlots);
                break;

            case PreviewEffect.InvalidateVisual:
                PostToUi(InvalidateVisual);
                break;

            case PreviewEffect.UpdateStatus:
                PostToUi(ApplyProjectedStatus);
                break;
        }
    }

    private void ApplyProjectedStatus()
    {
        bool isLive;
        string description;
        Exception? lastError;
        lock (_lifecycleLock)
        {
            isLive = _lifecycle.IsLive;
            description = _lifecycle.StatusDescription;
            lastError = _lifecycle.LastError;
        }

        IsLive = isLive;
        StatusDescription = description;
        LastError = lastError;
    }

    private void StartHostOpen(DeviceInfo device, PreviewResolution maxResolution, long generation)
    {
        var cts = new CancellationTokenSource();
        lock (_lifecycleLock)
            _openCts[generation] = cts;

        _ = OpenHostAsync(device, maxResolution, generation, cts);
    }

    private void CancelHostOpen(long generation)
    {
        CancellationTokenSource? cts;
        lock (_lifecycleLock)
            _openCts.TryGetValue(generation, out cts);

        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* open already finished */ }
    }

    private void StartHostDispose(long generation)
    {
        HostEntry? entry;
        CancellationTokenSource? cts;
        lock (_lifecycleLock)
        {
            _hosts.Remove(generation, out entry);
            _openCts.TryGetValue(generation, out cts);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { /* open already finished */ }
        }

        _ = DisposeHostAsync(entry, generation);
    }

    private async Task OpenHostAsync(
        DeviceInfo device,
        PreviewResolution maxResolution,
        long generation,
        CancellationTokenSource cts)
    {
        DeviceSessionHost<CameraSession> host;
        try
        {
            host = await DeviceSessionHost<CameraSession>.ForDeviceAsync(
                device,
                createSession: (dev, ct) => CreateSessionAsync(dev, maxResolution, ct),
                whileSessionActive: (session, ct) => RunCaptureLoopAsync(session, generation, ct),
                ct: cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_lifecycleLock)
                _openCts.Remove(generation);
            cts.Dispose();

            Dispatch(new PreviewEvent.HostOpenFailed(generation, ex));
            return;
        }

        EventHandler<HostStatus<CameraSession>> handler = (_, status) =>
            Dispatch(new PreviewEvent.HostStatusChanged(
                generation,
                MapStatus(status),
                host.StatusDescription,
                ExtractError(status)));

        lock (_lifecycleLock)
        {
            _openCts.Remove(generation);
            _hosts[generation] = new HostEntry(host, handler);
        }
        cts.Dispose();

        host.StatusChanged += handler;
        Dispatch(new PreviewEvent.HostOpenCompleted(generation));

        bool stillActive;
        lock (_lifecycleLock)
            stillActive = _hosts.TryGetValue(generation, out var current) && ReferenceEquals(current.Host, host);

        if (stillActive)
        {
            Dispatch(new PreviewEvent.HostStatusChanged(
                generation,
                MapStatus(host.Status),
                host.StatusDescription,
                ExtractError(host.Status)));
        }
    }

    private async Task DisposeHostAsync(HostEntry? entry, long generation)
    {
        if (entry is not null)
        {
            entry.Host.StatusChanged -= entry.Handler;
            try { await entry.Host.DisposeAsync().ConfigureAwait(false); }
            catch { /* shutdown best-effort */ }
        }

        Dispatch(new PreviewEvent.HostDisposed(generation));
    }

    // ── Session factory + capture loop ────────────────────────────────

    private static Task<CameraSession> CreateSessionAsync(
        DeviceInfo device, PreviewResolution maxResolution, CancellationToken ct) =>
        CameraSession
            .For(device)
            .UseFormat(snapshot =>
                PreviewFormatChoice.Select(snapshot.Formats, maxResolution.Width, maxResolution.Height)
                ?? throw new CameraConfigurationException(
                    PreviewFormatChoice.DescribeNoMatch(snapshot.Formats, maxResolution.Width, maxResolution.Height),
                    device.Id))
            .OpenAsync(ct);

    private async Task RunCaptureLoopAsync(CameraSession session, long hostGeneration, CancellationToken ct)
    {
        long stream = BeginStream();

        try
        {
            var format = session.Configuration.Format;
            await OnFormatChangedAsync(
                new CameraFormatInfo(format.Width, format.Height, format.PixelFormat), ct)
                .ConfigureAwait(false);

            await foreach (var frame in session.CaptureAsync(ct: ct).ConfigureAwait(false))
                PresentFrame(frame, hostGeneration, stream);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown — session ended or control detached.
        }
        catch (Exception ex)
        {
            Dispatch(new PreviewEvent.CaptureFaulted(hostGeneration, ex));
        }
        finally
        {
            PostToUi(() =>
            {
                DisposeFrameSlotsIfCurrent(stream);
                InvalidateVisual();
                SyncRenderTimerOnUi();
            });
        }
    }

    // ── Render timer & dispatcher helpers ─────────────────────────────

    private void SyncRenderTimer() => PostToUi(SyncRenderTimerOnUi);

    private void SyncRenderTimerIfIdle()
    {
        bool shouldRun;
        lock (_lifecycleLock)
            shouldRun = _lifecycle.ShouldTickRenderTimer(hasPendingFrame: false);

        if (!shouldRun)
            _renderTimer?.Stop();
    }

    private void SyncRenderTimerOnUi()
    {
        bool hasPending;
        lock (_slotsLock)
            hasPending = _slots.HasPending;

        bool shouldRun;
        lock (_lifecycleLock)
            shouldRun = _lifecycle.ShouldTickRenderTimer(hasPending);

        if (shouldRun)
        {
            _renderTimer ??= new DispatcherTimer(
                RenderInterval,
                DispatcherPriority.Render,
                (_, _) => InvalidateVisual());

            if (!_renderTimer.IsEnabled)
                _renderTimer.Start();
        }
        else
        {
            _renderTimer?.Stop();
        }
    }

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private static PreviewHostStatusKind MapStatus(HostStatus<CameraSession> status) => status switch
    {
        DeviceAbsent<CameraSession> => PreviewHostStatusKind.Absent,
        SessionStarting<CameraSession> => PreviewHostStatusKind.Starting,
        SessionActive<CameraSession> => PreviewHostStatusKind.Active,
        SessionUnavailable<CameraSession> => PreviewHostStatusKind.Unavailable,
        SessionGaveUp<CameraSession> => PreviewHostStatusKind.GaveUp,
        _ => PreviewHostStatusKind.Absent,
    };

    private static Exception? ExtractError(HostStatus<CameraSession> status) => status switch
    {
        SessionUnavailable<CameraSession> u => u.LastError,
        SessionGaveUp<CameraSession> g => g.LastError,
        _ => null,
    };
}

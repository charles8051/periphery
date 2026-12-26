// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Periphery;

namespace Periphery.Camera.Avalonia;

/// <summary>
/// Pure width/height pair for preview resolution negotiation. Avoids pulling
/// Avalonia types into <see cref="PreviewLifecycleCore"/>.
/// </summary>
internal readonly record struct PreviewResolution(int Width, int Height);

/// <summary>
/// Coarse host-open lifecycle phase tracked by <see cref="PreviewLifecycleCore"/>.
/// </summary>
internal enum PreviewLifecyclePhase
{
    /// <summary>No host is opening, active, or disposing.</summary>
    Idle,

    /// <summary>An asynchronous host open is currently in flight.</summary>
    Opening,

    /// <summary>A host is open and active.</summary>
    Active,

    /// <summary>A host is currently being disposed.</summary>
    Disposing,
}

/// <summary>
/// Pure projection of <c>HostStatus&lt;CameraSession&gt;</c> used by
/// <see cref="PreviewLifecycleCore"/>.
/// </summary>
internal enum PreviewHostStatusKind
{
    /// <summary>No matching active device is available.</summary>
    Absent,

    /// <summary>A matching device is active and session creation is in flight.</summary>
    Starting,

    /// <summary>A session is active and delivering frames.</summary>
    Active,

    /// <summary>Session creation failed and reconnect is pending.</summary>
    Unavailable,

    /// <summary>Reconnect policy stopped retrying.</summary>
    GaveUp,
}

/// <summary>
/// Closed union of events consumed by <see cref="PreviewLifecycleCore.Transition"/>.
/// </summary>
internal abstract record PreviewEvent
{
    private PreviewEvent() { }

    /// <summary>The control was attached to the visual tree.</summary>
    public sealed record Attached : PreviewEvent;

    /// <summary>The control was detached from the visual tree.</summary>
    public sealed record Detached : PreviewEvent;

    /// <summary>The desired <see cref="DeviceInfo"/> changed (or became <see langword="null"/>).</summary>
    public sealed record DeviceChanged(DeviceInfo? Device) : PreviewEvent;

    /// <summary>The desired maximum resolution box changed.</summary>
    public sealed record MaxResolutionChanged(PreviewResolution MaxResolution) : PreviewEvent;

    /// <summary>An in-flight host open completed for <paramref name="Generation"/>.</summary>
    public sealed record HostOpenCompleted(long Generation) : PreviewEvent;

    /// <summary>An in-flight host open failed for <paramref name="Generation"/>.</summary>
    public sealed record HostOpenFailed(long Generation, Exception Error) : PreviewEvent;

    /// <summary>The host reported a status transition for <paramref name="Generation"/>.</summary>
    public sealed record HostStatusChanged(
        long Generation,
        PreviewHostStatusKind Status,
        string Description,
        Exception? Error = null) : PreviewEvent;

    /// <summary>The capture loop faulted for <paramref name="Generation"/>.</summary>
    public sealed record CaptureFaulted(long Generation, Exception Error) : PreviewEvent;

    /// <summary>
    /// A frame arrived in a format the preview cannot display. Deduped per
    /// (<paramref name="Generation"/>, <paramref name="StreamGeneration"/>).
    /// </summary>
    public sealed record FormatRejected(
        long Generation,
        Exception Error,
        long StreamGeneration = 0) : PreviewEvent;

    /// <summary>Host disposal completed for <paramref name="Generation"/>.</summary>
    public sealed record HostDisposed(long Generation) : PreviewEvent;
}

/// <summary>
/// Closed union of imperative effects emitted by <see cref="PreviewLifecycleCore.Transition"/>.
/// </summary>
internal abstract record PreviewEffect
{
    private PreviewEffect() { }

    /// <summary>Open a session host for <paramref name="Device"/> within <paramref name="MaxResolution"/>.</summary>
    public sealed record OpenHost(
        DeviceInfo Device,
        PreviewResolution MaxResolution,
        long Generation) : PreviewEffect;

    /// <summary>Cancel the open cancellation token for <paramref name="Generation"/>.</summary>
    public sealed record CancelHostOpen(long Generation) : PreviewEffect;

    /// <summary>Dispose the session host associated with <paramref name="Generation"/>.</summary>
    public sealed record DisposeHost(long Generation) : PreviewEffect;

    /// <summary>Clear and dispose all frame slots on the UI thread.</summary>
    public sealed record ClearFrameSlots : PreviewEffect;

    /// <summary>Request a visual invalidation on the UI thread.</summary>
    public sealed record InvalidateVisual : PreviewEffect;

    /// <summary>Project the updated status properties onto the control on the UI thread.</summary>
    public sealed record UpdateStatus(
        bool IsLive,
        string StatusDescription,
        Exception? LastError) : PreviewEffect;
}

/// <summary>
/// Result of applying one <see cref="PreviewEvent"/> to a <see cref="PreviewLifecycleCore"/>.
/// </summary>
/// <param name="State">Next immutable lifecycle state.</param>
/// <param name="Effects">Ordered effects for the shell to execute outside locks.</param>
internal readonly record struct PreviewLifecycleStep(
    PreviewLifecycleCore State,
    IReadOnlyList<PreviewEffect> Effects);

/// <summary>
/// Pure, immutable lifecycle state machine for <see cref="CameraPreview"/>.
/// </summary>
/// <remarks>
/// <para>
/// Functional core: zero Avalonia controls, zero <c>Dispatcher</c>, zero
/// <c>Task</c>, zero <c>TimeProvider</c>, and zero locks. Handles:
/// </para>
/// <list type="bullet">
/// <item>Desired-device and <see cref="MaxResolution"/> coalescing so rapid
/// <c>A -&gt; B -&gt; C</c> flips never open <c>B</c>.</item>
/// <item>Clean visual-tree attach / detach / re-attach cycles without a
/// one-shot cancellation token permanently breaking the control.</item>
/// <item>Immediate <see cref="PreviewEffect.DisposeHost"/> emission if an
/// in-flight open completes after detach or supersession.</item>
/// <item>Generation-tagged status, capture fault, and format-rejection
/// projection so stale callbacks from outgoing hosts are ignored.</item>
/// <item>Per-stream deduplication of undisplayable-format errors.</item>
/// <item><see cref="ShouldTickRenderTimer"/> gating so the 60 Hz timer runs
/// only when attached and active, connecting, or draining a pending frame.</item>
/// </list>
/// </remarks>
internal sealed record PreviewLifecycleCore
{
    internal const string IdleDescription = "Idle.";
    internal const string ConnectingDescription = "Connecting...";

    /// <summary>Default maximum resolution negotiated by <see cref="CameraPreview"/>.</summary>
    public static PreviewResolution DefaultMaxResolution { get; } = new(1280, 720);

    /// <summary>Initial detached, idle state.</summary>
    public static PreviewLifecycleCore Initial { get; } = new();

    /// <summary>Whether the control is currently attached to the visual tree.</summary>
    public bool IsAttached { get; init; }

    /// <summary>Most recently requested device, or <see langword="null"/> when disconnected.</summary>
    public DeviceInfo? DesiredDevice { get; init; }

    /// <summary>Most recently requested maximum resolution box.</summary>
    public PreviewResolution MaxResolution { get; init; } = DefaultMaxResolution;

    /// <summary>Current phase of the single-host lifecycle.</summary>
    public PreviewLifecyclePhase Phase { get; init; } = PreviewLifecyclePhase.Idle;

    /// <summary>Monotonic desired-state generation. Incremented whenever the active host is invalidated or replaced.</summary>
    public long CurrentGeneration { get; init; }

    /// <summary>Generation of the host currently opening, active, or disposing, or 0 when idle.</summary>
    public long ActiveHostGeneration { get; init; }

    /// <summary>Device for which the current opening/active/disposing host was started.</summary>
    public DeviceInfo? ActiveDevice { get; init; }

    /// <summary>Resolution box with which the current opening/active/disposing host was started.</summary>
    public PreviewResolution ActiveMaxResolution { get; init; } = DefaultMaxResolution;

    /// <summary>Projected live state exposed on <see cref="CameraPreview.IsLive"/>.</summary>
    public bool IsLive { get; init; }

    /// <summary>Latest accepted host status kind.</summary>
    public PreviewHostStatusKind HostStatus { get; init; } = PreviewHostStatusKind.Absent;

    /// <summary>Projected status description exposed on <see cref="CameraPreview.StatusDescription"/>.</summary>
    public string StatusDescription { get; init; } = IdleDescription;

    /// <summary>Projected error exposed on <see cref="CameraPreview.LastError"/>.</summary>
    public Exception? LastError { get; init; }

    /// <summary>Stream generation for which a format rejection was already reported on the active host.</summary>
    public long? ReportedFormatStreamGeneration { get; init; }

    /// <summary>
    /// Returns <see langword="true"/> when the 60 Hz render timer should be
    /// ticking: attached, and either active, connecting, or draining a pending
    /// frame.
    /// </summary>
    public bool ShouldTickRenderTimer(bool hasPendingFrame = false) =>
        IsAttached
        && (hasPendingFrame
            || Phase == PreviewLifecyclePhase.Opening
            || (Phase == PreviewLifecyclePhase.Active
                && HostStatus is PreviewHostStatusKind.Active or PreviewHostStatusKind.Starting));

    /// <summary>Applies <paramref name="evt"/> and returns the next state and ordered effects.</summary>
    public PreviewLifecycleStep Transition(PreviewEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        return evt switch
        {
            PreviewEvent.Attached => OnAttached(),
            PreviewEvent.Detached => OnDetached(),
            PreviewEvent.DeviceChanged e => OnDeviceChanged(e.Device),
            PreviewEvent.MaxResolutionChanged e => OnMaxResolutionChanged(e.MaxResolution),
            PreviewEvent.HostOpenCompleted e => OnHostOpenCompleted(e.Generation),
            PreviewEvent.HostOpenFailed e => OnHostOpenFailed(e.Generation, e.Error),
            PreviewEvent.HostStatusChanged e => OnHostStatusChanged(e.Generation, e.Status, e.Description, e.Error),
            PreviewEvent.CaptureFaulted e => OnCaptureFaulted(e.Generation, e.Error),
            PreviewEvent.FormatRejected e => OnFormatRejected(e.Generation, e.Error, e.StreamGeneration),
            PreviewEvent.HostDisposed e => OnHostDisposed(e.Generation),
            _ => throw new ArgumentOutOfRangeException(nameof(evt), evt, "Unhandled preview lifecycle event."),
        };
    }

    private PreviewLifecycleStep OnAttached()
    {
        if (IsAttached)
            return NoOp();

        var attached = this with { IsAttached = true };
        return attached.Phase == PreviewLifecyclePhase.Idle && attached.DesiredDevice is not null
            ? attached.StartOpen(attached.DesiredDevice, attached.MaxResolution)
            : new PreviewLifecycleStep(attached, []);
    }

    private PreviewLifecycleStep OnDetached()
    {
        if (!IsAttached)
            return NoOp();

        var nextGen = CurrentGeneration + 1;

        return Phase switch
        {
            PreviewLifecyclePhase.Idle => new PreviewLifecycleStep(
                this with
                {
                    IsAttached = false,
                    CurrentGeneration = nextGen,
                    IsLive = false,
                    HostStatus = PreviewHostStatusKind.Absent,
                    StatusDescription = IdleDescription,
                    ReportedFormatStreamGeneration = null,
                },
                [
                    new PreviewEffect.ClearFrameSlots(),
                    new PreviewEffect.UpdateStatus(false, IdleDescription, LastError),
                ]),

            PreviewLifecyclePhase.Opening => new PreviewLifecycleStep(
                this with
                {
                    IsAttached = false,
                    CurrentGeneration = nextGen,
                    IsLive = false,
                    HostStatus = PreviewHostStatusKind.Absent,
                    StatusDescription = IdleDescription,
                    ReportedFormatStreamGeneration = null,
                },
                [
                    new PreviewEffect.CancelHostOpen(ActiveHostGeneration),
                    new PreviewEffect.ClearFrameSlots(),
                    new PreviewEffect.UpdateStatus(false, IdleDescription, LastError),
                ]),

            PreviewLifecyclePhase.Active => new PreviewLifecycleStep(
                this with
                {
                    IsAttached = false,
                    CurrentGeneration = nextGen,
                    Phase = PreviewLifecyclePhase.Disposing,
                    IsLive = false,
                    HostStatus = PreviewHostStatusKind.Absent,
                    StatusDescription = IdleDescription,
                    ReportedFormatStreamGeneration = null,
                },
                [
                    new PreviewEffect.DisposeHost(ActiveHostGeneration),
                    new PreviewEffect.ClearFrameSlots(),
                    new PreviewEffect.UpdateStatus(false, IdleDescription, LastError),
                ]),

            PreviewLifecyclePhase.Disposing => new PreviewLifecycleStep(
                this with
                {
                    IsAttached = false,
                    CurrentGeneration = nextGen,
                    IsLive = false,
                    HostStatus = PreviewHostStatusKind.Absent,
                    StatusDescription = IdleDescription,
                    ReportedFormatStreamGeneration = null,
                },
                [new PreviewEffect.ClearFrameSlots()]),

            _ => NoOp(),
        };
    }

    private PreviewLifecycleStep OnDeviceChanged(DeviceInfo? device)
    {
        var updated = this with { DesiredDevice = device };

        if (!IsAttached)
        {
            if (device is null && Phase == PreviewLifecyclePhase.Idle)
            {
                return new PreviewLifecycleStep(
                    updated with
                    {
                        IsLive = false,
                        HostStatus = PreviewHostStatusKind.Absent,
                        StatusDescription = IdleDescription,
                        LastError = null,
                        ReportedFormatStreamGeneration = null,
                    },
                    []);
            }

            return new PreviewLifecycleStep(updated, []);
        }

        return Phase switch
        {
            PreviewLifecyclePhase.Idle => device is null
                ? updated.TransitionToIdle(clearError: true)
                : updated.StartOpen(device, MaxResolution),

            PreviewLifecyclePhase.Opening => updated.CoalesceDuringOpen(),

            PreviewLifecyclePhase.Active => updated.MatchesActiveDesired()
                ? NoOp()
                : updated.BeginDispose(clearError: device is null),

            PreviewLifecyclePhase.Disposing => device is null
                ? new PreviewLifecycleStep(
                    updated with
                    {
                        IsLive = false,
                        HostStatus = PreviewHostStatusKind.Absent,
                        StatusDescription = IdleDescription,
                        LastError = null,
                    },
                    [new PreviewEffect.UpdateStatus(false, IdleDescription, null)])
                : new PreviewLifecycleStep(updated, []),

            _ => NoOp(),
        };
    }

    private PreviewLifecycleStep OnMaxResolutionChanged(PreviewResolution maxResolution)
    {
        if (maxResolution == MaxResolution)
            return NoOp();

        var updated = this with { MaxResolution = maxResolution };

        if (!IsAttached || DesiredDevice is null || Phase == PreviewLifecyclePhase.Idle)
            return new PreviewLifecycleStep(updated, []);

        return Phase switch
        {
            PreviewLifecyclePhase.Opening => updated.CoalesceDuringOpen(),

            PreviewLifecyclePhase.Active => updated.MatchesActiveDesired()
                ? new PreviewLifecycleStep(updated, [])
                : updated.BeginDispose(clearError: false),

            PreviewLifecyclePhase.Disposing => new PreviewLifecycleStep(updated, []),

            _ => NoOp(),
        };
    }

    private PreviewLifecycleStep OnHostOpenCompleted(long generation)
    {
        // Any unexpected completion for a host we are not waiting on must still
        // be disposed so it can never leak an open camera.
        if (Phase != PreviewLifecyclePhase.Opening || generation != ActiveHostGeneration)
            return new PreviewLifecycleStep(this, [new PreviewEffect.DisposeHost(generation)]);

        if (!MatchesActiveDesired())
        {
            return new PreviewLifecycleStep(
                this with
                {
                    Phase = PreviewLifecyclePhase.Disposing,
                    IsLive = false,
                    HostStatus = PreviewHostStatusKind.Absent,
                },
                [new PreviewEffect.DisposeHost(generation)]);
        }

        return new PreviewLifecycleStep(
            this with
            {
                Phase = PreviewLifecyclePhase.Active,
                HostStatus = PreviewHostStatusKind.Starting,
            },
            []);
    }

    private PreviewLifecycleStep OnHostOpenFailed(long generation, Exception error)
    {
        if (Phase != PreviewLifecyclePhase.Opening || generation != ActiveHostGeneration)
            return NoOp();

        bool superseded = !MatchesActiveDesired();

        var cleared = this with
        {
            Phase = PreviewLifecyclePhase.Idle,
            ActiveHostGeneration = 0,
            ActiveDevice = null,
            ReportedFormatStreamGeneration = null,
        };

        if (superseded)
        {
            // Superseded or detached open (often OperationCanceledException):
            // do not surface its error, and immediately open whatever is now desired.
            return cleared.IsAttached && cleared.DesiredDevice is not null
                ? cleared.StartOpen(cleared.DesiredDevice, cleared.MaxResolution)
                : new PreviewLifecycleStep(cleared, []);
        }

        var description = $"Failed to start: {error.Message}";
        return new PreviewLifecycleStep(
            cleared with
            {
                IsLive = false,
                HostStatus = PreviewHostStatusKind.Absent,
                StatusDescription = description,
                LastError = error,
            },
            [new PreviewEffect.UpdateStatus(false, description, error)]);
    }

    private PreviewLifecycleStep OnHostStatusChanged(
        long generation,
        PreviewHostStatusKind status,
        string description,
        Exception? error)
    {
        if (!IsCurrentActiveHost(generation))
            return NoOp();

        var isLive = status == PreviewHostStatusKind.Active;
        var nextError = status switch
        {
            PreviewHostStatusKind.Active => null,
            PreviewHostStatusKind.Unavailable or PreviewHostStatusKind.GaveUp when error is not null => error,
            _ => LastError,
        };

        return new PreviewLifecycleStep(
            this with
            {
                HostStatus = status,
                IsLive = isLive,
                StatusDescription = description,
                LastError = nextError,
            },
            [new PreviewEffect.UpdateStatus(isLive, description, nextError)]);
    }

    private PreviewLifecycleStep OnCaptureFaulted(long generation, Exception error)
    {
        if (!IsCurrentActiveHost(generation))
            return NoOp();

        return new PreviewLifecycleStep(
            this with { LastError = error },
            [new PreviewEffect.UpdateStatus(IsLive, StatusDescription, error)]);
    }

    private PreviewLifecycleStep OnFormatRejected(long generation, Exception error, long streamGeneration)
    {
        if (!IsCurrentActiveHost(generation))
            return NoOp();

        if (ReportedFormatStreamGeneration == streamGeneration)
            return NoOp();

        return new PreviewLifecycleStep(
            this with
            {
                ReportedFormatStreamGeneration = streamGeneration,
                LastError = error,
            },
            [new PreviewEffect.UpdateStatus(IsLive, StatusDescription, error)]);
    }

    private PreviewLifecycleStep OnHostDisposed(long generation)
    {
        if (Phase != PreviewLifecyclePhase.Disposing || generation != ActiveHostGeneration)
            return NoOp();

        var cleared = this with
        {
            Phase = PreviewLifecyclePhase.Idle,
            ActiveHostGeneration = 0,
            ActiveDevice = null,
            IsLive = false,
            HostStatus = PreviewHostStatusKind.Absent,
            ReportedFormatStreamGeneration = null,
        };

        if (cleared.IsAttached && cleared.DesiredDevice is not null)
            return cleared.StartOpen(cleared.DesiredDevice, cleared.MaxResolution);

        return new PreviewLifecycleStep(
            cleared with { StatusDescription = IdleDescription },
            [
                new PreviewEffect.ClearFrameSlots(),
                new PreviewEffect.InvalidateVisual(),
            ]);
    }

    private PreviewLifecycleStep CoalesceDuringOpen()
    {
        // If the in-flight open still matches the latest desired device and
        // resolution and has not already been invalidated, keep waiting for it.
        if (MatchesActiveDesired())
            return NoOp();

        var alreadyInvalidated = CurrentGeneration != ActiveHostGeneration;
        var nextGen = CurrentGeneration + 1;
        var effects = new List<PreviewEffect>(4);

        if (!alreadyInvalidated)
            effects.Add(new PreviewEffect.CancelHostOpen(ActiveHostGeneration));

        var next = this with { CurrentGeneration = nextGen };

        if (DesiredDevice is null)
        {
            next = next with
            {
                IsLive = false,
                HostStatus = PreviewHostStatusKind.Absent,
                StatusDescription = IdleDescription,
                LastError = null,
                ReportedFormatStreamGeneration = null,
            };
            effects.Add(new PreviewEffect.ClearFrameSlots());
            effects.Add(new PreviewEffect.InvalidateVisual());
            effects.Add(new PreviewEffect.UpdateStatus(false, IdleDescription, null));
        }

        return new PreviewLifecycleStep(next, effects);
    }

    private PreviewLifecycleStep StartOpen(DeviceInfo device, PreviewResolution maxResolution)
    {
        var nextGen = CurrentGeneration + 1;
        var next = this with
        {
            Phase = PreviewLifecyclePhase.Opening,
            CurrentGeneration = nextGen,
            ActiveHostGeneration = nextGen,
            ActiveDevice = device,
            ActiveMaxResolution = maxResolution,
            IsLive = false,
            HostStatus = PreviewHostStatusKind.Starting,
            StatusDescription = ConnectingDescription,
            LastError = null,
            ReportedFormatStreamGeneration = null,
        };

        return new PreviewLifecycleStep(
            next,
            [
                new PreviewEffect.OpenHost(device, maxResolution, nextGen),
                new PreviewEffect.UpdateStatus(false, ConnectingDescription, null),
            ]);
    }

    private PreviewLifecycleStep BeginDispose(bool clearError)
    {
        var nextGen = CurrentGeneration + 1;
        var nextError = clearError ? null : LastError;
        var next = this with
        {
            Phase = PreviewLifecyclePhase.Disposing,
            CurrentGeneration = nextGen,
            IsLive = false,
            HostStatus = PreviewHostStatusKind.Absent,
            StatusDescription = IdleDescription,
            LastError = nextError,
            ReportedFormatStreamGeneration = null,
        };

        return new PreviewLifecycleStep(
            next,
            [
                new PreviewEffect.DisposeHost(ActiveHostGeneration),
                new PreviewEffect.ClearFrameSlots(),
                new PreviewEffect.InvalidateVisual(),
                new PreviewEffect.UpdateStatus(false, IdleDescription, nextError),
            ]);
    }

    private PreviewLifecycleStep TransitionToIdle(bool clearError)
    {
        var nextError = clearError ? null : LastError;
        var next = this with
        {
            IsLive = false,
            HostStatus = PreviewHostStatusKind.Absent,
            StatusDescription = IdleDescription,
            LastError = nextError,
            ReportedFormatStreamGeneration = null,
        };

        return new PreviewLifecycleStep(
            next,
            [
                new PreviewEffect.ClearFrameSlots(),
                new PreviewEffect.InvalidateVisual(),
                new PreviewEffect.UpdateStatus(false, IdleDescription, nextError),
            ]);
    }

    private bool IsCurrentActiveHost(long generation) =>
        Phase == PreviewLifecyclePhase.Active
        && generation == ActiveHostGeneration
        && generation == CurrentGeneration;

    private bool MatchesActiveDesired() =>
        IsAttached
        && CurrentGeneration == ActiveHostGeneration
        && DesiredDevice is not null
        && ActiveDevice is not null
        && DesiredDevice.Id == ActiveDevice.Id
        && MaxResolution == ActiveMaxResolution;

    private PreviewLifecycleStep NoOp() => new(this, []);
}

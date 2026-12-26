using Periphery.Camera.Internal;
using Periphery.Camera.Testing;
using Periphery.Camera.Tests.Fakes;
using Periphery.Testing;

namespace Periphery.Camera.Tests;

/// <summary>
/// Deterministic lifecycle and concurrency regression tests for issue #369:
/// start-failure mode rollback, cross-mode <see cref="CameraSession.StopCaptureAsync"/>
/// guard, start-vs-dispose mutual exclusion, idempotent shared teardown, atomic
/// frame timestamp reads, stale-permit-free pool waiting, and
/// <see cref="CameraDevice.OpenSessionAsync"/> races / clock forwarding.
/// </summary>
[Collection("Camera")]
public sealed class CameraSessionLifecycleTests
{
    private static readonly TimeSpan Patience = TestHelpers.Patience;

    // ── Bug 1: Start-failure mode rollback ─────────────────────────────

    [Fact]
    public async Task StartCaptureAsync_BackendStartFails_ReleasesModeAndAllowsRetry()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        int attempts = 0;
        backend.OnStartCapture = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("Simulated start failure");
            return Task.CompletedTask;
        };

        await using var session = await CreateSessionAsync(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartCaptureAsync());
        Assert.False(session.IsCapturing);
        Assert.False(inner.IsCapturing);

        await session.StartCaptureAsync();
        Assert.True(session.IsCapturing);

        using var frame = await session.ReadFrameAsync();
        Assert.Equal(640, frame.Width);

        await session.StopCaptureAsync();
        Assert.False(session.IsCapturing);
    }

    [Fact]
    public async Task CaptureAsync_BackendStartFails_ReleasesModeAndAllowsRetry()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        int attempts = 0;
        backend.OnStartCapture = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("Simulated start failure");
            return Task.CompletedTask;
        };

        await using var session = await CreateSessionAsync(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var frame in session.CaptureAsync())
                frame.Dispose();
        });
        Assert.False(session.IsCapturing);
        Assert.False(inner.IsCapturing);

        using var cts = new CancellationTokenSource();
        int count = 0;
        await foreach (var frame in session.CaptureAsync(ct: cts.Token))
        {
            frame.Dispose();
            if (++count >= 1) cts.Cancel();
        }
        Assert.True(count >= 1);
        Assert.False(session.IsCapturing);
    }

    // ── Bug 2: Cross-mode StopCaptureAsync guard ───────────────────────

    [Fact]
    public async Task StopCaptureAsync_WhileCaptureAsyncActive_ThrowsAndLeavesStreamRunning()
    {
        await using var session = await TestHelpers.CreateSessionWithBackend();

        using var cts = new CancellationTokenSource();
        int count = 0;
        await foreach (var frame in session.CaptureAsync(ct: cts.Token))
        {
            frame.Dispose();
            count++;
            if (count == 1)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.StopCaptureAsync());
                Assert.True(session.IsCapturing);
            }
            else if (count >= 2)
            {
                cts.Cancel();
            }
        }

        Assert.True(count >= 2);
        Assert.False(session.IsCapturing);
    }

    [Fact]
    public async Task StopProducerAsync_StaleGeneration_DoesNotStopRestartedPullCapture()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        await using var session = await CreateSessionAsync(backend);

        await session.StartCaptureAsync();
        long gen1 = session.CaptureGeneration;
        await session.StopCaptureAsync();
        Assert.Equal(1, backend.StopCaptureCalls);

        await session.StartCaptureAsync();
        Assert.True(session.IsCapturing);
        Assert.True(inner.IsCapturing);
        Assert.NotEqual(gen1, session.CaptureGeneration);

        // A delayed stop carrying capture #1's mode and generation must not tear down capture #2.
        await session.StopProducerAsync(expectedMode: 2, expectedGeneration: gen1);
        Assert.True(session.IsCapturing);
        Assert.True(inner.IsCapturing);
        Assert.Equal(1, backend.StopCaptureCalls);

        using var frame = await session.ReadFrameAsync();
        Assert.Equal(640, frame.Width);

        await session.StopCaptureAsync();
        Assert.False(session.IsCapturing);
        Assert.False(inner.IsCapturing);
        Assert.Equal(2, backend.StopCaptureCalls);
    }

    [Fact]
    public async Task StopCaptureAsync_CalledDuringStart_StopsNewlyStartedCapture()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnStartCapture = async _ =>
        {
            startEntered.TrySetResult();
            await startGate.Task;
        };

        await using var session = await CreateSessionAsync(backend);

        // Mode 2 is claimed and _stopLock is held inside backend StartCaptureAsync,
        // before _captureGeneration is incremented.
        var startTask = session.StartCaptureAsync();
        await startEntered.Task.WaitAsync(Patience);

        // StopCaptureAsync must wait for _stopLock and stop the newly started capture,
        // not silently return due to a pre-lock stale generation snapshot.
        var stopTask = session.StopCaptureAsync();
        Assert.False(stopTask.IsCompleted);

        startGate.SetResult();
        await Task.WhenAll(startTask, stopTask).WaitAsync(Patience);

        Assert.False(session.IsCapturing);
        Assert.False(inner.IsCapturing);
        Assert.Equal(1, backend.StopCaptureCalls);
    }

    [Fact]
    public async Task StopCaptureAsync_WhenIdle_ReturnsImmediatelyWithoutAffectingSubsequentCapture()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        await using var session = await CreateSessionAsync(backend);

        var stopTask = session.StopCaptureAsync();
        Assert.True(stopTask.IsCompletedSuccessfully);
        await stopTask;

        Assert.Equal(0, backend.StopCaptureCalls);

        await session.StartCaptureAsync();
        Assert.True(session.IsCapturing);
        Assert.True(inner.IsCapturing);

        using var frame = await session.ReadFrameAsync();
        Assert.Equal(640, frame.Width);

        await session.StopCaptureAsync();
        Assert.False(session.IsCapturing);
        Assert.Equal(1, backend.StopCaptureCalls);
    }

    // ── Bug 3: Start-vs-dispose mutual exclusion & shared DisposeTask ──

    [Fact]
    public async Task StartCaptureAsync_DisposedDuringStart_StopsBackendAndDefersBackendDispose()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnStartCapture = async _ =>
        {
            startEntered.TrySetResult();
            await startGate.Task;
        };

        var session = await CreateSessionAsync(backend);

        var startTask = session.StartCaptureAsync();
        await startEntered.Task.WaitAsync(Patience);

        var disposeTask = session.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);
        Assert.False(inner.IsDisposed);

        startGate.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => startTask.WaitAsync(Patience));
        await disposeTask.WaitAsync(Patience);

        Assert.False(inner.IsCapturing);
        Assert.False(session.IsCapturing);
        Assert.True(inner.IsDisposed);
        Assert.True(backend.StopCaptureCalls >= 1);
    }

    [Fact]
    public async Task SessionDisposeAsync_ConcurrentCallers_AwaitSameTeardown()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnDispose = async () =>
        {
            disposeEntered.TrySetResult();
            await disposeGate.Task;
        };

        var session = await CreateSessionAsync(backend);

        var dispose1 = session.DisposeAsync().AsTask();
        await disposeEntered.Task.WaitAsync(Patience);

        var dispose2 = session.DisposeAsync().AsTask();
        Assert.False(dispose1.IsCompleted);
        Assert.False(dispose2.IsCompleted);
        Assert.Equal(1, backend.DisposeCalls);

        disposeGate.SetResult();
        await Task.WhenAll(dispose1, dispose2).WaitAsync(Patience);

        Assert.Equal(1, backend.DisposeCalls);
        Assert.True(inner.IsDisposed);
    }

    // ── Bug 4: Atomic LastFrameTimestamp reads ─────────────────────────

    [Fact]
    public async Task Metrics_LastFrameTimestamp_NeverTearsUnderConcurrentUpdates()
    {
        const long step = 1_000_000_000L;
        const long offset = 42L;
        const int targetFrames = 200;

        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        long index = 0;
        backend.OnReadRawFrame = raw =>
        {
            long n = Interlocked.Increment(ref index);
            return raw with { Timestamp = TimeSpan.FromTicks(n * step + offset) };
        };

        await using var session = await CreateSessionAsync(backend);

        using var done = new CancellationTokenSource();
        var observer = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                var ts = session.Metrics.LastFrameTimestamp;
                if (ts is { } value)
                {
                    Assert.True(
                        value.Ticks >= step + offset && (value.Ticks - offset) % step == 0,
                        $"Observed torn or invalid timestamp ticks: {value.Ticks}");
                }
            }
        });

        try
        {
            await session.StartCaptureAsync();
            for (int i = 0; i < targetFrames; i++)
            {
                using var frame = await session.ReadFrameAsync();
            }
            await session.StopCaptureAsync();
        }
        finally
        {
            done.Cancel();
            await observer.WaitAsync(Patience);
        }

        var finalTs = session.Metrics.LastFrameTimestamp;
        Assert.NotNull(finalTs);
        Assert.Equal(0, (finalTs!.Value.Ticks - offset) % step);
    }

    // ── Bug 5: CameraFramePool WaitForReturnAsync stale permits ────────

    [Fact]
    public async Task CameraFramePool_WaitForReturnAsync_DoesNotAccumulateStalePermits()
    {
        var pool = new CameraFramePool();
        int frameSize = CameraFrameLayout.FrameSize(CameraPixelFormat.Gray8, 4, 4);
        pool.Seed(frameSize, bufferCount: 2);

        var raw = new RawCameraFrame
        {
            Data = new byte[frameSize],
            Width = 4,
            Height = 4,
            PixelFormat = CameraPixelFormat.Gray8,
            Timestamp = TimeSpan.Zero,
            PlaneCount = 1,
            Planes = PlaneLayout.DescribePlanes(CameraPixelFormat.Gray8, 4, 4, 4),
        };

        // Return 5 frames while nobody is waiting.
        for (int i = 0; i < 5; i++)
        {
            using var delivered = pool.TryDeliver(in raw);
            Assert.NotNull(delivered);
        }

        // Hold all buffers so the pool is empty.
        var held1 = pool.TryDeliver(in raw);
        using var held2 = pool.TryDeliver(in raw);
        Assert.NotNull(held1);
        Assert.NotNull(held2);
        Assert.Null(pool.TryDeliver(in raw));

        // WaitForReturnAsync must stay incomplete until a frame is actually returned.
        var wait = pool.WaitForReturnAsync(CancellationToken.None);
        Assert.False(wait.IsCompleted);

        held1!.Dispose();
        await wait.WaitAsync(Patience);

        using var afterReturn = pool.TryDeliver(in raw);
        Assert.NotNull(afterReturn);
    }

    // ── Bug 6: CameraDevice races & clock forwarding ───────────────────

    [Fact]
    public async Task CameraDevice_OpenSessionAsync_ConcurrentCalls_OnlyOneSucceeds()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var configureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnConfigure = async _ =>
        {
            configureEntered.TrySetResult();
            await configureGate.Task;
        };

        await using var device = await OpenDeviceAsync(backend);

        var open1 = device.OpenSessionAsync(TestHelpers.DefaultConfig);
        await configureEntered.Task.WaitAsync(Patience);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => device.OpenSessionAsync(TestHelpers.DefaultConfig));

        configureGate.SetResult();
        await using var session = await open1.WaitAsync(Patience);
        Assert.NotNull(session);
        Assert.Equal(1, backend.ConfigureCalls);
    }

    [Fact]
    public async Task CameraDevice_OpenSessionAsync_ConfigureFails_ReleasesActiveSessionFlag()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        int attempts = 0;
        backend.OnConfigure = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("Simulated configure failure");
            return Task.CompletedTask;
        };

        await using var device = await OpenDeviceAsync(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => device.OpenSessionAsync(TestHelpers.DefaultConfig));

        await using var session = await device.OpenSessionAsync(TestHelpers.DefaultConfig);
        Assert.NotNull(session);
        Assert.Equal(2, backend.ConfigureCalls);
    }

    [Fact]
    public async Task CameraDevice_OpenSessionAsync_DisposedDuringConfigure_DefersBackendDispose()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var configureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnConfigure = async _ =>
        {
            configureEntered.TrySetResult();
            await configureGate.Task;
        };

        var device = await OpenDeviceAsync(backend);

        var openTask = device.OpenSessionAsync(TestHelpers.DefaultConfig);
        await configureEntered.Task.WaitAsync(Patience);

        var disposeTask = device.DisposeAsync().AsTask();
        Assert.False(disposeTask.IsCompleted);
        Assert.False(inner.IsDisposed);

        configureGate.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => openTask.WaitAsync(Patience));
        await disposeTask.WaitAsync(Patience);
        Assert.False(device.HasActiveSession);
        Assert.True(inner.IsDisposed);
        Assert.Equal(1, backend.DisposeCalls);
    }

    [Fact]
    public async Task CameraDevice_DisposeAsync_HungConfigure_AbandonsWithinBudgetAndDisposesWhenUnblocked()
    {
        var time = new TimerSignalingFakeTimeProvider();
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var configureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnConfigure = async _ =>
        {
            configureEntered.TrySetResult();
            await configureGate.Task;
        };

        var deviceId = $"TEST\\CAM\\BOUNDED-{Guid.NewGuid():N}";
        await backend.OpenAsync(CancellationToken.None);
        var device = new CameraDevice(TestHelpers.CreateDeviceInfo(deviceId), backend, timeProvider: time);

        var openTask = device.OpenSessionAsync(TestHelpers.DefaultConfig);
        await configureEntered.Task.WaitAsync(Patience);

        var disposeTask = device.DisposeAsync().AsTask();
        await TestHelpers.TimerArmedAsync(time, BoundedTeardown.BackendDisposeBudget);
        time.Advance(BoundedTeardown.BackendDisposeBudget);

        await disposeTask.WaitAsync(Patience);
        Assert.Equal(0, backend.DisposeCalls);
        Assert.NotNull(PendingTeardowns.Find(device.DeviceInfo.Id));

        configureGate.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => openTask.WaitAsync(Patience));
        await PendingTeardowns.WhenClearedAsync(device.DeviceInfo.Id).WaitAsync(Patience);
        Assert.Equal(1, backend.DisposeCalls);
        Assert.Null(PendingTeardowns.Find(device.DeviceInfo.Id));
    }

    [Fact]
    public async Task CameraDevice_DisposeAsync_ConcurrentCallers_AwaitSameBackendDispose()
    {
        var inner = new InMemoryCameraBackend();
        var backend = new HookedBackend(inner);
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        backend.OnDispose = async () =>
        {
            disposeEntered.TrySetResult();
            await disposeGate.Task;
        };

        var device = await OpenDeviceAsync(backend);

        var dispose1 = device.DisposeAsync().AsTask();
        await disposeEntered.Task.WaitAsync(Patience);

        var dispose2 = device.DisposeAsync().AsTask();
        Assert.False(dispose1.IsCompleted);
        Assert.False(dispose2.IsCompleted);
        Assert.Equal(1, backend.DisposeCalls);

        disposeGate.SetResult();
        await Task.WhenAll(dispose1, dispose2).WaitAsync(Patience);

        Assert.Equal(1, backend.DisposeCalls);
        Assert.True(inner.IsDisposed);
    }

    [Fact]
    public async Task CameraDevice_OpenSessionAsync_ForwardsDeviceTimeProvider_WhenNull()
    {
        var time = new TimerSignalingFakeTimeProvider();
        var inner = new InMemoryCameraBackend { HangOnRead = true };
        var backend = new HookedBackend(inner);
        await using var device = await OpenDeviceAsync(backend, timeProvider: time);

        await using var session = await device.OpenSessionAsync(TestHelpers.DefaultConfig);
        await session.StartCaptureAsync();

        var timeout = TimeSpan.FromSeconds(5);
        var readTask = session.ReadFrameAsync(new CameraCaptureOptions(timeout));

        await TestHelpers.TimerArmedAsync(time, timeout);
        time.Advance(timeout);

        await Assert.ThrowsAsync<CameraTimeoutException>(() => readTask.WaitAsync(Patience));
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static async Task<CameraDevice> OpenDeviceAsync(
        ICameraBackend backend, TimeProvider? timeProvider = null)
    {
        await backend.OpenAsync(CancellationToken.None);
        return new CameraDevice(TestHelpers.CreateDeviceInfo(), backend, timeProvider: timeProvider);
    }

    private static async Task<CameraSession> CreateSessionAsync(
        ICameraBackend backend,
        CameraSessionOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        var device = await OpenDeviceAsync(backend, timeProvider);
        await backend.ConfigureAsync(TestHelpers.DefaultConfig, CancellationToken.None);
        return new CameraSession(
            device, ownsDevice: true, backend, TestHelpers.DefaultConfig,
            options ?? new(), timeProvider: timeProvider);
    }

    private sealed class HookedBackend(ICameraBackend inner) : ICameraBackend
    {
        private int _configureCalls;
        private int _stopCaptureCalls;
        private int _disposeCalls;

        public Func<CameraConfiguration, Task>? OnConfigure { get; set; }
        public Func<CancellationToken, Task>? OnStartCapture { get; set; }
        public Func<RawCameraFrame, RawCameraFrame>? OnReadRawFrame { get; set; }
        public Func<Task>? OnDispose { get; set; }

        public int ConfigureCalls => Volatile.Read(ref _configureCalls);
        public int StopCaptureCalls => Volatile.Read(ref _stopCaptureCalls);
        public int DisposeCalls => Volatile.Read(ref _disposeCalls);

        public string NativeEndpointId => inner.NativeEndpointId;
        public Task OpenAsync(CancellationToken ct) => inner.OpenAsync(ct);
        public Task<IReadOnlyList<CameraFormat>> GetFormatsAsync(CancellationToken ct) => inner.GetFormatsAsync(ct);
        public Task<IReadOnlyList<CameraControlInfo>> GetControlsAsync(CancellationToken ct) => inner.GetControlsAsync(ct);
        public Task<CameraControlState?> GetControlAsync(CameraControlKind control, CancellationToken ct) => inner.GetControlAsync(control, ct);
        public Task SetControlAsync(CameraControlKind control, double value, CancellationToken ct) => inner.SetControlAsync(control, value, ct);
        public Task ResetControlAsync(CameraControlKind control, CancellationToken ct) => inner.ResetControlAsync(control, ct);

        public async Task ConfigureAsync(CameraConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref _configureCalls);
            if (OnConfigure is { } hook)
                await hook(configuration).ConfigureAwait(false);
            await inner.ConfigureAsync(configuration, ct).ConfigureAwait(false);
        }

        public async Task StartCaptureAsync(CancellationToken ct)
        {
            if (OnStartCapture is { } hook)
                await hook(ct).ConfigureAwait(false);
            await inner.StartCaptureAsync(ct).ConfigureAwait(false);
        }

        public async Task<RawCameraFrame> ReadRawFrameAsync(CancellationToken ct)
        {
            var raw = await inner.ReadRawFrameAsync(ct).ConfigureAwait(false);
            return OnReadRawFrame is { } hook ? hook(raw) : raw;
        }

        public Task StopCaptureAsync()
        {
            Interlocked.Increment(ref _stopCaptureCalls);
            return inner.StopCaptureAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCalls);
            if (OnDispose is { } hook)
                await hook().ConfigureAwait(false);
            await inner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

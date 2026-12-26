// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Periphery;

namespace Periphery.Camera.Avalonia.Tests;

public sealed class PreviewLifecycleCoreTests
{
    private static DeviceInfo Camera(string id) => new()
    {
        Id = new DeviceId(id),
        Name = id,
        Category = DeviceCategory.Camera,
    };

    [Fact]
    public void Attach_Connect_Detach_ReAttach_CleanlyReArms()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        Assert.False(state.IsAttached);
        Assert.Equal(PreviewLifecyclePhase.Idle, state.Phase);
        Assert.False(state.ShouldTickRenderTimer());

        // Attach with no device stays idle and does not tick.
        var s1 = state.Transition(new PreviewEvent.Attached());
        state = s1.State;
        Assert.True(state.IsAttached);
        Assert.Empty(s1.Effects);
        Assert.False(state.ShouldTickRenderTimer());

        // Select cam A -> opens cam A.
        var s2 = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = s2.State;
        var open1 = Assert.Single(s2.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open1.Device);
        Assert.Equal(PreviewLifecycleCore.DefaultMaxResolution, open1.MaxResolution);
        Assert.Equal(PreviewLifecyclePhase.Opening, state.Phase);
        Assert.True(state.ShouldTickRenderTimer());

        // Complete open and go active.
        var s3 = state.Transition(new PreviewEvent.HostOpenCompleted(open1.Generation));
        state = s3.State;
        Assert.Empty(s3.Effects);
        Assert.Equal(PreviewLifecyclePhase.Active, state.Phase);

        var s4 = state.Transition(new PreviewEvent.HostStatusChanged(
            open1.Generation, PreviewHostStatusKind.Active, "Streaming"));
        state = s4.State;
        Assert.True(state.IsLive);
        Assert.Equal("Streaming", state.StatusDescription);
        Assert.True(state.ShouldTickRenderTimer());

        // Detach disposes active host, clears slots, stops timer.
        var s5 = state.Transition(new PreviewEvent.Detached());
        state = s5.State;
        var dispose1 = Assert.Single(s5.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Equal(open1.Generation, dispose1.Generation);
        Assert.Contains(s5.Effects, e => e is PreviewEffect.ClearFrameSlots);
        Assert.False(state.IsAttached);
        Assert.False(state.IsLive);
        Assert.Equal(PreviewLifecycleCore.IdleDescription, state.StatusDescription);
        Assert.Equal(PreviewLifecyclePhase.Disposing, state.Phase);
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: true));

        // Dispose completes while detached -> idle.
        var s6 = state.Transition(new PreviewEvent.HostDisposed(open1.Generation));
        state = s6.State;
        Assert.Equal(PreviewLifecyclePhase.Idle, state.Phase);

        // Re-attach cleanly re-arms and opens cam A again with a new generation.
        var s7 = state.Transition(new PreviewEvent.Attached());
        state = s7.State;
        var open2 = Assert.Single(s7.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open2.Device);
        Assert.True(open2.Generation > open1.Generation);
        Assert.Equal(PreviewLifecyclePhase.Opening, state.Phase);
        Assert.True(state.ShouldTickRenderTimer());
    }

    [Fact]
    public void DeviceSetBeforeAttach_DefersOpenUntilAttached()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        var s1 = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = s1.State;
        Assert.Empty(s1.Effects);
        Assert.Equal(PreviewLifecyclePhase.Idle, state.Phase);

        var s2 = state.Transition(new PreviewEvent.Attached());
        state = s2.State;
        var open = Assert.Single(s2.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open.Device);
    }

    [Fact]
    public void DetachWhileOpenInFlight_ImmediatelyDisposesCompletedHost()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        state = state.Transition(new PreviewEvent.Attached()).State;
        var openStep = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = openStep.State;
        var open = Assert.Single(openStep.Effects.OfType<PreviewEffect.OpenHost>());

        // Detach while ForDeviceAsync is still in flight.
        var detachStep = state.Transition(new PreviewEvent.Detached());
        state = detachStep.State;
        var cancel = Assert.Single(detachStep.Effects.OfType<PreviewEffect.CancelHostOpen>());
        Assert.Equal(open.Generation, cancel.Generation);
        Assert.Equal(PreviewLifecyclePhase.Opening, state.Phase);

        // Open raced cancellation and completed anyway -> must emit immediate DisposeHost.
        var completedStep = state.Transition(new PreviewEvent.HostOpenCompleted(open.Generation));
        state = completedStep.State;
        var dispose = Assert.Single(completedStep.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Equal(open.Generation, dispose.Generation);
        Assert.Equal(PreviewLifecyclePhase.Disposing, state.Phase);

        var disposedStep = state.Transition(new PreviewEvent.HostDisposed(open.Generation));
        state = disposedStep.State;
        Assert.Equal(PreviewLifecyclePhase.Idle, state.Phase);
    }

    [Fact]
    public void DetachThenReAttachWhileOpenInFlight_DisposesOldHostThenReopensFresh()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        state = state.Transition(new PreviewEvent.Attached()).State;
        var openStep = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = openStep.State;
        var open1 = Assert.Single(openStep.Effects.OfType<PreviewEffect.OpenHost>());

        state = state.Transition(new PreviewEvent.Detached()).State;
        var reattach = state.Transition(new PreviewEvent.Attached());
        state = reattach.State;
        Assert.Empty(reattach.Effects.OfType<PreviewEffect.OpenHost>());

        // Old open completes -> disposed (its CTS was cancelled on detach).
        var completed = state.Transition(new PreviewEvent.HostOpenCompleted(open1.Generation));
        state = completed.State;
        Assert.Single(completed.Effects.OfType<PreviewEffect.DisposeHost>());

        // Old host finishes disposing -> opens cam A cleanly on a new generation.
        var disposed = state.Transition(new PreviewEvent.HostDisposed(open1.Generation));
        state = disposed.State;
        var open2 = Assert.Single(disposed.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open2.Device);
        Assert.True(open2.Generation > open1.Generation);
    }

    [Fact]
    public void RapidDeviceFlip_A_B_C_DuringOpen_CoalescesAndNeverOpensB()
    {
        var camA = Camera("cam-a");
        var camB = Camera("cam-b");
        var camC = Camera("cam-c");
        var opened = new List<DeviceInfo>();

        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;

        var stepA = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = stepA.State;
        var openA = Assert.Single(stepA.Effects.OfType<PreviewEffect.OpenHost>());
        opened.Add(openA.Device);

        // Rapid flips B -> C while A is still opening.
        var stepB = state.Transition(new PreviewEvent.DeviceChanged(camB));
        state = stepB.State;
        Assert.Empty(stepB.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Single(stepB.Effects.OfType<PreviewEffect.CancelHostOpen>());

        var stepC = state.Transition(new PreviewEvent.DeviceChanged(camC));
        state = stepC.State;
        Assert.Empty(stepC.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Empty(stepC.Effects.OfType<PreviewEffect.CancelHostOpen>());

        // A completes -> immediately disposed because desired is C.
        var completedA = state.Transition(new PreviewEvent.HostOpenCompleted(openA.Generation));
        state = completedA.State;
        var disposeA = Assert.Single(completedA.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Equal(openA.Generation, disposeA.Generation);
        Assert.Empty(completedA.Effects.OfType<PreviewEffect.OpenHost>());

        // A finishes disposing -> opens C directly; B was never opened.
        var disposedA = state.Transition(new PreviewEvent.HostDisposed(openA.Generation));
        state = disposedA.State;
        var openC = Assert.Single(disposedA.Effects.OfType<PreviewEffect.OpenHost>());
        opened.Add(openC.Device);

        Assert.Equal([camA, camC], opened);
    }

    [Fact]
    public void RapidDeviceFlip_A_B_C_DuringDispose_NeverOpensB()
    {
        var camA = Camera("cam-a");
        var camB = Camera("cam-b");
        var camC = Camera("cam-c");

        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var openA = Assert.Single(state.Transition(new PreviewEvent.DeviceChanged(camA)).Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.DeviceChanged(camA)).State;
        state = state.Transition(new PreviewEvent.HostOpenCompleted(openA.Generation)).State;

        var switchToB = state.Transition(new PreviewEvent.DeviceChanged(camB));
        state = switchToB.State;
        Assert.Single(switchToB.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Empty(switchToB.Effects.OfType<PreviewEffect.OpenHost>());

        var switchToC = state.Transition(new PreviewEvent.DeviceChanged(camC));
        state = switchToC.State;
        Assert.Empty(switchToC.Effects.OfType<PreviewEffect.OpenHost>());

        var disposedA = state.Transition(new PreviewEvent.HostDisposed(openA.Generation));
        var openC = Assert.Single(disposedA.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camC, openC.Device);
    }

    [Fact]
    public void RapidDeviceFlip_A_B_A_DuringOpen_StillDisposesCancelledAAndReopensFresh()
    {
        var camA = Camera("cam-a");
        var camB = Camera("cam-b");

        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var sA1 = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = sA1.State;
        var open1 = Assert.Single(sA1.Effects.OfType<PreviewEffect.OpenHost>());

        // Flip to B cancels open1.
        var sB = state.Transition(new PreviewEvent.DeviceChanged(camB));
        state = sB.State;
        Assert.Single(sB.Effects.OfType<PreviewEffect.CancelHostOpen>());

        // Flip back to A while open1 is still in flight.
        state = state.Transition(new PreviewEvent.DeviceChanged(camA)).State;

        // Because open1's token was already cancelled, completing open1 must dispose it
        // and reopen A on a fresh generation rather than keeping a cancelled host.
        var completed = state.Transition(new PreviewEvent.HostOpenCompleted(open1.Generation));
        state = completed.State;
        Assert.Single(completed.Effects.OfType<PreviewEffect.DisposeHost>());

        var disposed = state.Transition(new PreviewEvent.HostDisposed(open1.Generation));
        var open2 = Assert.Single(disposed.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open2.Device);
        Assert.True(open2.Generation > open1.Generation);
    }

    [Fact]
    public void SupersededOpenFailure_IsIgnoredAndOpensLatestDesiredDevice()
    {
        var camA = Camera("cam-a");
        var camC = Camera("cam-c");

        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var sA = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = sA.State;
        var openA = Assert.Single(sA.Effects.OfType<PreviewEffect.OpenHost>());

        state = state.Transition(new PreviewEvent.DeviceChanged(camC)).State;

        var failed = state.Transition(
            new PreviewEvent.HostOpenFailed(openA.Generation, new OperationCanceledException()));
        state = failed.State;

        Assert.Null(state.LastError);
        var openC = Assert.Single(failed.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camC, openC.Device);
    }

    [Fact]
    public void StaleCallbacksFromPreviousGeneration_AreIgnored()
    {
        var camA = Camera("cam-a");
        var camB = Camera("cam-b");

        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;

        var sA = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = sA.State;
        var openA = Assert.Single(sA.Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.HostOpenCompleted(openA.Generation)).State;

        // Switch to B.
        state = state.Transition(new PreviewEvent.DeviceChanged(camB)).State;
        var disposedA = state.Transition(new PreviewEvent.HostDisposed(openA.Generation));
        state = disposedA.State;
        var openB = Assert.Single(disposedA.Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.HostOpenCompleted(openB.Generation)).State;
        state = state.Transition(new PreviewEvent.HostStatusChanged(
            openB.Generation, PreviewHostStatusKind.Active, "B streaming")).State;

        // Now deliver every kind of stale callback tagged with gen A.
        var staleErr = new InvalidOperationException("stale boom");
        var afterStatus = state.Transition(new PreviewEvent.HostStatusChanged(
            openA.Generation, PreviewHostStatusKind.Unavailable, "A dead", staleErr));
        Assert.Same(state, afterStatus.State);
        Assert.Empty(afterStatus.Effects);

        var afterFault = state.Transition(new PreviewEvent.CaptureFaulted(openA.Generation, staleErr));
        Assert.Same(state, afterFault.State);
        Assert.Empty(afterFault.Effects);

        var afterFormat = state.Transition(new PreviewEvent.FormatRejected(openA.Generation, staleErr));
        Assert.Same(state, afterFormat.State);
        Assert.Empty(afterFormat.Effects);

        var afterFail = state.Transition(new PreviewEvent.HostOpenFailed(openA.Generation, staleErr));
        Assert.Same(state, afterFail.State);
        Assert.Empty(afterFail.Effects);

        var afterDisposed = state.Transition(new PreviewEvent.HostDisposed(openA.Generation));
        Assert.Same(state, afterDisposed.State);
        Assert.Empty(afterDisposed.Effects);

        Assert.True(state.IsLive);
        Assert.Equal("B streaming", state.StatusDescription);
        Assert.Null(state.LastError);
    }

    [Fact]
    public void MaxResolutionChanged_WhileActive_RenegotiatesWithNewResolution()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        state = state.Transition(new PreviewEvent.Attached()).State;
        var open1Step = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = open1Step.State;
        var open1 = Assert.Single(open1Step.Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.HostOpenCompleted(open1.Generation)).State;

        var res1080 = new PreviewResolution(1920, 1080);
        var changeStep = state.Transition(new PreviewEvent.MaxResolutionChanged(res1080));
        state = changeStep.State;
        var dispose1 = Assert.Single(changeStep.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Equal(open1.Generation, dispose1.Generation);
        Assert.Equal(PreviewLifecyclePhase.Disposing, state.Phase);

        var disposedStep = state.Transition(new PreviewEvent.HostDisposed(open1.Generation));
        state = disposedStep.State;
        var open2 = Assert.Single(disposedStep.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.Equal(camA, open2.Device);
        Assert.Equal(res1080, open2.MaxResolution);
        Assert.True(open2.Generation > open1.Generation);
    }

    [Fact]
    public void MaxResolutionChanged_SameValue_IsNoOp()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var open1 = Assert.Single(state.Transition(new PreviewEvent.DeviceChanged(camA)).Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.DeviceChanged(camA)).State;
        state = state.Transition(new PreviewEvent.HostOpenCompleted(open1.Generation)).State;

        var same = state.Transition(new PreviewEvent.MaxResolutionChanged(PreviewLifecycleCore.DefaultMaxResolution));
        Assert.Same(state, same.State);
        Assert.Empty(same.Effects);
    }

    [Fact]
    public void FormatRejected_DedupesPerStreamGeneration()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var open = Assert.Single(state.Transition(new PreviewEvent.DeviceChanged(camA)).Effects.OfType<PreviewEffect.OpenHost>());
        state = state.Transition(new PreviewEvent.DeviceChanged(camA)).State;
        state = state.Transition(new PreviewEvent.HostOpenCompleted(open.Generation)).State;

        var err1 = new CameraConfigurationException("bad format 1");
        var err2 = new CameraConfigurationException("bad format 2");

        var first = state.Transition(new PreviewEvent.FormatRejected(open.Generation, err1, StreamGeneration: 0));
        state = first.State;
        Assert.Same(err1, state.LastError);
        Assert.Single(first.Effects.OfType<PreviewEffect.UpdateStatus>());

        // Duplicate on the same stream is suppressed.
        var dup = state.Transition(new PreviewEvent.FormatRejected(open.Generation, err2, StreamGeneration: 0));
        Assert.Same(state, dup.State);
        Assert.Empty(dup.Effects);

        // New stream generation re-arms format error reporting.
        var nextStream = state.Transition(new PreviewEvent.FormatRejected(open.Generation, err2, StreamGeneration: 1));
        state = nextStream.State;
        Assert.Same(err2, state.LastError);
        Assert.Single(nextStream.Effects.OfType<PreviewEffect.UpdateStatus>());
    }

    [Fact]
    public void ShouldTickRenderTimer_OnlyTicksWhenAttachedAndActiveConnectingOrPendingFrame()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;

        // Detached: never ticks even with pending frame.
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: false));
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: true));

        // Attached & Idle: ticks only when draining a pending frame.
        state = state.Transition(new PreviewEvent.Attached()).State;
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: false));
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: true));

        // Opening (connecting): ticks.
        var openStep = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = openStep.State;
        var open = Assert.Single(openStep.Effects.OfType<PreviewEffect.OpenHost>());
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: false));

        // Active & Starting: ticks.
        state = state.Transition(new PreviewEvent.HostOpenCompleted(open.Generation)).State;
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: false));

        // Active & Unavailable (unplugged, no pending frame): stops ticking.
        state = state.Transition(new PreviewEvent.HostStatusChanged(
            open.Generation, PreviewHostStatusKind.Unavailable, "Unplugged")).State;
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: false));
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: true));

        // Active & Streaming: ticks.
        state = state.Transition(new PreviewEvent.HostStatusChanged(
            open.Generation, PreviewHostStatusKind.Active, "Streaming")).State;
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: false));

        // Active & GaveUp: stops ticking unless draining pending frame.
        state = state.Transition(new PreviewEvent.HostStatusChanged(
            open.Generation, PreviewHostStatusKind.GaveUp, "Gave up")).State;
        Assert.False(state.ShouldTickRenderTimer(hasPendingFrame: false));
        Assert.True(state.ShouldTickRenderTimer(hasPendingFrame: true));
    }

    [Fact]
    public void UnexpectedHostOpenCompletion_StillEmitsDisposeHost()
    {
        var state = PreviewLifecycleCore.Initial;
        var step = state.Transition(new PreviewEvent.HostOpenCompleted(Generation: 42));
        Assert.Same(state, step.State);
        var dispose = Assert.Single(step.Effects.OfType<PreviewEffect.DisposeHost>());
        Assert.Equal(42, dispose.Generation);
    }

    [Fact]
    public void HostOpenFailed_OnCurrentGeneration_SurfacesErrorAndGoesIdle()
    {
        var camA = Camera("cam-a");
        var state = PreviewLifecycleCore.Initial;
        state = state.Transition(new PreviewEvent.Attached()).State;
        var openStep = state.Transition(new PreviewEvent.DeviceChanged(camA));
        state = openStep.State;
        var open = Assert.Single(openStep.Effects.OfType<PreviewEffect.OpenHost>());

        var err = new InvalidOperationException("no device");
        var failStep = state.Transition(new PreviewEvent.HostOpenFailed(open.Generation, err));
        state = failStep.State;

        Assert.Equal(PreviewLifecyclePhase.Idle, state.Phase);
        Assert.False(state.IsLive);
        Assert.Same(err, state.LastError);
        Assert.Equal("Failed to start: no device", state.StatusDescription);
        Assert.False(state.ShouldTickRenderTimer());
        Assert.Empty(failStep.Effects.OfType<PreviewEffect.OpenHost>());
        var update = Assert.Single(failStep.Effects.OfType<PreviewEffect.UpdateStatus>());
        Assert.False(update.IsLive);
        Assert.Same(err, update.LastError);
    }
}

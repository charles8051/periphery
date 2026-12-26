// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Periphery.Core;

namespace Periphery.Tests;

/// <summary>
/// Pure unit tests for <see cref="WatcherLedger"/> state transitions.
/// Zero I/O, zero locks, zero clocks.
/// </summary>
public class WatcherLedgerTests
{
    private static DeviceInfo MakeDevice(
        string id = "USB\\VID_1234&PID_5678\\1",
        string? name = "Test Device",
        DeviceCategory category = DeviceCategory.Usb,
        bool isActive = true) => new()
    {
        Id = id,
        Name = name,
        Category = category,
        IsActive = isActive,
        Status = DeviceStatus.OK,
    };

    // ── Lifecycle transitions ──────────────────────────────────────────

    [Fact]
    public void Lifecycle_IdleToStartingToRunningToDisposed()
    {
        var (starting, r1) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        Assert.Equal(WatcherStartResult.Begin, r1);
        Assert.Equal(WatcherPhase.Starting, starting.Phase);
        Assert.True(starting.SnapshotInFlight);

        var (alreadyStarting, r2) = WatcherLedger.BeginStart(starting);
        Assert.Equal(WatcherStartResult.AlreadyStarted, r2);
        Assert.Same(starting, alreadyStarting);

        var running = WatcherLedger.CommitStart(starting);
        Assert.Equal(WatcherPhase.Running, running.Phase);
        Assert.False(running.SnapshotInFlight);
        Assert.Empty(running.LiveStreamHandledIds);

        var (alreadyRunning, r3) = WatcherLedger.BeginStart(running);
        Assert.Equal(WatcherStartResult.AlreadyStarted, r3);
        Assert.Same(running, alreadyRunning);

        var disposed = WatcherLedger.Dispose(running);
        Assert.Equal(WatcherPhase.Disposed, disposed.Phase);
        Assert.False(disposed.SnapshotInFlight);
        Assert.Empty(disposed.KnownConnectedIds);
        Assert.Empty(disposed.LiveStreamHandledIds);

        var (afterDispose, r4) = WatcherLedger.BeginStart(disposed);
        Assert.Equal(WatcherStartResult.Disposed, r4);
        Assert.Same(disposed, afterDispose);
    }

    [Fact]
    public void RollBackStart_ClearsCacheAndClosesWindow_PreservesKnownConnectedIds()
    {
        var dev = MakeDevice(isActive: true);
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        var afterLiveAppear = WatcherLedger.Step(starting, new LiveAppeared(dev)).Ledger;
        var afterLiveActivate = WatcherLedger.Step(afterLiveAppear, new LiveActivated(dev)).Ledger;

        Assert.True(afterLiveActivate.SnapshotInFlight);
        Assert.Contains(dev.Id, afterLiveActivate.LiveStreamHandledIds);
        Assert.Contains(dev.Id, afterLiveActivate.DeviceCache.Keys);
        Assert.Contains(dev.Id, afterLiveActivate.KnownConnectedIds);

        var rolledBack = WatcherLedger.RollBackStart(afterLiveActivate);

        Assert.Equal(WatcherPhase.Idle, rolledBack.Phase);
        Assert.False(rolledBack.SnapshotInFlight);
        Assert.Empty(rolledBack.LiveStreamHandledIds);
        Assert.Empty(rolledBack.DeviceCache);
        // Preserved so a subsequent Disappeared for a device activated during a
        // failing start still cascades Deactivated.
        Assert.Contains(dev.Id, rolledBack.KnownConnectedIds);
    }

    [Fact]
    public void DisposedLedger_IgnoresEventObservations_AndStaysDisposed()
    {
        var dev = MakeDevice(isActive: true);
        var disposed = WatcherLedger.Dispose(WatcherLedger.Initial);

        WatcherObservation[] observations =
        [
            new SnapshotDeviceSeen(dev),
            new SnapshotDeviceAfterAppeared(dev),
            new LiveAppeared(dev),
            new LiveAppearedAfterRaise(dev),
            new LiveActivated(dev),
            new LiveDeactivated(dev with { IsActive = false }),
            new LiveDisappeared(dev),
            new LivePropertyChanged(dev, dev with { Name = "Renamed" }),
        ];

        foreach (var obs in observations)
        {
            var step = WatcherLedger.Step(disposed, obs);
            Assert.Same(disposed, step.Ledger);
            Assert.Empty(step.Effects);
        }

        Assert.Equal(WatcherPhase.Disposed, WatcherLedger.CommitStart(disposed).Phase);
        Assert.Equal(WatcherPhase.Disposed, WatcherLedger.RollBackStart(disposed).Phase);
        Assert.Equal(WatcherPhase.Disposed, WatcherLedger.Stop(disposed).Phase);
    }

    [Fact]
    public void Stop_ReturnsToIdle_ClearsKnownConnectedIdsAndClosesWindow()
    {
        var dev = MakeDevice(isActive: true);
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        var afterLive = WatcherLedger.Step(starting, new LiveAppeared(dev)).Ledger;
        var active = WatcherLedger.Step(afterLive, new LiveActivated(dev)).Ledger;

        var stopped = WatcherLedger.Stop(active);
        Assert.Equal(WatcherPhase.Idle, stopped.Phase);
        Assert.Empty(stopped.KnownConnectedIds);
        Assert.Empty(stopped.LiveStreamHandledIds);
        Assert.False(stopped.SnapshotInFlight);
    }

    // ── Snapshot supersession & activity reconciliation (ADR-0087) ─────

    [Fact]
    public void Snapshot_SkippedWhenLiveAppearedAlreadyHandledDevice()
    {
        var dev = MakeDevice(id: "USB\\1", isActive: true);
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        var afterLive = WatcherLedger.Step(starting, new LiveAppeared(dev)).Ledger;

        var seen = WatcherLedger.Step(afterLive, new SnapshotDeviceSeen(dev));
        Assert.Empty(seen.Effects);

        var after = WatcherLedger.Step(seen.Ledger, new SnapshotDeviceAfterAppeared(dev));
        Assert.Empty(after.Effects);
    }

    [Fact]
    public void Snapshot_SkippedWhenLiveDisappearedHandledDeviceBeforeOrDuringRaise()
    {
        var dev = MakeDevice(id: "USB\\1", isActive: true);
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);

        var seen = WatcherLedger.Step(starting, new SnapshotDeviceSeen(dev));
        var raise = Assert.IsType<RaiseAppeared>(Assert.Single(seen.Effects));
        Assert.Equal(dev.Id, raise.Device.Id);

        // Live Disappeared arrives while the public Appeared raise is in flight.
        var afterDisappear = WatcherLedger.Step(seen.Ledger, new LiveDisappeared(dev)).Ledger;
        Assert.DoesNotContain(dev.Id, afterDisappear.DeviceCache.Keys);
        Assert.Contains(dev.Id, afterDisappear.LiveStreamHandledIds);

        var after = WatcherLedger.Step(afterDisappear, new SnapshotDeviceAfterAppeared(dev));
        Assert.Empty(after.Effects);
        Assert.DoesNotContain(dev.Id, after.Ledger.KnownConnectedIds);
        Assert.DoesNotContain(dev.Id, after.Ledger.DeviceCache.Keys);
    }

    [Fact]
    public void LiveActivatedDuringSnapshot_UpgradesStaleInactiveWalkPayload_WithoutSuppressingAppeared()
    {
        var stale = MakeDevice(id: "USB\\1", isActive: false);
        var active = stale with { IsActive = true };

        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        var afterLive = WatcherLedger.Step(starting, new LiveActivated(active)).Ledger;

        // Activity edge must not enter LiveStreamHandledIds.
        Assert.DoesNotContain(stale.Id, afterLive.LiveStreamHandledIds);

        var seen = WatcherLedger.Step(afterLive, new SnapshotDeviceSeen(stale));
        var raise = Assert.IsType<RaiseAppeared>(Assert.Single(seen.Effects));
        Assert.True(raise.Device.IsActive);

        var after = WatcherLedger.Step(seen.Ledger, new SnapshotDeviceAfterAppeared(stale));
        // No duplicate RaiseActivated because KnownConnectedIds already contains the ID.
        Assert.DoesNotContain(after.Effects, e => e is RaiseActivated);
        var fanAppear = Assert.IsType<FanOutAppeared>(after.Effects[0]);
        Assert.True(fanAppear.Device.IsActive);
        var fanActivate = Assert.IsType<FanOutActivated>(after.Effects[1]);
        Assert.True(fanActivate.Device.IsActive);
    }

    [Fact]
    public void CloseSnapshotWindow_ClearsSupersessionSet()
    {
        var dev = MakeDevice(id: "USB\\1");
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);
        var afterLive = WatcherLedger.Step(starting, new LiveAppeared(dev)).Ledger;
        Assert.Contains(dev.Id, afterLive.LiveStreamHandledIds);

        var closed = WatcherLedger.CloseSnapshotWindow(afterLive);
        Assert.False(closed.SnapshotInFlight);
        Assert.Empty(closed.LiveStreamHandledIds);
    }

    // ── Unconditional active tracking (#368) ───────────────────────────

    [Fact]
    public void SnapshotAfterAppeared_RecordsActiveIdUnconditionally_SoDisappearCascadesDeactivated()
    {
        var dev = MakeDevice(id: "BT\\1", category: DeviceCategory.Bluetooth, isActive: true);
        var (starting, _) = WatcherLedger.BeginStart(WatcherLedger.Initial);

        var seen = WatcherLedger.Step(starting, new SnapshotDeviceSeen(dev));
        var after = WatcherLedger.Step(seen.Ledger, new SnapshotDeviceAfterAppeared(dev));

        Assert.Contains(dev.Id, after.Ledger.KnownConnectedIds);
        Assert.Collection(after.Effects,
            e => Assert.IsType<RaiseActivated>(e),
            e => Assert.IsType<FanOutAppeared>(e),
            e => Assert.IsType<FanOutActivated>(e));

        var running = WatcherLedger.CommitStart(after.Ledger);
        var gone = WatcherLedger.Step(running, new LiveDisappeared(dev));

        Assert.DoesNotContain(dev.Id, gone.Ledger.KnownConnectedIds);
        Assert.DoesNotContain(dev.Id, gone.Ledger.DeviceCache.Keys);
        Assert.Collection(gone.Effects,
            e =>
            {
                var d = Assert.IsType<RaiseDeactivated>(e);
                Assert.True(d.IsCascade);
            },
            e => Assert.IsType<FanOutDeactivated>(e),
            e => Assert.IsType<RaiseDisappeared>(e),
            e => Assert.IsType<FanOutDisappeared>(e));
    }

    // ── Split-lock interleaving scenarios (#368) ───────────────────────

    [Fact]
    public void LiveDeactivated_AfterLiveDisappeared_DoesNotResurrectDeviceInCache()
    {
        var dev = MakeDevice(id: "USB\\1", isActive: true);
        var running = WatcherLedger.CommitStart(WatcherLedger.BeginStart(WatcherLedger.Initial).Ledger);
        var active = WatcherLedger.Step(running, new LiveActivated(dev)).Ledger;
        var gone = WatcherLedger.Step(active, new LiveDisappeared(dev)).Ledger;

        Assert.Empty(gone.DeviceCache);
        Assert.Empty(gone.KnownConnectedIds);

        var deactivated = WatcherLedger.Step(gone, new LiveDeactivated(dev with { IsActive = false }));

        Assert.Empty(deactivated.Ledger.DeviceCache);
        Assert.Empty(deactivated.Ledger.KnownConnectedIds);
        Assert.Collection(deactivated.Effects,
            e => Assert.IsType<RaiseDeactivated>(e),
            e => Assert.IsType<FanOutDeactivated>(e));
    }

    [Fact]
    public void LiveDeactivated_ThenLiveDisappeared_DoesNotDoubleCascadeDeactivated()
    {
        var dev = MakeDevice(id: "USB\\1", isActive: true);
        var running = WatcherLedger.CommitStart(WatcherLedger.BeginStart(WatcherLedger.Initial).Ledger);
        var active = WatcherLedger.Step(running, new LiveActivated(dev)).Ledger;

        var deactivated = WatcherLedger.Step(active, new LiveDeactivated(dev with { IsActive = false }));
        Assert.DoesNotContain(dev.Id, deactivated.Ledger.KnownConnectedIds);
        Assert.False(deactivated.Ledger.DeviceCache[dev.Id].IsActive);

        var gone = WatcherLedger.Step(deactivated.Ledger, new LiveDisappeared(dev with { IsActive = false }));
        Assert.DoesNotContain(dev.Id, gone.Ledger.DeviceCache.Keys);
        Assert.Collection(gone.Effects,
            e => Assert.IsType<RaiseDisappeared>(e),
            e => Assert.IsType<FanOutDisappeared>(e));
    }

    [Fact]
    public void LiveActivated_AfterLiveDisappeared_MaintainsCacheAndConnectedInvariant()
    {
        var dev = MakeDevice(id: "USB\\1", isActive: true);
        var running = WatcherLedger.CommitStart(WatcherLedger.BeginStart(WatcherLedger.Initial).Ledger);
        var appeared = WatcherLedger.Step(running, new LiveAppeared(dev with { IsActive = false })).Ledger;
        var gone = WatcherLedger.Step(appeared, new LiveDisappeared(dev with { IsActive = false })).Ledger;

        // Every ID in KnownConnectedIds must also exist in DeviceCache (no zombie ID).
        var reactivated = WatcherLedger.Step(gone, new LiveActivated(dev)).Ledger;
        foreach (var id in reactivated.KnownConnectedIds)
            Assert.True(reactivated.DeviceCache.ContainsKey(id));
    }

    // ── Other core invariants (#201, #202, case-insensitivity) ─────────

    [Fact]
    public void LiveActivated_WithInactivePayload_IsIgnored()
    {
        var inactive = MakeDevice(id: "USB\\1", isActive: false);
        var step = WatcherLedger.Step(WatcherLedger.Initial, new LiveActivated(inactive));

        Assert.Same(WatcherLedger.Initial, step.Ledger);
        Assert.Empty(step.Effects);
    }

    [Fact]
    public void LiveActivated_Duplicate_RefreshesCacheWithoutReEmittingEvents()
    {
        var first = MakeDevice(id: "USB\\1", name: "Old", isActive: true);
        var second = MakeDevice(id: "usb\\1", name: "New", isActive: true);

        var s1 = WatcherLedger.Step(WatcherLedger.Initial, new LiveActivated(first));
        Assert.Equal(2, s1.Effects.Length);

        var s2 = WatcherLedger.Step(s1.Ledger, new LiveActivated(second));
        Assert.Empty(s2.Effects);
        Assert.Equal("New", s2.Ledger.DeviceCache[first.Id].Name);
        Assert.Single(s2.Ledger.KnownConnectedIds);
    }

    [Fact]
    public void LiveAppearedAfterRaise_SkipsFanOutIfRemoved_AndUpgradesIfActivated()
    {
        var inactive = MakeDevice(id: "USB\\1", isActive: false);
        var active = inactive with { IsActive = true };

        var s1 = WatcherLedger.Step(WatcherLedger.Initial, new LiveAppeared(inactive));
        var afterActivate = WatcherLedger.Step(s1.Ledger, new LiveActivated(active)).Ledger;
        var fanOut = WatcherLedger.Step(afterActivate, new LiveAppearedAfterRaise(inactive));
        var appearedEffect = Assert.IsType<FanOutAppeared>(Assert.Single(fanOut.Effects));
        Assert.True(appearedEffect.Device.IsActive);

        var afterRemove = WatcherLedger.Step(afterActivate, new LiveDisappeared(active)).Ledger;
        var skipped = WatcherLedger.Step(afterRemove, new LiveAppearedAfterRaise(inactive));
        Assert.Empty(skipped.Effects);
    }

    [Fact]
    public void LivePropertyChanged_AlwaysUpdatesCache_AndSkipsEffectsWhenUnchanged()
    {
        var dev = MakeDevice(id: "USB\\1", name: "Mouse");
        var same = WatcherLedger.Step(WatcherLedger.Initial, new LivePropertyChanged(dev, dev));
        Assert.Empty(same.Effects);
        Assert.Contains(dev.Id, same.Ledger.DeviceCache.Keys);

        var renamed = dev with { Name = "Keyboard" };
        var diff = WatcherLedger.Step(same.Ledger, new LivePropertyChanged(dev, renamed));
        Assert.Equal("Keyboard", diff.Ledger.DeviceCache[dev.Id].Name);
        Assert.Collection(diff.Effects,
            e => Assert.IsType<RaisePropertyChanged>(e),
            e => Assert.IsType<FanOutPropertyChanged>(e));
    }
}

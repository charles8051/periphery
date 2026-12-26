// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace Periphery.Core;

/// <summary>Lifecycle phase of a <see cref="DeviceWatcher"/>.</summary>
internal enum WatcherPhase
{
    Idle,
    Starting,
    Running,
    Disposed,
}

/// <summary>Outcome of attempting to begin a start transition on <see cref="WatcherLedger"/>.</summary>
internal enum WatcherStartResult
{
    Begin,
    AlreadyStarted,
    Disposed,
}

/// <summary>An input event to <see cref="WatcherLedger.Step"/>.</summary>
internal abstract record WatcherObservation;

/// <summary>First phase of handling an enumerated snapshot device (before the public <c>Appeared</c> raise).</summary>
internal sealed record SnapshotDeviceSeen(DeviceInfo Device) : WatcherObservation;

/// <summary>Second phase of handling a snapshot device (after the public <c>Appeared</c> raise returns).</summary>
internal sealed record SnapshotDeviceAfterAppeared(DeviceInfo Device) : WatcherObservation;

/// <summary>First phase of handling a live provider <c>Appeared</c> event (before the public raise).</summary>
internal sealed record LiveAppeared(DeviceInfo Device) : WatcherObservation;

/// <summary>Second phase of handling a live provider <c>Appeared</c> event (after the public raise returns).</summary>
internal sealed record LiveAppearedAfterRaise(DeviceInfo Device) : WatcherObservation;

/// <summary>A live provider <c>Activated</c> event.</summary>
internal sealed record LiveActivated(DeviceInfo Device) : WatcherObservation;

/// <summary>A live provider <c>Deactivated</c> event.</summary>
internal sealed record LiveDeactivated(DeviceInfo Device) : WatcherObservation;

/// <summary>A live provider <c>Disappeared</c> event.</summary>
internal sealed record LiveDisappeared(DeviceInfo Device) : WatcherObservation;

/// <summary>A live provider <c>PropertyChanged</c> event.</summary>
internal sealed record LivePropertyChanged(DeviceInfo Previous, DeviceInfo Current) : WatcherObservation;

/// <summary>An effect that <see cref="DeviceWatcher"/> executes strictly outside its ledger lock.</summary>
internal abstract record WatcherEffect;

internal sealed record RaiseAppeared(DeviceInfo Device) : WatcherEffect;
internal sealed record RaiseActivated(DeviceInfo Device) : WatcherEffect;
internal sealed record RaiseDeactivated(DeviceInfo Device, bool IsCascade = false) : WatcherEffect;
internal sealed record RaiseDisappeared(DeviceInfo Device) : WatcherEffect;
internal sealed record RaisePropertyChanged(
    DeviceInfo Previous,
    DeviceInfo Current,
    IReadOnlySet<string> ChangedProperties) : WatcherEffect;

internal sealed record FanOutAppeared(DeviceInfo Device) : WatcherEffect;
internal sealed record FanOutActivated(DeviceInfo Device) : WatcherEffect;
internal sealed record FanOutDeactivated(DeviceInfo Device) : WatcherEffect;
internal sealed record FanOutDisappeared(DeviceInfo Device) : WatcherEffect;
internal sealed record FanOutPropertyChanged(
    DeviceInfo Previous,
    DeviceInfo Current,
    IReadOnlySet<string> ChangedProperties) : WatcherEffect;

/// <summary>The result of one pure <see cref="WatcherLedger.Step"/> transition.</summary>
internal readonly record struct WatcherStep(WatcherLedger Ledger, ImmutableArray<WatcherEffect> Effects);

/// <summary>
/// Pure, immutable state machine for <see cref="DeviceWatcher"/>.
/// Owns the replay cache, known-active device set, startup snapshot window,
/// live-stream supersession set, and lifecycle phase. All transitions are total
/// and side-effect free; the watcher shell commits each transition atomically
/// under a single lock and executes returned <see cref="WatcherEffect"/> values
/// strictly outside that lock.
/// </summary>
internal sealed record WatcherLedger
{
    public static WatcherLedger Initial { get; } = new();

    public WatcherPhase Phase { get; init; } = WatcherPhase.Idle;

    /// <summary>
    /// Most recent <see cref="DeviceInfo"/> snapshot per <see cref="DeviceId"/> (ADR-0087 D3).
    /// <see cref="DeviceId"/> carries case-insensitive equality.
    /// </summary>
    public ImmutableDictionary<DeviceId, DeviceInfo> DeviceCache { get; init; } =
        ImmutableDictionary<DeviceId, DeviceInfo>.Empty;

    /// <summary>
    /// Device IDs currently held as active (for <c>Activated</c> deduplication,
    /// activity reconciliation per ADR-0087 D1, and <c>Disappeared</c> to
    /// <c>Deactivated</c> cascading).
    /// </summary>
    public ImmutableHashSet<DeviceId> KnownConnectedIds { get; init; } =
        ImmutableHashSet<DeviceId>.Empty;

    /// <summary>
    /// Device IDs that received a live presence edge (<c>Appeared</c> or
    /// <c>Disappeared</c>) while the startup snapshot walk was in flight (ADR-0087 D2).
    /// </summary>
    public ImmutableHashSet<DeviceId> LiveStreamHandledIds { get; init; } =
        ImmutableHashSet<DeviceId>.Empty;

    /// <summary>Whether the startup snapshot window is currently open.</summary>
    public bool SnapshotInFlight { get; init; }

    /// <summary>
    /// Attempts to enter <see cref="WatcherPhase.Starting"/> and open a fresh snapshot window.
    /// </summary>
    internal static (WatcherLedger Ledger, WatcherStartResult Result) BeginStart(WatcherLedger state) =>
        state.Phase switch
        {
            WatcherPhase.Disposed => (state, WatcherStartResult.Disposed),
            WatcherPhase.Starting or WatcherPhase.Running => (state, WatcherStartResult.AlreadyStarted),
            _ => (state with
            {
                Phase = WatcherPhase.Starting,
                SnapshotInFlight = true,
                LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
            }, WatcherStartResult.Begin),
        };

    /// <summary>
    /// Commits a successful start attempt and ensures the snapshot window is closed.
    /// </summary>
    internal static WatcherLedger CommitStart(WatcherLedger state)
    {
        if (state.Phase == WatcherPhase.Disposed)
            return CloseSnapshotWindow(state);

        return state with
        {
            Phase = WatcherPhase.Running,
            SnapshotInFlight = false,
            LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
        };
    }

    /// <summary>
    /// Rolls back a failed start attempt so the watcher can be started again.
    /// Clears <see cref="DeviceCache"/> and closes the snapshot window.
    /// <see cref="KnownConnectedIds"/> is deliberately preserved because a live
    /// arrival during the failed attempt may already have raised <c>Activated</c>
    /// to consumers; clearing it would suppress the eventual <c>Deactivated</c> cascade.
    /// </summary>
    internal static WatcherLedger RollBackStart(WatcherLedger state)
    {
        if (state.Phase == WatcherPhase.Disposed)
            return CloseSnapshotWindow(state);

        return state with
        {
            Phase = WatcherPhase.Idle,
            DeviceCache = ImmutableDictionary<DeviceId, DeviceInfo>.Empty,
            SnapshotInFlight = false,
            LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
        };
    }

    /// <summary>
    /// Closes the startup snapshot window and clears the live-stream supersession set.
    /// </summary>
    internal static WatcherLedger CloseSnapshotWindow(WatcherLedger state) =>
        !state.SnapshotInFlight && state.LiveStreamHandledIds.IsEmpty
            ? state
            : state with
            {
                SnapshotInFlight = false,
                LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
            };

    /// <summary>
    /// Stops a running watcher during disposal, clearing <see cref="KnownConnectedIds"/>
    /// and closing any open snapshot window before trackers are unbound. Leaves
    /// <see cref="WatcherPhase.Disposed"/> unchanged.
    /// </summary>
    internal static WatcherLedger Stop(WatcherLedger state)
    {
        if (state.Phase == WatcherPhase.Disposed)
            return CloseSnapshotWindow(state);

        return state with
        {
            Phase = WatcherPhase.Idle,
            KnownConnectedIds = ImmutableHashSet<DeviceId>.Empty,
            SnapshotInFlight = false,
            LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
        };
    }

    /// <summary>
    /// Marks the watcher disposed, clears <see cref="KnownConnectedIds"/>, and closes
    /// any open snapshot window.
    /// </summary>
    internal static WatcherLedger Dispose(WatcherLedger state) =>
        state with
        {
            Phase = WatcherPhase.Disposed,
            KnownConnectedIds = ImmutableHashSet<DeviceId>.Empty,
            SnapshotInFlight = false,
            LiveStreamHandledIds = ImmutableHashSet<DeviceId>.Empty,
        };

    /// <summary>
    /// Applies one observation and returns the next immutable ledger plus the effects
    /// the shell should execute outside its lock.
    /// </summary>
    internal static WatcherStep Step(WatcherLedger state, WatcherObservation observation)
    {
        if (state.Phase == WatcherPhase.Disposed)
            return new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty);

        return observation switch
        {
            SnapshotDeviceSeen seen => HandleSnapshotDeviceSeen(state, seen.Device),
            SnapshotDeviceAfterAppeared after => HandleSnapshotDeviceAfterAppeared(state, after.Device),
            LiveAppeared appeared => HandleLiveAppeared(state, appeared.Device),
            LiveAppearedAfterRaise after => HandleLiveAppearedAfterRaise(state, after.Device),
            LiveActivated activated => HandleLiveActivated(state, activated.Device),
            LiveDeactivated deactivated => HandleLiveDeactivated(state, deactivated.Device),
            LiveDisappeared disappeared => HandleLiveDisappeared(state, disappeared.Device),
            LivePropertyChanged changed => HandleLivePropertyChanged(state, changed.Previous, changed.Current),
            _ => new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty),
        };
    }

    // ADR-0087 D1: only ever upgrades IsActive against a live, un-retracted activation.
    private static DeviceInfo ReconcileActivity(WatcherLedger state, DeviceInfo device) =>
        device.IsActive || !state.KnownConnectedIds.Contains(device.Id)
            ? device
            : device with { IsActive = true };

    private static WatcherStep HandleSnapshotDeviceSeen(WatcherLedger state, DeviceInfo enumerated)
    {
        var device = ReconcileActivity(state, enumerated);
        if (state.LiveStreamHandledIds.Contains(device.Id))
            return new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty);

        var next = state with
        {
            DeviceCache = state.DeviceCache.SetItem(device.Id, device),
        };
        return new WatcherStep(next, [new RaiseAppeared(device)]);
    }

    private static WatcherStep HandleSnapshotDeviceAfterAppeared(WatcherLedger state, DeviceInfo device)
    {
        if (state.LiveStreamHandledIds.Contains(device.Id))
            return new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty);

        var reconciled = ReconcileActivity(state, device);
        var effects = ImmutableArray.CreateBuilder<WatcherEffect>();
        var next = state;

        // Unconditionally record active devices in KnownConnectedIds regardless of the
        // watcher-level filter (#368): tracker fan-out below is unfiltered, so a device
        // rejected by the watcher filter still needs its ID tracked to cascade Deactivated
        // when it later disappears.
        if (reconciled.IsActive && !state.KnownConnectedIds.Contains(reconciled.Id))
        {
            next = next with
            {
                KnownConnectedIds = next.KnownConnectedIds.Add(reconciled.Id),
            };
            effects.Add(new RaiseActivated(reconciled));
        }

        effects.Add(new FanOutAppeared(reconciled));
        if (reconciled.IsActive)
            effects.Add(new FanOutActivated(reconciled));

        return new WatcherStep(next, effects.ToImmutable());
    }

    private static WatcherStep HandleLiveAppeared(WatcherLedger state, DeviceInfo device)
    {
        var reconciled = ReconcileActivity(state, device);
        var liveHandled = state.SnapshotInFlight
            ? state.LiveStreamHandledIds.Add(reconciled.Id)
            : state.LiveStreamHandledIds;

        var next = state with
        {
            LiveStreamHandledIds = liveHandled,
            DeviceCache = state.DeviceCache.SetItem(reconciled.Id, reconciled),
        };
        return new WatcherStep(next, [new RaiseAppeared(reconciled)]);
    }

    private static WatcherStep HandleLiveAppearedAfterRaise(WatcherLedger state, DeviceInfo device)
    {
        // Re-check presence and activity after the public Appeared raise ran consumer code (#201).
        if (!state.DeviceCache.ContainsKey(device.Id))
            return new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty);

        var reconciled = ReconcileActivity(state, device);
        return new WatcherStep(state, [new FanOutAppeared(reconciled)]);
    }

    private static WatcherStep HandleLiveActivated(WatcherLedger state, DeviceInfo device)
    {
        // An Activated edge carrying IsActive == false is not evidence of activity (#202).
        if (!device.IsActive)
            return new WatcherStep(state, ImmutableArray<WatcherEffect>.Empty);

        bool isNew = !state.KnownConnectedIds.Contains(device.Id);
        var next = state with
        {
            DeviceCache = state.DeviceCache.SetItem(device.Id, device),
            KnownConnectedIds = isNew ? state.KnownConnectedIds.Add(device.Id) : state.KnownConnectedIds,
        };

        if (!isNew)
            return new WatcherStep(next, ImmutableArray<WatcherEffect>.Empty);

        return new WatcherStep(next, [new RaiseActivated(device), new FanOutActivated(device)]);
    }

    private static WatcherStep HandleLiveDeactivated(WatcherLedger state, DeviceInfo device)
    {
        // Only update DeviceCache when the device is still present, so a Deactivated
        // arriving after Disappeared cannot resurrect a removed entry (#368).
        var next = state with
        {
            KnownConnectedIds = state.KnownConnectedIds.Remove(device.Id),
            DeviceCache = state.DeviceCache.ContainsKey(device.Id)
                ? state.DeviceCache.SetItem(device.Id, device)
                : state.DeviceCache,
        };
        return new WatcherStep(next, [new RaiseDeactivated(device), new FanOutDeactivated(device)]);
    }

    private static WatcherStep HandleLiveDisappeared(WatcherLedger state, DeviceInfo device)
    {
        var liveHandled = state.SnapshotInFlight
            ? state.LiveStreamHandledIds.Add(device.Id)
            : state.LiveStreamHandledIds;
        bool wasConnected = state.KnownConnectedIds.Contains(device.Id);

        var next = state with
        {
            LiveStreamHandledIds = liveHandled,
            DeviceCache = state.DeviceCache.Remove(device.Id),
            KnownConnectedIds = wasConnected ? state.KnownConnectedIds.Remove(device.Id) : state.KnownConnectedIds,
        };

        var effects = ImmutableArray.CreateBuilder<WatcherEffect>();
        if (wasConnected)
        {
            effects.Add(new RaiseDeactivated(device, IsCascade: true));
            effects.Add(new FanOutDeactivated(device));
        }

        effects.Add(new RaiseDisappeared(device));
        effects.Add(new FanOutDisappeared(device));
        return new WatcherStep(next, effects.ToImmutable());
    }

    private static WatcherStep HandleLivePropertyChanged(
        WatcherLedger state,
        DeviceInfo previous,
        DeviceInfo current)
    {
        var next = state with
        {
            DeviceCache = state.DeviceCache.SetItem(current.Id, current),
        };

        var changedProperties = DeviceInfoDiff.Compute(previous, current);
        if (changedProperties.Count == 0)
            return new WatcherStep(next, ImmutableArray<WatcherEffect>.Empty);

        return new WatcherStep(next,
        [
            new RaisePropertyChanged(previous, current, changedProperties),
            new FanOutPropertyChanged(previous, current, changedProperties),
        ]);
    }
}

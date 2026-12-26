// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Collections.Immutable;
using Periphery.Bootloader;

namespace Periphery.FlashAnything.Core;

/// <summary>A bound probe-loop entry tracked by <see cref="FlashSessionCore"/>.</summary>
internal readonly record struct BoundBridgeSession(int ProbeGeneration, DeviceId? LastDevice);

/// <summary>
/// Immutable operational coordination state for <see cref="FlashAnythingService"/>.
/// Holds no locks, no IO handles, no clocks, and no tasks.
/// </summary>
internal sealed record FlashSessionState
{
    /// <summary>The starting session state: disarmed, nothing queued or flashing, no bindings.</summary>
    public static FlashSessionState Initial { get; } = new();

    /// <summary>Monotonically increasing autoflash arm-session generation.</summary>
    public int ArmGeneration { get; init; }

    /// <summary>Currently armed autoflash config, or <see langword="null"/> when disarmed.</summary>
    public AutoflashConfig? Armed { get; init; }

    /// <summary>Ids already acted on in the current armed session (case-insensitive via <see cref="DeviceId"/>).</summary>
    public ImmutableHashSet<DeviceId> FlashedThisSession { get; init; } = ImmutableHashSet<DeviceId>.Empty;

    /// <summary>
    /// Ids enqueued for autoflash whose flash has neither started nor been abandoned yet.
    /// Held separately from <see cref="FlashingNow"/> so a <see cref="ProbeRowAction.Removed"/>
    /// arriving in the queue window defers reopening instead of clearing <see cref="FlashedThisSession"/>.
    /// </summary>
    public ImmutableHashSet<DeviceId> QueuedAutoflash { get; init; } = ImmutableHashSet<DeviceId>.Empty;

    /// <summary>Ids currently executing a manual or automatic flash, mapped to the <see cref="ArmGeneration"/> in which each started.</summary>
    public ImmutableDictionary<DeviceId, int> FlashingNow { get; init; } = ImmutableDictionary<DeviceId, int>.Empty;

    /// <summary>
    /// Ids that received <see cref="ProbeRowAction.Removed"/> while queued or flashing under
    /// <see cref="RepeatMode.Silence"/>, awaiting completion to reopen <see cref="FlashedThisSession"/>.
    /// </summary>
    public ImmutableHashSet<DeviceId> ReopenWhenFlashed { get; init; } = ImmutableHashSet<DeviceId>.Empty;

    /// <summary>Bootloader filters claimed by in-flight app-mode flashes.</summary>
    public ImmutableList<DeviceFilter> ClaimedFilters { get; init; } = ImmutableList<DeviceFilter>.Empty;

    /// <summary>Monotonically increasing generation for bound-bridge probe loops.</summary>
    public int ProbeGeneration { get; init; }

    /// <summary>Currently active probe-loop bindings keyed by bridge identity.</summary>
    public ImmutableDictionary<BridgeIdentity, BoundBridgeSession> BoundBridges { get; init; } =
        ImmutableDictionary<BridgeIdentity, BoundBridgeSession>.Empty;
}

/// <summary>Outcome of evaluating <see cref="FlashSessionCore.DecideAutoflash"/>.</summary>
internal abstract record AutoflashSessionDecision
{
    private AutoflashSessionDecision() { }

    /// <summary>Autoflash is disarmed or the expected arm generation is stale; do nothing.</summary>
    public sealed record NotArmed : AutoflashSessionDecision
    {
        public static readonly NotArmed Instance = new();
    }

    /// <summary>Enqueue this target tagged with <paramref name="ArmGeneration"/>.</summary>
    public sealed record Enqueue(DeviceId Id, string Label, int ArmGeneration) : AutoflashSessionDecision;

    /// <summary>Record a surfaced skip tagged with <paramref name="ArmGeneration"/>.</summary>
    public sealed record Skip(DeviceId Id, string Reason, string Label, int ArmGeneration) : AutoflashSessionDecision;
}

/// <summary>Outcome of validating a dequeued autoflash work item.</summary>
internal abstract record AutoflashDequeueDecision
{
    private AutoflashDequeueDecision() { }

    /// <summary>The queue item belongs to a superseded or disarmed session; drop without touching state or tally.</summary>
    public sealed record RejectStale : AutoflashDequeueDecision
    {
        public static readonly RejectStale Instance = new();
    }

    /// <summary>Skip this item in the current session with <paramref name="Reason"/>.</summary>
    public sealed record Skip(string Reason) : AutoflashDequeueDecision;

    /// <summary>Proceed to flash with the armed session's <paramref name="Options"/>.</summary>
    public sealed record Proceed(FlashOptions Options) : AutoflashDequeueDecision;
}

/// <summary>Outcome of attempting to enter <see cref="FlashSessionState.FlashingNow"/>.</summary>
internal enum FlashBeginDecision
{
    /// <summary>The caller now owns <c>FlashingNow</c> for this device id.</summary>
    Started,

    /// <summary>Another manual or automatic flash already holds this device id.</summary>
    AlreadyFlashing,

    /// <summary>The autoflash item's arm generation no longer matches the active session.</summary>
    Stale,
}

/// <summary>Effects reported when a flash finishes in <see cref="FlashSessionCore.EndFlash"/>.</summary>
internal readonly record struct EndFlashResult(bool ReopenedForRepeat, bool RecordAutoflashOutcome);

/// <summary>Effects reported when a probe loop reports an action.</summary>
internal abstract record ProbeActionDecision
{
    private ProbeActionDecision() { }

    /// <summary>The callback belongs to a superseded or stopped probe loop; drop it.</summary>
    public sealed record DropStale : ProbeActionDecision
    {
        public static readonly DropStale Instance = new();
    }

    /// <summary>Nothing to emit.</summary>
    public sealed record Ignore : ProbeActionDecision
    {
        public static readonly Ignore Instance = new();
    }

    /// <summary>A target answered on the bound bridge under the current arm session.</summary>
    public sealed record Detected(DeviceId Id, DeviceIdentity Identity, string Family, int ArmGeneration) : ProbeActionDecision;

    /// <summary>The target departed from the bound bridge.</summary>
    public sealed record Removed(DeviceId Id, bool ReopenedForRepeat, bool DeferredForRepeat) : ProbeActionDecision;

    /// <summary>The bound bridge faulted; the binding has been removed.</summary>
    public sealed record Faulted(DeviceId? DeviceId, string Message) : ProbeActionDecision;
}

/// <summary>Result of evaluating <see cref="FlashSessionCore.ReopenOrDeferRepeat"/>.</summary>
internal readonly record struct RepeatReopenResult(bool Reopened, bool Deferred);

/// <summary>
/// Pure, total coordination state machine for <see cref="FlashAnythingService"/>.
/// Tracks arm generations, queued vs. flashing autoflash lifecycles, <c>--repeat</c>
/// deferral, exclusive per-device flashing, bootloader claim tokens, bridge probe
/// bindings, and family serialization policy. Zero IO, zero locks, zero clocks, zero tasks.
/// </summary>
internal static class FlashSessionCore
{
    /// <summary>
    /// Whether app-mode flashes for a family must be serialized one at a time.
    /// <see cref="DeviceCorrelationMode.FirstAppearance"/> has no per-board distinguisher
    /// surviving the reboot, so concurrent waits would collide; <see cref="DeviceCorrelationMode.BySerial"/>
    /// and <see cref="DeviceCorrelationMode.ByLocationPath"/> carry distinct per-board identities.
    /// </summary>
    public static bool RequiresFamilySerialization(DeviceCorrelationMode correlation) =>
        correlation == DeviceCorrelationMode.FirstAppearance;

    /// <summary>Transitions to a newly armed session, bumping <see cref="FlashSessionState.ArmGeneration"/> and clearing session dedupe/queue sets.</summary>
    public static (FlashSessionState State, int ArmGeneration) Arm(FlashSessionState state, AutoflashConfig config)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);

        int nextGen = state.ArmGeneration + 1;
        var next = state with
        {
            ArmGeneration = nextGen,
            Armed = config,
            FlashedThisSession = ImmutableHashSet<DeviceId>.Empty,
            QueuedAutoflash = ImmutableHashSet<DeviceId>.Empty,
            ReopenWhenFlashed = ImmutableHashSet<DeviceId>.Empty,
        };
        return (next, nextGen);
    }

    /// <summary>
    /// Disarms autoflash (also used when a re-arm fails), bumping both arm and probe generations
    /// so queued work items and in-flight probe callbacks from the previous session are rejected.
    /// </summary>
    public static FlashSessionState Disarm(FlashSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state with
        {
            ArmGeneration = state.ArmGeneration + 1,
            Armed = null,
            FlashedThisSession = ImmutableHashSet<DeviceId>.Empty,
            QueuedAutoflash = ImmutableHashSet<DeviceId>.Empty,
            ReopenWhenFlashed = ImmutableHashSet<DeviceId>.Empty,
            BoundBridges = ImmutableDictionary<BridgeIdentity, BoundBridgeSession>.Empty,
            ProbeGeneration = state.ProbeGeneration + 1,
        };
    }

    /// <summary>Clears all active probe bindings and bumps <see cref="FlashSessionState.ProbeGeneration"/>.</summary>
    public static FlashSessionState StopProbeLoops(FlashSessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state with
        {
            BoundBridges = ImmutableDictionary<BridgeIdentity, BoundBridgeSession>.Empty,
            ProbeGeneration = state.ProbeGeneration + 1,
        };
    }

    /// <summary>Binds a new generation of probe loops for <paramref name="bridges"/> when armed.</summary>
    public static (FlashSessionState State, int ProbeGeneration) StartProbeLoops(
        FlashSessionState state, ImmutableHashSet<BridgeIdentity> bridges)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(bridges);

        if (state.Armed is null || bridges.IsEmpty)
            return (state, state.ProbeGeneration);

        int nextGen = state.ProbeGeneration + 1;
        var builder = ImmutableDictionary.CreateBuilder<BridgeIdentity, BoundBridgeSession>();
        foreach (var bridge in bridges)
            builder[bridge] = new BoundBridgeSession(nextGen, LastDevice: null);

        return (state with { ProbeGeneration = nextGen, BoundBridges = builder.ToImmutable() }, nextGen);
    }

    /// <summary>Whether a probe loop currently owns detection on <paramref name="bridge"/>.</summary>
    public static bool IsArmedOnBridge(FlashSessionState state, BridgeIdentity bridge)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.BoundBridges.ContainsKey(bridge);
    }

    /// <summary>The last device id observed on <paramref name="bridge"/>, if bound.</summary>
    public static DeviceId? LastDeviceFor(FlashSessionState state, BridgeIdentity bridge)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.BoundBridges.TryGetValue(bridge, out var session) ? session.LastDevice : null;
    }

    /// <summary>
    /// Handles one action reported by a probe loop, rejecting stale generations and applying
    /// <c>--repeat</c> reopening or deferral on <see cref="ProbeRowAction.Removed"/>.
    /// </summary>
    public static (FlashSessionState State, ProbeActionDecision Decision) HandleProbeAction(
        FlashSessionState state,
        BridgeIdentity bridge,
        int probeGeneration,
        ProbeRowAction action,
        DeviceId? resolvedDeviceId)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(action);

        if (!state.BoundBridges.TryGetValue(bridge, out var session) || session.ProbeGeneration != probeGeneration)
            return (state, ProbeActionDecision.DropStale.Instance);

        if (resolvedDeviceId is { } rid)
        {
            session = session with { LastDevice = rid };
            state = state with { BoundBridges = state.BoundBridges.SetItem(bridge, session) };
        }

        switch (action)
        {
            case ProbeRowAction.Detected detected:
                if (resolvedDeviceId is not { } detectedId)
                    return (state, ProbeActionDecision.Ignore.Instance);
                return (state, new ProbeActionDecision.Detected(
                    detectedId, detected.Identity, state.Armed?.Family ?? "serial", state.ArmGeneration));

            case ProbeRowAction.Removed:
                if ((resolvedDeviceId ?? session.LastDevice) is not { } removedId)
                    return (state, ProbeActionDecision.Ignore.Instance);
                var (afterRepeat, repeat) = ReopenOrDeferRepeat(state, removedId);
                return (afterRepeat, new ProbeActionDecision.Removed(removedId, repeat.Reopened, repeat.Deferred));

            case ProbeRowAction.Faulted faulted:
                var faultedId = resolvedDeviceId ?? session.LastDevice;
                return (state with { BoundBridges = state.BoundBridges.Remove(bridge) },
                    new ProbeActionDecision.Faulted(faultedId, faulted.Message));

            default:
                return (state, ProbeActionDecision.Ignore.Instance);
        }
    }

    /// <summary>
    /// Evaluates <c>--repeat</c> when a probe row is retracted.
    /// If the target is currently queued OR flashing, reopening is deferred into
    /// <see cref="FlashSessionState.ReopenWhenFlashed"/> so a rapid re-detection cannot enqueue a
    /// duplicate concurrent flash.
    /// </summary>
    public static (FlashSessionState State, RepeatReopenResult Result) ReopenOrDeferRepeat(
        FlashSessionState state, DeviceId id)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.Armed is not { Repeat: RepeatMode.Silence })
            return (state, new RepeatReopenResult(Reopened: false, Deferred: false));

        if (state.FlashingNow.ContainsKey(id) || state.QueuedAutoflash.Contains(id))
            return (state with { ReopenWhenFlashed = state.ReopenWhenFlashed.Add(id) },
                new RepeatReopenResult(Reopened: false, Deferred: true));

        if (state.FlashedThisSession.Contains(id))
            return (state with { FlashedThisSession = state.FlashedThisSession.Remove(id) },
                new RepeatReopenResult(Reopened: true, Deferred: false));

        return (state, new RepeatReopenResult(Reopened: false, Deferred: false));
    }

    /// <summary>
    /// Runs <see cref="AutoflashPolicy.Decide"/> against the current session and atomically marks
    /// the target as both flashed-this-session and queued when enqueueing.
    /// </summary>
    public static (FlashSessionState State, AutoflashSessionDecision Decision) DecideAutoflash(
        FlashSessionState state, FlashTargetView target, int? expectedArmGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(target);

        if (state.Armed is not { } armed)
            return (state, AutoflashSessionDecision.NotArmed.Instance);
        if (expectedArmGeneration is { } gen && gen != state.ArmGeneration)
            return (state, AutoflashSessionDecision.NotArmed.Instance);

        string label = target.OperatorLabel;
        switch (AutoflashPolicy.Decide(armed, target, state.FlashedThisSession))
        {
            case AutoflashAction.Flash:
                var next = state with
                {
                    FlashedThisSession = state.FlashedThisSession.Add(target.Id),
                    QueuedAutoflash = state.QueuedAutoflash.Add(target.Id),
                };
                return (next, new AutoflashSessionDecision.Enqueue(target.Id, label, state.ArmGeneration));

            case AutoflashAction.Skip skip:
                return (state, new AutoflashSessionDecision.Skip(target.Id, skip.Reason, label, state.ArmGeneration));

            default:
                return (state, AutoflashSessionDecision.NotArmed.Instance);
        }
    }

    /// <summary>
    /// Validates a dequeued autoflash work item against the current arm generation and activity.
    /// When returning <see cref="AutoflashDequeueDecision.Proceed"/>, the id remains in
    /// <see cref="FlashSessionState.QueuedAutoflash"/> until <see cref="TryBeginFlash"/> or
    /// <see cref="AbandonQueuedAutoflash"/> transitions it.
    /// </summary>
    public static (FlashSessionState State, AutoflashDequeueDecision Decision) DequeueAutoflash(
        FlashSessionState state, DeviceId id, int armGeneration, bool isActive)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.Armed is not { } armed || armGeneration != state.ArmGeneration)
            return (state, AutoflashDequeueDecision.RejectStale.Instance);

        if (!isActive)
        {
            var next = state with { QueuedAutoflash = state.QueuedAutoflash.Remove(id) };
            (next, _) = ConsumeDeferredReopenIfIdle(next, id);
            return (next, new AutoflashDequeueDecision.Skip("target went inactive before flash"));
        }

        return (state, new AutoflashDequeueDecision.Proceed(armed.Options));
    }

    /// <summary>
    /// Cleans up a queued autoflash entry that never reached <see cref="TryBeginFlash"/>
    /// (for example due to a missing target, missing firmware, or cancellation while waiting on a bridge gate).
    /// Idempotent and safe against stale generations and active flashes.
    /// </summary>
    public static (FlashSessionState State, bool ReopenedForRepeat) AbandonQueuedAutoflash(
        FlashSessionState state, DeviceId id, int armGeneration)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (armGeneration != state.ArmGeneration || !state.QueuedAutoflash.Contains(id))
            return (state, false);

        var next = state with { QueuedAutoflash = state.QueuedAutoflash.Remove(id) };
        return ConsumeDeferredReopenIfIdle(next, id);
    }

    /// <summary>
    /// Atomically checks exclusivity against <see cref="FlashSessionState.FlashingNow"/> and starts a flash.
    /// For autoflash (<paramref name="expectedArmGeneration"/> non-null), also validates the arm generation
    /// and removes the id from <see cref="FlashSessionState.QueuedAutoflash"/>.
    /// </summary>
    public static (FlashSessionState State, FlashBeginDecision Decision) TryBeginFlash(
        FlashSessionState state, DeviceId id, int? expectedArmGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (expectedArmGeneration is { } gen)
        {
            if (gen != state.ArmGeneration || state.Armed is null)
                return (state, FlashBeginDecision.Stale);

            var withoutQueued = state with { QueuedAutoflash = state.QueuedAutoflash.Remove(id) };
            if (withoutQueued.FlashingNow.TryGetValue(id, out int activeGen))
            {
                // Only release this session's dedupe and deferred-reopen marks when the active flash
                // started in a prior session (whose stale EndFlash will not reopen this session).
                // When the active flash started in the same arm generation (e.g., a same-session
                // manual flash), preserve FlashedThisSession so a reboot does not re-flash when
                // repeat is disabled, and preserve ReopenWhenFlashed for the active flash's EndFlash.
                if (activeGen != state.ArmGeneration)
                {
                    var released = withoutQueued with
                    {
                        FlashedThisSession = withoutQueued.FlashedThisSession.Remove(id),
                        ReopenWhenFlashed = withoutQueued.ReopenWhenFlashed.Remove(id),
                    };
                    return (released, FlashBeginDecision.AlreadyFlashing);
                }

                return (withoutQueued, FlashBeginDecision.AlreadyFlashing);
            }

            return (withoutQueued with { FlashingNow = withoutQueued.FlashingNow.Add(id, gen) },
                FlashBeginDecision.Started);
        }

        if (state.FlashingNow.ContainsKey(id))
            return (state, FlashBeginDecision.AlreadyFlashing);

        return (state with { FlashingNow = state.FlashingNow.Add(id, state.ArmGeneration) },
            FlashBeginDecision.Started);
    }

    private static (FlashSessionState State, bool ReopenedForRepeat) ConsumeDeferredReopenIfIdle(
        FlashSessionState state, DeviceId id)
    {
        if (state.FlashingNow.ContainsKey(id) || !state.ReopenWhenFlashed.Contains(id))
            return (state, false);

        var next = state with { ReopenWhenFlashed = state.ReopenWhenFlashed.Remove(id) };
        if (next.Armed is { Repeat: RepeatMode.Silence } && next.FlashedThisSession.Contains(id))
            return (next with { FlashedThisSession = next.FlashedThisSession.Remove(id) }, true);

        return (next, false);
    }

    /// <summary>
    /// Completes an active flash, applies any deferred <c>--repeat</c> reopen when still in the same
    /// arm session, and reports whether an autoflash outcome may be recorded in the current tally.
    /// </summary>
    public static (FlashSessionState State, EndFlashResult Result) EndFlash(
        FlashSessionState state, DeviceId id, int? expectedArmGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        var next = state with { FlashingNow = state.FlashingNow.Remove(id) };
        bool sameOrManual = expectedArmGeneration is null || expectedArmGeneration == next.ArmGeneration;
        bool reopened = false;

        if (sameOrManual && next.ReopenWhenFlashed.Contains(id))
        {
            next = next with { ReopenWhenFlashed = next.ReopenWhenFlashed.Remove(id) };
            if (next.Armed is { Repeat: RepeatMode.Silence } && next.FlashedThisSession.Contains(id))
            {
                next = next with { FlashedThisSession = next.FlashedThisSession.Remove(id) };
                reopened = true;
            }
        }

        bool recordOutcome = expectedArmGeneration is { } g
            && g == next.ArmGeneration
            && next.Armed is not null;
        return (next, new EndFlashResult(reopened, recordOutcome));
    }

    /// <summary>Whether an autoflash outcome tagged with <paramref name="armGeneration"/> belongs to the current armed session.</summary>
    public static bool CanRecordAutoflashOutcome(FlashSessionState state, int armGeneration)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Armed is not null && state.ArmGeneration == armGeneration;
    }

    /// <summary>Whether a device disappearing from discovery must be retained because a flash is in flight.</summary>
    public static bool ShouldRetainDuringRemoval(FlashSessionState state, DeviceId id)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.FlashingNow.ContainsKey(id);
    }

    /// <summary>Claims a bootloader filter for an in-flight app-mode flash.</summary>
    public static FlashSessionState ClaimBootloader(FlashSessionState state, DeviceFilter filter)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(filter);

        return state with { ClaimedFilters = state.ClaimedFilters.Add(filter) };
    }

    /// <summary>Releases one matching bootloader filter claim.</summary>
    public static FlashSessionState ReleaseBootloader(FlashSessionState state, DeviceFilter filter)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(filter);

        return state with { ClaimedFilters = state.ClaimedFilters.Remove(filter) };
    }

    /// <summary>Whether <paramref name="device"/> matches any bootloader filter claimed by an in-flight app-mode flash.</summary>
    public static bool IsClaimed(FlashSessionState state, DeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(device);

        for (int i = 0; i < state.ClaimedFilters.Count; i++)
        {
            if (state.ClaimedFilters[i].Matches(device))
                return true;
        }
        return false;
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Logging;
using Periphery.Camera.Core;

namespace Periphery.Camera.Internal;

/// <summary>
/// Process-wide record of camera teardown work that overran its budget and was
/// left running on a background thread while still holding the device
/// (issue #123).
/// </summary>
/// <remarks>
/// <para>
/// A bounded teardown step (<see cref="BoundedTeardown"/>) that overruns is
/// abandoned, not cancelled: the thread is still inside a driver call, and that
/// call may hold the device's COM source, file descriptor, or buffer queue. The
/// next open of the same device contends with it. On a wedged Media Foundation
/// driver, one abandoned teardown cascaded into nineteen consecutive failures on
/// a C270, each of which looked like the camera could not produce the format.
/// So an abandoned step is registered here against its device id, and every
/// open path (<see cref="CameraDevice.OpenAsync(DeviceInfo, CancellationToken, Microsoft.Extensions.Logging.ILogger{CameraDevice}?)"/>,
/// <see cref="CameraDevice.ReadSnapshotAsync(DeviceInfo, System.Threading.CancellationToken)"/>,
/// <see cref="CameraDevice.OpenSessionAsync"/>, <see cref="CameraSession.OpenAsync"/>)
/// refuses the device with <see cref="CameraTeardownPendingException"/> until the
/// work completes, or until the refusal expires — see <see cref="RefusalWindow"/>
/// and <see cref="RefusalCeiling"/>.
/// </para>
/// <para>
/// Keyed by <see cref="DeviceInfo.Id"/>, compared
/// <see cref="StringComparer.OrdinalIgnoreCase"/>. Windows presents the same
/// device instance id in different cases depending on which API produced it,
/// and a miss here reopens into exactly the contention this registry exists to
/// prevent.
/// </para>
/// <para>
/// Static by necessity. The abandoned thread is a process-level fact with no
/// owner left alive to hold it: the session and device that started the
/// teardown are disposed by the time it matters.
/// </para>
/// <para>
/// The guarantee is exact for the case this exists to cover. Abandonment
/// registers <em>before</em> the disposing session's <c>DisposeAsync</c>
/// returns, so a consumer that disposes one session and then opens another on
/// the same device — the long-lived reopen-after-fault pattern, and the #123
/// cascade itself — always sees the registration and is refused. An open that
/// <em>overlaps</em> a still-running dispose is narrower: each open path
/// rechecks after its last device access, so an abandonment that registers
/// while the open is doing native work is caught before a usable handle is
/// returned, but the check is a read, not a reservation.
/// </para>
/// <para>
/// <b>There is no per-device lease, and that is now a decision rather than a
/// deferral.</b> The reservation was left to <c>CameraDeviceProxy</c> when it
/// landed (ADR-0084 D5); the proxy has landed and does not take it, for three
/// reasons. A proxy-owned lease covers only proxy-driven opens, and
/// <c>CameraSession.For(DeviceInfo)</c> remains supported, so it would buy
/// partial atomicity in place of a stated boundary. A registry-owned lease
/// fares no better on the case that matters: the abandoned thread is already
/// inside a driver call, so the contention it causes is at the OS and no C#
/// mutual exclusion reaches it. And the residual window it would close — an
/// abandonment registering between the recheck and the handle being returned —
/// hands the caller a session that faults on first use, which the recovery
/// ladder already treats as an ordinary stream fault. The lease would convert
/// one recoverable fault into another.
/// </para>
/// <para>
/// <b>A refusal expires after <see cref="RefusalWindow"/>, and the entry does
/// not.</b> The premise the earlier bounded window was reverted over is now
/// measured (issue #221 item 1): on a re-enumerating UVC camera the parked calls
/// were still parked 14 hours later, and the process was refused across 6,989
/// consecutive opens before an unrelated restart cleared it. So a permanent
/// refusal is not a conservative failure — it is an outage that no caller can
/// end, on a device every other process on the machine can open.
/// </para>
/// <para>
/// The objection that reverted it was real and is answered by shape rather than
/// by argument. Past the window a proxy on the default backoff retries forever,
/// and each retry is a real native open against a driver that may still be
/// wedged. But the measured alternative is the same caller retrying forever
/// against a refusal that provably cannot lift, so the choice is between retries
/// that can eventually succeed and retries that cannot. What the window must not
/// do is destroy the diagnostic, which is the part of #123 that actually cost the
/// time: so expiry stops the <em>refusal</em> and keeps the <em>record</em>. The
/// entry stays until its work completes, <see cref="WhenClearedAsync"/> still
/// resolves against it, and each open that proceeds over an expired entry
/// increments <see cref="CameraDiagnostics.TeardownRefusalsExpired"/> and logs at
/// Warning naming the steps and how long they have been parked. A failure after
/// that reads as "opened over an abandoned teardown" rather than as a fresh
/// format negotiation failure.
/// </para>
/// <para>
/// The window length is a policy choice, not a derived number, and is documented
/// as one on <see cref="RefusalWindow"/>. What would let it be derived is a bench
/// measurement on a genuinely wedged driver; the histogram
/// <see cref="CameraDiagnostics.AbandonedTeardownDuration"/> collects the
/// distribution for the steps that do come back.
/// </para>
/// <para>
/// This registry still never sees PnP edges, and observing them would not replace
/// the window. Windows commonly preserves the device instance id across a
/// re-enumeration, so the returning device hashes to the same key; and the
/// provider's stale-removal guard deliberately drops a removal whose instance is
/// started again by the time it is processed, which is exactly the fast bounce
/// that produced the measurement above.
/// </para>
/// </remarks>
internal static partial class PendingTeardowns
{
    private static readonly object s_gate = new();
    private static readonly Dictionary<string, DeviceState> s_pending =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long a device stays refused after its most recently abandoned teardown
    /// step. Past this the open is allowed through, and the record is kept.
    /// </summary>
    /// <remarks>
    /// A policy choice rather than a derived number, and deliberately far above
    /// the budgets it backstops: the longest is
    /// <see cref="BoundedTeardown.BackendDisposeBudget"/> at 3 seconds, so a step
    /// that reaches this one has been parked for twenty times the budget it
    /// overran. That gap is the point. The window exists to end a permanent
    /// lockout, not to hurry a teardown that is merely slow, and a driver call
    /// that has not returned in a minute is not going to be rescued by refusing
    /// one more open. Deriving this properly needs the duration distribution for
    /// steps that do eventually come back, which
    /// <see cref="CameraDiagnostics.AbandonedTeardownDuration"/> records.
    /// </remarks>
    internal static readonly TimeSpan RefusalWindow = PendingTeardownPolicy.Default.RefusalWindow;

    /// <summary>
    /// The longest a device is refused in total, however many steps pile up on
    /// it. Measured from the first abandonment rather than the newest.
    /// </summary>
    /// <remarks>
    /// <see cref="RefusalWindow"/> alone is not a bound, because a refused caller
    /// can extend it. An open that is admitted and then wedges on the same driver
    /// abandons a step of its own, which restarts the window; a retry loop on any
    /// backoff repeats that indefinitely and the lockout never ends. The
    /// composed open paths make this the normal case rather than an exotic one:
    /// <see cref="CameraSessionBuilder"/> opens twice, a snapshot pass and then
    /// the capture, so on a wedged driver the snapshot's own bounded disposal
    /// re-arms the window milliseconds before the capture open asks.
    /// <para>
    /// So the window bounds one parked call's refusal and this bounds the device's.
    /// Five minutes is a policy choice like the window: far enough above it that a
    /// device accumulating genuinely distinct wedges still gets a fresh refusal
    /// each time, and near enough that a caller which has waited it out has waited
    /// minutes rather than the 14 hours that motivated all of this.
    /// </para>
    /// </remarks>
    internal static readonly TimeSpan RefusalCeiling = PendingTeardownPolicy.Default.RefusalCeiling;

    /// <summary>Devices with at least one abandoned teardown step still running.</summary>
    internal static int Count
    {
        get
        {
            lock (s_gate)
                return s_pending.Count;
        }
    }

    /// <summary>
    /// Records <paramref name="work"/> as an abandoned teardown step on
    /// <paramref name="deviceId"/>. A device that already has one pending gains a
    /// second active item; completed items are pruned under the registry lock and
    /// the device clears when every active step has completed.
    /// </summary>
    internal static PendingTeardown Register(string deviceId, string step, Task work, TimeProvider clock)
    {
        var settled = Settle(work);
        if (settled.IsCompleted)
        {
            long originTicks = clock.GetTimestamp();
            var record = PendingTeardownLedger.Start(deviceId, step, TimeSpan.Zero);
            return new PendingTeardown(record, settled, originTicks, clock);
        }

        DeviceState state;
        ActiveItem item;
        PendingTeardown snapshot;
        TaskCompletionSource? expiredSignal = null;

        lock (s_gate)
        {
            // Prune completed entries first so a dead teardown's FirstAbandonedAt,
            // steps, and clock are never inherited by a new registration.
            if (s_pending.TryGetValue(deviceId, out var existing) && existing.PruneCompleted())
            {
                state = existing;
                item = new ActiveItem(step, settled, state.SampleElapsed());
                state.Append(item);
            }
            else
            {
                if (existing is not null)
                    expiredSignal = existing.Cleared;

                long originTicks = clock.GetTimestamp();
                item = new ActiveItem(step, settled, TimeSpan.Zero);
                state = new DeviceState(deviceId, clock, originTicks, item);
                s_pending[deviceId] = state;
            }

            snapshot = state.Snapshot;
        }

        // Complete any superseded state's signal outside the lock.
        expiredSignal?.TrySetResult();

        // When this individual work completes, remove it under s_gate and recompute
        // FirstAbandonedAt from the remaining live items (or remove the device).
        settled.ContinueWith(
            static (_, raw) =>
            {
                var (id, owner, finished) = ((string, DeviceState, ActiveItem))raw!;
                TaskCompletionSource? cleared = null;

                lock (s_gate)
                {
                    if (!s_pending.TryGetValue(id, out var current) || !ReferenceEquals(current, owner))
                        return;

                    if (!owner.Remove(finished))
                    {
                        s_pending.Remove(id);
                        cleared = owner.Cleared;
                    }
                }

                // Signal waiters outside the lock so continuations never run under s_gate.
                cleared?.TrySetResult();
            },
            (deviceId, state, item),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return snapshot;
    }

    /// <summary>The pending teardown snapshot on <paramref name="deviceId"/>, or null when none is active.</summary>
    internal static PendingTeardown? Find(string deviceId)
    {
        PendingTeardown? snapshot = null;
        TaskCompletionSource? cleared = null;

        lock (s_gate)
        {
            if (s_pending.TryGetValue(deviceId, out var state))
            {
                if (state.PruneCompleted())
                {
                    snapshot = state.Snapshot;
                }
                else
                {
                    s_pending.Remove(deviceId);
                    cleared = state.Cleared;
                }
            }
        }

        cleared?.TrySetResult();
        return snapshot;
    }

    /// <summary>
    /// Refuses an open on a device whose previous teardown has not finished, for
    /// up to <see cref="RefusalWindow"/> after its newest step was abandoned.
    /// </summary>
    /// <remarks>
    /// The recheck form. Each open path calls this again after its native work,
    /// so it stays silent when it admits: <see cref="AdmitOrThrow"/> has already
    /// counted and warned for this open, and counting here as well would report
    /// three admissions for one.
    /// </remarks>
    /// <exception cref="CameraTeardownPendingException">
    /// A step on <paramref name="deviceId"/> is still running and was abandoned
    /// less than <see cref="RefusalWindow"/> ago.
    /// </exception>
    internal static void ThrowIfPending(string deviceId)
    {
        if (Find(deviceId) is not { } pending)
            return;

        // One sample decides and reports, so the refusal decision, remaining
        // duration, and pending age can never disagree (issue #370).
        var decision = pending.Evaluate();
        if (decision.IsRefused)
            throw pending.ToException(decision);
    }

    /// <summary>
    /// The same refusal at the top of an open path, recorded when it admits.
    /// </summary>
    /// <remarks>
    /// Admitting past the window is the interesting event, not the refusal: it is
    /// a real native open against a device a background thread may still hold. One
    /// counter increment and one Warning per open carry that, so a failure
    /// downstream reads as "opened over an abandoned teardown" rather than as a
    /// camera that cannot produce the format, which is how the #123 cascade was
    /// misread for nineteen consecutive failures.
    /// </remarks>
    /// <param name="deviceId">The device about to be opened.</param>
    /// <param name="logger">The opening caller's logger.</param>
    /// <exception cref="CameraTeardownPendingException">
    /// A step on <paramref name="deviceId"/> is still running and was abandoned
    /// less than <see cref="RefusalWindow"/> ago.
    /// </exception>
    internal static void AdmitOrThrow(string deviceId, ILogger logger)
    {
        if (Find(deviceId) is not { } pending)
            return;

        // One sample decides, reports on refusal, and logs on expiry (issue #370).
        var decision = pending.Evaluate();
        if (decision.IsRefused)
            throw pending.ToException(decision);

        CameraDiagnostics.TeardownRefusalsExpired.Add(1);
        LogRefusalExpired(
            logger,
            deviceId,
            string.Join(", ", pending.Steps),
            PendingTeardownLedger.CeilTenthsOfSecond(decision.PendingFor),
            decision.Window.TotalSeconds);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Opening camera {DeviceId} over an abandoned teardown ({Steps}) that has been "
            + "running for {PendingSec:F1}s, past the {WindowSec:F0}s refusal window. The thread may "
            + "still hold the device, so this open can fail or return a faulting session; a failure "
            + "here is not evidence about the camera's formats or capabilities.")]
    private static partial void LogRefusalExpired(
        ILogger logger, string deviceId, string steps, double pendingSec, double windowSec);

    /// <summary>
    /// Completes when the device has no abandoned teardown step still running.
    /// </summary>
    /// <remarks>
    /// Returns the active device state's shared completion signal, so any step
    /// registered while the device remains active extends the wait automatically
    /// (issue #123 review).
    /// </remarks>
    internal static Task WhenClearedAsync(string deviceId) =>
        Find(deviceId)?.Completion ?? Task.CompletedTask;

    /// <summary>
    /// Test seam: forgets every registration. The abandoned work itself keeps
    /// running; only the record of it is dropped.
    /// </summary>
    internal static void Clear()
    {
        lock (s_gate)
            s_pending.Clear();
    }

    private sealed record ActiveItem(string Step, Task SettledWork, TimeSpan AbandonedAt);

    private sealed class DeviceState
    {
        private readonly string _deviceId;

        internal DeviceState(string deviceId, TimeProvider clock, long originTicks, ActiveItem first)
        {
            _deviceId = deviceId;
            Clock = clock;
            OriginTicks = originTicks;
            Items = [first];
            Cleared = new TaskCompletionSource();
            Snapshot = BuildSnapshot();
        }

        internal TimeProvider Clock { get; }
        internal long OriginTicks { get; }
        internal List<ActiveItem> Items { get; }
        internal TaskCompletionSource Cleared { get; }
        internal PendingTeardown Snapshot { get; private set; }

        internal TimeSpan SampleElapsed() =>
            Clock.GetElapsedTime(OriginTicks, Clock.GetTimestamp());

        internal bool PruneCompleted()
        {
            int removed = Items.RemoveAll(static item => item.SettledWork.IsCompleted);
            if (Items.Count == 0)
                return false;

            if (removed > 0)
                Snapshot = BuildSnapshot();

            return true;
        }

        internal void Append(ActiveItem item)
        {
            Items.Add(item);
            Snapshot = BuildSnapshot();
        }

        internal bool Remove(ActiveItem item)
        {
            bool removed = Items.Remove(item);
            int extraRemoved = Items.RemoveAll(static i => i.SettledWork.IsCompleted);
            if (Items.Count == 0)
                return false;

            if (removed || extraRemoved > 0)
                Snapshot = BuildSnapshot();

            return true;
        }

        private PendingTeardown BuildSnapshot()
        {
            var activeSteps = new ActiveTeardownStep[Items.Count];
            for (int i = 0; i < Items.Count; i++)
                activeSteps[i] = new ActiveTeardownStep(Items[i].Step, Items[i].AbandonedAt);

            var record = PendingTeardownLedger.FromActive(_deviceId, activeSteps);
            return new PendingTeardown(record, Cleared.Task, OriginTicks, Clock);
        }
    }

    /// <summary>
    /// A task that completes when <paramref name="work"/> does, successfully
    /// whatever the outcome. Reading the fault is what marks it observed, so an
    /// abandoned step that eventually throws never surfaces as an unobserved
    /// task exception.
    /// </summary>
    private static Task Settle(Task work) =>
        work.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}

/// <summary>
/// One device's abandoned teardown: an immutable <see cref="PendingTeardownEntry"/>
/// paired with its completion task and the clock that owns its origin timestamp.
/// </summary>
internal sealed class PendingTeardown
{
    private readonly long _originTicks;
    private readonly TimeProvider _clock;

    internal PendingTeardown(
        PendingTeardownEntry record,
        Task completion,
        long originTicks,
        TimeProvider clock)
    {
        Record = record;
        Completion = completion;
        _originTicks = originTicks;
        _clock = clock;
    }

    /// <summary>Pure immutable timing and step metadata for this teardown.</summary>
    internal PendingTeardownEntry Record { get; }

    internal string DeviceId => Record.DeviceId;

    /// <summary>The steps that overran, in the order they were abandoned.</summary>
    internal IReadOnlyList<string> Steps => Record.Steps;

    /// <summary>Completes, always successfully, once every abandoned step has finished.</summary>
    internal Task Completion { get; }

    /// <summary>Time since the first step on this device was abandoned, on the clock that abandoned it.</summary>
    /// <remarks>
    /// Reported, not decided on. This is the number a caller watches grow and the
    /// one the field report sampled, so it stays anchored to the first step even
    /// as later ones join the composite.
    /// </remarks>
    internal TimeSpan PendingFor => Evaluate().PendingFor;

    /// <summary>Time since the most recent step on this device was abandoned.</summary>
    internal TimeSpan SinceLastAbandoned => Evaluate().SinceLastAbandoned;

    /// <summary>
    /// How much longer this device is refused. Zero or less means it is not.
    /// </summary>
    /// <remarks>
    /// Two bounds, and the shorter one wins, because each answers a failure the
    /// other allows.
    /// <para>
    /// <see cref="PendingTeardowns.RefusalWindow"/> runs from the newest
    /// abandonment. Anchoring it to the first would hand a newly wedged step no
    /// refusal at all whenever an older one on the same device had already aged
    /// out: the composite would be born expired, and a call parked for one
    /// millisecond would be admitted over.
    /// </para>
    /// <para>
    /// <see cref="PendingTeardowns.RefusalCeiling"/> runs from the first, and is
    /// what keeps the window from being extended indefinitely by the callers it
    /// refuses. Without it a retry that wedges on the same driver restarts the
    /// window with its own abandoned step, forever.
    /// </para>
    /// <para>
    /// Both elapsed times come from one clock read, so the value that decides a
    /// refusal is the value written into its message.
    /// </para>
    /// </remarks>
    internal TimeSpan RemainingRefusal => Evaluate().Remaining;

    /// <summary>
    /// Samples the entry's clock once and evaluates the default refusal policy at
    /// that single timestamp.
    /// </summary>
    internal PendingTeardownDecision Evaluate() =>
        PendingTeardownLedger.Evaluate(Record, SampleNow(), PendingTeardownPolicy.Default);

    /// <param name="decision">
    /// The single-timestamp evaluation the refusal was decided on, so the remaining
    /// time and pending age in the exception cannot disagree with the decision or
    /// with each other.
    /// </param>
    internal CameraTeardownPendingException ToException(PendingTeardownDecision decision)
    {
        // The exception's Completion is resolved against the registry, not from
        // this entry's snapshot: a step abandoned after this instance was read
        // replaces the entry with a wider composite, and a caller awaiting the
        // signal must wait for that step too (issue #123 review).
        // No unconditional replug advice. On Windows the registration usually
        // survives one: the key is the device instance id, which the OS commonly
        // preserves across a re-enumeration, so the returning device hashes to this
        // same entry and is refused on arrival. That was the measured case in
        // issue #221 item 1, and telling the caller to replug named the one action
        // that could not help.
        //
        // It is not universal, so the message does not claim it is. On Linux the
        // key is the udev syspath, whose leaf is the V4L2 node: a device that comes
        // back while a thread still holds the old minor is given a different one,
        // which is a different key and therefore no refusal. Saying "replugging
        // never works" there would withhold a recovery that does.
        return new CameraTeardownPendingException(
            PendingTeardownLedger.FormatRefusalMessage(Record, decision),
            DeviceId,
            PendingTeardowns.WhenClearedAsync(DeviceId),
            decision.PendingFor);
    }

    private TimeSpan SampleNow() => _clock.GetElapsedTime(_originTicks, _clock.GetTimestamp());
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using System.Globalization;

namespace Periphery.Camera.Core;

/// <summary>
/// Policy bounds governing how long an abandoned camera teardown refuses
/// subsequent opens of the same device.
/// </summary>
/// <param name="RefusalWindow">
/// How long a device stays refused after its most recently abandoned teardown step.
/// </param>
/// <param name="RefusalCeiling">
/// The longest a device is refused in total, measured from the first abandoned step,
/// regardless of how many later steps pile up on it.
/// </param>
internal readonly record struct PendingTeardownPolicy(TimeSpan RefusalWindow, TimeSpan RefusalCeiling)
{
    /// <summary>
    /// Default refusal policy: 60s rolling window from the most recent abandonment,
    /// capped at 5 minutes from the first abandonment.
    /// </summary>
    internal static readonly PendingTeardownPolicy Default = new(
        RefusalWindow: TimeSpan.FromSeconds(60),
        RefusalCeiling: TimeSpan.FromMinutes(5));
}

/// <summary>
/// Immutable timing and step metadata for one device's abandoned teardown.
/// Timestamps are monotonic offsets relative to an entry-owned origin so the
/// pure ledger carries no clock dependency and cannot overflow an OS tick epoch.
/// </summary>
/// <param name="DeviceId">The device identifier associated with the abandoned teardown.</param>
/// <param name="Steps">Distinct step names that overran, in order of first abandonment.</param>
/// <param name="FirstAbandonedAt">Offset when the first step in this entry was abandoned.</param>
/// <param name="LastAbandonedAt">Offset when the most recent step in this entry was abandoned.</param>
internal sealed record PendingTeardownEntry(
    string DeviceId,
    ImmutableArray<string> Steps,
    TimeSpan FirstAbandonedAt,
    TimeSpan LastAbandonedAt);

/// <summary>
/// Result of evaluating a <see cref="PendingTeardownEntry"/> at a single instant.
/// </summary>
/// <param name="IsRefused">True when the open must be refused; false when it may proceed.</param>
/// <param name="Remaining">
/// Remaining refusal time at the sampled instant (the shorter of window and ceiling).
/// Positive when and only when <paramref name="IsRefused"/> is true.
/// </param>
/// <param name="PendingFor">Elapsed time since the first abandoned step at the sampled instant.</param>
/// <param name="SinceLastAbandoned">Elapsed time since the most recent abandoned step at the sampled instant.</param>
/// <param name="Window">The refusal window from the policy that produced this decision.</param>
/// <param name="Ceiling">The refusal ceiling from the policy that produced this decision.</param>
internal readonly record struct PendingTeardownDecision(
    bool IsRefused,
    TimeSpan Remaining,
    TimeSpan PendingFor,
    TimeSpan SinceLastAbandoned,
    TimeSpan Window,
    TimeSpan Ceiling);

/// <summary>
/// One active (not yet completed) teardown step tracked for a device, carrying
/// its abandonment offset on the device's monotonic timeline.
/// </summary>
/// <param name="Step">The teardown step name that overran.</param>
/// <param name="AbandonedAt">Monotonic offset when this step was abandoned.</param>
internal readonly record struct ActiveTeardownStep(string Step, TimeSpan AbandonedAt);

/// <summary>
/// Pure, clock-free state transitions, refusal policy evaluation, and message
/// formatting for abandoned camera teardowns.
/// </summary>
internal static class PendingTeardownLedger
{
    private const long TicksPerTenthSecond = TimeSpan.TicksPerSecond / 10;

    /// <summary>
    /// Creates a fresh entry anchored at <paramref name="at"/> for the first
    /// abandoned step on <paramref name="deviceId"/>.
    /// </summary>
    internal static PendingTeardownEntry Start(string deviceId, string step, TimeSpan at) =>
        new(deviceId, [step], FirstAbandonedAt: at, LastAbandonedAt: at);

    /// <summary>
    /// Derives an immutable <see cref="PendingTeardownEntry"/> from the currently
    /// active teardown steps on <paramref name="deviceId"/>.
    /// </summary>
    /// <remarks>
    /// Distinct step names are preserved in order of first appearance.
    /// <see cref="PendingTeardownEntry.FirstAbandonedAt"/> is the minimum offset
    /// across the live items, so when the oldest teardown finishes, the ceiling
    /// anchor advances to the oldest remaining live teardown.
    /// </remarks>
    internal static PendingTeardownEntry FromActive(
        string deviceId,
        IReadOnlyList<ActiveTeardownStep> active)
    {
        if (active.Count == 0)
            throw new ArgumentException("At least one active teardown step is required.", nameof(active));

        var steps = ImmutableArray.CreateBuilder<string>();
        var firstAt = active[0].AbandonedAt;
        var lastAt = active[0].AbandonedAt;

        for (int i = 0; i < active.Count; i++)
        {
            var item = active[i];
            if (!steps.Contains(item.Step))
                steps.Add(item.Step);
            if (item.AbandonedAt < firstAt)
                firstAt = item.AbandonedAt;
            if (item.AbandonedAt > lastAt)
                lastAt = item.AbandonedAt;
        }

        return new PendingTeardownEntry(deviceId, steps.ToImmutable(), firstAt, lastAt);
    }

    /// <summary>
    /// Records an additional abandoned step on a live entry, or starts a fresh
    /// entry when <paramref name="priorCompleted"/> is <c>true</c>.
    /// </summary>
    /// <remarks>
    /// When the prior teardown has already completed, its first-abandonment anchor
    /// and step names are dead history: inheriting them would let a brand-new
    /// wedged teardown be born past <see cref="PendingTeardownPolicy.RefusalCeiling"/>
    /// with zero refusal protection (issue #370).
    /// </remarks>
    internal static PendingTeardownEntry RecordAbandonment(
        PendingTeardownEntry prior,
        bool priorCompleted,
        string step,
        TimeSpan at)
    {
        if (priorCompleted)
            return Start(prior.DeviceId, step, at);

        var steps = prior.Steps.Contains(step, StringComparer.Ordinal)
            ? prior.Steps
            : prior.Steps.Add(step);

        // Keep LastAbandonedAt monotonic even if a caller passes an earlier timestamp.
        var lastAt = at > prior.LastAbandonedAt ? at : prior.LastAbandonedAt;
        return prior with { Steps = steps, LastAbandonedAt = lastAt };
    }

    /// <summary>
    /// Evaluates whether an open should be refused at a single sampled timestamp
    /// <paramref name="now"/>. Both window and ceiling remainders and the reported
    /// <see cref="PendingTeardownDecision.PendingFor"/> age derive from that one sample.
    /// </summary>
    internal static PendingTeardownDecision Evaluate(
        PendingTeardownEntry entry,
        TimeSpan now,
        PendingTeardownPolicy policy)
    {
        var pendingFor = ClampNonNegative(now - entry.FirstAbandonedAt);
        var sinceLastAbandoned = ClampNonNegative(now - entry.LastAbandonedAt);

        var byWindow = policy.RefusalWindow - sinceLastAbandoned;
        var byCeiling = policy.RefusalCeiling - pendingFor;
        var remaining = byWindow < byCeiling ? byWindow : byCeiling;

        return new PendingTeardownDecision(
            IsRefused: remaining > TimeSpan.Zero,
            Remaining: remaining,
            PendingFor: pendingFor,
            SinceLastAbandoned: sinceLastAbandoned,
            Window: policy.RefusalWindow,
            Ceiling: policy.RefusalCeiling);
    }

    /// <summary>
    /// Formats the refusal message for a <see cref="CameraTeardownPendingException"/>
    /// using <see cref="CultureInfo.InvariantCulture"/> and ceiling-rounded durations
    /// so the age never rounds down across the window boundary (issue #271) and the
    /// remaining wait never advises <c>0s</c>.
    /// </summary>
    internal static string FormatRefusalMessage(
        PendingTeardownEntry entry,
        PendingTeardownDecision decision)
    {
        var pendingSec = CeilTenthsOfSecond(decision.PendingFor);
        var remainingSec = CeilSecondsAtLeastOne(decision.Remaining);
        var steps = string.Join(", ", entry.Steps);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Camera '{entry.DeviceId}' cannot be opened: a previous session's teardown ({steps}) overran its budget {pendingSec:F1}s ago and is still running in the background, holding the device. Await Completion and retry. Failing that, the refusal lifts on its own in {remainingSec}s and the open is allowed through. Replugging may not clear it: the registration is keyed by device id, and on Windows that id commonly survives a re-enumeration, so the returning camera is refused on arrival.");
    }

    /// <summary>
    /// Rounds <paramref name="duration"/> up to the nearest tenth of a second using
    /// exact integer tick arithmetic to avoid binary floating-point overshoot.
    /// </summary>
    internal static double CeilTenthsOfSecond(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return 0.0;

        long ticks = duration.Ticks;
        long tenths = ticks / TicksPerTenthSecond + (ticks % TicksPerTenthSecond == 0 ? 0 : 1);
        return tenths / 10.0;
    }

    /// <summary>
    /// Rounds <paramref name="remaining"/> up to a whole number of seconds, with a
    /// floor of 1 so a sub-second refusal never advises waiting <c>0s</c>.
    /// </summary>
    internal static int CeilSecondsAtLeastOne(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return 1;

        long ticks = remaining.Ticks;
        long wholeSeconds = ticks / TimeSpan.TicksPerSecond + (ticks % TimeSpan.TicksPerSecond == 0 ? 0 : 1);
        return (int)Math.Min(int.MaxValue, wholeSeconds);
    }

    private static TimeSpan ClampNonNegative(TimeSpan value) =>
        value < TimeSpan.Zero ? TimeSpan.Zero : value;
}

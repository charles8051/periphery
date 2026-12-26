// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Periphery.Camera.Core;
using Periphery.Camera.Internal;

namespace Periphery.Camera.Tests;

/// <summary>
/// Pure unit tests for <see cref="PendingTeardownLedger"/> (issues #370 and #271).
/// No static registry, no clocks, no threads, and no IO.
/// </summary>
public sealed class PendingTeardownLedgerTests
{
    private static readonly PendingTeardownPolicy Policy = new(
        RefusalWindow: TimeSpan.FromSeconds(60),
        RefusalCeiling: TimeSpan.FromMinutes(5));

    [Fact]
    public void Start_AnchorsBothTimestampsAndFirstStep()
    {
        var at = TimeSpan.FromSeconds(12);
        var entry = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, at);

        Assert.Equal("dev-1", entry.DeviceId);
        Assert.Equal([BoundedTeardown.Steps.StopCapture], entry.Steps);
        Assert.Equal(at, entry.FirstAbandonedAt);
        Assert.Equal(at, entry.LastAbandonedAt);
    }

    [Fact]
    public void FromActive_DeduplicatesStepsAndComputesMinMaxAnchors()
    {
        var active = new ActiveTeardownStep[]
        {
            new(BoundedTeardown.Steps.StopCapture, TimeSpan.FromSeconds(10)),
            new(BoundedTeardown.Steps.BackendDispose, TimeSpan.FromSeconds(2)),
            new(BoundedTeardown.Steps.StopCapture, TimeSpan.FromSeconds(25)),
        };

        var entry = PendingTeardownLedger.FromActive("dev-1", active);

        Assert.Equal("dev-1", entry.DeviceId);
        Assert.Equal([BoundedTeardown.Steps.StopCapture, BoundedTeardown.Steps.BackendDispose], entry.Steps);
        Assert.Equal(TimeSpan.FromSeconds(2), entry.FirstAbandonedAt);
        Assert.Equal(TimeSpan.FromSeconds(25), entry.LastAbandonedAt);
    }

    [Fact]
    public void FromActive_EmptyThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => PendingTeardownLedger.FromActive("dev-1", []));
    }

    [Fact]
    public void RecordAbandonment_OnLiveEntry_DeduplicatesStepsAndPreservesFirstAnchor()
    {
        var initial = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);

        var second = PendingTeardownLedger.RecordAbandonment(
            initial, priorCompleted: false, BoundedTeardown.Steps.BackendDispose, TimeSpan.FromSeconds(30));
        var duplicate = PendingTeardownLedger.RecordAbandonment(
            second, priorCompleted: false, BoundedTeardown.Steps.StopCapture, TimeSpan.FromSeconds(45));

        Assert.Equal([BoundedTeardown.Steps.StopCapture, BoundedTeardown.Steps.BackendDispose], duplicate.Steps);
        Assert.Equal(TimeSpan.Zero, duplicate.FirstAbandonedAt);
        Assert.Equal(TimeSpan.FromSeconds(45), duplicate.LastAbandonedAt);

        // Original immutable entry is untouched.
        Assert.Equal([BoundedTeardown.Steps.StopCapture], initial.Steps);
        Assert.Equal(TimeSpan.Zero, initial.LastAbandonedAt);
    }

    [Fact]
    public void RecordAbandonment_OnLiveEntry_KeepsLastAbandonedAtMonotonic()
    {
        var initial = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.FromSeconds(10));
        var advanced = PendingTeardownLedger.RecordAbandonment(
            initial, priorCompleted: false, BoundedTeardown.Steps.ProducerExit, TimeSpan.FromSeconds(25));

        var backwards = PendingTeardownLedger.RecordAbandonment(
            advanced, priorCompleted: false, BoundedTeardown.Steps.BackendDispose, TimeSpan.FromSeconds(20));

        Assert.Equal(TimeSpan.FromSeconds(25), backwards.LastAbandonedAt);
        Assert.Equal(TimeSpan.FromSeconds(10), backwards.FirstAbandonedAt);
    }

    [Fact]
    public void RecordAbandonment_WhenPriorCompleted_StartsFreshEntryWithNoStaleHistory()
    {
        // Prior entry has lived past the 5-minute refusal ceiling.
        var dead = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);

        var fresh = PendingTeardownLedger.RecordAbandonment(
            dead, priorCompleted: true, BoundedTeardown.Steps.BackendDispose, TimeSpan.FromMinutes(10));

        Assert.Equal("dev-1", fresh.DeviceId);
        Assert.Equal([BoundedTeardown.Steps.BackendDispose], fresh.Steps);
        Assert.Equal(TimeSpan.FromMinutes(10), fresh.FirstAbandonedAt);
        Assert.Equal(TimeSpan.FromMinutes(10), fresh.LastAbandonedAt);

        // The new entry gets a full refusal window instead of inheriting dead ceiling expiry.
        var decision = PendingTeardownLedger.Evaluate(fresh, TimeSpan.FromMinutes(10), Policy);
        Assert.True(decision.IsRefused);
        Assert.Equal(Policy.RefusalWindow, decision.Remaining);
        Assert.Equal(TimeSpan.Zero, decision.PendingFor);
    }

    [Fact]
    public void Evaluate_RespectsWindowBoundary()
    {
        var entry = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);

        var oneTickBefore = PendingTeardownLedger.Evaluate(
            entry, Policy.RefusalWindow - TimeSpan.FromTicks(1), Policy);
        Assert.True(oneTickBefore.IsRefused);
        Assert.Equal(TimeSpan.FromTicks(1), oneTickBefore.Remaining);
        Assert.Equal(Policy.RefusalWindow - TimeSpan.FromTicks(1), oneTickBefore.PendingFor);
        Assert.Equal(oneTickBefore.PendingFor, oneTickBefore.SinceLastAbandoned);

        var exact = PendingTeardownLedger.Evaluate(entry, Policy.RefusalWindow, Policy);
        Assert.False(exact.IsRefused);
        Assert.Equal(TimeSpan.Zero, exact.Remaining);
        Assert.Equal(Policy.RefusalWindow, exact.PendingFor);
    }

    [Fact]
    public void Evaluate_CapsRollingWindowAtRefusalCeiling()
    {
        var entry = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);
        // Second step arrives 20 seconds before the ceiling.
        entry = PendingTeardownLedger.RecordAbandonment(
            entry, priorCompleted: false, BoundedTeardown.Steps.BackendDispose, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(40));

        // 10s later, 50s remain on the rolling window, but only 10s remain on the ceiling.
        var atFourFifty = PendingTeardownLedger.Evaluate(
            entry, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(50), Policy);
        Assert.True(atFourFifty.IsRefused);
        Assert.Equal(TimeSpan.FromSeconds(10), atFourFifty.Remaining);
        Assert.Equal(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(50), atFourFifty.PendingFor);
        Assert.Equal(TimeSpan.FromSeconds(10), atFourFifty.SinceLastAbandoned);

        // At the ceiling, admission is allowed even though the newest step is only 20s old.
        var atCeiling = PendingTeardownLedger.Evaluate(entry, Policy.RefusalCeiling, Policy);
        Assert.False(atCeiling.IsRefused);
        Assert.Equal(TimeSpan.Zero, atCeiling.Remaining);
        Assert.Equal(Policy.RefusalCeiling, atCeiling.PendingFor);
    }

    [Fact]
    public void Evaluate_ClampsNegativeElapsedToZero()
    {
        var entry = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.FromSeconds(10));

        var decision = PendingTeardownLedger.Evaluate(entry, TimeSpan.FromSeconds(5), Policy);

        Assert.True(decision.IsRefused);
        Assert.Equal(TimeSpan.Zero, decision.PendingFor);
        Assert.Equal(TimeSpan.Zero, decision.SinceLastAbandoned);
        Assert.Equal(Policy.RefusalWindow, decision.Remaining);
    }

    [Fact]
    public void Evaluate_UsesSingleTimestampForAllDerivedValues()
    {
        var entry = PendingTeardownLedger.Start("dev-1", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);
        entry = PendingTeardownLedger.RecordAbandonment(
            entry, priorCompleted: false, BoundedTeardown.Steps.ProducerExit, TimeSpan.FromSeconds(60));

        var now = TimeSpan.FromSeconds(119.5);
        var decision = PendingTeardownLedger.Evaluate(entry, now, Policy);

        Assert.True(decision.IsRefused);
        Assert.Equal(TimeSpan.FromSeconds(119.5), decision.PendingFor);
        Assert.Equal(TimeSpan.FromSeconds(59.5), decision.SinceLastAbandoned);
        Assert.Equal(TimeSpan.FromSeconds(0.5), decision.Remaining);
        // Invariant: PendingFor + (Ceiling - PendingFor) == Ceiling, and SinceLast + Remaining == Window when window binds.
        Assert.Equal(Policy.RefusalWindow, decision.SinceLastAbandoned + decision.Remaining);
    }

    [Theory]
    [InlineData(0L, 0.0)]
    [InlineData(-500L, 0.0)]
    [InlineData(1L, 0.1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 10, 0.1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 100, 0.1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 1400, 1.4)]
    [InlineData(TimeSpan.TicksPerMillisecond * 2300, 2.3)]
    [InlineData(TimeSpan.TicksPerSecond * 60, 60.0)]
    [InlineData(TimeSpan.TicksPerSecond * 60 + 1L, 60.1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 60040, 60.1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 60300, 60.3)]
    [InlineData(TimeSpan.TicksPerSecond * 119, 119.0)]
    public void CeilTenthsOfSecond_RoundsUpWithoutFloatingPointOvershoot(long ticks, double expected)
    {
        Assert.Equal(expected, PendingTeardownLedger.CeilTenthsOfSecond(TimeSpan.FromTicks(ticks)));
    }

    [Theory]
    [InlineData(-1L, 1)]
    [InlineData(0L, 1)]
    [InlineData(TimeSpan.TicksPerMillisecond * 400, 1)]
    [InlineData(TimeSpan.TicksPerSecond, 1)]
    [InlineData(TimeSpan.TicksPerSecond + 1L, 2)]
    [InlineData(TimeSpan.TicksPerMillisecond * 1400, 2)]
    [InlineData(TimeSpan.TicksPerSecond * 59, 59)]
    [InlineData(long.MaxValue, int.MaxValue)]
    public void CeilSecondsAtLeastOne_RoundsUpWithFloorOfOneAndNoOverflow(long ticks, int expected)
    {
        Assert.Equal(expected, PendingTeardownLedger.CeilSecondsAtLeastOne(TimeSpan.FromTicks(ticks)));
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("pt-BR")]
    public void FormatRefusalMessage_UsesInvariantCultureAndRoundsAgeUpAcrossWindow(string cultureName)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureName);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            var entry = PendingTeardownLedger.Start("CAM\\01", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);
            entry = PendingTeardownLedger.RecordAbandonment(
                entry, priorCompleted: false, BoundedTeardown.Steps.BackendDispose, TimeSpan.FromSeconds(59));

            // PendingFor is 60.04s: old F1 formatting rounded down to "60.0s" (or "60,0s" in de-DE).
            var decision = PendingTeardownLedger.Evaluate(entry, TimeSpan.FromMilliseconds(60040), Policy);
            Assert.True(decision.IsRefused);

            var message = PendingTeardownLedger.FormatRefusalMessage(entry, decision);

            Assert.Contains("Camera 'CAM\\01'", message);
            Assert.Contains("(stop_capture, backend_dispose)", message);
            Assert.Contains("overran its budget 60.1s ago", message);
            Assert.DoesNotContain("60.0s", message);
            Assert.DoesNotContain("60,1s", message);
            Assert.DoesNotContain("60,0s", message);
            Assert.Contains("lifts on its own in 59s", message);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void FormatRefusalMessage_SubSecondRemainingNeverAdvisesZeroSeconds()
    {
        var entry = PendingTeardownLedger.Start("CAM\\02", BoundedTeardown.Steps.StopCapture, TimeSpan.Zero);
        var decision = PendingTeardownLedger.Evaluate(entry, TimeSpan.FromMilliseconds(59600), Policy);

        var message = PendingTeardownLedger.FormatRefusalMessage(entry, decision);

        Assert.Contains("overran its budget 59.6s ago", message);
        Assert.Contains("lifts on its own in 1s", message);
        Assert.DoesNotContain("in 0s", message);
    }
}

/// <summary>
/// Targeted imperative-shell tests for <see cref="PendingTeardowns"/> and
/// <see cref="PendingTeardown"/> verifying single-clock-read evaluation and
/// fresh-entry reset after a completed prior teardown (issues #370 and #271).
/// </summary>
[Collection("Camera")]
public sealed class PendingTeardownShellTests : IDisposable
{
    public PendingTeardownShellTests() => PendingTeardowns.Clear();

    public void Dispose() => PendingTeardowns.Clear();

    [Fact]
    public void AdmitOrThrow_RefusalPath_SamplesClockOnce()
    {
        var clock = new CountingTimeProvider();
        var id = "TEST\\CAM\\SINGLECLOCK\\REFUSE";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingTeardowns.Register(id, BoundedTeardown.Steps.StopCapture, gate.Task, clock);

        clock.Advance(TimeSpan.FromSeconds(5));
        clock.ResetCount();

        var logger = new CapturingLogger();
        var ex = Assert.Throws<CameraTeardownPendingException>(() => PendingTeardowns.AdmitOrThrow(id, logger));

        Assert.Equal(1, clock.TimestampReads);
        Assert.Equal(TimeSpan.FromSeconds(5), ex.PendingFor);
        Assert.Contains("overran its budget 5.0s ago", ex.Message);
        Assert.Contains("lifts on its own in 55s", ex.Message);

        gate.SetResult();
    }

    [Fact]
    public void AdmitOrThrow_ExpiredPath_SamplesClockOnceAndRoundsWarningAgeUp()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

            var clock = new CountingTimeProvider();
            var id = "TEST\\CAM\\SINGLECLOCK\\ADMIT";
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingTeardowns.Register(id, BoundedTeardown.Steps.BackendDispose, gate.Task, clock);

            // 60.04s: past the 60s refusal window, previously rounded down to "60.0s".
            clock.Advance(TimeSpan.FromMilliseconds(60040));
            clock.ResetCount();

            var logger = new CapturingLogger();
            PendingTeardowns.AdmitOrThrow(id, logger);

            Assert.Equal(1, clock.TimestampReads);
            var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
            Assert.Contains("60.1s", warning.Message);
            Assert.DoesNotContain("60.0s", warning.Message);
            Assert.DoesNotContain("60,1s", warning.Message);

            gate.SetResult();
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void ThrowIfPending_RefusalPath_SamplesClockOnce()
    {
        var clock = new CountingTimeProvider();
        var id = "TEST\\CAM\\SINGLECLOCK\\RECHECK";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingTeardowns.Register(id, BoundedTeardown.Steps.StopCapture, gate.Task, clock);

        clock.Advance(TimeSpan.FromMilliseconds(59600));
        clock.ResetCount();

        var ex = Assert.Throws<CameraTeardownPendingException>(() => PendingTeardowns.ThrowIfPending(id));

        Assert.Equal(1, clock.TimestampReads);
        Assert.Equal(TimeSpan.FromMilliseconds(59600), ex.PendingFor);
        Assert.Contains("59.6s ago", ex.Message);
        Assert.Contains("in 1s", ex.Message);

        gate.SetResult();
    }

    [Fact]
    public async Task Register_WhenPriorCompleted_StartsFreshEntryUsingCallersClock()
    {
        var id = "TEST\\CAM\\FRESH";
        var staleClock = new FakeTimeProvider();
        var callerClock = new FakeTimeProvider();
        var priorWork = new TaskCompletionSource();
        var freshWork = new TaskCompletionSource();

        PendingTeardowns.Register(id, BoundedTeardown.Steps.StopCapture, priorWork.Task, staleClock);

        // Age the prior entry well past the 5-minute ceiling, then complete it.
        staleClock.Advance(PendingTeardowns.RefusalCeiling + TimeSpan.FromMinutes(5));
        await Task.Run(() => priorWork.SetResult());

        PendingTeardowns.Register(id, BoundedTeardown.Steps.BackendDispose, freshWork.Task, callerClock);
        var replacement = PendingTeardowns.Find(id)!;

        Assert.Equal([BoundedTeardown.Steps.BackendDispose], replacement.Steps);

        // Bound to callerClock: advancing staleClock must not age replacement.
        staleClock.Advance(TimeSpan.FromHours(1));
        var decisionBefore = replacement.Evaluate();
        Assert.True(decisionBefore.IsRefused);
        Assert.Equal(TimeSpan.Zero, decisionBefore.PendingFor);
        Assert.Equal(PendingTeardowns.RefusalWindow, decisionBefore.Remaining);

        // Advancing callerClock ages replacement normally through its full window.
        callerClock.Advance(PendingTeardowns.RefusalWindow - TimeSpan.FromTicks(1));
        Assert.True(replacement.Evaluate().IsRefused);

        callerClock.Advance(TimeSpan.FromTicks(1));
        Assert.False(replacement.Evaluate().IsRefused);

        await Task.Run(() => freshWork.SetResult());
        Assert.Null(PendingTeardowns.Find(id));
    }

    [Fact]
    public async Task RegisterTwoTeardowns_WhenFirstCompletes_CeilingAnchorAdvancesToSecond()
    {
        var id = "TEST\\CAM\\ANCHOR\\ADVANCE";
        var clock = new FakeTimeProvider();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var third = new TaskCompletionSource();

        // Teardown #1 at t = 0.
        PendingTeardowns.Register(id, BoundedTeardown.Steps.StopCapture, first.Task, clock);

        // Teardown #2 at t = 10s while #1 is still running.
        clock.Advance(TimeSpan.FromSeconds(10));
        PendingTeardowns.Register(id, BoundedTeardown.Steps.BackendDispose, second.Task, clock);

        var bothActive = PendingTeardowns.Find(id)!;
        Assert.Equal([BoundedTeardown.Steps.StopCapture, BoundedTeardown.Steps.BackendDispose], bothActive.Steps);
        Assert.Equal(TimeSpan.FromSeconds(10), bothActive.Evaluate().PendingFor);

        // Complete teardown #1: the active list drops #1 and recomputes FirstAbandonedAt to t = 10s.
        await Task.Run(() => first.SetResult());

        var afterFirstCompleted = PendingTeardowns.Find(id)!;
        Assert.Equal([BoundedTeardown.Steps.BackendDispose], afterFirstCompleted.Steps);
        Assert.Equal(TimeSpan.Zero, afterFirstCompleted.Evaluate().PendingFor);
        Assert.Equal(PendingTeardowns.RefusalWindow, afterFirstCompleted.Evaluate().Remaining);

        // Advance to t = 4m50s (280s past t = 10s) and register a third step so the rolling
        // window is fresh and only the refusal ceiling binds.
        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(40));
        PendingTeardowns.Register(id, BoundedTeardown.Steps.ProducerExit, third.Task, clock);

        // At t = 5m00s (300s from t = 0, 290s from t = 10s), the ceiling must still have 10s left.
        // If FirstAbandonedAt had stayed pinned at t = 0, ThrowIfPending would admit here.
        clock.Advance(TimeSpan.FromSeconds(10));
        var ex = Assert.Throws<CameraTeardownPendingException>(() => PendingTeardowns.ThrowIfPending(id));
        Assert.Equal(TimeSpan.FromSeconds(290), ex.PendingFor);
        Assert.Contains("lifts on its own in 10s", ex.Message);

        // At t = 5m10s (300s from t = 10s), the ceiling expires and admission succeeds.
        clock.Advance(TimeSpan.FromSeconds(10));
        PendingTeardowns.ThrowIfPending(id);

        await Task.Run(() => second.SetResult());
        Assert.NotNull(PendingTeardowns.Find(id));

        await Task.Run(() => third.SetResult());
        Assert.Null(PendingTeardowns.Find(id));
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new();
        private int _timestampReads;

        public int TimestampReads => _timestampReads;

        public void ResetCount() => Interlocked.Exchange(ref _timestampReads, 0);

        public void Advance(TimeSpan delta) => _inner.Advance(delta);

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp()
        {
            Interlocked.Increment(ref _timestampReads);
            return _inner.GetTimestamp();
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public readonly record struct Entry(LogLevel Level, string Message);

        public List<Entry> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add(new Entry(logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}

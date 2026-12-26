using System.Collections.Immutable;
using Periphery.FlashAnything.Core;
using Periphery.FlashAnything.Gui.ViewModels;
using Periphery.Firmware;
using Periphery.Testing;

namespace Periphery.FlashAnything.Tests;

/// <summary>
/// Pure unit tests for <see cref="FlashSessionCore"/> plus shell regression tests for the bugs
/// resolved by extracting it (issue #378 and issue #265).
/// </summary>
public class FlashSessionCoreTests
{
    private const string ProbeFamily = "STM32 UART (AN3155)";
    private const string PassiveFamily = "STM32 USB DFU";

    private static readonly DeviceIdentity G431 = new(
        Family: "STM32", Chip: "0x468", BootloaderVersion: "3.1",
        TransferSize: 256, Regions: ImmutableArray<MemoryRegion>.Empty,
        SupportedCommands: ImmutableArray<string>.Empty);

    private static DeviceInfo BridgeDevice(string port = "COM7", string serial = "92EA014C") => new()
    {
        Id = new DeviceId($"USB-CP210X-{port}"),
        Name = "CP210x",
        VendorId = new HardwareId(0x10C4),
        ProductId = new HardwareId(0xEA60),
        SerialNumber = serial,
        LocationPath = $"PCIROOT(0)#USB({port})",
        PortName = new SerialPortName(port),
    };

    private static BridgeIdentity BridgeId(string port = "COM7", string serial = "92EA014C")
    {
        Assert.True(BridgeIdentity.TryFrom(BridgeDevice(port, serial), out var id, out _));
        return id;
    }

    private static AutoflashConfig ProbeConfig(RepeatMode repeat = RepeatMode.None, BridgeIdentity? bridge = null) =>
        new(ProbeFamily, FlashOptions.Default)
        {
            Repeat = repeat,
            Bridges = ImmutableHashSet.Create(bridge ?? BridgeId()),
        };

    private static AutoflashConfig PassiveConfig(string family = PassiveFamily) =>
        new(family, FlashOptions.Default);

    private static FlashTargetView ProbeTarget(DeviceId id, BridgeIdentity? bridge = null) =>
        new(id, "COM7", ProbeFamily, IdentificationMode.Probe, DeviceMode.Bootloader,
            Bridge: bridge ?? BridgeId(), PortName: new SerialPortName("COM7"));

    private static FlashTargetView PassiveTarget(DeviceId id, string family = PassiveFamily) =>
        new(id, id.Value, family, IdentificationMode.Passive, DeviceMode.Bootloader);

    // ── Repeat deferral (#265 & #378 queue-window race) ─────────────────────────

    [Fact]
    public void Repeat_removed_while_flashing_defers_reopen_until_flash_ends()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);
        var (s, armGen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));

        // Enqueue and start flashing.
        (s, var enq) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq);
        (s, var begin) = FlashSessionCore.TryBeginFlash(s, id, armGen);
        Assert.Equal(FlashBeginDecision.Started, begin);
        Assert.True(s.FlashingNow.ContainsKey(id));
        Assert.DoesNotContain(id, s.QueuedAutoflash);

        // Removed arrives mid-flash (typical when LeaveAfterFlash jumps to the app).
        (s, var repeat) = FlashSessionCore.ReopenOrDeferRepeat(s, id);
        Assert.False(repeat.Reopened);
        Assert.True(repeat.Deferred);
        Assert.Contains(id, s.FlashedThisSession);
        Assert.Contains(id, s.ReopenWhenFlashed);

        // A second Detected while still flashing must be skipped, not queued again.
        (s, var second) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Skip>(second);

        // When the first flash finishes, the deferred reopen fires.
        (s, var ended) = FlashSessionCore.EndFlash(s, id, armGen);
        Assert.True(ended.ReopenedForRepeat);
        Assert.True(ended.RecordAutoflashOutcome);
        Assert.False(s.FlashingNow.ContainsKey(id));
        Assert.DoesNotContain(id, s.ReopenWhenFlashed);
        Assert.DoesNotContain(id, s.FlashedThisSession);

        // Now the next board can enqueue.
        (_, var next) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(next);
    }

    [Fact]
    public void Repeat_removed_while_queued_defers_reopen_until_flash_ends()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);
        var (s, armGen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));

        // Enqueue only: worker has NOT picked it up or entered FlashingNow yet.
        (s, var enq) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq);
        Assert.Contains(id, s.QueuedAutoflash);
        Assert.False(s.FlashingNow.ContainsKey(id));

        // Removed lands in the queue window before the worker starts flashing.
        (s, var repeat) = FlashSessionCore.ReopenOrDeferRepeat(s, id);
        Assert.False(repeat.Reopened);
        Assert.True(repeat.Deferred);
        Assert.Contains(id, s.FlashedThisSession);
        Assert.Contains(id, s.ReopenWhenFlashed);

        // A rapid re-detection during the queue window must NOT enqueue a second copy.
        (s, var dup) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Skip>(dup);

        // Worker proceeds (stays in QueuedAutoflash while awaiting bridge gate).
        (s, var deq) = FlashSessionCore.DequeueAutoflash(s, id, armGen, isActive: true);
        Assert.IsType<AutoflashDequeueDecision.Proceed>(deq);
        Assert.Contains(id, s.QueuedAutoflash);

        // Worker enters FlashingNow: ReopenWhenFlashed stays armed until EndFlash.
        (s, var begin) = FlashSessionCore.TryBeginFlash(s, id, armGen);
        Assert.Equal(FlashBeginDecision.Started, begin);
        Assert.DoesNotContain(id, s.QueuedAutoflash);
        Assert.True(s.FlashingNow.ContainsKey(id));
        Assert.Contains(id, s.ReopenWhenFlashed);

        // Still skipped while flashing.
        (s, var duringFlash) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Skip>(duringFlash);

        // EndFlash honours the deferral queued before the flash even began.
        (s, var ended) = FlashSessionCore.EndFlash(s, id, armGen);
        Assert.True(ended.ReopenedForRepeat);
        Assert.DoesNotContain(id, s.FlashedThisSession);

        (_, var next) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(next);
    }

    [Fact]
    public void Repeat_removed_while_queued_then_abandoned_reopens_gate()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);
        var (s, armGen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));

        (s, _) = FlashSessionCore.DecideAutoflash(s, target);
        (s, var repeat) = FlashSessionCore.ReopenOrDeferRepeat(s, id);
        Assert.True(repeat.Deferred);

        // Worker hits missing target / missing firmware / gate cancellation before TryBeginFlash.
        (s, bool reopened) = FlashSessionCore.AbandonQueuedAutoflash(s, id, armGen);
        Assert.True(reopened);
        Assert.DoesNotContain(id, s.QueuedAutoflash);
        Assert.DoesNotContain(id, s.ReopenWhenFlashed);
        Assert.DoesNotContain(id, s.FlashedThisSession);

        // Abandoning again is an idempotent no-op.
        (s, bool reopenedAgain) = FlashSessionCore.AbandonQueuedAutoflash(s, id, armGen);
        Assert.False(reopenedAgain);
    }

    [Fact]
    public void Repeat_removed_when_idle_reopens_immediately_only_in_silence_mode()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);

        // RepeatMode.Silence: idle removal reopens immediately.
        var (sSilence, gen1) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));
        (sSilence, _) = FlashSessionCore.DecideAutoflash(sSilence, target);
        (sSilence, _) = FlashSessionCore.TryBeginFlash(sSilence, id, gen1);
        (sSilence, _) = FlashSessionCore.EndFlash(sSilence, id, gen1);
        (sSilence, var res1) = FlashSessionCore.ReopenOrDeferRepeat(sSilence, id);
        Assert.True(res1.Reopened);
        Assert.False(res1.Deferred);
        Assert.DoesNotContain(id, sSilence.FlashedThisSession);

        // RepeatMode.None: idle removal never reopens.
        var (sNone, gen2) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.None));
        (sNone, _) = FlashSessionCore.DecideAutoflash(sNone, target);
        (sNone, _) = FlashSessionCore.TryBeginFlash(sNone, id, gen2);
        (sNone, _) = FlashSessionCore.EndFlash(sNone, id, gen2);
        (sNone, var res2) = FlashSessionCore.ReopenOrDeferRepeat(sNone, id);
        Assert.False(res2.Reopened);
        Assert.False(res2.Deferred);
        Assert.Contains(id, sNone.FlashedThisSession);
    }

    [Fact]
    public void Device_id_sets_are_case_insensitive_across_deferral_and_exclusivity()
    {
        var upper = new DeviceId("USB-BRIDGE-ABC");
        var lower = new DeviceId("usb-bridge-abc");
        var (s, gen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));

        (s, var enq) = FlashSessionCore.DecideAutoflash(s, ProbeTarget(upper));
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq);

        (s, var repeat) = FlashSessionCore.ReopenOrDeferRepeat(s, lower);
        Assert.True(repeat.Deferred);

        (s, var begin) = FlashSessionCore.TryBeginFlash(s, lower, gen);
        Assert.Equal(FlashBeginDecision.Started, begin);

        (s, var dupManual) = FlashSessionCore.TryBeginFlash(s, upper);
        Assert.Equal(FlashBeginDecision.AlreadyFlashing, dupManual);

        (s, var ended) = FlashSessionCore.EndFlash(s, lower, gen);
        Assert.True(ended.ReopenedForRepeat);
        Assert.DoesNotContain(upper, s.FlashedThisSession);
    }

    // ── Stale ArmGeneration rejection ───────────────────────────────────────────

    [Fact]
    public void Stale_arm_generation_is_rejected_on_dequeue_begin_abandon_and_end()
    {
        var id = new DeviceId("board-1");
        var (s, gen1) = FlashSessionCore.Arm(FlashSessionState.Initial, PassiveConfig("FamilyA"));
        (s, var enq) = FlashSessionCore.DecideAutoflash(s, PassiveTarget(id, "FamilyA"));
        var queued = Assert.IsType<AutoflashSessionDecision.Enqueue>(enq);
        Assert.Equal(gen1, queued.ArmGeneration);

        // Disarm and re-arm for a different family.
        s = FlashSessionCore.Disarm(s);
        Assert.False(FlashSessionCore.CanRecordAutoflashOutcome(s, gen1));
        Assert.IsType<AutoflashDequeueDecision.RejectStale>(
            FlashSessionCore.DequeueAutoflash(s, id, gen1, isActive: true).Decision);

        int gen2;
        (s, gen2) = FlashSessionCore.Arm(s, PassiveConfig("FamilyB"));
        Assert.NotEqual(gen1, gen2);
        Assert.False(FlashSessionCore.CanRecordAutoflashOutcome(s, gen1));
        Assert.True(FlashSessionCore.CanRecordAutoflashOutcome(s, gen2));

        // Seed gen2 with the same id so we verify gen1 operations cannot mutate gen2 state.
        (s, _) = FlashSessionCore.DecideAutoflash(s, PassiveTarget(id, "FamilyB"));
        Assert.Contains(id, s.FlashedThisSession);
        Assert.Contains(id, s.QueuedAutoflash);

        var (sDeq, deq) = FlashSessionCore.DequeueAutoflash(s, id, gen1, isActive: true);
        Assert.IsType<AutoflashDequeueDecision.RejectStale>(deq);
        Assert.Equal(s, sDeq);

        var (sBegin, begin) = FlashSessionCore.TryBeginFlash(s, id, gen1);
        Assert.Equal(FlashBeginDecision.Stale, begin);
        Assert.Equal(s, sBegin);

        var (sAbandon, reopened) = FlashSessionCore.AbandonQueuedAutoflash(s, id, gen1);
        Assert.False(reopened);
        Assert.Equal(s, sAbandon);

        // Even if a gen1 flash was already running during re-arm, EndFlash must not record into gen2.
        var sWithRunning = s with
        {
            FlashingNow = s.FlashingNow.Add(id, gen1),
            ReopenWhenFlashed = s.ReopenWhenFlashed.Add(id),
        };
        var (sEnded, ended) = FlashSessionCore.EndFlash(sWithRunning, id, gen1);
        Assert.False(ended.RecordAutoflashOutcome);
        Assert.False(ended.ReopenedForRepeat);
        Assert.False(sEnded.FlashingNow.ContainsKey(id));
        Assert.Contains(id, sEnded.FlashedThisSession);
        Assert.Contains(id, sEnded.ReopenWhenFlashed);
    }

    [Fact]
    public void DecideAutoflash_rejects_mismatched_expected_arm_generation()
    {
        var id = new DeviceId("board-1");
        var (s, gen1) = FlashSessionCore.Arm(FlashSessionState.Initial, PassiveConfig());
        var (next, decision) = FlashSessionCore.DecideAutoflash(s, PassiveTarget(id), expectedArmGeneration: gen1 + 1);

        Assert.IsType<AutoflashSessionDecision.NotArmed>(decision);
        Assert.Equal(s, next);
    }

    // ── Concurrent manual + autoflash exclusion ─────────────────────────────────

    [Fact]
    public void TryBeginFlash_excludes_concurrent_manual_and_autoflash()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var (s, gen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));
        (s, _) = FlashSessionCore.DecideAutoflash(s, ProbeTarget(id));

        // Manual flash acquires FlashingNow first.
        (s, var manualBegin) = FlashSessionCore.TryBeginFlash(s, id);
        Assert.Equal(FlashBeginDecision.Started, manualBegin);

        // Removed arrives while manual flash is running.
        (s, var repeat) = FlashSessionCore.ReopenOrDeferRepeat(s, id);
        Assert.True(repeat.Deferred);

        // Second manual attempt is rejected.
        (s, var manualDup) = FlashSessionCore.TryBeginFlash(s, id);
        Assert.Equal(FlashBeginDecision.AlreadyFlashing, manualDup);

        // Queued autoflash is rejected and dequeued; because the manual flash started in the same
        // arm generation, FlashedThisSession and ReopenWhenFlashed are preserved for EndFlash.
        (s, var autoDup) = FlashSessionCore.TryBeginFlash(s, id, gen);
        Assert.Equal(FlashBeginDecision.AlreadyFlashing, autoDup);
        Assert.DoesNotContain(id, s.QueuedAutoflash);
        Assert.Contains(id, s.FlashedThisSession);
        Assert.Contains(id, s.ReopenWhenFlashed);

        // Active manual flash finishes and honors the deferred reopen.
        (s, var ended) = FlashSessionCore.EndFlash(s, id);
        Assert.True(ended.ReopenedForRepeat);
        Assert.False(ended.RecordAutoflashOutcome);
        Assert.False(s.FlashingNow.ContainsKey(id));
        Assert.DoesNotContain(id, s.FlashedThisSession);
    }

    [Fact]
    public void TryBeginFlash_same_session_manual_flash_preserves_dedupe_when_repeat_disabled()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);
        var (s, gen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.None));

        // Same-session manual flash starts while armed.
        (s, var manualBegin) = FlashSessionCore.TryBeginFlash(s, id);
        Assert.Equal(FlashBeginDecision.Started, manualBegin);
        Assert.Equal(gen, s.FlashingNow[id]);

        // Autoflash queues id and hits AlreadyFlashing against the same-session manual flash.
        (s, var enq) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq);
        (s, var autoDup) = FlashSessionCore.TryBeginFlash(s, id, gen);
        Assert.Equal(FlashBeginDecision.AlreadyFlashing, autoDup);
        Assert.DoesNotContain(id, s.QueuedAutoflash);
        Assert.Contains(id, s.FlashedThisSession);

        // Manual flash finishes; reboot/re-detection must not re-flash when repeat is disabled.
        (s, var ended) = FlashSessionCore.EndFlash(s, id);
        Assert.False(ended.ReopenedForRepeat);
        Assert.False(s.FlashingNow.ContainsKey(id));
        Assert.Contains(id, s.FlashedThisSession);

        (_, var afterReboot) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Skip>(afterReboot);
    }

    [Fact]
    public void TryBeginFlash_already_flashing_from_previous_session_does_not_suppress_new_session()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);

        // Session 1 starts flashing id.
        var (s, gen1) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));
        (s, _) = FlashSessionCore.DecideAutoflash(s, target);
        (s, var begin1) = FlashSessionCore.TryBeginFlash(s, id, gen1);
        Assert.Equal(FlashBeginDecision.Started, begin1);

        // Re-arm while session 1's flash is still in flight.
        s = FlashSessionCore.Disarm(s);
        int gen2;
        (s, gen2) = FlashSessionCore.Arm(s, ProbeConfig(RepeatMode.None));

        // Session 2 detects id, marks it flashed, and queues it; TryBeginFlash rejects it as AlreadyFlashing
        // and must release session 2's dedupe mark.
        (s, var enq2) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq2);
        (s, var begin2) = FlashSessionCore.TryBeginFlash(s, id, gen2);
        Assert.Equal(FlashBeginDecision.AlreadyFlashing, begin2);
        Assert.DoesNotContain(id, s.QueuedAutoflash);
        Assert.DoesNotContain(id, s.FlashedThisSession);
        Assert.DoesNotContain(id, s.ReopenWhenFlashed);

        // Session 1 finishes (stale generation does not touch session 2).
        (s, var ended1) = FlashSessionCore.EndFlash(s, id, gen1);
        Assert.False(ended1.RecordAutoflashOutcome);
        Assert.False(ended1.ReopenedForRepeat);

        // Session 2 can now enqueue and flash id normally.
        (s, var enq2Retry) = FlashSessionCore.DecideAutoflash(s, target);
        Assert.IsType<AutoflashSessionDecision.Enqueue>(enq2Retry);
        (s, var begin2Retry) = FlashSessionCore.TryBeginFlash(s, id, gen2);
        Assert.Equal(FlashBeginDecision.Started, begin2Retry);
    }

    [Fact]
    public void DequeueAutoflash_inactive_honors_deferred_repeat_reopen_only_when_pending()
    {
        var id = new DeviceId("USB-CP210X-COM7");
        var target = ProbeTarget(id);

        // With deferred repeat pending: skipping an inactive queued item reopens FlashedThisSession.
        var (sRepeat, gen1) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));
        (sRepeat, _) = FlashSessionCore.DecideAutoflash(sRepeat, target);
        (sRepeat, var deferred) = FlashSessionCore.ReopenOrDeferRepeat(sRepeat, id);
        Assert.True(deferred.Deferred);
        (sRepeat, var skip1) = FlashSessionCore.DequeueAutoflash(sRepeat, id, gen1, isActive: false);
        Assert.IsType<AutoflashDequeueDecision.Skip>(skip1);
        Assert.DoesNotContain(id, sRepeat.QueuedAutoflash);
        Assert.DoesNotContain(id, sRepeat.ReopenWhenFlashed);
        Assert.DoesNotContain(id, sRepeat.FlashedThisSession);

        // Without deferred repeat pending: ADR-0088 keeps FlashedThisSession marked.
        var (sNoRepeat, gen2) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence));
        (sNoRepeat, _) = FlashSessionCore.DecideAutoflash(sNoRepeat, target);
        (sNoRepeat, var skip2) = FlashSessionCore.DequeueAutoflash(sNoRepeat, id, gen2, isActive: false);
        Assert.IsType<AutoflashDequeueDecision.Skip>(skip2);
        Assert.DoesNotContain(id, sNoRepeat.QueuedAutoflash);
        Assert.Contains(id, sNoRepeat.FlashedThisSession);
    }

    // ── Bridge binding & detection ownership ────────────────────────────────────

    [Fact]
    public void HandleProbeAction_enforces_probe_generation_and_tracks_last_device()
    {
        var bridge = BridgeId();
        var devId = new DeviceId("USB-CP210X-COM7");
        var (s, armGen) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence, bridge));
        int probeGen;
        (s, probeGen) = FlashSessionCore.StartProbeLoops(s, ImmutableHashSet.Create(bridge));
        Assert.True(FlashSessionCore.IsArmedOnBridge(s, bridge));

        // Wrong generation is dropped.
        var (sStale, stale) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen - 1, new ProbeRowAction.Detected(G431), devId);
        Assert.IsType<ProbeActionDecision.DropStale>(stale);
        Assert.Equal(s, sStale);

        // Matching generation detects and remembers LastDevice.
        (s, var detDec) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen, new ProbeRowAction.Detected(G431), devId);
        var det = Assert.IsType<ProbeActionDecision.Detected>(detDec);
        Assert.Equal(devId, det.Id);
        Assert.Equal(ProbeFamily, det.Family);
        Assert.Equal(armGen, det.ArmGeneration);
        Assert.Equal(devId, FlashSessionCore.LastDeviceFor(s, bridge));

        // Fault when resolved device is null still reports LastDevice and removes the binding.
        (s, var faultDec) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen, new ProbeRowAction.Faulted("unplugged"), null);
        var fault = Assert.IsType<ProbeActionDecision.Faulted>(faultDec);
        Assert.Equal(devId, fault.DeviceId);
        Assert.False(FlashSessionCore.IsArmedOnBridge(s, bridge));

        // Subsequent callback on the faulted bridge is dropped.
        (_, var afterFault) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen, new ProbeRowAction.Removed(), devId);
        Assert.IsType<ProbeActionDecision.DropStale>(afterFault);
    }

    [Fact]
    public void HandleProbeAction_removed_uses_last_device_and_defers_repeat_when_queued()
    {
        var bridge = BridgeId();
        var devId = new DeviceId("USB-CP210X-COM7");
        var (s, _) = FlashSessionCore.Arm(FlashSessionState.Initial, ProbeConfig(RepeatMode.Silence, bridge));
        int probeGen;
        (s, probeGen) = FlashSessionCore.StartProbeLoops(s, ImmutableHashSet.Create(bridge));
        (s, _) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen, new ProbeRowAction.Detected(G431), devId);
        (s, _) = FlashSessionCore.DecideAutoflash(s, ProbeTarget(devId, bridge));

        (s, var remDec) = FlashSessionCore.HandleProbeAction(s, bridge, probeGen, ProbeRowAction.Removed.Instance, null);
        var rem = Assert.IsType<ProbeActionDecision.Removed>(remDec);
        Assert.Equal(devId, rem.Id);
        Assert.False(rem.ReopenedForRepeat);
        Assert.True(rem.DeferredForRepeat);
        Assert.Contains(devId, s.FlashedThisSession);
    }

    [Fact]
    public void ClaimBootloader_isolates_concurrent_claims_for_same_filter()
    {
        var filter = new DeviceFilter().WithUsbId("10C4", "EAC9");
        var boot = new DeviceInfo { Id = "boot-1", VendorId = new HardwareId(0x10C4), ProductId = new HardwareId(0xEAC9) };

        var s = FlashSessionCore.ClaimBootloader(FlashSessionState.Initial, filter);
        s = FlashSessionCore.ClaimBootloader(s, filter);
        Assert.True(FlashSessionCore.IsClaimed(s, boot));

        s = FlashSessionCore.ReleaseBootloader(s, filter);
        Assert.True(FlashSessionCore.IsClaimed(s, boot));

        s = FlashSessionCore.ReleaseBootloader(s, filter);
        Assert.False(FlashSessionCore.IsClaimed(s, boot));
    }

    [Fact]
    public void ShouldRetainDuringRemoval_tracks_FlashingNow()
    {
        var id = new DeviceId("app-1");
        Assert.False(FlashSessionCore.ShouldRetainDuringRemoval(FlashSessionState.Initial, id));
        var (s, _) = FlashSessionCore.TryBeginFlash(FlashSessionState.Initial, id);
        Assert.True(FlashSessionCore.ShouldRetainDuringRemoval(s, id));
        (s, _) = FlashSessionCore.EndFlash(s, id);
        Assert.False(FlashSessionCore.ShouldRetainDuringRemoval(s, id));
    }

    [Theory]
    [InlineData(DeviceCorrelationMode.FirstAppearance, true)]
    [InlineData(DeviceCorrelationMode.BySerial, false)]
    [InlineData(DeviceCorrelationMode.ByLocationPath, false)]
    public void RequiresFamilySerialization_matches_correlation_mode(DeviceCorrelationMode mode, bool expected)
    {
        Assert.Equal(expected, FlashSessionCore.RequiresFamilySerialization(mode));
    }

    // ── SerialProbeLoop cancellation ────────────────────────────────────────────

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SerialProbeLoop_returns_cleanly_when_cancelled_during_probe(bool cancelDuringIdentify, bool useGate)
    {
        var actions = new List<ProbeRowAction>();
        var gate = useGate ? new SemaphoreSlim(1, 1) : null;
        using var loopCts = new CancellationTokenSource();
        var liveLoop = new SerialProbeLoop(
            BridgeId(),
            _ => BridgeDevice(),
            new CancelOnCallProvider(cancelDuringIdentify, loopCts),
            actions.Add,
            (_, _) => Task.CompletedTask,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(10))
        {
            Gate = gate,
        };

        await liveLoop.RunAsync(loopCts.Token);
        Assert.Empty(actions);
        if (gate is not null)
            Assert.Equal(1, gate.CurrentCount);
    }

    private sealed class CancelOnCallProvider(bool cancelDuringIdentify, CancellationTokenSource cts) : IBootloaderProvider
    {
        public string Name => ProbeFamily;
        public IdentificationMode Identification => IdentificationMode.Probe;
        public bool CanHandle(DeviceInfo device) => true;

        public Task<IFirmwareProgrammer> OpenAsync(DeviceInfo device, CancellationToken ct = default)
        {
            if (!cancelDuringIdentify)
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            return Task.FromResult<IFirmwareProgrammer>(new CancelIdentifyProgrammer(device, cts));
        }

        private sealed class CancelIdentifyProgrammer(DeviceInfo device, CancellationTokenSource cts) : IFirmwareProgrammer
        {
            public DeviceInfo Device { get; } = device;
            public ImmutableArray<FirmwareFormat> AcceptedFormats { get; } = ImmutableArray.Create(FirmwareFormat.RawBinary);
            public Task<DeviceIdentity> IdentifyAsync(CancellationToken ct = default)
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(G431);
            }
            public Task<FlashResult> FlashAsync(FirmwarePayload payload, FlashOptions options, IProgress<FlashProgress>? progress = null, CancellationToken ct = default) =>
                throw new NotSupportedException();
            public Task LeaveAsync(CancellationToken ct = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // ── _probeGates teardown during active flash ────────────────────────────────

    private sealed class HeldFlashProvider : IBootloaderProvider
    {
        private int _opens;
        public TaskCompletionSource FlashEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFlash { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => ProbeFamily;
        public IdentificationMode Identification => IdentificationMode.Probe;
        public bool CanHandle(DeviceInfo device) => device.PortName is not null;

        public Task<IFirmwareProgrammer> OpenAsync(DeviceInfo device, CancellationToken ct = default)
        {
            int open = Interlocked.Increment(ref _opens);
            if (open == 1)
                return Task.FromResult<IFirmwareProgrammer>(new FakeFirmwareProgrammer(device, identity: G431));
            return Task.FromResult<IFirmwareProgrammer>(new HeldProgrammer(device, FlashEntered, ReleaseFlash));
        }

        private sealed class HeldProgrammer(
            DeviceInfo device, TaskCompletionSource entered, TaskCompletionSource release) : IFirmwareProgrammer
        {
            public DeviceInfo Device { get; } = device;
            public ImmutableArray<FirmwareFormat> AcceptedFormats { get; } = ImmutableArray.Create(FirmwareFormat.RawBinary);
            public Task<DeviceIdentity> IdentifyAsync(CancellationToken ct = default) => Task.FromResult(G431);
            public async Task<FlashResult> FlashAsync(
                FirmwarePayload payload, FlashOptions options, IProgress<FlashProgress>? progress = null,
                CancellationToken ct = default)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return FlashResult.Ok(payload.ByteLength, verified: true);
            }
            public Task LeaveAsync(CancellationToken ct = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Disarming_while_a_probe_flash_holds_the_bridge_gate_does_not_dispose_it()
    {
        var provider = new HeldFlashProvider();
        var registry = new BootloaderRegistry();
        registry.Register(provider);
        var monitor = new FakeMonitor();
        var time = new TimerSignalingFakeTimeProvider();
        var probes = new ProbeStepper(time);
        var fw = Path.Combine(Path.GetTempPath(), $"probe-gate-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(fw, new byte[64]);

        await using var svc = new FlashAnythingService(registry, FakeDevices.Watcher(monitor)) { TimeProvider = time };
        try
        {
            await svc.RefreshAsync();
            var bridge = BridgeDevice();
            monitor.Plug(bridge);
            await ServiceWait.UntilAsync(svc, s => s.Targets.Length == 1);
            await svc.LoadFirmwareAsync(fw);
            await svc.DispatchAsync(new AppIntent.ArmAutoflash(
                ProbeFamily, FlashOptions.Default, [new SerialPortName("COM7")]));

            await probes.ParkedAsync();
            await provider.FlashEntered.Task.WaitAsync(ServiceWait.Bound);

            // Disarm while the flash still holds the bridge gate. Previously this disposed the
            // SemaphoreSlim out from under the active flash, throwing ObjectDisposedException on release.
            await svc.DispatchAsync(new AppIntent.DisarmAutoflash());
            Assert.Null(svc.State.Autoflash);

            provider.ReleaseFlash.TrySetResult();
            await ServiceWait.UntilAsync(svc, s => s.Find(bridge.Id)?.Stage == FlashStage.Flashed);
            Assert.Null(svc.State.Find(bridge.Id)?.LastError);
        }
        finally
        {
            provider.ReleaseFlash.TrySetResult();
            File.Delete(fw);
        }
    }

    // ── Stale queue item after disarm + re-arm ──────────────────────────────────

    [Fact]
    public async Task Disarm_and_rearm_drops_stale_queued_target_without_corrupting_new_tally()
    {
        const string OtherFamily = "OtherPassive";
        var opened = new List<DeviceId>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = new BootloaderRegistry();
        reg.Register(new FakeBootloaderProvider(
            PassiveFamily, d => d.Id != new DeviceId("other"),
            d => new GateFirstProgrammer(d, opened, firstEntered, releaseFirst)));
        reg.Register(new FakeBootloaderProvider(
            OtherFamily, d => d.Id == new DeviceId("other"),
            d => new GateFirstProgrammer(d, opened, firstEntered, releaseFirst)));

        var monitor = new FakeMonitor();
        var fw = Path.Combine(Path.GetTempPath(), $"stale-gen-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(fw, new byte[64]);

        await using var svc = new FlashAnythingService(reg, FakeDevices.Watcher(monitor), maxFlashConcurrency: 1);
        try
        {
            await svc.RefreshAsync();
            await svc.LoadFirmwareAsync(fw);
            await svc.DispatchAsync(new AppIntent.ArmAutoflash(PassiveFamily, FlashOptions.Default));

            monitor.Plug(FakeDevices.Usb("a"));
            await firstEntered.Task.WaitAsync(ServiceWait.Bound);

            // B queues behind A in arm generation 1.
            monitor.Plug(FakeDevices.Usb("b"));
            await ServiceWait.UntilAsync(svc, s => s.Find("b") is not null);

            // Disarm and re-arm for OtherFamily before the worker picks up B.
            // Note: the arm-time sweep emits skips for A and B (wrong family); remember that baseline,
            // then plug "other" strictly behind stale B in the single worker's FIFO queue.
            await svc.DispatchAsync(new AppIntent.DisarmAutoflash());
            await svc.DispatchAsync(new AppIntent.ArmAutoflash(OtherFamily, FlashOptions.Default));
            int skippedAtArm = svc.State.AutoflashTally.Skipped;

            monitor.Plug(FakeDevices.Usb("other"));
            releaseFirst.TrySetResult();
            await ServiceWait.UntilAsync(svc, s => s.AutoflashTally.Flashed >= 1);

            lock (opened)
            {
                Assert.DoesNotContain(new DeviceId("b"), opened);
                Assert.Contains(new DeviceId("other"), opened);
            }
            Assert.Equal(1, svc.State.AutoflashTally.Flashed);
            Assert.Equal(skippedAtArm, svc.State.AutoflashTally.Skipped);
        }
        finally
        {
            releaseFirst.TrySetResult();
            File.Delete(fw);
        }
    }

    private sealed class GateFirstProgrammer(
        DeviceInfo device, List<DeviceId> opened, TaskCompletionSource entered, TaskCompletionSource release) : IFirmwareProgrammer
    {
        public DeviceInfo Device { get; } = device;
        public ImmutableArray<FirmwareFormat> AcceptedFormats { get; } = ImmutableArray.Create(FirmwareFormat.RawBinary);
        public Task<DeviceIdentity> IdentifyAsync(CancellationToken ct = default) => Task.FromResult(DeviceIdentity.Unknown("Fake"));
        public async Task<FlashResult> FlashAsync(
            FirmwarePayload payload, FlashOptions options, IProgress<FlashProgress>? progress = null,
            CancellationToken ct = default)
        {
            bool hold;
            lock (opened)
            {
                hold = opened.Count == 0;
                opened.Add(Device.Id);
            }
            if (hold)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return FlashResult.Ok(payload.ByteLength, verified: true);
        }
        public Task LeaveAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // ── entry.CanVerify single FlashFinished emission ───────────────────────────

    [Fact]
    public async Task CanVerify_emits_terminal_stage_only_once_after_verification()
    {
        var app = new DeviceInfo { Id = "app", VendorId = new HardwareId(0x10C4), ProductId = new HardwareId(0x8A7E) };
        var boot = new DeviceInfo { Id = "boot", VendorId = new HardwareId(0x10C4), ProductId = new HardwareId(0xEAC9) };
        var monitor = new FakeMonitor();
        var prog = new FakeFirmwareProgrammer(boot, FlashResult.Ok(8, verified: false),
            acceptedFormats: ImmutableArray.Create(FirmwareFormat.Efm8BootRecords),
            onFlashed: () => { monitor.Unplug(boot); monitor.Plug(app); });

        var registry = new BootloaderRegistry();
        registry.Register(new FakeBootloaderProvider("EFM8", d => d.ProductId == new HardwareId(0xEAC9), _ => prog));
        var entries = new BootloaderEntryRegistry();
        entries.Register(new FakeBootloaderEntry("Treehopper",
            d => d.ProductId == new HardwareId(0x8A7E),
            new DeviceFilter().WithUsbId("10C4", "EAC9"),
            onEnter: _ => { monitor.Unplug(app); monitor.Plug(boot); return Task.CompletedTask; },
            canVerify: true,
            verify: (_, _) => { monitor.Unplug(boot); monitor.Plug(app); return Task.FromResult(true); }));

        var fw = Path.Combine(Path.GetTempPath(), $"verify-once-{Guid.NewGuid():N}.efm8");
        await File.WriteAllBytesAsync(fw, new byte[] { (byte)'$', 0x03, 0x36, 0x00, 0x00 });
        await using var svc = new FlashAnythingService(registry, FakeDevices.Watcher(monitor, app), entries: entries);
        try
        {
            await svc.RefreshAsync();
            await svc.LoadFirmwareAsync(fw);

            var stages = new List<FlashStage>();
            svc.StateChanged += s =>
            {
                if (s.Find("app") is { } t)
                    stages.Add(t.Stage);
            };

            Assert.True(await svc.FlashAsync("app"));
            Assert.Equal(1, stages.Count(st => st == FlashStage.Flashed));
            Assert.DoesNotContain(FlashStage.Failed, stages);
        }
        finally { File.Delete(fw); }
    }

    // ── MainViewModel FirmwareSummary visibility ────────────────────────────────

    [Fact]
    public void MainViewModel_FormatFirmwareSummary_surfaces_error_even_when_firmware_is_loaded()
    {
        var fw = new FirmwareSelection("C:\\fw.bin", "fw.bin", 1024);

        Assert.Equal("No firmware loaded.", MainViewModel.FormatFirmwareSummary(AppState.Empty));
        Assert.Equal("bad file", MainViewModel.FormatFirmwareSummary(AppState.Empty with { FirmwareError = "bad file" }));
        Assert.Equal("Firmware: fw.bin (1024 bytes)", MainViewModel.FormatFirmwareSummary(AppState.Empty with { Firmware = fw }));
        Assert.Equal("Firmware: fw.bin (1024 bytes) - port COM99 missing",
            MainViewModel.FormatFirmwareSummary(AppState.Empty with { Firmware = fw, FirmwareError = "port COM99 missing" }));
    }
}

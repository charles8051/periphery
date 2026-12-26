using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Periphery.Testing;
using Periphery.Usb;

namespace Periphery.Bootloader.Stm32.Usb.Tests;

/// <summary>
/// Shell tests: the GETSTATUS-driven flash loop over the fake transport — the AN3156
/// execution model, error reporting, and CLRSTATUS recovery. No hardware.
/// </summary>
public class Stm32DfuProgrammerTests
{
    private static DeviceInfo Device() => new() { Id = "stm32-dfu" };

    private static FakeStm32DfuTransport HappyFlashScript() =>
        new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                  // EnsureIdle
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // mass erase
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // set address
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // write block
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // leave set address
            .Ok(DfuState.DfuManifest);                             // leave zero-length DNLOAD

    [Fact]
    public async Task FlashAsync_erases_sets_address_writes_and_leaves()
    {
        var fake = HappyFlashScript();
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);

        var result = await prog.FlashAsync(FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default with { Verify = false });

        Assert.True(result.Success);
        Assert.Equal(5, fake.Downloads.Count);
        Assert.Equal(new byte[] { 0x41 }, fake.Downloads[0].Data);                          // mass erase
        Assert.Equal(new byte[] { 0x21, 0x00, 0x00, 0x00, 0x08 }, fake.Downloads[1].Data);  // set address 0x08000000
        Assert.Equal((ushort)0, fake.Downloads[1].Block);
        Assert.Equal((ushort)2, fake.Downloads[2].Block);                                   // first data block
        Assert.Equal(100, fake.Downloads[2].Data.Length);
        Assert.Equal((ushort)0, fake.Downloads[3].Block);
        Assert.Equal(new byte[] { 0x21, 0x00, 0x00, 0x00, 0x08 }, fake.Downloads[3].Data);  // leave: set jump address
        Assert.Empty(fake.Downloads[4].Data);                                               // leave: zero-length DNLOAD
    }

    [Fact]
    public async Task FlashAsync_reports_progress_phases()
    {
        var fake = HappyFlashScript();
        var phases = new List<FlashPhase>();
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);

        await prog.FlashAsync(
            FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default with { Verify = false },
            new TestProgress(p => phases.Add(p.Phase)));

        Assert.Contains(FlashPhase.Erasing, phases);
        Assert.Contains(FlashPhase.Writing, phases);
        Assert.Contains(FlashPhase.Leaving, phases);
        Assert.Contains(FlashPhase.Done, phases);
    }

    [Fact]
    public async Task FlashAsync_fails_on_errTarget()
    {
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                  // EnsureIdle
            .Status(DfuStatusCode.ErrTarget, DfuState.DfuError);   // mass erase rejected

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var result = await prog.FlashAsync(FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default);

        Assert.False(result.Success);
        Assert.Contains("ErrTarget", result.Error);
    }

    [Fact]
    public async Task FlashAsync_recovers_from_error_state_via_clrstatus()
    {
        var fake = new FakeStm32DfuTransport()
            .Status(DfuStatusCode.ErrVendor, DfuState.DfuError)    // EnsureIdle sees an error...
            .Ok(DfuState.DfuIdle)                                  // ...clears it, then idle
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // mass erase
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // set address
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // write block
            .Ok(DfuState.DfuDnbusy).Ok(DfuState.DfuDnloadIdle)     // leave set address
            .Ok(DfuState.DfuManifest);                             // leave zero-length DNLOAD

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var result = await prog.FlashAsync(FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default with { Verify = false });

        Assert.True(result.Success);
        Assert.Equal(1, fake.ClearStatusCalls);
    }

    [Fact]
    public async Task FlashAsync_reads_back_and_reports_verified_when_enabled()
    {
        // The fake's UPLOAD returns the image bytes, so the read-back matches.
        var fake = new FakeStm32DfuTransport { UploadResponse = new byte[100] };
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);

        var result = await prog.FlashAsync(FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default);

        Assert.True(result.Success);
        Assert.True(result.Verified);
    }

    [Fact]
    public async Task FlashAsync_fails_when_read_back_mismatches()
    {
        var corrupt = new byte[100];
        corrupt[0] = 0xFF;                                   // flash reads back a different first byte
        var fake = new FakeStm32DfuTransport { UploadResponse = corrupt };
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);

        var result = await prog.FlashAsync(FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[100]), FirmwareFormat.RawBinary), FlashOptions.Default);

        Assert.False(result.Success);
        Assert.Contains("verify", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FlashAsync_leave_sets_jump_address_to_lowest_segment_for_multi_segment_image()
    {
        var fake = new FakeStm32DfuTransport { UploadResponse = new byte[16] };
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, new byte[16]),
            new FirmwareSegment(0x08010000, new byte[16]),
        });

        var result = await prog.FlashAsync(
            FirmwarePayload.FromImage(image, FirmwareFormat.IntelHex),
            FlashOptions.Default);

        Assert.True(result.Success);
        Assert.True(fake.Downloads.Count >= 2);
        // The last download is the zero-length leave DNLOAD; immediately before it must be
        // SetAddress(0x08000000) rather than the last written/verified segment (0x08010000).
        var leaveSetAddress = fake.Downloads[^2];
        Assert.Equal((ushort)0, leaveSetAddress.Block);
        Assert.Equal(new byte[] { 0x21, 0x00, 0x00, 0x00, 0x08 }, leaveSetAddress.Data);
        Assert.Equal((ushort)0, fake.Downloads[^1].Block);
        Assert.Empty(fake.Downloads[^1].Data);
    }

    [Fact]
    public async Task LeaveAsync_without_jump_address_issues_only_zero_length_dnload()
    {
        var fake = new FakeStm32DfuTransport().Ok(DfuState.DfuManifest);
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);

        await prog.LeaveAsync();

        var download = Assert.Single(fake.Downloads);
        Assert.Equal((ushort)0, download.Block);
        Assert.Empty(download.Data);
    }

    [Fact]
    public async Task FlashAsync_waits_for_nonzero_poll_timeout_using_time_provider()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                                        // EnsureIdle
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(250))                      // set address busy
            .Ok(DfuState.DfuDnloadIdle)                                                  // set address done
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(500))                      // write block busy
            .Ok(DfuState.DfuDnloadIdle);                                                 // write block done
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.True(result.Success);
        Assert.Equal(
            new[] { TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500) },
            clock.ArmedDueTimes);
    }

    [Fact]
    public async Task FlashAsync_polls_multiple_times_while_dfuDnbusy_until_idle()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                                        // EnsureIdle
            .Ok(DfuState.DfuDnloadIdle)                                                  // set address
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(10))                       // write: busy #1
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(25))                       // write: busy #2
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(50))                       // write: busy #3
            .Ok(DfuState.DfuDnloadIdle);                                                 // write: idle
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.True(result.Success);
        Assert.Equal(6, fake.GetStatusCalls);
        Assert.Equal(
            new[]
            {
                TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(25),
                TimeSpan.FromMilliseconds(50),
            },
            clock.ArmedDueTimes);
    }

    [Fact]
    public async Task FlashAsync_with_only_empty_segments_does_not_set_address_before_leave()
    {
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)
            .Ok(DfuState.DfuManifest);
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, Array.Empty<byte>()),
        });

        var result = await prog.FlashAsync(
            FirmwarePayload.FromImage(image, FirmwareFormat.IntelHex),
            FlashOptions.Default with { Erase = EraseMode.None, Verify = false });

        Assert.True(result.Success);
        var download = Assert.Single(fake.Downloads);
        Assert.Equal((ushort)0, download.Block);
        Assert.Empty(download.Data);
    }

    [Fact]
    public async Task FlashAsync_allows_more_than_100_busy_polls_when_within_elapsed_budget()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                                        // EnsureIdle
            .Ok(DfuState.DfuDnloadIdle);                                                 // set address
        const int busyPolls = 150;
        for (int i = 0; i < busyPolls; i++)
            fake.Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(1));
        fake.Ok(DfuState.DfuDnloadIdle);                                                 // clears after 150 ms

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.True(result.Success);
        Assert.Equal(busyPolls, clock.ArmedDueTimes.Count);
        Assert.Equal(2 + busyPolls + 1, fake.GetStatusCalls);
    }

    [Fact]
    public async Task FlashAsync_fails_when_dfuDnbusy_exceeds_max_busy_wait()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle);                                                       // EnsureIdle
        int expectedDelays = (int)(Stm32DfuProgrammer.MaxBusyWait / TimeSpan.FromSeconds(1));
        for (int i = 0; i < expectedDelays + 5; i++)
            fake.Ok(DfuState.DfuDnbusy, TimeSpan.FromSeconds(1));

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.False(result.Success);
        Assert.Contains("dfuDNBUSY", result.Error);
        Assert.Equal(expectedDelays, clock.ArmedDueTimes.Count);
        Assert.Equal(1 + expectedDelays + 1, fake.GetStatusCalls);
    }

    [Fact]
    public async Task FlashAsync_fails_when_dfuDnbusy_exceeds_consecutive_zero_timeout_poll_cap()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle);                                                       // EnsureIdle
        for (int i = 0; i < Stm32DfuProgrammer.MaxZeroTimeoutPolls + 5; i++)
            fake.Ok(DfuState.DfuDnbusy, TimeSpan.Zero);

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.False(result.Success);
        Assert.Contains("dfuDNBUSY", result.Error);
        Assert.Contains("zero-timeout", result.Error);
        Assert.Empty(clock.ArmedDueTimes);
        Assert.Equal(1 + Stm32DfuProgrammer.MaxZeroTimeoutPolls, fake.GetStatusCalls);
    }

    [Fact]
    public async Task FlashAsync_resets_consecutive_zero_timeout_poll_count_after_nonzero_timeout()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                                        // EnsureIdle
            .Ok(DfuState.DfuDnloadIdle);                                                 // set address
        for (int i = 0; i < Stm32DfuProgrammer.MaxZeroTimeoutPolls - 1; i++)
            fake.Ok(DfuState.DfuDnbusy, TimeSpan.Zero);
        fake.Ok(DfuState.DfuDnbusy, TimeSpan.FromMilliseconds(1));
        for (int i = 0; i < 50; i++)
            fake.Ok(DfuState.DfuDnbusy, TimeSpan.Zero);
        fake.Ok(DfuState.DfuDnloadIdle);

        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.True(result.Success);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(1) }, clock.ArmedDueTimes);
    }

    [Fact]
    public async Task FlashAsync_returns_failure_when_usb_exception_is_thrown()
    {
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)
            .Ok(DfuState.DfuDnloadIdle)
            .Ok(DfuState.DfuDnloadIdle);
        fake.DownloadFault = (block, _) =>
            block == 2 ? new UsbException("WinUSB control transfer failed", "stm32-dfu") : null;
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false });

        Assert.False(result.Success);
        Assert.Contains("WinUSB control transfer failed", result.Error);
    }

    [Fact]
    public async Task FlashAsync_returns_failure_when_leave_set_address_throws_usb_exception()
    {
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)
            .Ok(DfuState.DfuDnloadIdle)
            .Ok(DfuState.DfuDnloadIdle);
        int setAddressCalls = 0;
        fake.DownloadFault = (block, data) =>
        {
            if (block == 0 && data.Length == 5 && data.Span[0] == 0x21 && ++setAddressCalls == 2)
                return new UsbException("USB disconnected before leave", "stm32-dfu");
            return null;
        };
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false });

        Assert.False(result.Success);
        Assert.Contains("USB disconnected before leave", result.Error);
    }

    [Fact]
    public async Task FlashAsync_uses_explicit_jump_address_for_sparse_multi_segment_image()
    {
        var fake = new FakeStm32DfuTransport { UploadResponse = new byte[16] };
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048);
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08002000, new byte[16]),
            new FirmwareSegment(0x08004000, new byte[16]),
        });

        var result = await prog.FlashAsync(
            FirmwarePayload.FromImage(image, FirmwareFormat.IntelHex),
            FlashOptions.Default with { JumpAddress = 0x08004000u });

        Assert.True(result.Success);
        Assert.True(fake.Downloads.Count >= 2);
        var leaveSetAddress = fake.Downloads[^2];
        Assert.Equal((ushort)0, leaveSetAddress.Block);
        Assert.Equal(new byte[] { 0x21, 0x00, 0x40, 0x00, 0x08 }, leaveSetAddress.Data);
        Assert.Equal((ushort)0, fake.Downloads[^1].Block);
        Assert.Empty(fake.Downloads[^1].Data);
    }

    [Fact]
    public async Task FlashAsync_caps_busy_delay_to_remaining_max_busy_wait_budget()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fake = new FakeStm32DfuTransport()
            .Ok(DfuState.DfuIdle)                                                        // EnsureIdle
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMinutes(2))                             // exceeds 30s budget
            .Ok(DfuState.DfuDnbusy, TimeSpan.FromMinutes(2));                            // still busy at 30s
        var prog = Stm32DfuProgrammer.CreateForTest(Device(), fake, transferSize: 2048, timeProvider: clock);
        var payload = FirmwarePayload.FromImage(FirmwareImage.FromBytes(0x08000000, new byte[16]), FirmwareFormat.RawBinary);

        var result = await clock.RunAdvancingAsync(() =>
            prog.FlashAsync(payload, FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.False(result.Success);
        Assert.Contains("dfuDNBUSY", result.Error);
        Assert.Equal(new[] { Stm32DfuProgrammer.MaxBusyWait }, clock.ArmedDueTimes);
        Assert.Equal(3, fake.GetStatusCalls);
    }

    private sealed class TestProgress(Action<FlashProgress> onReport) : IProgress<FlashProgress>
    {
        public void Report(FlashProgress value) => onReport(value);
    }
}

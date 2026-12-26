using System.Linq;

namespace Periphery.Bootloader.Stm32.Usb.Tests;

/// <summary>Pure planner tests: image -> the ordered DFU step sequence.</summary>
public class Stm32DfuPlanTests
{
    [Fact]
    public void Plan_is_mass_erase_then_set_address_then_chunks_then_leave()
    {
        var image = FirmwareImage.FromBytes(0x08000000, new byte[5000]); // 2048 + 2048 + 904
        var steps = Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default);

        Assert.IsType<DfuStep.MassErase>(steps[0]);
        var setAddress = Assert.IsType<DfuStep.SetAddress>(steps[1]);
        Assert.Equal(0x08000000u, setAddress.Address);

        var writes = steps.OfType<DfuStep.WriteBlock>().ToArray();
        Assert.Equal(3, writes.Length);
        Assert.Equal((ushort)2, writes[0].BlockNum);   // blocks restart at 2 after SetAddress
        Assert.Equal((ushort)4, writes[2].BlockNum);
        Assert.Equal(2048, writes[0].Data.Length);
        Assert.Equal(904, writes[2].Data.Length);      // final short chunk

        Assert.IsType<DfuStep.Leave>(steps[^1]);
    }

    [Fact]
    public void Plan_emits_a_set_address_per_segment_at_its_own_address()
    {
        // A multi-region image (e.g. from Intel HEX): each segment is written where it belongs,
        // never collapsed onto one base (the trap fixed in ADR-0061 phase 0).
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, new byte[10]),
            new FirmwareSegment(0x08010000, new byte[10]),
        });

        var steps = Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default);

        var setAddresses = steps.OfType<DfuStep.SetAddress>().Select(s => s.Address).ToArray();
        Assert.Equal(new[] { 0x08000000u, 0x08010000u }, setAddresses);

        // Leave jumps to the lowest address (the application's entry point).
        var leave = Assert.IsType<DfuStep.Leave>(steps[^1]);
        Assert.Equal(0x08000000u, leave.JumpAddress);
    }

    [Fact]
    public void Plan_emits_a_read_back_verify_per_segment_after_writes_before_leave()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, new byte[10]),
            new FirmwareSegment(0x08010000, new byte[10]),
        });

        var steps = Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default); // Verify = true

        var verifies = steps.OfType<DfuStep.Verify>().ToArray();
        Assert.Equal(new[] { 0x08000000u, 0x08010000u }, verifies.Select(v => v.Address).ToArray());

        var list = steps.ToList();
        int lastWrite = list.FindLastIndex(s => s is DfuStep.WriteBlock);
        int firstVerify = list.FindIndex(s => s is DfuStep.Verify);
        int leave = list.FindIndex(s => s is DfuStep.Leave);
        Assert.True(lastWrite < firstVerify, "verify must run after all writes");
        Assert.True(firstVerify < leave, "verify must run before leave");

        // ...and is absent when verify is off.
        var noVerify = Stm32DfuPlan.Plan(image, 2048, FlashOptions.Default with { Verify = false });
        Assert.DoesNotContain(noVerify, s => s is DfuStep.Verify);
    }

    [Fact]
    public void Plan_skips_erase_and_leave_when_disabled()
    {
        var steps = Stm32DfuPlan.Plan(
            FirmwareImage.FromBytes(0x08000000, new byte[10]), 2048,
            FlashOptions.Default with { Erase = EraseMode.None, LeaveAfterFlash = false });

        Assert.DoesNotContain(steps, s => s is DfuStep.MassErase);
        Assert.DoesNotContain(steps, s => s is DfuStep.Leave);
    }

    [Fact]
    public void Plan_accepts_segment_filling_all_valid_ushort_block_numbers()
    {
        var image = FirmwareImage.FromBytes(0x08000000, new byte[Stm32DfuPlan.MaxBlocksPerSegment]);

        var steps = Stm32DfuPlan.Plan(
            image,
            transferSize: 1,
            FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false });

        var writes = steps.OfType<DfuStep.WriteBlock>().ToArray();
        Assert.Equal(Stm32DfuPlan.MaxBlocksPerSegment, writes.Length);
        Assert.Equal((ushort)2, writes[0].BlockNum);
        Assert.Equal(ushort.MaxValue, writes[^1].BlockNum);
    }

    [Fact]
    public void Plan_rejects_segment_whose_block_count_overflows_ushort()
    {
        var image = FirmwareImage.FromBytes(0x08000000, new byte[Stm32DfuPlan.MaxBlocksPerSegment + 1]);

        var ex = Assert.Throws<Stm32DfuException>(() =>
            Stm32DfuPlan.Plan(
                image,
                transferSize: 1,
                FlashOptions.Default with { Erase = EraseMode.None, Verify = false, LeaveAfterFlash = false }));

        Assert.Contains("wBlockNum", ex.Message);
    }

    [Fact]
    public void Plan_does_not_treat_empty_flash_base_segment_as_valid_jump_target()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, System.Array.Empty<byte>()),
            new FirmwareSegment(0x08004000, new byte[16]),
        });

        var ex = Assert.Throws<Stm32DfuException>(() =>
            Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default));

        Assert.Contains("0x08000000", ex.Message);
        Assert.Contains("JumpAddress", ex.Message);
        Assert.Contains("LeaveAfterFlash", ex.Message);
    }

    [Fact]
    public void Plan_emits_null_jump_address_when_all_segments_are_empty()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, System.Array.Empty<byte>()),
        });

        var steps = Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default);

        var leave = Assert.IsType<DfuStep.Leave>(steps[^1]);
        Assert.Null(leave.JumpAddress);
    }

    [Fact]
    public void Plan_prefers_internal_flash_segment_over_auxiliary_low_address_segment()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x00200000, new byte[16]),
            new FirmwareSegment(0x08000000, new byte[16]),
            new FirmwareSegment(0x08010000, new byte[16]),
        });

        var steps = Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default);

        var leave = Assert.IsType<DfuStep.Leave>(steps[^1]);
        Assert.Equal(Stm32DfuPlan.FlashBase, leave.JumpAddress);
    }

    [Fact]
    public void Plan_rejects_sparse_multi_segment_image_without_flash_base_when_jump_address_unset()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08002000, new byte[16]),
            new FirmwareSegment(0x08004000, new byte[16]),
        });

        var ex = Assert.Throws<Stm32DfuException>(() =>
            Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default));

        Assert.Contains("0x08000000", ex.Message);
        Assert.Contains("JumpAddress", ex.Message);
        Assert.Contains("LeaveAfterFlash", ex.Message);
    }

    [Fact]
    public void Plan_uses_explicit_jump_address_for_sparse_multi_segment_image()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08002000, new byte[16]),
            new FirmwareSegment(0x08004000, new byte[16]),
        });

        var steps = Stm32DfuPlan.Plan(
            image,
            transferSize: 2048,
            FlashOptions.Default with { JumpAddress = 0x08004000u });

        var leave = Assert.IsType<DfuStep.Leave>(steps[^1]);
        Assert.Equal(0x08004000u, leave.JumpAddress);
    }

    [Fact]
    public void Plan_allows_sparse_multi_segment_image_when_leave_after_flash_is_disabled()
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08002000, new byte[16]),
            new FirmwareSegment(0x08004000, new byte[16]),
        });

        var steps = Stm32DfuPlan.Plan(
            image,
            transferSize: 2048,
            FlashOptions.Default with { LeaveAfterFlash = false });

        Assert.DoesNotContain(steps, s => s is DfuStep.Leave);
    }

    [Theory]
    [InlineData(0x08004000u)]
    [InlineData(0x20000000u)]
    public void Plan_rejects_single_non_empty_segment_outside_flash_base_without_explicit_jump_address(uint address)
    {
        var image = FirmwareImage.FromSegments(new[]
        {
            new FirmwareSegment(0x08000000, System.Array.Empty<byte>()),
            new FirmwareSegment(address, new byte[16]),
        });

        var ex = Assert.Throws<Stm32DfuException>(() =>
            Stm32DfuPlan.Plan(image, transferSize: 2048, FlashOptions.Default));

        Assert.Contains("0x08000000", ex.Message);
        Assert.Contains("JumpAddress", ex.Message);
        Assert.Contains("LeaveAfterFlash", ex.Message);

        var explicitLeave = Stm32DfuPlan.Plan(
            image,
            transferSize: 2048,
            FlashOptions.Default with { JumpAddress = address });
        Assert.Equal(address, Assert.IsType<DfuStep.Leave>(explicitLeave[^1]).JumpAddress);

        var noLeave = Stm32DfuPlan.Plan(
            image,
            transferSize: 2048,
            FlashOptions.Default with { LeaveAfterFlash = false });
        Assert.DoesNotContain(noLeave, s => s is DfuStep.Leave);
    }
}

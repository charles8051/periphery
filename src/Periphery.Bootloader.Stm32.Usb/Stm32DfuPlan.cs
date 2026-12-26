// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Collections.Immutable;
using Periphery.Firmware;

namespace Periphery.Bootloader.Stm32.Usb;

/// <summary>
/// Pure planner: turns a <see cref="FirmwareImage"/> + transfer size + options into the
/// ordered <see cref="DfuStep"/> sequence the shell executes. No IO, no clock.
/// </summary>
/// <remarks>
/// Mass-erase, then per segment a Set-Address-Pointer followed by <c>wTransferSize</c>-sized write
/// blocks (numbered from 2); then, when <see cref="FlashOptions.Verify"/>, a read-back Verify per
/// segment; then Leave. Per-page erase (needs the DfuSe memory-layout descriptor) is still phase 2.
/// </remarks>
internal static class Stm32DfuPlan
{
    /// <summary>Base of STM32 internal flash (matching <c>Stm32SerialPlan.FlashBase</c>).</summary>
    internal const uint FlashBase = 0x08000000u;

    private const ushort FirstDataBlock = 2; // wBlockNum 0/1 are reserved; data blocks start at 2 (AN3156 §5.1)

    /// <summary>
    /// Maximum data blocks per segment so <c>wBlockNum</c> stays within <see cref="ushort"/>
    /// (blocks <c>2..65535</c> inclusive).
    /// </summary>
    internal const int MaxBlocksPerSegment = ushort.MaxValue - FirstDataBlock + 1;

    public static ImmutableArray<DfuStep> Plan(FirmwareImage image, int transferSize, FlashOptions options)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transferSize);

        var steps = ImmutableArray.CreateBuilder<DfuStep>();

        if (options.Erase != EraseMode.None)
            steps.Add(DfuStep.MassErase.Instance); // phase 1: mass erase only

        foreach (var segment in image.Segments)
        {
            if (segment.Data.Length == 0)
                continue;

            long blockCount = ((long)segment.Data.Length + transferSize - 1) / transferSize;
            if (blockCount > MaxBlocksPerSegment)
                throw new Stm32DfuException(
                    $"segment at 0x{segment.Address:X8} requires {blockCount} blocks at transfer size " +
                    $"{transferSize}, exceeding the DFU wBlockNum limit of {MaxBlocksPerSegment} blocks.");

            // Each segment is written at its own absolute address (Intel HEX carries them; a
            // raw binary was placed at its base when loaded). The planner never overrides them.
            steps.Add(new DfuStep.SetAddress(segment.Address));

            int blockIndex = 0;
            for (int offset = 0; offset < segment.Data.Length; offset += transferSize, blockIndex++)
            {
                int length = Math.Min(transferSize, segment.Data.Length - offset);
                steps.Add(new DfuStep.WriteBlock((ushort)(FirstDataBlock + blockIndex), segment.Data.Slice(offset, length)));
            }
        }

        if (options.Verify)
        {
            // Read-back verify after the whole image is written, before leaving (a left device has
            // already reset and can't be read). Each non-empty segment is uploaded and compared.
            foreach (var segment in image.Segments)
                if (segment.Data.Length > 0)
                    steps.Add(new DfuStep.Verify(segment.Address, segment.Data));
        }

        if (options.LeaveAfterFlash)
        {
            // FirmwareImage carries segments without a separate entry point, and AN3156 section 5.5
            // Leave targets the Cortex-M vector-table base in internal flash (matching Stm32SerialPlan).
            steps.Add(new DfuStep.Leave(SelectJumpAddress(image, options)));
        }

        return steps.ToImmutable();
    }

    // Prefer an explicit FlashOptions.JumpAddress. Otherwise skip empty segments so we never
    // SetAddress to one or jump into erased flash. A single non-empty segment is unambiguous; for
    // multi-segment images, select the canonical STM32 internal flash base (0x08000000) when a
    // non-empty segment starts there, and reject sparse multi-segment images with no segment at
    // FlashBase rather than guessing a vector table.
    private static uint? SelectJumpAddress(FirmwareImage image, FlashOptions options)
    {
        if (options.JumpAddress is { } explicitAddress)
            return explicitAddress;

        if (image.Segments.IsDefaultOrEmpty)
            return null;

        int nonEmptyCount = 0;
        uint singleAddress = 0;
        bool hasFlashBase = false;
        foreach (var segment in image.Segments)
        {
            if (segment.Data.Length == 0)
                continue;

            nonEmptyCount++;
            singleAddress = segment.Address;
            if (segment.Address == FlashBase)
                hasFlashBase = true;
        }

        if (nonEmptyCount == 0)
            return null;

        if (nonEmptyCount == 1)
            return singleAddress;

        if (hasFlashBase)
            return FlashBase;

        throw new Stm32DfuException(
            $"multi-segment image has {nonEmptyCount} non-empty segments and none at 0x{FlashBase:X8}, " +
            "so the vector-table jump target is ambiguous. Set FlashOptions.JumpAddress or LeaveAfterFlash = false.");
    }
}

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
            steps.Add(new DfuStep.Leave(SelectJumpAddress(image)));
        }

        return steps.ToImmutable();
    }

    // Ignore empty segments so we never SetAddress to one or jump into erased flash on an empty/erase-only
    // image. Prefer the lowest non-empty segment at or above STM32 internal flash base (0x08000000) so
    // auxiliary low-address segments do not override the vector table; fall back to the lowest non-empty
    // segment only when all non-empty segments sit below FlashBase.
    private static uint? SelectJumpAddress(FirmwareImage image)
    {
        if (image.Segments.IsDefaultOrEmpty)
            return null;

        uint? lowestFlash = null;
        uint? lowestAny = null;
        foreach (var segment in image.Segments)
        {
            if (segment.Data.Length == 0)
                continue;

            if (lowestAny is null || segment.Address < lowestAny.Value)
                lowestAny = segment.Address;

            if (segment.Address >= FlashBase && (lowestFlash is null || segment.Address < lowestFlash.Value))
                lowestFlash = segment.Address;
        }

        return lowestFlash ?? lowestAny;
    }
}

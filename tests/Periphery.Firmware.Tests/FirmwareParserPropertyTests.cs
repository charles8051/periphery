// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using CsCheck;

namespace Periphery.Firmware.Tests;

/// <summary>
/// CsCheck property-based and fuzz tests for the pure firmware parsers:
/// <see cref="ElfImage.ReadLoadableSegments"/>, <see cref="IntelHexImage.Parse"/>,
/// and <see cref="FirmwareImage.Load"/> (issues #358, #383).
/// </summary>
public class FirmwareParserPropertyTests
{
    private static readonly byte[] ElfMagic = [0x7F, (byte)'E', (byte)'L', (byte)'F'];

    private static string HexRecord(byte count, ushort address, byte type, ReadOnlySpan<byte> data)
    {
        var bytes = new byte[4 + data.Length];
        bytes[0] = count;
        bytes[1] = (byte)(address >> 8);
        bytes[2] = (byte)(address & 0xFF);
        bytes[3] = type;
        data.CopyTo(bytes.AsSpan(4));
        byte sum = 0;
        foreach (byte b in bytes) sum += b;
        byte checksum = (byte)(0 - sum);

        var sb = new StringBuilder(1 + (bytes.Length + 1) * 2);
        sb.Append(':');
        foreach (byte b in bytes) sb.Append(b.ToString("X2"));
        sb.Append(checksum.ToString("X2"));
        return sb.ToString();
    }

    private static byte[] BuildElf64SinglePh(
        ulong pOffset, ulong pPaddr, ulong pFilesz, ulong pMemsz, uint pType = 1, bool le = true, byte[]? trailing = null)
    {
        int extra = trailing?.Length ?? 0;
        var buf = new byte[64 + 56 + extra];
        ElfMagic.CopyTo(buf, 0);
        buf[4] = 2; // ELFCLASS64
        buf[5] = (byte)(le ? 1 : 2);
        buf[6] = 1;

        void W16(int o, ushort v)
        {
            if (le) BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(o, 2), v);
            else BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(o, 2), v);
        }
        void W32(int o, uint v)
        {
            if (le) BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(o, 4), v);
            else BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(o, 4), v);
        }
        void W64(int o, ulong v)
        {
            if (le) BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(o, 8), v);
            else BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(o, 8), v);
        }

        W16(16, 2);
        W32(20, 1);
        W64(32, 64); // e_phoff
        W16(52, 64); // e_ehsize
        W16(54, 56); // e_phentsize
        W16(56, 1);  // e_phnum

        int p = 64;
        W32(p + 0, pType);
        W64(p + 8, pOffset);
        W64(p + 24, pPaddr);
        W64(p + 32, pFilesz);
        W64(p + 40, pMemsz);

        trailing?.CopyTo(buf, 64 + 56);
        return buf;
    }

    private static void AssertElfInvariants(ReadOnlyMemory<byte> input)
    {
        var segs = ElfImage.ReadLoadableSegments(input);
        Assert.False(segs.IsEmpty);
        for (int i = 0; i < segs.Length; i++)
        {
            var seg = segs[i];
            Assert.True(seg.Data.Length > 0, "Emitted ELF segment must be non-empty.");
            Assert.True(
                (ulong)seg.Data.Length <= ((ulong)uint.MaxValue + 1) - seg.Address,
                "Emitted ELF segment must fit inside the 32-bit address space.");
            if (i > 0)
            {
                Assert.True(
                    segs[i].Address >= segs[i - 1].Address,
                    "Emitted ELF segments must be sorted ascending by address.");
            }
        }
    }

    // ── ELF fuzz / property tests ─────────────────────────────────────

    [Fact]
    public void ElfImage_ArbitraryBytes_OnlyThrowsElfFormatExceptionOrValidSegments()
    {
        Gen.Byte.Array[0, 256].Sample(bytes =>
        {
            try
            {
                AssertElfInvariants(bytes);
            }
            catch (ElfFormatException)
            {
                // Declared exception.
            }
        }, iter: 3000);
    }

    [Fact]
    public void ElfImage_MagicPrefixedArbitraryBytes_OnlyThrowsElfFormatExceptionOrValidSegments()
    {
        var gen = Gen.Select(
            Gen.Int[0, 128],
            Gen.Byte.Array[0, 128],
            (_, tail) => ElfMagic.Concat(tail).ToArray());

        gen.Sample(bytes =>
        {
            try
            {
                AssertElfInvariants(bytes);
            }
            catch (ElfFormatException)
            {
                // Declared exception.
            }
        }, iter: 3000);
    }

    [Fact]
    public void ElfImage_RegressionSeed_ShortMagicOnly_Issue358()
    {
        // Caught IndexOutOfRangeException on 4-byte ELF magic before checking span.Length < 6.
        var gen = Gen.Select(
            Gen.Int[0, 128],
            Gen.Byte.Array[0, 128],
            (_, tail) => ElfMagic.Concat(tail).ToArray());

        gen.Sample(bytes =>
        {
            try
            {
                AssertElfInvariants(bytes);
            }
            catch (ElfFormatException)
            {
            }
        }, seed: "2eliAm3g0s_2", iter: 1);
    }

    [Fact]
    public void ElfImage_Elf64StructuredHeaderFuzz_OnlyThrowsElfFormatExceptionOrValidSegments()
    {
        var edgeUlongGen = Gen.OneOf(
            Gen.Const(0UL),
            Gen.Const(1UL),
            Gen.Const(2UL),
            Gen.Const(16UL),
            Gen.Const(0x10UL),
            Gen.Const((ulong)uint.MaxValue),
            Gen.Const((ulong)uint.MaxValue + 1),
            Gen.Const(0xFFFFFFFF00000010UL),
            Gen.Const(ulong.MaxValue - 1),
            Gen.Const(ulong.MaxValue),
            Gen.ULong);

        var gen = Gen.Select(
            edgeUlongGen,
            edgeUlongGen,
            edgeUlongGen,
            Gen.Bool,
            Gen.Byte.Array[0, 32],
            (pOffset, pPaddr, pFilesz, le, trailing) =>
                BuildElf64SinglePh(pOffset, pPaddr, pFilesz, pFilesz, pType: 1, le: le, trailing: trailing));

        gen.Sample(elf =>
        {
            try
            {
                AssertElfInvariants(elf);
            }
            catch (ElfFormatException)
            {
                // Declared exception.
            }
        }, iter: 3000);
    }

    [Fact]
    public void ElfImage_RegressionSeed_Elf64OffsetFileszWrap_Issue358()
    {
        // Caught ArgumentOutOfRangeException when p_offset + p_filesz wrapped ulong.
        var edgeUlongGen = Gen.OneOf(
            Gen.Const(0UL),
            Gen.Const(1UL),
            Gen.Const(2UL),
            Gen.Const(16UL),
            Gen.Const(0x10UL),
            Gen.Const((ulong)uint.MaxValue),
            Gen.Const((ulong)uint.MaxValue + 1),
            Gen.Const(0xFFFFFFFF00000010UL),
            Gen.Const(ulong.MaxValue - 1),
            Gen.Const(ulong.MaxValue),
            Gen.ULong);

        var gen = Gen.Select(
            edgeUlongGen,
            edgeUlongGen,
            edgeUlongGen,
            Gen.Bool,
            Gen.Byte.Array[0, 32],
            (pOffset, pPaddr, pFilesz, le, trailing) =>
                BuildElf64SinglePh(pOffset, pPaddr, pFilesz, pFilesz, pType: 1, le: le, trailing: trailing));

        gen.Sample(elf =>
        {
            try
            {
                AssertElfInvariants(elf);
            }
            catch (ElfFormatException)
            {
            }
        }, seed: "3a6L8oAxxlDm", iter: 1);
    }

    [Fact]
    public void ElfImage_MalformedInputsFromIssue358_ThrowElfFormatException()
    {
        // Magic only (4 bytes) and magic + class byte (5 bytes).
        Assert.Throws<ElfFormatException>(() => ElfImage.ReadLoadableSegments(ElfMagic));
        Assert.Throws<ElfFormatException>(() => ElfImage.ReadLoadableSegments(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 1 }));

        // ELF64 PT_LOAD with p_offset = ulong.MaxValue, p_filesz = 2 (addition wraps past bounds check).
        var wrapCrash = BuildElf64SinglePh(pOffset: ulong.MaxValue, pPaddr: 0, pFilesz: 2, pMemsz: 2);
        Assert.Throws<ElfFormatException>(() => ElfImage.ReadLoadableSegments(wrapCrash));

        // ELF64 PT_LOAD with p_offset = 0xFFFFFFFF00000010, p_filesz = 0x100000000, p_paddr = 0 (accepted as empty segment).
        var wrapEmpty = BuildElf64SinglePh(
            pOffset: 0xFFFFFFFF00000010UL,
            pPaddr: 0,
            pFilesz: 0x100000000UL,
            pMemsz: 0x100000000UL,
            trailing: new byte[32]);
        Assert.Throws<ElfFormatException>(() => ElfImage.ReadLoadableSegments(wrapEmpty));
    }

    // ── Intel HEX fuzz / property tests ───────────────────────────────

    [Fact]
    public void IntelHexImage_ArbitraryStrings_OnlyThrowsIntelHexFormatException()
    {
        Gen.String.Sample(text =>
        {
            try
            {
                _ = IntelHexImage.Parse(text);
            }
            catch (IntelHexFormatException)
            {
                // Declared exception.
            }
        }, iter: 3000);
    }

    [Fact]
    public void IntelHexImage_ValidChecksumRecordsWithFuzzedTypesAndCounts_NeverThrowsUndeclaredException()
    {
        var recordGen = Gen.Select(
            Gen.Int[0, 6].Select(i => (byte)i),
            Gen.UShort,
            Gen.Int[0, 6].Select(i => (byte)i),
            Gen.Byte.Array[0, 8],
            (declaredCount, addr, type, rawData) =>
            {
                int len = Math.Min(declaredCount, rawData.Length);
                return HexRecord((byte)len, addr, type, rawData.AsSpan(0, len));
            });

        var fileGen = recordGen.Array[0, 6].Select(lines => string.Join('\n', lines.Append(":00000001FF")) + "\n");

        fileGen.Sample(hex =>
        {
            try
            {
                var image = IntelHexImage.Parse(hex);
                // If parsing succeeded, any extended address record (02/04) in the file must have count == 2.
                foreach (var line in hex.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length >= 9 && line[0] == ':')
                    {
                        byte count = Convert.ToByte(line.Substring(1, 2), 16);
                        byte type = Convert.ToByte(line.Substring(7, 2), 16);
                        if (type is 0x02 or 0x04)
                            Assert.Equal(2, count);
                    }
                }
                _ = FirmwareImage.FromIntelHex(image);
            }
            catch (IntelHexFormatException)
            {
                // Declared exception.
            }
        }, iter: 3000);
    }

    [Fact]
    public void IntelHexImage_RegressionSeed_ShortExtendedRecord_Issue358()
    {
        // Caught IndexOutOfRangeException on type 02 record with byte count < 2.
        var recordGen = Gen.Select(
            Gen.Int[0, 6].Select(i => (byte)i),
            Gen.UShort,
            Gen.Int[0, 6].Select(i => (byte)i),
            Gen.Byte.Array[0, 8],
            (declaredCount, addr, type, rawData) =>
            {
                int len = Math.Min(declaredCount, rawData.Length);
                return HexRecord((byte)len, addr, type, rawData.AsSpan(0, len));
            });

        var fileGen = recordGen.Array[0, 6].Select(lines => string.Join('\n', lines.Append(":00000001FF")) + "\n");

        fileGen.Sample(hex =>
        {
            try
            {
                _ = IntelHexImage.Parse(hex);
            }
            catch (IntelHexFormatException)
            {
            }
        }, seed: "d8bfWtm60ETe", iter: 1);
    }

    [Fact]
    public void IntelHexImage_ValidDataRecords_RoundTripExactBytesAndCoalesceProperly()
    {
        var dataRecGen = Gen.Select(
            Gen.UShort.Where(a => a <= 0xFFF0),
            Gen.Byte.Array[1, 16],
            (addr, data) => (addr, data));

        dataRecGen.Array[0, 8].Sample(records =>
        {
            var expected = new Dictionary<int, byte>();
            var sb = new StringBuilder();
            foreach (var (addr, data) in records)
            {
                sb.AppendLine(HexRecord((byte)data.Length, addr, 0x00, data));
                for (int i = 0; i < data.Length; i++)
                    expected[addr + i] = data[i];
            }
            sb.AppendLine(":00000001FF");

            var image = IntelHexImage.Parse(sb.ToString());
            Assert.Equal(expected.Count == 0, image.IsEmpty);
            foreach (var (addr, b) in expected)
                Assert.Equal(b, image.Get(addr));

            var fw = FirmwareImage.FromIntelHex(image);
            Assert.Equal(expected.Count, fw.TotalBytes);

            // Segments must be strictly non-adjacent and ascending.
            for (int i = 1; i < fw.Segments.Length; i++)
            {
                var prev = fw.Segments[i - 1];
                var curr = fw.Segments[i];
                Assert.True(
                    (ulong)curr.Address > (ulong)prev.Address + (ulong)prev.Data.Length,
                    "Coalesced segments must be strictly separated by a gap.");
            }
        }, iter: 1000);
    }

    [Fact]
    public void IntelHexImage_MalformedInputsFromIssue358_ThrowIntelHexFormatException()
    {
        // Extended linear/segment records with count = 0 (IndexOutOfRangeException before fix).
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":00000004FC\n"));
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":00000002FE\n"));
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":00000004FC\n:00000001FF\n"));
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":00000002FE\n:00000001FF\n"));

        // Extended linear/segment records with count = 1 (checksum byte read as address data before fix).
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":0100000400FB\n:01000000AA55\n:00000001FF\n"));
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(":0100000200FD\n:01000000AA55\n:00000001FF\n"));

        // Also reject count > 2 on record types 02 and 04.
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(
            HexRecord(3, 0, 0x04, [0x00, 0x01, 0x02]) + "\n:00000001FF\n"));
        Assert.Throws<IntelHexFormatException>(() => IntelHexImage.Parse(
            HexRecord(3, 0, 0x02, [0x00, 0x01, 0x02]) + "\n:00000001FF\n"));
    }

    // ── FirmwareImage.Load fuzz tests ─────────────────────────────────

    [Fact]
    public void FirmwareImage_Load_ArbitraryBytesAndExtensions_OnlyThrowsDeclaredExceptions()
    {
        string[] extensions = [".hex", ".ihex", ".elf", ".axf", ".out", ".bin", ".dfu", "", ".xyz", ".srec"];

        var gen = Gen.Select(
            Gen.Byte.Array[0, 128],
            Gen.OneOf(extensions),
            Gen.UInt,
            (bytes, ext, baseAddr) => (bytes, fileName: "fw" + ext, baseAddr));

        gen.Sample(item =>
        {
            var (bytes, fileName, baseAddr) = item;
            try
            {
                _ = FirmwareImage.Load(bytes, fileName, baseAddr);
            }
            catch (FirmwareFormatException)
            {
            }
            catch (IntelHexFormatException)
            {
            }
            catch (ElfFormatException)
            {
            }
            catch (NotSupportedException) when (fileName.EndsWith(".dfu", StringComparison.OrdinalIgnoreCase))
            {
            }
        }, iter: 3000);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using System.Buffers.Binary;
using System.Collections.Immutable;
using Periphery.Firmware;

namespace Periphery.Bootloader.Efm8.Usb;

/// <summary>
/// Turns a firmware image into the boot-record stream the EFM8 factory bootloader accepts, or into a
/// stream that only checks what a device already holds. Pure: the same input gives the same bytes.
/// </summary>
/// <remarks>
/// <para>Three rules reduce the risk of losing a board:</para>
/// <list type="bullet">
/// <item><description>The first byte of the reset vector is written last, after every region has
/// verified. If the flash is interrupted, that byte is still erased and the bootloader stays in
/// control.</description></item>
/// <item><description>No Lock record is sent unless the options ask for one. A lock can permanently
/// disable bootloader writes.</description></item>
/// <item><description>The byte at a flash region's end address is never written or verified. On some
/// parts it is a flash lock byte, and writing it can lock the part permanently.</description></item>
/// </list>
/// <para>
/// An EFM8UB1 image with data in <c>0x3A00</c>-<c>0x3FFF</c> is refused. The part's USB bootloader occupies that
/// range and rejects writes to it, so the flash would fail partway and leave the board with no application.
/// </para>
/// </remarks>
public static class Efm8BootRecordGenerator
{
    /// <summary>Command byte of a Setup record, which unlocks flash access and selects the bank.</summary>
    public const byte SetupCommand = 0x31;

    /// <summary>Command byte of a Verify record, which checks a CRC over an address range.</summary>
    public const byte VerifyCommand = 0x34;

    private const byte IdentifyCommand = 0x30;
    private const byte EraseCommand = 0x32;
    private const byte WriteCommand = 0x33;
    private const byte LockCommand = 0x35;
    private const byte RunAppCommand = 0x36;

    private const ushort FlashKeys = 0xA5F1;
    private const ushort RunApplication = 0x0000;
    private const byte Erased = 0xFF;
    private const int MaxDataPerRecord = 128;
    private const int HeaderSize = 3;
    private const int AddressSize = 2;

    // The UB1's USB bootloader fills the top 1.5 KB of its 16 KB of code flash.
    private const int Ub1BootloaderStart = 0x3A00;
    private const int Ub1BootloaderEnd = 0x4000;

    private static readonly ImmutableArray<FlashRegion> DefaultRegions = [new(0x0000, 0xFBFF, 512)];
    private static readonly ImmutableArray<FlashRegion> Sb2Regions = [new(0x0000, 0xF7FF, 1024)];
    private static readonly ImmutableArray<FlashRegion> Bb2Regions =
        [new(0x0000, 0x3DFF, 512), new(0xF800, 0xFBBF, 64)];
    private static readonly ImmutableArray<FlashRegion> Ub1Regions =
        [new(0x0000, Ub1BootloaderStart, 512), new(0xF800, 0xFBBF, 64)];

    /// <summary>Parses Intel HEX text and builds the stream that flashes it. See <see cref="FromImage"/>.</summary>
    /// <param name="hexText">The Intel HEX text.</param>
    /// <param name="options">The part's flash map and the record options.</param>
    /// <returns>The boot-record stream.</returns>
    /// <exception cref="IntelHexFormatException"><paramref name="hexText"/> is not well-formed.</exception>
    public static byte[] FromIntelHex(string hexText, Efm8BootOptions options)
        => FromImage(IntelHexImage.Parse(hexText), options);

    /// <summary>Builds the stream that flashes an image.</summary>
    /// <remarks>
    /// <para>
    /// When the bank and start address are both 0, the byte at address 0 is sent as <c>0xFF</c> at
    /// first, and the Verify record expects <c>0xFF</c> there. The real byte goes out in its own Write
    /// after every region has verified. An interrupted flash therefore leaves the bootloader in control.
    /// </para>
    /// <para>
    /// A Lock record is sent only if <see cref="Efm8BootOptions.Lock"/> is set, because a lock can
    /// permanently disable bootloader writes.
    /// </para>
    /// <para>
    /// Image bytes outside the flash map, or outside the start and top bounds, are ignored, except where
    /// the part's bootloader is. Those are refused.
    /// </para>
    /// </remarks>
    /// <param name="image">The firmware image. An empty image gives a stream that writes nothing.</param>
    /// <param name="options">The part's flash map and the record options.</param>
    /// <returns>The boot-record stream.</returns>
    /// <exception cref="Efm8BootFormatException">
    /// The image has selected data in flash the part's bootloader occupies.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The map, erase mode or bank is not valid.</exception>
    public static byte[] FromImage(IntelHexImage image, Efm8BootOptions options)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);

        var (spans, resetByte) = HoldBackResetByte(PopulatedSpans(image, options), options);

        return Concat(
        [
            .. options.IdsOrEmpty.Select(id => Record(IdentifyCommand, id)),
            Setup(options.Bank),
            .. spans.SelectMany(span => (IEnumerable<byte[]>)[.. DataRecords(span, options.Erase), Verify(span)]),
            .. resetByte is { } reset ? [Record(WriteCommand, 0x0000, [reset])] : Array.Empty<byte[]>(),
            .. options.Lock is { } lockValue ? [Record(LockCommand, lockValue)] : Array.Empty<byte[]>(),
            .. options.Wait ? Array.Empty<byte[]>() : [RunAppOnly()],
        ]);
    }

    /// <summary>
    /// Builds a stream that checks whether a device holds an image, without changing the device. It
    /// contains one Setup record, then one Verify record per region that has image data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The CRC covers the image as given, with the real byte at address 0, because that is what a
    /// finished flash leaves on the device.
    /// </para>
    /// <para>
    /// There is no RunApp record. The uploader stops at the first rejected record, so after a mismatch
    /// a trailing RunApp would never be sent and the board would stay in the bootloader. Send
    /// <see cref="RunAppOnly"/> separately, whatever the result.
    /// </para>
    /// </remarks>
    /// <param name="image">The image the device should hold.</param>
    /// <param name="options">The part's flash map, bank and address bounds.</param>
    /// <returns>The boot-record stream.</returns>
    /// <exception cref="ArgumentException">
    /// The image has no data in the selected regions. The stream would have no Verify record, so it
    /// would report a match without checking anything.
    /// </exception>
    /// <exception cref="Efm8BootFormatException">
    /// The image has selected data in flash the part's bootloader occupies.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The map or bank is not valid.</exception>
    public static byte[] VerifyOnly(IntelHexImage image, Efm8BootOptions options)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);

        var spans = PopulatedSpans(image, options);
        if (spans.IsEmpty)
            throw new ArgumentException(
                "The image has no data in the selected flash regions, so there is nothing to verify.",
                nameof(image));

        return Concat([Setup(options.Bank), .. spans.Select(Verify)]);
    }

    /// <summary>
    /// Builds a <see cref="VerifyOnly"/> stream from a flash stream, for a caller that does not have the
    /// original image.
    /// </summary>
    /// <remarks>
    /// The Verify records in the flash stream are not reused. They expect the temporary <c>0xFF</c> at
    /// address 0, so they would reject a correctly flashed device. Instead, the Erase and Write records
    /// are replayed in order to work out what the device holds at the end.
    /// </remarks>
    /// <param name="flashBlob">The flash stream.</param>
    /// <param name="options">The part's flash map, bank and address bounds.</param>
    /// <returns>The boot-record stream.</returns>
    /// <exception cref="Efm8BootFormatException"><paramref name="flashBlob"/> is malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An Erase record without data has an address outside the flash map, so its page size is unknown.
    /// </exception>
    /// <exception cref="ArgumentException">The stream leaves no data to verify.</exception>
    public static byte[] VerifyOnlyFromBlob(ReadOnlyMemory<byte> flashBlob, Efm8BootOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return VerifyOnly(ReplayFlash(flashBlob, RegionsOf(options.Map)), options);
    }

    /// <summary>
    /// Builds a stream with a single RunApp record, which makes the board leave the bootloader and start
    /// its application.
    /// </summary>
    /// <returns>The boot-record stream.</returns>
    public static byte[] RunAppOnly() => Record(RunAppCommand, RunApplication);

    /// <summary>
    /// Computes the CRC-16/XMODEM the bootloader uses: polynomial <c>0x1021</c>, no reflection, no
    /// final XOR.
    /// </summary>
    /// <param name="data">The bytes to cover.</param>
    /// <param name="seed">The initial value. Pass an earlier result to continue it over more data.</param>
    /// <returns>The CRC.</returns>
    public static ushort Crc16Xmodem(ReadOnlySpan<byte> data, ushort seed = 0)
    {
        const int polynomial = 0x1021;

        int crc = seed;
        foreach (byte value in data)
        {
            crc ^= value << 8;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (crc << 1) ^ polynomial : crc << 1;
        }

        return unchecked((ushort)crc);
    }

    /// <summary>A writable address range. <c>End</c> is exclusive, because the byte there can be a lock byte.</summary>
    private readonly record struct FlashRegion(int Start, int End, int PageSize)
    {
        public bool Contains(int address) => address >= Start && address < End;

        public int PageStart(int address) => address - (address - Start) % PageSize;
    }

    /// <summary>The contiguous bytes to put in one region, starting on a page boundary.</summary>
    private readonly record struct FlashSpan(int Address, byte[] Data, int PageSize);

    private static ImmutableArray<FlashRegion> RegionsOf(Efm8FlashMap map) => map switch
    {
        Efm8FlashMap.Default => DefaultRegions,
        Efm8FlashMap.Sb2 => Sb2Regions,
        Efm8FlashMap.Bb2 => Bb2Regions,
        Efm8FlashMap.Ub1 => Ub1Regions,
        _ => throw new ArgumentOutOfRangeException(nameof(map), map, "Unknown EFM8 flash map."),
    };

    private static ImmutableArray<FlashSpan> PopulatedSpans(IntelHexImage image, Efm8BootOptions options)
    {
        RejectBootloaderData(image, options);

        var spans = ImmutableArray.CreateBuilder<FlashSpan>();
        foreach (var region in RegionsOf(options.Map))
        {
            var populated = image.Slice(
                Math.Max(region.Start, options.Start), Math.Min(region.End, options.Top));
            if (populated.IsEmpty)
                continue;

            // Not ToBinary: it fills gaps with the image's own padding value, which may not be 0xFF.
            int address = region.PageStart(populated.MinAddress);
            var data = new byte[populated.MaxAddress - address + 1];
            Array.Fill(data, Erased);
            foreach (int populatedAddress in populated.Addresses)
                data[populatedAddress - address] = populated.Get(populatedAddress);

            spans.Add(new FlashSpan(address, data, region.PageSize));
        }

        return spans.ToImmutable();
    }

    private static void RejectBootloaderData(IntelHexImage image, Efm8BootOptions options)
    {
        if (options.Map != Efm8FlashMap.Ub1)
            return;

        var overlap = image.Slice(
            Math.Max(Ub1BootloaderStart, options.Start), Math.Min(Ub1BootloaderEnd, options.Top));
        if (!overlap.IsEmpty)
            throw new Efm8BootFormatException(
                $"The image has data at 0x{overlap.MinAddress:X4}, in the flash the EFM8UB1 bootloader occupies "
                + $"(0x{Ub1BootloaderStart:X4}-0x{Ub1BootloaderEnd - 1:X4}). The application must end below "
                + $"0x{Ub1BootloaderStart:X4}.");
    }

    private static (ImmutableArray<FlashSpan> Spans, byte? ResetByte) HoldBackResetByte(
        ImmutableArray<FlashSpan> spans, Efm8BootOptions options)
    {
        // A negative Start narrows nothing, so it needs the same protection as 0.
        bool applies = options is { Bank: 0, Start: <= 0 }
            && !spans.IsEmpty
            && spans[0].Address == 0
            && spans[0].Data[0] != Erased;
        if (!applies)
            return (spans, null);

        var first = spans[0];
        return (spans.SetItem(0, first with { Data = [Erased, .. first.Data.AsSpan(1)] }), first.Data[0]);
    }

    private static IEnumerable<byte[]> DataRecords(FlashSpan span, Efm8EraseMode erase)
    {
        int recordSize = Math.Min(MaxDataPerRecord, span.PageSize);
        for (int offset = 0; offset < span.Data.Length; offset += recordSize)
        {
            int address = span.Address + offset;
            var data = span.Data.AsSpan(offset, Math.Min(recordSize, span.Data.Length - offset)).ToArray();

            if (offset % span.PageSize != 0)
            {
                yield return Record(WriteCommand, address, data);
                continue;
            }

            switch (erase)
            {
                case Efm8EraseMode.WithData:
                    yield return Record(EraseCommand, address, data);
                    break;
                case Efm8EraseMode.Separate:
                    yield return Record(EraseCommand, address);
                    yield return Record(WriteCommand, address, data);
                    break;
                case Efm8EraseMode.None:
                    yield return Record(WriteCommand, address, data);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(erase), erase, "Unknown EFM8 erase mode.");
            }
        }
    }

    private static IntelHexImage ReplayFlash(ReadOnlyMemory<byte> stream, ImmutableArray<FlashRegion> regions)
    {
        var flash = new Dictionary<int, byte>();
        foreach (var record in Efm8Protocol.ParseRecords(stream))
        {
            if (record.Command is not (EraseCommand or WriteCommand))
                continue;

            var payload = record.Frame.Span[HeaderSize..];
            if (payload.Length < AddressSize)
                throw new Efm8BootFormatException(
                    $"Malformed boot record {record.Index}: command 0x{record.Command:X2} needs a 16-bit address.");

            int address = BinaryPrimitives.ReadUInt16BigEndian(payload);
            var data = payload[AddressSize..];

            if (record.Command == EraseCommand && data.IsEmpty)
            {
                var region = RegionHolding(address, regions);
                int pageStart = region.PageStart(address);
                for (int i = 0; i < region.PageSize; i++)
                    flash.Remove(pageStart + i);
            }

            for (int i = 0; i < data.Length; i++)
                flash[address + i] = data[i];
        }

        return IntelHexImage.FromBytes(flash.Select(entry => (entry.Key, entry.Value)));
    }

    private static FlashRegion RegionHolding(int address, ImmutableArray<FlashRegion> regions)
    {
        foreach (var region in regions)
            if (region.Contains(address))
                return region;

        throw new ArgumentOutOfRangeException(
            nameof(address), $"0x{address:X4}", "The erase address is in no region of the flash map.");
    }

    private static byte[] Setup(int bank)
    {
        // A truncated bank could select bank 0 after the reset-byte protection was skipped for it.
        if (bank is < byte.MinValue or > byte.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bank), bank, "The flash bank must fit in one byte.");

        return Record(SetupCommand, FlashKeys, [(byte)bank]);
    }

    private static byte[] Verify(FlashSpan span)
    {
        Span<byte> lastAndCrc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(lastAndCrc, (ushort)(span.Address + span.Data.Length - 1));
        BinaryPrimitives.WriteUInt16BigEndian(lastAndCrc[2..], Crc16Xmodem(span.Data));
        return Record(VerifyCommand, span.Address, lastAndCrc);
    }

    /// <summary>Frames one record. Every command's payload starts with a 16-bit value.</summary>
    private static byte[] Record(byte command, int leadingValue, ReadOnlySpan<byte> rest = default)
    {
        var frame = new byte[HeaderSize + AddressSize + rest.Length];
        frame[0] = Efm8Protocol.StartByte;
        frame[1] = checked((byte)(frame.Length - 2));
        frame[2] = command;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(HeaderSize), checked((ushort)leadingValue));
        rest.CopyTo(frame.AsSpan(HeaderSize + AddressSize));
        return frame;
    }

    private static byte[] Concat(IEnumerable<byte[]> records) => records.SelectMany(record => record).ToArray();
}

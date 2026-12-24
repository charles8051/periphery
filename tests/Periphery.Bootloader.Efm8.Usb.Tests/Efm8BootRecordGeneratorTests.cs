using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Periphery.Bootloader.Efm8.Usb.Tests;

/// <summary>
/// Tests the in-house Intel-HEX -> boot-record generator (the hex2boot replacement).
/// The anchor is a <b>byte-for-byte</b> comparison against a real hex2boot-produced
/// <c>.efm8</c> for the same <c>.hex</c> — on a brick-capable path, "identical to the
/// reference tool" is the contract.
/// </summary>
public class Efm8BootRecordGeneratorTests
{
    private static string AssetPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Assets", name);

    // ── The golden test: identical to hex2boot -m ub1 -b 0 ──────────────

    [Fact]
    public void FromIntelHex_Ub1_MatchesRealHex2bootOutput_ByteForByte()
    {
        string hex = File.ReadAllText(AssetPath("synthetic.hex"));
        byte[] expected = File.ReadAllBytes(AssetPath("synthetic.efm8"));

        byte[] actual = Efm8BootRecordGenerator.FromIntelHex(hex, Efm8BootOptions.Ub1);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FromIntelHex_Ub1_RoundTripsThroughParserToExpectedCommands()
    {
        string hex = File.ReadAllText(AssetPath("synthetic.hex"));
        byte[] stream = Efm8BootRecordGenerator.FromIntelHex(hex, Efm8BootOptions.Ub1);

        var records = Efm8Protocol.ParseRecords(stream);
        // Setup, Erase-with-data, Write, Verify, failsafe reset-vector Write, RunApp.
        Assert.Equal(new byte[] { 0x31, 0x32, 0x33, 0x34, 0x33, 0x36 },
            records.Select(r => r.Command).ToArray());
    }

    [Fact]
    public async Task GeneratedStream_UploadsCleanlyAgainstAckingTransport()
    {
        // End-to-end: our generator's output feeds the uploader unchanged.
        string hex = File.ReadAllText(AssetPath("synthetic.hex"));
        byte[] stream = Efm8BootRecordGenerator.FromIntelHex(hex, Efm8BootOptions.Ub1);
        var transport = new FakeEfm8Transport();

        var result = await Efm8BootloaderUploader.UploadAsync(
            transport, stream, Efm8FlashConfirmation.ConfirmEraseAndReflash);

        Assert.True(result.Success);
        Assert.Equal(Efm8Protocol.ParseRecords(stream).Length, result.RecordsSent);
    }

    // ── CRC-16/XMODEM ───────────────────────────────────────────────────

    [Fact]
    public void Crc16Xmodem_KnownCheckVector()
    {
        // The canonical CRC-16/XMODEM check value for the ASCII string "123456789".
        byte[] data = "123456789"u8.ToArray();
        Assert.Equal((ushort)0x31C3, Efm8BootRecordGenerator.Crc16Xmodem(data));
    }

    [Fact]
    public void Crc16Xmodem_SeedChainsAcrossChunks()
    {
        byte[] whole = { 1, 2, 3, 4, 5, 6 };
        ushort once = Efm8BootRecordGenerator.Crc16Xmodem(whole);
        ushort chained = Efm8BootRecordGenerator.Crc16Xmodem(whole.AsSpan(3),
            Efm8BootRecordGenerator.Crc16Xmodem(whole.AsSpan(0, 3)));
        Assert.Equal(once, chained);
    }

    // ── Brick-safety: reset-vector written last ─────────────────────────

    private static IntelHexImage ImageFromBytes(int start, params byte[] data)
    {
        // Build a tiny image by emitting a single Intel HEX data record + EOF.
        int sum = data.Length + ((start >> 8) & 0xFF) + (start & 0xFF) + 0x00;
        foreach (byte b in data) sum += b;
        byte checksum = (byte)(-sum & 0xFF);
        string rec = $":{data.Length:X2}{start:X4}00{string.Concat(data.Select(b => b.ToString("X2")))}{checksum:X2}";
        return IntelHexImage.Parse(rec + "\n:00000001FF\n");
    }

    [Fact]
    public void Failsafe_HoldsResetVector_BlanksItInVerifyPass_AndWritesItLast()
    {
        // Reset vector 0x02 (LJMP opcode) — non-0xFF, so the failsafe applies.
        var image = ImageFromBytes(0, 0x02, 0x11, 0x22, 0x33);
        byte[] stream = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);
        var records = Efm8Protocol.ParseRecords(stream);

        // The erase-with-data record's first data byte (address 0) is blanked to 0xFF.
        var erase = records.First(r => r.Command == 0x32);
        Assert.Equal(0xFF, erase.Frame.Span[5]);   // $, len, cmd, addrHi, addrLo, data[0]

        // The penultimate record is a 1-byte Write of the REAL reset vector at addr 0,
        // and the last record is RunApp.
        Assert.Equal(0x36, records[^1].Command);
        var resetWrite = records[^2];
        Assert.Equal(0x33, resetWrite.Command);
        Assert.Equal(0x00, resetWrite.Frame.Span[3]); // addrHi
        Assert.Equal(0x00, resetWrite.Frame.Span[4]); // addrLo
        Assert.Equal(0x02, resetWrite.Frame.Span[5]); // the held-back reset vector
    }

    [Fact]
    public void Failsafe_NotApplied_WhenResetVectorAlreadyErased()
    {
        // Reset vector already 0xFF -> nothing to hold back, no extra reset Write.
        var image = ImageFromBytes(0, 0xFF, 0x11, 0x22, 0x33);
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1));

        Assert.Equal(new byte[] { 0x31, 0x32, 0x34, 0x36 },
            records.Select(r => r.Command).ToArray());   // no second 0x33 reset-write
    }

    [Fact]
    public void Failsafe_NotApplied_ForNonZeroStartOrBank()
    {
        // start != 0 disables the failsafe even with a non-0xFF reset vector.
        var image = ImageFromBytes(0, 0x02, 0x11);
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1 with { Start = 0x0000, Bank = 1 }));
        Assert.DoesNotContain(records, r => r.Command == 0x33 && r.DeclaredLength == 4); // no 1-byte reset write
    }

    // ── Safety defaults: no Lock; RunApp unless Wait ────────────────────

    [Fact]
    public void NeverEmitsLockRecord_ByDefault()
    {
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(ImageFromBytes(0, 1, 2, 3), Efm8BootOptions.Ub1));
        Assert.DoesNotContain(records, r => r.Command == 0x35);
    }

    [Fact]
    public void Wait_OmitsTrailingRunApp()
    {
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(ImageFromBytes(0, 1, 2, 3), Efm8BootOptions.Ub1 with { Wait = true }));
        Assert.DoesNotContain(records, r => r.Command == 0x36);
    }

    [Fact]
    public void Ids_EmitLeadingIdentifyRecords()
    {
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(ImageFromBytes(0, 1, 2, 3),
                Efm8BootOptions.Ub1 with { Ids = [0x1234] }));
        Assert.Equal(0x30, records[0].Command);                 // Identify leads
        Assert.Equal(0x12, records[0].Frame.Span[3]);           // big-endian id
        Assert.Equal(0x34, records[0].Frame.Span[4]);
        Assert.Equal(0x31, records[1].Command);                 // then Setup
    }

    [Fact]
    public void Setup_CarriesFlashKeysAndBank()
    {
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(ImageFromBytes(0, 1, 2, 3), Efm8BootOptions.Ub1));
        var setup = records.First(r => r.Command == 0x31);
        Assert.Equal(0xA5, setup.Frame.Span[3]);   // keys 0xA5F1
        Assert.Equal(0xF1, setup.Frame.Span[4]);
        Assert.Equal(0x00, setup.Frame.Span[5]);   // bank 0
    }

    // ── Region map: bootloader region is never targeted ─────────────────

    [Fact]
    public void EmptyImage_ProducesOnlySetupAndRunApp()
    {
        // No data anywhere -> no erase/write/verify; just the framing.
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(IntelHexImage.Parse(":00000001FF\n"), Efm8BootOptions.Ub1));
        Assert.Equal(new byte[] { 0x31, 0x36 }, records.Select(r => r.Command).ToArray());
    }

    // ── VerifyOnly: read-only stream, no Erase/Write/RunApp, same CRC as a real flash ────

    [Fact]
    public void VerifyOnly_EmitsOnlySetupAndVerify_NoEraseWriteOrRunApp()
    {
        var image = ImageFromBytes(0, 1, 2, 3);
        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1));

        Assert.Equal(new byte[] { 0x31, 0x34 }, records.Select(r => r.Command).ToArray());
    }

    [Fact]
    public void VerifyOnly_EmptyImage_Throws()
    {
        // An empty image would otherwise yield zero Verify records - just the Setup record, which
        // any board acknowledges trivially - so the upload would report Success without having
        // checked a single byte of flash. Reject it instead of returning a vacuous "match".
        Assert.Throws<ArgumentException>(() =>
            Efm8BootRecordGenerator.VerifyOnly(IntelHexImage.Parse(":00000001FF\n"), Efm8BootOptions.Ub1));
    }

    [Fact]
    public void VerifyOnly_NeverEmitsIdentifyOrLockRecords()
    {
        // Even when the options would ask FromImage to emit them - a verify check has no business
        // identifying a bootloader variant or touching the lock byte.
        var image = ImageFromBytes(0, 1, 2, 3);
        var options = Efm8BootOptions.Ub1 with { Ids = [0x1234], Lock = 0x00FF };
        var records = Efm8Protocol.ParseRecords(Efm8BootRecordGenerator.VerifyOnly(image, options));

        Assert.DoesNotContain(records, r => r.Command is 0x30 or 0x35);
    }

    [Fact]
    public void VerifyOnly_ComputesTheSameCrcAndAddressRangeAsARealFlashsOwnVerifyRecord()
    {
        // The property that actually matters: a verify built independently of a flash must be
        // checking "does the device match a flash of this image," which only holds if its Verify
        // record is byte-for-byte identical to the one a real flash of the same image would send.
        // Reset vector already 0xFF -> the reset-vector failsafe below does not apply, so this is
        // the case where the two really must agree exactly: nothing else makes them diverge.
        var image = ImageFromBytes(0, 0xFF, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77);

        var flashVerify = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var checkVerify = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);

        Assert.Equal(flashVerify.Frame.ToArray(), checkVerify.Frame.ToArray());
    }

    [Fact]
    public void VerifyOnly_ChecksTheTrueFinalImage_NotTheFlashsTransientlyBlankedFailsafePass()
    {
        // When the reset-vector failsafe DOES apply (a non-0xFF byte at address 0), FromImage's own
        // embedded Verify record deliberately covers a BLANKED address 0 (0xFF) - the failsafe's
        // main write+verify pass never sees the real reset vector; that's written in a separate
        // Write record afterward, once every other byte is already confirmed. A device a completed
        // flash actually leaves behind holds the REAL byte at address 0, not the blanked one. A
        // verify-only check exists to confirm that completed, final state - so it must NOT reuse
        // FromImage's embedded CRC here; the two are legitimately different checks.
        var image = ImageFromBytes(0, 0x02, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77);

        var flashVerify = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var checkVerify = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);

        Assert.NotEqual(flashVerify.Frame.ToArray(), checkVerify.Frame.ToArray());

        // And the check's CRC is exactly what verifying the raw, un-blanked image by hand computes -
        // i.e. VerifyOnly is checking the real image, not silently reproducing the failsafe's
        // transient view under a different name.
        byte[] whole = image.ToBinary(0, image.MaxAddress + 1);
        ushort expected = Efm8BootRecordGenerator.Crc16Xmodem(whole);
        // Frame: '$'(0) len(1) cmd(2) orgHi(3) orgLo(4) endHi(5) endLo(6) crcHi(7) crcLo(8).
        ushort actualCrc = (ushort)((checkVerify.Frame.Span[7] << 8) | checkVerify.Frame.Span[8]);
        Assert.Equal(expected, actualCrc);
    }

    // Builds a multi-record Intel HEX image from (address, data) pairs, computing each record's
    // checksum for real (the two's-complement of LL+addrHi+addrLo+type+sum(data)) — an extension of
    // ImageFromBytes for the two-region test, which needs data at two disjoint addresses.
    private static IntelHexImage ImageFromRegions(params (int Start, byte[] Data)[] regions)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var (start, data) in regions)
        {
            int sum = data.Length + ((start >> 8) & 0xFF) + (start & 0xFF);
            foreach (byte b in data) sum += b;
            byte checksum = (byte)(-sum & 0xFF);
            sb.Append($":{data.Length:X2}{start:X4}00{string.Concat(data.Select(b => b.ToString("X2")))}{checksum:X2}\n");
        }
        sb.Append(":00000001FF\n");
        return IntelHexImage.Parse(sb.ToString());
    }

    [Fact]
    public void VerifyOnly_OneVerifyRecordPerRegion_WhenImageSpansBothUb1Regions()
    {
        // Ub1's map has two regions ((0x0000,0x3DFF) and (0xF800,0xFBBF)); an image touching both
        // must get one Verify per region, exactly as FromImage would for a real flash.
        var image = ImageFromRegions((0x0000, [0x01, 0x02, 0x03]), (0xF800, [0xAA]));

        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1));

        Assert.Equal(2, records.Count(r => r.Command == 0x34));
    }

    // ── RunAppOnly: the unconditional leave-the-bootloader transfer ─────

    [Fact]
    public void RunAppOnly_IsExactlyOneRunAppRecord()
    {
        var records = Efm8Protocol.ParseRecords(Efm8BootRecordGenerator.RunAppOnly());

        var record = Assert.Single(records);
        Assert.Equal(0x36, record.Command);
    }

    // ── VerifyOnlyFromBlob: rebuilding a verify-only stream from an already-built flash blob ────

    [Fact]
    public void VerifyOnlyFromBlob_EmitsOnlySetupAndVerify()
    {
        var image = ImageFromBytes(0, 0xFF, 0x11, 0x22, 0x33);
        byte[] flashBlob = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);

        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(flashBlob, Efm8BootOptions.Ub1));

        Assert.Equal(new byte[] { 0x31, 0x34 }, records.Select(r => r.Command).ToArray());
    }

    [Fact]
    public void VerifyOnlyFromBlob_MatchesVerifyOnlyOfTheSourceImage_WhenTheFailsafeDoesNotApply()
    {
        // Reset vector already 0xFF -> FromImage's failsafe never blanks anything, so its embedded
        // Verify already covers the true final state. Reconstructing from the blob should agree.
        var image = ImageFromBytes(0, 0xFF, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77);
        byte[] flashBlob = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);

        var expected = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var reconstructed = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(flashBlob, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);

        Assert.Equal(expected.Frame.ToArray(), reconstructed.Frame.ToArray());
    }

    [Fact]
    public void VerifyOnlyFromBlob_DataLessEraseInvalidatesAnEarlierWriteToTheSamePage()
    {
        // Efm8EraseMode.Separate emits a data-less Erase (Ub1's default WithData mode never does,
        // but the wire format and this reconstruction must still handle it correctly): it resets its
        // WHOLE PAGE to erased flash, not just the address byte the record names. A write to that
        // page followed by such an erase, with no subsequent write to the SAME bytes, must NOT show
        // up in the reconstructed image - only a write to address 5 that lands AFTER the erase does.
        byte[] blob =
        [
            (byte)'$', 6, 0x33, 0x00, 0x00, 0x11, 0x22, 0x33, // Write [0x11,0x22,0x33] at address 0
            (byte)'$', 3, 0x32, 0x00, 0x00,                   // data-less Erase at address 0 (whole 512-byte page)
            (byte)'$', 4, 0x33, 0x00, 0x05, 0x44,             // Write [0x44] at address 5 (survives - after the erase)
        ];

        var expectedImage = IntelHexImage.FromBytes([(5, (byte)0x44)]);
        var expected = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(expectedImage, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var reconstructed = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(blob, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);

        Assert.Equal(expected.Frame.ToArray(), reconstructed.Frame.ToArray());
    }

    [Fact]
    public void VerifyOnlyFromBlob_ReconstructsTheTrueFinalImage_NotTheBlobsTransientlyBlankedFailsafeVerify()
    {
        // The case that matters: a real reset vector (never 0xFF - that's erased flash, not a valid
        // vector) triggers FromImage's failsafe. Its OWN embedded Verify record covers address 0
        // transiently blanked to 0xFF; the real byte lands in a separate, later Write record the
        // embedded Verify never re-checks. Naively replaying that embedded Verify (an earlier,
        // buggy revision of this method did exactly that) checks a state the device is never
        // actually left in - every real firmware image would then report a permanent, spurious
        // mismatch. VerifyOnlyFromBlob must instead reconstruct the image from ALL of the blob's
        // Write records (the failsafe's final override included) and match what VerifyOnly computes
        // from the true, original source image.
        var image = ImageFromBytes(0, 0x02, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77);
        byte[] flashBlob = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);

        var expected = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnly(image, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var reconstructed = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(flashBlob, Efm8BootOptions.Ub1)).Single(r => r.Command == 0x34);
        var blobsOwnTransientVerify = Efm8Protocol.ParseRecords(flashBlob).Single(r => r.Command == 0x34);

        Assert.Equal(expected.Frame.ToArray(), reconstructed.Frame.ToArray());
        Assert.NotEqual(blobsOwnTransientVerify.Frame.ToArray(), reconstructed.Frame.ToArray());
    }

    [Fact]
    public void VerifyOnlyFromBlob_OneVerifyRecordPerRegion_WhenTheBlobSpansBothUb1Regions()
    {
        var image = ImageFromRegions((0x0000, [0x01, 0x02, 0x03]), (0xF800, [0xAA]));
        byte[] flashBlob = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);

        var records = Efm8Protocol.ParseRecords(
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(flashBlob, Efm8BootOptions.Ub1));

        Assert.Equal(2, records.Count(r => r.Command == 0x34));
    }

    [Fact]
    public void VerifyOnlyFromBlob_DropsIdentifyAndLockRecordsToo()
    {
        var image = ImageFromBytes(0, 0xFF, 0x11, 0x22, 0x33);
        var options = Efm8BootOptions.Ub1 with { Ids = [0x1234], Lock = 0x00FF };
        byte[] flashBlob = Efm8BootRecordGenerator.FromImage(image, options);

        var records = Efm8Protocol.ParseRecords(Efm8BootRecordGenerator.VerifyOnlyFromBlob(flashBlob, options));

        Assert.DoesNotContain(records, r => r.Command is 0x30 or 0x35);
    }

    [Fact]
    public void VerifyOnlyFromBlob_NoWriteDataInTheBlob_ThrowsViaVerifyOnlysOwnEmptyImageGuard()
    {
        // A hand-assembled Setup-only stream (as if some other tool produced it with no Write
        // records) reconstructs to an empty image - VerifyOnly's own empty-image guard rejects it
        // rather than reporting a trivial match without checking any flash content.
        byte[] setupOnly = [0x24, 0x04, 0x31, 0xA5, 0xF1, 0x00];

        Assert.Throws<ArgumentException>(() =>
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(setupOnly, Efm8BootOptions.Ub1));
    }

    [Fact]
    public void VerifyOnlyFromBlob_MalformedBlob_Throws()
    {
        byte[] malformed = [0x24, 0xFF, 0x31]; // declares 255 bytes but the stream ends immediately

        Assert.Throws<Efm8BootFormatException>(() =>
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(malformed, Efm8BootOptions.Ub1));
    }

    // ── Region bounds and record layout, from the behavior spec ─────────

    private static IntelHexImage Filled(int first, int last)
        => IntelHexImage.FromBytes(
            Enumerable.Range(first, last - first + 1).Select(a => (a, (byte)(a % 251))));

    private static int Word(Efm8BootRecord record, int payloadOffset)
        => (record.Frame.Span[3 + payloadOffset] << 8) | record.Frame.Span[4 + payloadOffset];

    // (command, address, data length) of each Erase and Write record.
    private static (byte Command, int Address, int Length)[] DataLayout(byte[] stream)
        => Efm8Protocol.ParseRecords(stream)
            .Where(r => r.Command is 0x32 or 0x33)
            .Select(r => (r.Command, Word(r, 0), r.Frame.Length - 5))
            .ToArray();

    private static (int First, int Last, int Crc)[] Verifies(byte[] stream)
        => Efm8Protocol.ParseRecords(stream)
            .Where(r => r.Command == 0x34)
            .Select(r => (Word(r, 0), Word(r, 2), Word(r, 4)))
            .ToArray();

    [Theory]
    [InlineData(Efm8FlashMap.Ub1, 0xFBBF, 0xFB80)]
    [InlineData(Efm8FlashMap.Bb2, 0x3DFF, 0x3C00)]
    [InlineData(Efm8FlashMap.Bb2, 0xFBBF, 0xFB80)]
    [InlineData(Efm8FlashMap.Sb2, 0xF7FF, 0xF400)]
    [InlineData(Efm8FlashMap.Default, 0xFBFF, 0xFA00)]
    public void ByteBelowARegionEnd_IsWrittenAndVerified_AndTheByteAtTheEndIsNot(
        Efm8FlashMap map, int end, int pageStart)
    {
        // The byte at the end address can be a flash lock byte, so it must not be in any record.
        int last = end - 1;
        var image = IntelHexImage.FromBytes([(last, (byte)0x5A), (end, (byte)0x00)]);
        var options = new Efm8BootOptions(map);
        byte[] stream = Efm8BootRecordGenerator.FromImage(image, options);

        var final = Efm8Protocol.ParseRecords(stream).Last(r => r.Command is 0x32 or 0x33);
        Assert.Equal(last, Word(final, 0) + final.Frame.Length - 5 - 1);
        Assert.Equal(0x5A, final.Frame.Span[^1]);

        byte[] covered = [.. Enumerable.Repeat((byte)0xFF, last - pageStart), 0x5A];
        var expected = (pageStart, last, (int)Efm8BootRecordGenerator.Crc16Xmodem(covered));
        Assert.Equal(expected, Assert.Single(Verifies(stream)));
        Assert.Equal(expected, Assert.Single(Verifies(Efm8BootRecordGenerator.VerifyOnly(image, options))));
    }

    [Theory]
    [InlineData(Efm8FlashMap.Ub1, 0xFBBF)]
    [InlineData(Efm8FlashMap.Bb2, 0x3DFF)]
    [InlineData(Efm8FlashMap.Bb2, 0xFBBF)]
    [InlineData(Efm8FlashMap.Sb2, 0xF7FF)]
    [InlineData(Efm8FlashMap.Default, 0xFBFF)]
    [InlineData(Efm8FlashMap.Ub1, 0x4000)]
    [InlineData(Efm8FlashMap.Ub1, 0xF7FF)]
    [InlineData(Efm8FlashMap.Ub1, 0xFBC0)]
    [InlineData(Efm8FlashMap.Sb2, 0xF800)]
    [InlineData(Efm8FlashMap.Default, 0xFC00)]
    [InlineData(Efm8FlashMap.Default, 0x10000)]
    public void ByteOutsideEveryRegion_IsNeverWritten_AndCannotBeVerified(Efm8FlashMap map, int address)
    {
        var image = IntelHexImage.FromBytes([(address, (byte)0x5A)]);
        var options = new Efm8BootOptions(map);

        Assert.Equal(new byte[] { 0x31, 0x36 },
            Efm8Protocol.ParseRecords(Efm8BootRecordGenerator.FromImage(image, options)).Select(r => r.Command));
        Assert.Throws<ArgumentException>(() => Efm8BootRecordGenerator.VerifyOnly(image, options));
    }

    [Theory]
    [InlineData(0x3A00)]
    [InlineData(0x3DFF)]
    [InlineData(0x3FFF)]
    public void Ub1ImageWithDataInTheBootloader_IsRefused(int address)
    {
        var image = ImageFromBytes(0, 0x02, 0x11).With(address, 0x5A);

        foreach (var build in new Func<IntelHexImage, Efm8BootOptions, byte[]>[]
            { Efm8BootRecordGenerator.FromImage, Efm8BootRecordGenerator.VerifyOnly })
        {
            var ex = Assert.Throws<Efm8BootFormatException>(() => build(image, Efm8BootOptions.Ub1));
            Assert.Contains($"0x{address:X4}", ex.Message);
        }
    }

    [Fact]
    public void Ub1ImageThatEndsRightBelowTheBootloader_IsWrittenAndVerifiedToItsLastByte()
    {
        byte[] stream = Efm8BootRecordGenerator.FromImage(Filled(0x3900, 0x39FF), Efm8BootOptions.Ub1);

        var verify = Assert.Single(Verifies(stream));
        Assert.Equal((0x3800, 0x39FF), (verify.First, verify.Last));
        Assert.Equal((0x3980, 128), DataLayout(stream).Select(r => (r.Address, r.Length)).Last());
    }

    [Fact]
    public void Ub1BootloaderData_IsIgnored_WhenTopExcludesIt()
    {
        var fits = ImageFromBytes(0, 0x02, 0x11);
        var options = Efm8BootOptions.Ub1 with { Top = 0x3A00 };

        Assert.Equal(
            Efm8BootRecordGenerator.FromImage(fits, options),
            Efm8BootRecordGenerator.FromImage(fits.With(0x3A00, 0x5A), options));
    }

    [Fact]
    public void Ub1StartAboveTheBootloader_WritesOnlyTheUpperRegion()
    {
        var image = IntelHexImage.FromBytes([(0x0000, 1), (0x3A00, 2), (0xF800, 3)]);

        byte[] stream = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1 with { Start = 0xF800 });

        Assert.Equal([(0x32, 0xF800, 1)], DataLayout(stream));
    }

    [Fact]
    public void StartIsInclusive_TopIsExclusive_AndBothClipTheImage()
    {
        var options = Efm8BootOptions.Ub1 with { Start = 0x0210, Top = 0x0220 };
        byte[] stream = Efm8BootRecordGenerator.FromImage(Filled(0x0000, 0x0400), options);

        // The span still starts on the page boundary; bytes there that are below Start carry 0xFF.
        var erase = Efm8Protocol.ParseRecords(stream).Single(r => r.Command == 0x32);
        Assert.Equal([(0x32, 0x0200, 0x20)], DataLayout(stream));
        byte[] expected =
        [
            .. Enumerable.Repeat((byte)0xFF, 0x10),
            .. Enumerable.Range(0x0210, 0x10).Select(a => (byte)(a % 251)),
        ];
        Assert.Equal(expected, erase.Frame.Span[5..].ToArray());
        Assert.Equal([(0x0200, 0x021F, (int)Efm8BootRecordGenerator.Crc16Xmodem(expected))], Verifies(stream));
    }

    [Fact]
    public void StartAndTop_NarrowEveryRegion()
    {
        var image = IntelHexImage.FromBytes([(0x0000, 1), (0x3DFE, 2), (0xF800, 3), (0xF801, 4)]);

        var verifies = Verifies(Efm8BootRecordGenerator.FromImage(
            image, Efm8BootOptions.Ub1 with { Map = Efm8FlashMap.Bb2, Start = 0x3DFE, Top = 0xF801 }));

        Assert.Equal([(0x3C00, 0x3DFE), (0xF800, 0xF800)], verifies.Select(v => (v.First, v.Last)));
    }

    [Fact]
    public void NonZeroStart_DisablesTheResetByteHoldBack()
    {
        byte[] stream = Efm8BootRecordGenerator.FromImage(
            Filled(0x0001, 0x0003).With(0, 0x02), Efm8BootOptions.Ub1 with { Start = 0x0001 });

        Assert.Equal([(0x32, 0x0000, 4)], DataLayout(stream));
    }

    [Theory]
    [InlineData(Efm8EraseMode.WithData)]
    [InlineData(Efm8EraseMode.Separate)]
    [InlineData(Efm8EraseMode.None)]
    public void EraseMode_DecidesTheRecordsAtEachPageStart(Efm8EraseMode mode)
    {
        // Two pages: 0x0200-0x03FF in full, then five bytes of the next.
        byte[] stream = Efm8BootRecordGenerator.FromImage(
            Filled(0x0200, 0x0404), Efm8BootOptions.Ub1 with { Erase = mode });

        (byte, int, int)[] PageStart(int address, int length) => mode switch
        {
            Efm8EraseMode.WithData => [(0x32, address, length)],
            Efm8EraseMode.Separate => [(0x32, address, 0), (0x33, address, length)],
            _ => [(0x33, address, length)],
        };
        (byte, int, int)[] expected =
        [
            .. PageStart(0x0200, 128),
            (0x33, 0x0280, 128), (0x33, 0x0300, 128), (0x33, 0x0380, 128),
            .. PageStart(0x0400, 5),
        ];
        Assert.Equal(expected, DataLayout(stream));
    }

    [Fact]
    public void PageSmallerThanARecord_LimitsEachRecordToOnePage()
    {
        byte[] stream = Efm8BootRecordGenerator.FromImage(Filled(0xF800, 0xF881), Efm8BootOptions.Ub1);

        Assert.Equal([(0x32, 0xF800, 64), (0x32, 0xF840, 64), (0x32, 0xF880, 2)], DataLayout(stream));
    }

    [Theory]
    [InlineData(0xFF)]
    [InlineData(0x00)] // the image's own padding must not leak into the stream
    public void GapInsideARegion_IsSentAndVerifiedAsErasedFlash(byte padding)
    {
        // The gap covers all of page 0x0200, which is still erased and written.
        var image = IntelHexImage.FromBytes([(0x0002, (byte)0x11), (0x0401, (byte)0x22)], padding);
        byte[] stream = Efm8BootRecordGenerator.FromImage(image, Efm8BootOptions.Ub1);

        var expected = Enumerable.Repeat((byte)0xFF, 0x0402).ToArray();
        expected[0x0002] = 0x11;
        expected[0x0401] = 0x22;

        var records = Efm8Protocol.ParseRecords(stream);
        Assert.Equal(expected,
            records.Where(r => r.Command is 0x32 or 0x33).SelectMany(r => r.Frame.ToArray().Skip(5)));
        Assert.Equal([0x0000, 0x0200, 0x0400], records.Where(r => r.Command == 0x32).Select(r => Word(r, 0)));
        Assert.Equal([(0, 0x0401, (int)Efm8BootRecordGenerator.Crc16Xmodem(expected))], Verifies(stream));
    }

    [Fact]
    public void AllRecords_ComeInTheSpecifiedOrder_WithIdsAndLock()
    {
        var image = ImageFromRegions((0x0000, [0x02, 0x11]), (0xF800, [0xAA]));
        var options = Efm8BootOptions.Ub1 with { Ids = [0x1234, 0x5678], Lock = 0xABCD };

        var records = Efm8Protocol.ParseRecords(Efm8BootRecordGenerator.FromImage(image, options));

        Assert.Equal(
            new byte[] { 0x30, 0x30, 0x31, 0x32, 0x34, 0x32, 0x34, 0x33, 0x35, 0x36 },
            records.Select(r => r.Command));
        Assert.Equal(0x1234, Word(records[0], 0));
        Assert.Equal(0x5678, Word(records[1], 0));
        Assert.Equal(new byte[] { 0x24, 0x04, 0x33, 0x00, 0x00, 0x02 }, records[7].Frame.ToArray());
        Assert.Equal(new byte[] { 0x24, 0x03, 0x35, 0xAB, 0xCD }, records[8].Frame.ToArray());
        Assert.Equal(new byte[] { 0x24, 0x03, 0x36, 0x00, 0x00 }, records[9].Frame.ToArray());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    public void BankThatDoesNotFitTheRecord_Throws(int bank)
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            Efm8BootRecordGenerator.FromImage(ImageFromBytes(0, 1, 2), Efm8BootOptions.Ub1 with { Bank = bank }));

    [Theory]
    [InlineData(0x3A00)]
    [InlineData(0x3DFF)]
    [InlineData(0xFBC0)]
    public void VerifyOnlyFromBlob_DataLessEraseOutsideEveryRegion_Throws(int address)
    {
        byte[] blob = BootRecordBuilder.Stream(
            BootRecordBuilder.Frame(0x33, 0x00, 0x00, 0x11),
            BootRecordBuilder.Frame(0x32, (byte)(address >> 8), (byte)address));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(blob, Efm8BootOptions.Ub1));
    }

    [Fact]
    public void VerifyOnlyFromBlob_DataLessEraseClearsOnlyItsOwnPage_WithTheRegionsPageSize()
    {
        byte[] blob = BootRecordBuilder.Stream(
            BootRecordBuilder.Frame(0x33, 0xF8, 0x3F, 0x11, 0x22), // last byte of one 64-byte page, first of the next
            BootRecordBuilder.Frame(0x32, 0xF8, 0x50));            // mid-page address, clears 0xF840-0xF87F

        Assert.Equal(
            Efm8BootRecordGenerator.VerifyOnly(
                IntelHexImage.FromBytes([(0xF83F, (byte)0x11)]), Efm8BootOptions.Ub1),
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(blob, Efm8BootOptions.Ub1));
    }

    [Fact]
    public void VerifyOnlyFromBlob_EraseWithData_KeepsTheRestOfThePage()
    {
        byte[] blob = BootRecordBuilder.Stream(
            BootRecordBuilder.Frame(0x33, 0x00, 0x00, 0x11, 0x22),
            BootRecordBuilder.Frame(0x32, 0x00, 0x00, 0x33));

        Assert.Equal(
            Efm8BootRecordGenerator.VerifyOnly(ImageFromBytes(0, 0x33, 0x22), Efm8BootOptions.Ub1),
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(blob, Efm8BootOptions.Ub1));
    }

    [Theory]
    [InlineData(0x32)]
    [InlineData(0x33)]
    public void VerifyOnlyFromBlob_RecordTooShortForItsAddress_Throws(byte command)
        => Assert.Throws<Efm8BootFormatException>(() =>
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(
                BootRecordBuilder.Frame(command, 0x00), Efm8BootOptions.Ub1));

    [Theory]
    [InlineData(Efm8EraseMode.WithData)]
    [InlineData(Efm8EraseMode.Separate)]
    [InlineData(Efm8EraseMode.None)]
    public void VerifyOnlyFromBlob_AgreesWithTheSourceImage_AcrossPagesAndRegions(Efm8EraseMode mode)
    {
        var image = IntelHexImage.FromBytes(
            new[] { (0x0000, (byte)0x02) }
                .Concat(Enumerable.Range(0x01F0, 0x300).Select(a => (a, (byte)(a % 251))))
                .Concat(Enumerable.Range(0xF830, 0x40).Select(a => (a, (byte)(a % 251)))));
        var options = Efm8BootOptions.Ub1 with { Erase = mode };

        Assert.Equal(
            Efm8BootRecordGenerator.VerifyOnly(image, options),
            Efm8BootRecordGenerator.VerifyOnlyFromBlob(Efm8BootRecordGenerator.FromImage(image, options), options));
    }
}

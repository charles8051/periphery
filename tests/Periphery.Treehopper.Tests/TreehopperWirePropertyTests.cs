// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using CsCheck;
using Periphery.Treehopper.Wire;

namespace Periphery.Treehopper.Tests;

/// <summary>
/// CsCheck property-based tests for the pure <see cref="TreehopperWire"/> codec
/// and reconcile planner (issue #383).
/// </summary>
public class TreehopperWirePropertyTests
{
    private static readonly PinMode[] AllPinModes =
        [PinMode.Reserved, PinMode.DigitalInput, PinMode.PushPullOutput, PinMode.OpenDrainOutput, PinMode.AnalogInput];

    private static readonly AdcReferenceLevel[] AllRefs =
        [AdcReferenceLevel.Vref_3V3, AdcReferenceLevel.Vref_1V65, AdcReferenceLevel.Vref_1V85, AdcReferenceLevel.Vref_2V4, AdcReferenceLevel.Vref_3V7];

    private static readonly SpiMode[] AllSpiModes =
        [SpiMode.Mode00, SpiMode.Mode01, SpiMode.Mode10, SpiMode.Mode11];

    private static readonly PwmFrequency[] AllPwmFreqs =
        Enum.GetValues<PwmFrequency>();

    private static readonly Gen<byte> PinNumGen = Gen.Int[0, TreehopperWire.PinCount - 1].Select(i => (byte)i);

    private static readonly Gen<PinConfig> PinConfigGen =
        Gen.Select(
            Gen.OneOf(AllPinModes),
            Gen.Bool,
            Gen.OneOf(AllRefs),
            (mode, value, reference) => new PinConfig(mode, value, reference));

    private static readonly Gen<ImmutableDictionary<byte, PinConfig>> PinsMapGen =
        Gen.Select(PinNumGen, PinConfigGen).Array[0, 6].Select(entries =>
        {
            var builder = ImmutableDictionary.CreateBuilder<byte, PinConfig>();
            foreach (var (pin, cfg) in entries)
                builder[pin] = cfg;
            return builder.ToImmutable();
        });

    private static readonly Gen<ImmutableDictionary<byte, ushort>> SoftPwmMapGen =
        Gen.Select(PinNumGen, Gen.UShort).Array[0, 5].Select(entries =>
        {
            var builder = ImmutableDictionary.CreateBuilder<byte, ushort>();
            foreach (var (pin, ticks) in entries)
                builder[pin] = ticks;
            return builder.ToImmutable();
        });

    private static readonly Gen<I2cConfig?> I2cConfigGen =
        Gen.Bool.SelectMany(enabled =>
            enabled
                ? Gen.Int[100, 1000].Select<int, I2cConfig?>(khz => new I2cConfig(khz))
                : Gen.Const(() => (I2cConfig?)null));

    private static readonly Gen<SpiConfig?> SpiConfigGen =
        Gen.Bool.Select(enabled => enabled ? new SpiConfig() : null);

    private static readonly Gen<UartConfig?> UartConfigGen =
        Gen.Bool.SelectMany(enabled =>
            enabled
                ? Gen.Select(
                    Gen.Int[9600, 1_000_000],
                    Gen.Bool,
                    Gen.OneOf(UartMode.Uart, UartMode.OneWire),
                    (baud, od, mode) => (UartConfig?)new UartConfig(baud, od, mode))
                : Gen.Const(() => (UartConfig?)null));

    private static readonly Gen<PwmConfig?> PwmConfigGen =
        Gen.Bool.SelectMany(enabled =>
            enabled
                ? Gen.Select(
                    Gen.OneOf(AllPwmFreqs),
                    Gen.Int[0, 3].Select(i => (byte)i),
                    Gen.Double[0.0, 1.0],
                    Gen.Double[0.0, 1.0],
                    Gen.Double[0.0, 1.0],
                    (freq, em, d7, d8, d9) => (PwmConfig?)new PwmConfig(freq, em, d7, d8, d9))
                : Gen.Const(() => (PwmConfig?)null));

    private static readonly Gen<ParallelConfig?> ParallelConfigGen =
        Gen.Bool.SelectMany(enabled =>
            enabled
                ? Gen.Select(
                    PinNumGen.Array[4, 8],
                    Gen.Int[-1, 19],
                    Gen.Int[-1, 19],
                    Gen.Int[-1, 19],
                    Gen.Int[0, 100],
                    (bus, rs, rw, en, delay) =>
                        (ParallelConfig?)new ParallelConfig(bus.ToImmutableArray(), rs, rw, en, delay))
                : Gen.Const(() => (ParallelConfig?)null));

    private static readonly Gen<BoardConfig> BoardConfigGen =
        Gen.Select(
            PinsMapGen,
            Gen.Bool,
            I2cConfigGen,
            SpiConfigGen,
            UartConfigGen,
            PwmConfigGen,
            SoftPwmMapGen,
            ParallelConfigGen,
            (pins, led, i2c, spi, uart, pwm, softPwm, parallel) => new BoardConfig
            {
                Pins = pins,
                LedOn = led,
                I2c = i2c,
                Spi = spi,
                Uart = uart,
                Pwm = pwm,
                SoftPwm = softPwm,
                Parallel = parallel,
            });

    private static readonly Gen<string> ValidIdentityGen =
        Gen.String[0, TreehopperWire.IdentityMaxBytes]
            .Select(s =>
            {
                // Trim by Unicode scalar / char boundary until UTF-8 length fits.
                while (Encoding.UTF8.GetByteCount(s) > TreehopperWire.IdentityMaxBytes)
                    s = s[..^1];
                return s;
            });

    private static readonly Gen<Command> CommandGen =
        Gen.OneOf(
            Gen.Select(PinNumGen, Gen.OneOf(AllPinModes), Gen.OneOf(AllRefs),
                (pin, mode, r) => (Command)new Command.ConfigurePin(pin, mode, r)),
            Gen.Select(PinNumGen, Gen.Bool,
                (pin, high) => (Command)new Command.WriteDigital(pin, high)),
            Gen.Const<Command>(new Command.ConfigureDevice()),
            Gen.Bool.Select(on => (Command)new Command.SetLed(on)),
            Gen.Select(Gen.Bool, Gen.Int[100, 1000],
                (en, khz) => (Command)new Command.ConfigureI2c(en, khz)),
            Gen.Select(Gen.Byte, Gen.Byte.Array[0, 32], Gen.Int[0, 32],
                (addr, tx, rlen) => (Command)new Command.I2cTransaction(addr, tx, rlen)),
            Gen.Bool.Select(en => (Command)new Command.ConfigureSpi(en)),
            Gen.Select(
                Gen.Byte.Array[0, 32],
                Gen.Int[-1, 255],
                Gen.Byte,
                Gen.Double[0.1, 24.0],
                Gen.OneOf(AllSpiModes),
                Gen.Int[0, 2].Select(i => (byte)i),
                Gen.Bool,
                (tx, cs, csMode, mhz, mode, burst, allow) =>
                    (Command)new Command.SpiTransaction(tx, cs, csMode, mhz, mode, burst, allow)),
            Gen.Select(Gen.Bool, Gen.Int[9600, 1_000_000], Gen.Bool, Gen.OneOf(UartMode.Uart, UartMode.OneWire),
                (en, baud, od, mode) => (Command)new Command.ConfigureUart(en, baud, od, mode)),
            Gen.Byte.Array[0, 32].Select(d => (Command)new Command.UartTransmit(d)),
            Gen.Int[0, 32].Select(n => (Command)new Command.UartReceive(n)),
            Gen.Const<Command>(new Command.OneWireReset()),
            Gen.Const<Command>(new Command.OneWireScan()),
            Gen.Select(Gen.Int[0, 3].Select(i => (byte)i), Gen.OneOf(AllPwmFreqs),
                Gen.Double[0.0, 1.0], Gen.Double[0.0, 1.0], Gen.Double[0.0, 1.0],
                (em, f, d7, d8, d9) => (Command)new Command.ConfigurePwm(em, f, d7, d8, d9)),
            SoftPwmMapGen.Select(m => (Command)new Command.ConfigureSoftPwm(m)),
            Gen.Select(Gen.Bool, Gen.Int[0, 100], PinNumGen.Array[0, 16], Gen.Int[-1, 19], Gen.Int[-1, 19], Gen.Int[-1, 19],
                (en, delay, bus, rs, rw, e) =>
                    (Command)new Command.ConfigureParallel(en, delay, bus.ToImmutableArray(), rs, rw, e)),
            Gen.Select(Gen.Bool, Gen.UInt.Array[0, 16], Gen.OneOf(4, 8, 16),
                (isData, words, width) => (Command)new Command.ParallelWrite(isData, words.ToImmutableArray(), width)),
            ValidIdentityGen.Select(n => (Command)new Command.UpdateName(n)),
            ValidIdentityGen.Select(s => (Command)new Command.UpdateSerial(s)),
            Gen.Const<Command>(new Command.Reboot()),
            Gen.Const<Command>(new Command.EnterBootloader()));

    // ── Decode invariants ─────────────────────────────────────────────

    [Fact]
    public void DecodeReport_ValidLength_DecodesExactDigitalAndAdcValuesAndIsImmutable()
    {
        Gen.Select(Gen.Byte.Array[TreehopperWire.PinReportLength, 64], Gen.Long).Sample(item =>
        {
            var (raw, seq) = item;
            var snapshotCopy = raw.ToArray();
            var report = TreehopperWire.DecodeReport(raw, seq);

            Assert.Equal(seq, report.Sequence);
            Assert.Equal(TreehopperWire.PinCount, report.Pins.Length);
            for (int i = 0; i < TreehopperWire.PinCount; i++)
            {
                byte high = snapshotCopy[1 + i * 2];
                byte low = snapshotCopy[2 + i * 2];
                Assert.Equal(high != 0, report.Pins[i].Digital);
                Assert.Equal((high << 8) | low, report.Pins[i].Adc);
            }

            // Mutating the source buffer must not affect the returned report.
            Array.Fill(raw, (byte)0xFF);
            for (int i = 0; i < TreehopperWire.PinCount; i++)
            {
                byte high = snapshotCopy[1 + i * 2];
                byte low = snapshotCopy[2 + i * 2];
                Assert.Equal((high << 8) | low, report.Pins[i].Adc);
            }
        }, iter: 1000);
    }

    [Fact]
    public void DecodeReport_TooShort_AlwaysThrowsArgumentException()
    {
        Gen.Byte.Array[0, TreehopperWire.PinReportLength - 1].Sample(raw =>
        {
            Assert.Throws<ArgumentException>(() => TreehopperWire.DecodeReport(raw, 0));
        }, iter: 500);
    }

    [Fact]
    public void DecodeOneWireRom_ValidLength_MatchesBigEndianBytes1To8()
    {
        Gen.Byte.Array[TreehopperWire.OneWireRomPacketLength, 20].Sample(packet =>
        {
            ulong expected = BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(1, 8));
            ulong actual = TreehopperWire.DecodeOneWireRom(packet);
            Assert.Equal(expected, actual);

            // Status byte [0] and trailing bytes past index 8 do not affect decoded ROM.
            var modified = packet.ToArray();
            modified[0] ^= 0x55;
            for (int i = TreehopperWire.OneWireRomPacketLength; i < modified.Length; i++)
                modified[i] ^= 0xAA;
            Assert.Equal(expected, TreehopperWire.DecodeOneWireRom(modified));
        }, iter: 1000);
    }

    [Fact]
    public void DecodeOneWireRom_TooShort_AlwaysThrowsArgumentException()
    {
        Gen.Byte.Array[0, TreehopperWire.OneWireRomPacketLength - 1].Sample(packet =>
        {
            Assert.Throws<ArgumentException>(() => TreehopperWire.DecodeOneWireRom(packet));
        }, iter: 200);
    }

    // ── Encode invariants ─────────────────────────────────────────────

    [Fact]
    public void Encode_AllCommandVariants_TotalDeterministicAndWellFormed()
    {
        CommandGen.Sample(cmd =>
        {
            var (ep1, bytes1) = TreehopperWire.Encode(cmd);
            var (ep2, bytes2) = TreehopperWire.Encode(cmd);

            Assert.Equal(ep1, ep2);
            Assert.Equal(bytes1, bytes2);
            Assert.True(ep1 is TreehopperWire.PinConfigEndpoint or TreehopperWire.PeripheralConfigEndpoint);
            Assert.NotEmpty(bytes1);

            if (ep1 == TreehopperWire.PinConfigEndpoint)
                Assert.Equal(6, bytes1.Length);

            int respLen = TreehopperWire.ResponseLength(cmd);
            Assert.True(respLen >= 0);
        }, iter: 3000);
    }

    [Fact]
    public void SoftPwmBytes_RoundTripsDeltaTimingSchedule()
    {
        SoftPwmMapGen.Sample(pins =>
        {
            var packet = TreehopperWire.SoftPwmBytes(pins);
            Assert.Equal(0x09, packet[0]);

            if (pins.Count == 0)
            {
                Assert.Equal(new byte[] { 0x09, 0x00 }, packet);
                return;
            }

            int count = packet[1];
            Assert.Equal(pins.Count + 1, count);
            Assert.Equal(2 + 3 * count, packet.Length);

            // Reconstruct cumulative ticks from the delta-encoded timer reload entries.
            var decoded = new List<(byte Pin, int Ticks)>(pins.Count);
            int time = 0;
            byte? pendingPin = null;
            for (int j = 0; j < count; j++)
            {
                byte pin = packet[2 + j * 3];
                int tmrVal = (packet[3 + j * 3] << 8) | packet[4 + j * 3];
                int delta = ushort.MaxValue - tmrVal;
                Assert.True(delta >= 0);

                if (j == 0)
                {
                    Assert.Equal(0, pin);
                }
                else
                {
                    pendingPin = pin;
                    decoded.Add((pendingPin.Value, time));
                }
                time += delta;
            }

            Assert.Equal(ushort.MaxValue, time);
            var expected = pins.OrderBy(kv => kv.Value).Select(kv => (kv.Key, (int)kv.Value)).ToList();
            Assert.Equal(expected, decoded);
        }, iter: 1000);
    }

    [Fact]
    public void UpdateIdentity_RespectsUtf8ByteBound()
    {
        Gen.String[0, 100].Sample(text =>
        {
            int byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount <= TreehopperWire.IdentityMaxBytes)
            {
                var (_, namePkt) = TreehopperWire.Encode(new Command.UpdateName(text));
                var (_, serialPkt) = TreehopperWire.Encode(new Command.UpdateSerial(text));
                Assert.Equal(byteCount, namePkt[1]);
                Assert.Equal(byteCount + 2, namePkt.Length);
                Assert.Equal(byteCount, serialPkt[1]);
                Assert.Equal(byteCount + 2, serialPkt.Length);
            }
            else
            {
                Assert.Throws<ArgumentException>(() => TreehopperWire.Encode(new Command.UpdateName(text)));
                Assert.Throws<ArgumentException>(() => TreehopperWire.Encode(new Command.UpdateSerial(text)));
            }
        }, iter: 1000);
    }

    [Fact]
    public void SpiClockByte_DangerBandClampedToSafe6MHz()
    {
        Gen.Double[0.800001, 5.999999].Sample(mhz =>
        {
            byte safe = TreehopperWire.SpiClockByte(mhz, allowDangerBand: false);
            Assert.Equal(TreehopperWire.SpiClockByte(6.0), safe);
        }, iter: 500);
    }

    [Fact]
    public void NumericHelpers_StayBoundedAndMonotonic()
    {
        Gen.Select(Gen.Double[-1.0, 2.0], Gen.Double[-1.0, 2.0]).Sample(pair =>
        {
            double lo = Math.Min(pair.Item1, pair.Item2);
            double hi = Math.Max(pair.Item1, pair.Item2);
            Assert.True(TreehopperWire.PwmDutyRegister(lo) <= TreehopperWire.PwmDutyRegister(hi));
            Assert.True(TreehopperWire.SoftPwmTicksFromDuty(lo) <= TreehopperWire.SoftPwmTicksFromDuty(hi));
        }, iter: 500);

        Gen.Select(Gen.Double[-100.0, 20000.0], Gen.Double[-100.0, 20000.0]).Sample(pair =>
        {
            double lo = Math.Min(pair.Item1, pair.Item2);
            double hi = Math.Max(pair.Item1, pair.Item2);
            Assert.True(TreehopperWire.SoftPwmTicksFromPulseWidth(lo) <= TreehopperWire.SoftPwmTicksFromPulseWidth(hi));
        }, iter: 500);

        Gen.Int[1, 20_000_000].Sample(khz =>
        {
            try
            {
                _ = TreehopperWire.I2cRateByte(khz);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }, iter: 500);

        Gen.Int[1, 5_000_000].Sample(baud =>
        {
            try
            {
                _ = TreehopperWire.UartTimer(baud);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }, iter: 500);
    }

    // ── Plan invariants ───────────────────────────────────────────────

    [Fact]
    public void Plan_SelfTransition_AlwaysEmitsZeroCommands()
    {
        BoardConfigGen.Sample(cfg =>
        {
            var cmds = TreehopperWire.Plan(cfg, cfg);
            Assert.Empty(cmds);
        }, iter: 1000);
    }

    [Fact]
    public void Plan_NullVsNonNullApplied_ConfigureDeviceContractAndDeterminism()
    {
        Gen.Select(BoardConfigGen, BoardConfigGen).Sample(pair =>
        {
            var (desired, applied) = pair;

            // Null applied always starts with exactly one ConfigureDevice.
            var fromNull = TreehopperWire.Plan(desired, null);
            Assert.NotEmpty(fromNull);
            Assert.IsType<Command.ConfigureDevice>(fromNull[0]);
            Assert.Single(fromNull.OfType<Command.ConfigureDevice>());

            // Non-null applied never emits ConfigureDevice.
            var delta1 = TreehopperWire.Plan(desired, applied);
            var delta2 = TreehopperWire.Plan(desired, applied);
            Assert.DoesNotContain(delta1, c => c is Command.ConfigureDevice);
            Assert.Equal(delta1.Count, delta2.Count);

            // Every emitted command encodes cleanly and deterministically.
            for (int i = 0; i < delta1.Count; i++)
            {
                var (ep1, b1) = TreehopperWire.Encode(delta1[i]);
                var (ep2, b2) = TreehopperWire.Encode(delta2[i]);
                Assert.Equal(ep1, ep2);
                Assert.Equal(b1, b2);
            }

            // A soft-PWM pin removed while simultaneously reassigned in desired.Pins
            // must not emit a duplicate release ConfigurePin(pin, DigitalInput) in the soft-PWM phase.
            var softIdx = delta1.ToList().FindIndex(c => c is Command.ConfigureSoftPwm);
            if (softIdx >= 0)
            {
                foreach (var pin in applied.SoftPwm.Keys)
                {
                    if (!desired.SoftPwm.ContainsKey(pin) && desired.Pins.ContainsKey(pin))
                    {
                        // If desired.Pins[pin] was explicitly DigitalInput, it was emitted in the Pins loop,
                        // never as a soft-PWM release; check exact count of ConfigurePin for this pin.
                        int expectedCount =
                            (desired.Pins[pin].Mode != (applied.Pins.GetValueOrDefault(pin)?.Mode ?? PinMode.Reserved)
                             || (desired.Pins[pin].Mode == PinMode.AnalogInput
                                 && desired.Pins[pin].Reference != (applied.Pins.GetValueOrDefault(pin)?.Reference ?? AdcReferenceLevel.Vref_3V3)))
                            ? 1
                            : 0;
                        int actualCount = delta1.OfType<Command.ConfigurePin>().Count(c => c.Pin == pin);
                        Assert.Equal(expectedCount, actualCount);
                    }
                }
            }
        }, iter: 1500);
    }

    [Fact]
    public void Plan_SingleFieldDelta_EmitsExactlyOneMatchingCommand()
    {
        BoardConfigGen.Sample(cfg =>
        {
            var ledCmd = Assert.Single(TreehopperWire.Plan(cfg with { LedOn = !cfg.LedOn }, cfg));
            Assert.Equal(new Command.SetLed(!cfg.LedOn), ledCmd);

            var spiToggled = cfg.Spi is null ? new SpiConfig() : null;
            var spiCmd = Assert.Single(TreehopperWire.Plan(cfg with { Spi = spiToggled }, cfg));
            Assert.Equal(new Command.ConfigureSpi(spiToggled is not null), spiCmd);

            var i2cToggled = cfg.I2c is null ? new I2cConfig(400) : null;
            var i2cCmd = Assert.Single(TreehopperWire.Plan(cfg with { I2c = i2cToggled }, cfg));
            Assert.IsType<Command.ConfigureI2c>(i2cCmd);

            var uartToggled = cfg.Uart is null ? new UartConfig(115200) : null;
            var uartCmd = Assert.Single(TreehopperWire.Plan(cfg with { Uart = uartToggled }, cfg));
            Assert.IsType<Command.ConfigureUart>(uartCmd);

            var pwmToggled = cfg.Pwm is null ? new PwmConfig(PwmFrequency.Freq732Hz, EnableMode: 1, Duty7: 0.5) : null;
            var pwmCmd = Assert.Single(TreehopperWire.Plan(cfg with { Pwm = pwmToggled }, cfg));
            Assert.IsType<Command.ConfigurePwm>(pwmCmd);
        }, iter: 500);
    }
}

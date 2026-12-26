// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using CsCheck;

namespace Periphery.Tests;

/// <summary>
/// CsCheck property-based and command-sequence model tests for the pure
/// <see cref="DeviceTrackerResolution"/> transition core (issue #357, #383).
/// </summary>
public class DeviceTrackerResolutionPropertyTests
{
    private enum OpKind
    {
        Appeared,
        Connected,
        Disconnected,
        Disappeared,
        PropertyChanged,
        Replay,
    }

    private readonly record struct TrackerOp(
        OpKind Kind,
        int DeviceIndex,
        bool IsActive,
        bool UseLowerCase,
        int NameVariant);

    private readonly record struct ProfileSpec(int Kind);

    private static DeviceProfile BuildProfile(ProfileSpec spec, int index)
    {
        var filter = new DeviceFilter();
        switch (spec.Kind)
        {
            case 0:
                filter.OfCategory(DeviceCategory.Usb);
                break;
            case 1:
                filter.OfCategory(DeviceCategory.Usb).WithUsbId("046D", "C52B");
                break;
            case 2:
                filter.OfCategory(DeviceCategory.Bluetooth);
                break;
            default:
                filter.OfCategory(DeviceCategory.Usb).WithUsbId("1234", "5678");
                break;
        }
        return new DeviceProfile(filter, $"P{index}-K{spec.Kind}");
    }

    private static DeviceInfo BuildDevice(TrackerOp op)
    {
        var (baseId, category, vid, pid) = op.DeviceIndex switch
        {
            0 => ("USB\\VID_046D&PID_C52B\\DEV0", DeviceCategory.Usb, 0x046D, 0xC52B),
            1 => ("USB\\VID_046D&PID_C52B\\DEV1", DeviceCategory.Usb, 0x046D, 0xC52B),
            2 => ("USB\\VID_1234&PID_5678\\DEV2", DeviceCategory.Usb, 0x1234, 0x5678),
            _ => ("BT\\ADDR_001122334455\\DEV3", DeviceCategory.Bluetooth, 0x046D, 0xC52B),
        };

        var id = op.UseLowerCase ? baseId.ToLowerInvariant() : baseId;
        var isActive = op.Kind != OpKind.Disconnected && op.IsActive;
        return new DeviceInfo
        {
            Id = id,
            Name = $"Dev{op.DeviceIndex}-v{op.NameVariant}",
            Category = category,
            IsActive = isActive,
            VendorId = new HardwareId((ushort)vid),
            ProductId = new HardwareId((ushort)pid),
        };
    }

    private static DeviceTrackerResolution Apply(DeviceTrackerResolution state, TrackerOp op, DeviceInfo device) =>
        op.Kind switch
        {
            OpKind.Appeared => state.ApplyAppeared(device),
            OpKind.Connected => state.ApplyConnected(device),
            OpKind.Disconnected => state.ApplyDisconnected(device),
            OpKind.Disappeared => state.ApplyDisappeared(device),
            OpKind.PropertyChanged => state.ApplyPropertyChanged(device),
            OpKind.Replay => state.ApplyReplay(device),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };

    private static readonly Gen<ProfileSpec> ProfileSpecGen =
        Gen.Int[0, 3].Select(k => new ProfileSpec(k));

    private static readonly Gen<TrackerOp> OpGen =
        Gen.Select(
            Gen.Int[0, 5].Select(i => (OpKind)i),
            Gen.Int[0, 3],
            Gen.Bool,
            Gen.Bool,
            Gen.Int[0, 2],
            (kind, idx, active, lower, nameVar) => new TrackerOp(kind, idx, active, lower, nameVar));

    private static readonly Gen<(ProfileSpec[] Profiles, TrackerOp[] Ops)> ScenarioGen =
        Gen.Select(
            ProfileSpecGen.Array[1, 4],
            OpGen.Array[1, 30],
            (profiles, ops) => (profiles, ops));

    private static void CheckModel(ProfileSpec[] profileSpecs, TrackerOp[] ops)
    {
        var profiles = profileSpecs.Select(BuildProfile).ToArray();
        var profileSet = profiles.ToHashSet();

        var state = DeviceTrackerResolution.Create(profiles);
        var history = new List<(DeviceTrackerResolution State, DeviceTrackerState Resolved)>(ops.Length + 1);

        var disappearedIds = new HashSet<DeviceId>();
        var disconnectedIds = new HashSet<DeviceId>();
        var disconnectedInactiveIds = new HashSet<DeviceId>();
        var connectedSlotCandidates = new HashSet<DeviceId>();

        var initialResolved = state.Resolve();
        AssertResolvedCoherence(initialResolved, profileSet, configured: true);
        history.Add((state, initialResolved));

        for (int step = 0; step < ops.Length; step++)
        {
            var op = ops[step];
            var device = BuildDevice(op);
            var id = device.Id;
            bool matchesAny = profiles.Any(p => p.Filter.Matches(device));

            state = Apply(state, op, device);
            var resolved = state.Resolve();

            switch (op.Kind)
            {
                case OpKind.Appeared:
                    if (matchesAny)
                    {
                        disappearedIds.Remove(id);
                        if (device.IsActive)
                            disconnectedInactiveIds.Remove(id);
                    }
                    break;

                case OpKind.Connected:
                    if (matchesAny)
                    {
                        disappearedIds.Remove(id);
                        disconnectedIds.Remove(id);
                        disconnectedInactiveIds.Remove(id);
                        connectedSlotCandidates.Add(id);
                    }
                    break;

                case OpKind.Replay:
                    if (matchesAny)
                    {
                        disappearedIds.Remove(id);
                        if (device.IsActive)
                        {
                            disconnectedIds.Remove(id);
                            disconnectedInactiveIds.Remove(id);
                            connectedSlotCandidates.Add(id);
                        }
                    }
                    break;

                case OpKind.Disconnected:
                    disconnectedIds.Add(id);
                    disconnectedInactiveIds.Add(id);
                    connectedSlotCandidates.Remove(id);
                    break;

                case OpKind.Disappeared:
                    disappearedIds.Add(id);
                    disconnectedIds.Remove(id);
                    disconnectedInactiveIds.Remove(id);
                    connectedSlotCandidates.Remove(id);
                    break;

                case OpKind.PropertyChanged:
                    if (device.IsActive)
                    {
                        disconnectedIds.Remove(id);
                        disconnectedInactiveIds.Remove(id);
                    }
                    break;
            }

            AssertResolvedCoherence(resolved, profileSet, configured: true);

            if (resolved.Device is { } rd)
            {
                Assert.False(
                    disappearedIds.Contains(rd.Id),
                    $"Step {step} ({op}): disappeared device {rd.Id} still resolved as {resolved.ActivityStatus} on profile {resolved.ActiveProfile?.Name}.");

                if (resolved.ActivityStatus == DeviceActivityStatus.Active)
                {
                    Assert.False(
                        disconnectedIds.Contains(rd.Id),
                        $"Step {step} ({op}): disconnected device {rd.Id} still resolved as Active on profile {resolved.ActiveProfile?.Name}.");
                    Assert.True(
                        connectedSlotCandidates.Contains(rd.Id),
                        $"Step {step} ({op}): device {rd.Id} resolved as Active without a connected latch candidate.");
                }
                else if (resolved.ActivityStatus == DeviceActivityStatus.Present && disconnectedInactiveIds.Contains(rd.Id))
                {
                    Assert.False(
                        rd.IsActive,
                        $"Step {step} ({op}): disconnected device {rd.Id} resolved as Present with stale IsActive=true on profile {resolved.ActiveProfile?.Name}.");
                }
            }

            history.Add((state, resolved));
        }

        // Immutability & purity: every prior snapshot still resolves identically.
        foreach (var (pastState, expected) in history)
            Assert.Equal(expected, pastState.Resolve());
    }

    private static void AssertResolvedCoherence(
        DeviceTrackerState resolved,
        HashSet<DeviceProfile> profiles,
        bool configured)
    {
        Assert.Equal(configured, resolved.IsConfigured);

        switch (resolved.ActivityStatus)
        {
            case DeviceActivityStatus.Absent:
                Assert.Null(resolved.Device);
                Assert.Null(resolved.ActiveProfile);
                Assert.False(resolved.IsPresent);
                Assert.False(resolved.IsActive);
                break;

            case DeviceActivityStatus.Present:
                Assert.NotNull(resolved.Device);
                Assert.NotNull(resolved.ActiveProfile);
                Assert.Contains(resolved.ActiveProfile, profiles);
                Assert.True(resolved.IsPresent);
                Assert.False(resolved.IsActive);
                break;

            case DeviceActivityStatus.Active:
                Assert.NotNull(resolved.Device);
                Assert.NotNull(resolved.ActiveProfile);
                Assert.Contains(resolved.ActiveProfile, profiles);
                Assert.True(resolved.Device.IsActive);
                Assert.True(resolved.IsPresent);
                Assert.True(resolved.IsActive);
                break;

            default:
                Assert.Fail($"Unexpected ActivityStatus from Resolve(): {resolved.ActivityStatus}");
                break;
        }
    }

    [Fact]
    public void ModelCheck_OverlappingProfiles_NeverResolvesDisappearedOrDisconnectedActive()
    {
        ScenarioGen.Sample(
            scenario => CheckModel(scenario.Profiles, scenario.Ops),
            iter: 5000);
    }

    [Fact]
    public void ModelCheck_RegressionSeed_Issue357()
    {
        // Shrunk counterexample seed caught before fixing ApplyDisappeared/ApplyDisconnected:
        // DEV0 held across overlapping profiles remained Active after Disappeared(DEV0).
        ScenarioGen.Sample(
            scenario => CheckModel(scenario.Profiles, scenario.Ops),
            seed: "6NVYpRWI_oHk",
            iter: 1);
    }

    [Fact]
    public void EmptyProfiles_AlwaysNoOpAndUnconfiguredAbsent()
    {
        OpGen.Array[1, 20].Sample(ops =>
        {
            var initial = DeviceTrackerResolution.Create([]);
            var state = initial;
            foreach (var op in ops)
            {
                state = Apply(state, op, BuildDevice(op));
                Assert.Same(initial, state);
                AssertResolvedCoherence(state.Resolve(), [], configured: false);
            }
        }, iter: 200);
    }

    [Fact]
    public void DisappearedDevice_CaseInsensitive_NeverResolvesAcrossOverlappingProfiles()
    {
        // Exact repro from issue #357.
        var a = new DeviceProfile(new DeviceFilter().OfCategory(DeviceCategory.Usb), "a");
        var b = new DeviceProfile(new DeviceFilter().OfCategory(DeviceCategory.Usb), "b");

        var x = new DeviceInfo
        {
            Id = "USB\\VID_046D&PID_C52B\\X",
            Name = "X",
            Category = DeviceCategory.Usb,
            IsActive = false,
            VendorId = new HardwareId(0x046D),
            ProductId = new HardwareId(0xC52B),
        };
        var y = x with { Id = "USB\\VID_046D&PID_C52B\\Y", Name = "Y" };

        var resolved = DeviceTrackerResolution.Create([a, b])
            .ApplyAppeared(y)                            // a's present slot
            .ApplyAppeared(x)                            // b's present slot
            .ApplyConnected(x with { IsActive = true })  // a's connected slot
            .ApplyDisappeared(x)
            .ApplyDisappeared(y)
            .Resolve();

        Assert.Equal(DeviceActivityStatus.Absent, resolved.ActivityStatus);
        Assert.Null(resolved.Device);
        Assert.Null(resolved.ActiveProfile);
    }

    [Fact]
    public void ApplyDisconnected_UpdatesSnapshotOnPresentOnlyOverlappingProfile()
    {
        // Overlapping profiles: Y takes a's present slot, so X lands in b's present slot
        // (with IsActive = true) and a's connected slot. Disconnecting X releases a's
        // connected slot and must also refresh b's present-only snapshot so IsActive is false.
        var a = new DeviceProfile(new DeviceFilter().OfCategory(DeviceCategory.Usb), "a");
        var b = new DeviceProfile(new DeviceFilter().OfCategory(DeviceCategory.Usb), "b");

        var x = new DeviceInfo
        {
            Id = "USB\\VID_046D&PID_C52B\\X",
            Name = "X",
            Category = DeviceCategory.Usb,
            IsActive = true,
            VendorId = new HardwareId(0x046D),
            ProductId = new HardwareId(0xC52B),
        };
        var y = x with { Id = "USB\\VID_046D&PID_C52B\\Y", Name = "Y", IsActive = false };

        var resolved = DeviceTrackerResolution.Create([a, b])
            .ApplyAppeared(y)                            // a's present slot
            .ApplyAppeared(x)                            // b's present slot (IsActive = true)
            .ApplyConnected(x)                           // a's connected slot
            .ApplyDisconnected(x with { IsActive = false })
            .ApplyDisappeared(y)                         // b's present slot for X now resolves
            .Resolve();

        Assert.Equal(DeviceActivityStatus.Present, resolved.ActivityStatus);
        Assert.NotNull(resolved.Device);
        Assert.Equal(x.Id, resolved.Device.Id);
        Assert.False(resolved.Device.IsActive);
        Assert.Same(b, resolved.ActiveProfile);
    }
}

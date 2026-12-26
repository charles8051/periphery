// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using Xunit;

namespace Periphery.Bootloader.Tests;

/// <summary>
/// Pure unit tests for <see cref="BootloaderEntryOrchestrator.IdentityFilterFor"/> and
/// <see cref="BootloaderEntryOrchestrator.WithApplicationFilter"/>. No IO, no clocks, no wait sources.
/// </summary>
public class BootloaderEntryIdentityFilterTests
{
    private const string PortA = "PCIROOT(0)#USB(1)#USB(3)";
    private const string PortB = "PCIROOT(0)#USB(1)#USB(4)";

    private static DeviceInfo FullDevice(
        string id = "app-a",
        ushort? vid = 0x10C4,
        ushort? pid = 0x8A7E,
        string? location = PortA,
        string? serial = "SERIAL-A") => new()
    {
        Id = id,
        VendorId = vid is { } v ? new HardwareId(v) : null,
        ProductId = pid is { } p ? new HardwareId(p) : null,
        LocationPath = location,
        SerialNumber = serial,
    };

    // ── IdentityFilterFor ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void IdentityFilterFor_returns_null_when_vendor_id_is_missing()
    {
        Assert.Null(BootloaderEntryOrchestrator.IdentityFilterFor(FullDevice(vid: null)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IdentityFilterFor_returns_null_when_location_path_is_missing_or_whitespace(string? location)
    {
        Assert.Null(BootloaderEntryOrchestrator.IdentityFilterFor(FullDevice(location: location)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IdentityFilterFor_returns_null_when_serial_number_is_missing_or_whitespace(string? serial)
    {
        Assert.Null(BootloaderEntryOrchestrator.IdentityFilterFor(FullDevice(serial: serial)));
    }

    [Fact]
    public void IdentityFilterFor_matches_same_vid_pid_port_and_serial_ignoring_id_and_case()
    {
        var original = FullDevice();
        var filter = BootloaderEntryOrchestrator.IdentityFilterFor(original);

        Assert.NotNull(filter);
        Assert.True(filter!.Matches(original));
        Assert.True(filter.Matches(FullDevice(
            id: "APP-A-REENUMERATED",
            location: PortA.ToLowerInvariant(),
            serial: "serial-a")));
    }

    [Fact]
    public void IdentityFilterFor_rejects_mismatch_on_any_identity_field()
    {
        var filter = BootloaderEntryOrchestrator.IdentityFilterFor(FullDevice());
        Assert.NotNull(filter);

        Assert.False(filter!.Matches(FullDevice(location: PortB)));
        Assert.False(filter.Matches(FullDevice(serial: "SERIAL-B")));
        Assert.False(filter.Matches(FullDevice(vid: 0x0483)));
        Assert.False(filter.Matches(FullDevice(pid: 0xEAC9)));
        Assert.False(filter.Matches(FullDevice(location: null)));
        Assert.False(filter.Matches(FullDevice(serial: null)));
    }

    [Fact]
    public void IdentityFilterFor_allows_missing_product_id_on_source_device()
    {
        var filter = BootloaderEntryOrchestrator.IdentityFilterFor(FullDevice(pid: null));
        Assert.NotNull(filter);

        Assert.True(filter!.Matches(FullDevice(pid: 0x8A7E)));
        Assert.True(filter.Matches(FullDevice(pid: 0xEAC9)));
        Assert.False(filter.Matches(FullDevice(vid: 0x0483, pid: 0x8A7E)));
        Assert.False(filter.Matches(FullDevice(location: PortB)));
        Assert.False(filter.Matches(FullDevice(serial: "SERIAL-B")));
    }

    // ── WithApplicationFilter ───────────────────────────────────────────────────────────────────

    [Fact]
    public void WithApplicationFilter_preserves_caller_supplied_filter_verbatim()
    {
        var custom = new DeviceFilter().WithUsbId("0483", "DF11");
        var options = new BootloaderEntryOptions { ApplicationFilter = custom };

        var effective = BootloaderEntryOrchestrator.WithApplicationFilter(options, FullDevice(vid: null));

        Assert.Same(custom, effective.ApplicationFilter);
    }

    [Fact]
    public void WithApplicationFilter_derives_identity_filter_when_full_identity_is_present()
    {
        var original = FullDevice();
        var sibling = FullDevice(id: "app-b", location: PortB, serial: "SERIAL-B");
        var swapped = FullDevice(id: "app-c", location: PortA, serial: "SERIAL-C");
        var moved = FullDevice(id: "app-d", location: PortB, serial: "SERIAL-A");

        var effective = BootloaderEntryOrchestrator.WithApplicationFilter(new BootloaderEntryOptions(), original);

        Assert.NotNull(effective.ApplicationFilter);
        Assert.True(effective.ApplicationFilter!.Matches(original));
        Assert.False(effective.ApplicationFilter.Matches(sibling));
        Assert.False(effective.ApplicationFilter.Matches(swapped));
        Assert.False(effective.ApplicationFilter.Matches(moved));
    }

    [Theory]
    [InlineData(null, "SERIAL-A")]
    [InlineData(PortA, null)]
    [InlineData("   ", "SERIAL-A")]
    [InlineData(PortA, "   ")]
    [InlineData(null, null)]
    public void WithApplicationFilter_falls_back_to_usb_id_only_when_identity_is_incomplete(
        string? location, string? serial)
    {
        var device = FullDevice(location: location, serial: serial);

        var effective = BootloaderEntryOrchestrator.WithApplicationFilter(new BootloaderEntryOptions(), device);

        Assert.NotNull(effective.ApplicationFilter);
        Assert.True(effective.ApplicationFilter!.Matches(FullDevice(id: "other", location: PortB, serial: "OTHER")));
        Assert.False(effective.ApplicationFilter.Matches(FullDevice(vid: 0x0483, pid: 0x8A7E)));
        Assert.False(effective.ApplicationFilter.Matches(FullDevice(pid: 0xEAC9)));
    }

    [Fact]
    public void WithApplicationFilter_throws_when_no_filter_and_no_vendor_id()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            BootloaderEntryOrchestrator.WithApplicationFilter(new BootloaderEntryOptions(), FullDevice(vid: null)));

        Assert.Contains("VendorId", ex.Message);
    }
}

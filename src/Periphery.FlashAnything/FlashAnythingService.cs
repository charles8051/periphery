// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Periphery.Bootloader;
using Periphery.Firmware;
using Periphery.FlashAnything.Core;

namespace Periphery.FlashAnything;

/// <summary>
/// The imperative shell: owns device discovery and the <see cref="BootloaderRegistry"/>,
/// dispatches <see cref="AppIntent"/>s, drives the bootloader contract, and emits
/// <see cref="AppEvent"/>s that the pure <see cref="AppReducer"/> folds into
/// <see cref="State"/> — the value both front-ends render.
/// </summary>
/// <remarks>
/// <para>This establishes the orchestration patterns the whole app follows:</para>
/// <list type="number">
///   <item><b>Discovery</b> (<see cref="RefreshAsync"/>): a watcher-driven push model - a
///   <see cref="MultiDeviceTracker"/> over a flashable-device filter coalesces OS events into a
///   per-device child tracker whose state stream drives detect/remove (autoflash spec Decision 1).</item>
///   <item><b>Flash one</b> (the per-target pattern): open → identify → flash
///   (progress → events) → leave, error-isolated, terminating in a
///   <see cref="AppEvent.FlashFinished"/>.</item>
///   <item><b>Fan-out</b> (<see cref="FlashAllAsync"/>): flash every matched target concurrently
///   (bounded by the configured flash concurrency), isolating per-target failures and aggregating
///   into a <see cref="FleetFlashSummary"/>.</item>
/// </list>
/// <para>Protocol cores behind the contract (Periphery.Bootloader.Stm32.Usb, .Efm8.Usb, ...) ride
/// the same contract, so with no providers registered the watcher's flashable-device filter matches
/// nothing. The watcher is injectable (built over fake device providers) so the whole flow is
/// unit-testable without hardware. Dispatch is expected to be serial (one front-end loop).</para>
/// </remarks>
public sealed class FlashAnythingService : IAsyncDisposable
{
    private readonly BootloaderRegistry _registry;
    private readonly BootloaderEntryRegistry _entries;        // app-mode devices an entry can reboot (ADR-0063 DEC-004)
    private readonly BootloaderEntryOptions _entryOptions;    // reboot-into-bootloader tunables (timeouts, correlation) for every app-mode flash
    private readonly FirmwareConverterRegistry _converters;   // bridges a loaded format to one a programmer accepts
    private readonly DeviceWatcher _watcher;
    private readonly MultiDeviceTracker _tracker;
    private readonly IDisposable _trackerSub;
    private readonly ILogger _logger;
    // Device ids are compared case-insensitively: Windows re-enumerates the same USB device with
    // different casing across a reset (e.g. app 8A7E \IMNUZ6YW -> bootloader-returned \imnuz6yw), and a
    // case-sensitive key treats the returned board as a NEW device — which double-flashes it under
    // autoflash (flashed once as \IMNUZ6YW, then again as \imnuz6yw before the dedupe finally matches).
    //
    // These collections take NO explicit comparer on purpose. The invariant lives in DeviceId's own
    // Equals/GetHashCode (StringComparison.OrdinalIgnoreCase, pinned by Periphery.Tests'
    // DeviceIdTests.Equals_DifferentCasing_ReturnsTrue / GetHashCode_DiffersOnlyByCasing_SameHash /
    // Dictionary_KeyedByDeviceId_IsCaseInsensitive), so it cannot be forgotten at one construction
    // site the way a per-collection StringComparer.OrdinalIgnoreCase argument can — which is exactly
    // how AutoflashPolicy.Decide's already-flashed set came to depend on caller discipline.
    private readonly Dictionary<DeviceId, DeviceInfo> _devices = new();
    private FlashSessionState _session = FlashSessionState.Initial; // pure coordination state, guarded by _gate
    private readonly object _gate = new();     // guards _devices, _session, _payload, _rawContent, _probeLoops, _probeGates, _familyGates, and the _state swap
    private readonly object _emitGate = new();  // serializes Emit (fold + notify) for in-order delivery; lock order is always _emitGate -> _gate
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private bool _started;

    // Per-family one-at-a-time gates for no-serial families. Every EFM8 device in its bootloader
    // enumerates as the shared id 0x10C4:0xEAC9 — there is no serial to tell two apart. Flashing two
    // such boards concurrently through the app-mode reboot path corrupts deterministically (a garbage
    // 0x90 reply to a 0x33 write): established on hardware as a *physical* current-collision on the
    // shared USB bus by a stagger dose-response (single board fine; two overlapping fail; separating
    // them in time fixes it), NOT a software id/correlation defect. So a no-serial family must flash
    // strictly one board at a time even though _maxFlashConcurrency would run several — ADR-0063
    // DEC-005 ("one device at a time") and the autoflash spec's Safety rule 4. Serial-bearing families
    // (STM32 DFU / BySerial) keep flashing concurrently. Instance-scoped shell state (not static, not
    // an env var), created on demand and shared by every app-mode flash of that family; guarded by _gate.
    // Never disposed: SemaphoreSlim allocates no OS handle unless AvailableWaitHandle is read, and
    // keeping gates alive prevents ObjectDisposedException for active or racing waiters.
    private readonly Dictionary<string, SemaphoreSlim> _familyGates = new(StringComparer.Ordinal);

    /// <summary>Default cap on how many boards flash at once. Bounded by USB power/bandwidth on a shared hub, not CPU.</summary>
    public const int DefaultMaxFlashConcurrency = 4;
    private readonly int _maxFlashConcurrency;

    /// <summary>
    /// The effective cap on how many boards flash simultaneously (autoflash and
    /// <see cref="FlashAllAsync"/>). A composition may pin this low as a deliberate posture — e.g. the
    /// Treehopper flasher exposes an opt-out that forces it to 1 (serialize), though it flashes
    /// concurrently by default.
    /// </summary>
    public int MaxFlashConcurrency => _maxFlashConcurrency;

    // Autoflash: a multi-reader queue drains to a bounded pool of flash workers (up to
    // _maxFlashConcurrency boards flash at once). Coordination state (arm generation, dedupe, queued
    // vs flashing sets, repeat deferral) lives in FlashSessionCore; each queue item carries the
    // ArmGeneration that produced it so stale items from a prior session are rejected cleanly.
    private readonly Channel<(DeviceId Id, string? Label, int ArmGeneration)> _autoflashQueue =
        Channel.CreateUnbounded<(DeviceId Id, string? Label, int ArmGeneration)>(new() { SingleReader = false, SingleWriter = false });
    private readonly CancellationTokenSource _cts = new();

    // Active shell handles for probe loops started since the last StopProbeLoopsAsync. Guarded by _gate.
    // Ownership of bridge bindings and probe generations lives in FlashSessionCore; only StopProbeLoopsAsync
    // cancels, awaits, and disposes these handles' CancellationTokenSources.
    private readonly List<ProbeLoopHandle> _probeLoops = new();

    // One gate per bound bridge: a serial port is an exclusive open, so a probe cycle and a flash
    // on the same fixture must not overlap (ADR-0062 section 1). Guarded by _gate.
    // Never disposed: SemaphoreSlim allocates no OS handle unless AvailableWaitHandle is read, and
    // keeping gates alive prevents ObjectDisposedException when a flash awaits/releases across loop teardown.
    private readonly Dictionary<BridgeIdentity, SemaphoreSlim> _probeGates = new();

    /// <summary>Shell lifetime handle for one running probe loop.</summary>
    private sealed class ProbeLoopHandle(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    /// <summary>Interval between probes on a live row. Overridable for tests.</summary>
    internal TimeSpan ProbeCadence { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Interval once a row has stalled — a fixture that has been sitting empty.</summary>
    internal TimeSpan StalledProbeCadence { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The clock the probe loops wait on between cycles. Tests pass a fake they advance (ADR-0089).</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    private readonly Task[] _autoflashWorkers;

    private FirmwarePayload? _payload;  // the parsed firmware payload, loaded once and flashed many; guarded by _gate
    private byte[]? _rawContent;        // the loaded file's raw bytes, kept so a converter can re-derive a target's format; guarded by _gate

    /// <summary>
    /// Creates the service over a registry of flasher providers and a <see cref="DeviceWatcher"/>
    /// (defaults to <see cref="Devices.Watch"/>; tests inject one built over fake providers). The
    /// watcher is filtered to devices some provider can flash; the service owns its lifecycle.
    /// </summary>
    /// <param name="registry">The flasher providers to match discovered devices against.</param>
    /// <param name="watcher">Device discovery source; defaults to the real OS watcher (tests inject a fake).</param>
    /// <param name="maxFlashConcurrency">
    /// How many boards may flash simultaneously (autoflash and <see cref="FlashAllAsync"/>); the
    /// bound is USB power/bandwidth on a shared hub, not CPU. Defaults to
    /// <see cref="DefaultMaxFlashConcurrency"/>; must be at least 1.
    /// </param>
    /// <param name="logger">
    /// Optional sink for the discovery/flash trace (off by default). A front-end wires this to a
    /// file for the debug loop; it complements Periphery's own watcher/provider logs.
    /// </param>
    /// <param name="entries">Bootloader entries: how an app-mode device is rebooted into its bootloader (DEC-004).</param>
    /// <param name="converters">Firmware converters bridging a loaded format to one a programmer accepts.</param>
    /// <param name="entryOptions">
    /// Tunables for the app-mode reboot orchestration — most usefully
    /// <see cref="BootloaderEntryOptions.BootloaderTimeout"/>, how long to wait for a rebooted board's
    /// bootloader to re-enumerate. Defaults to <see cref="BootloaderEntryOptions"/>'s own defaults
    /// (15s); a slow or marginal board needs more, and a front-end exposes it as a flag.
    /// </param>
    public FlashAnythingService(
        BootloaderRegistry registry, DeviceWatcher? watcher = null,
        int maxFlashConcurrency = DefaultMaxFlashConcurrency, ILogger? logger = null,
        BootloaderEntryRegistry? entries = null, FirmwareConverterRegistry? converters = null,
        BootloaderEntryOptions? entryOptions = null)
    {
        if (maxFlashConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxFlashConcurrency), "must flash at least one board at a time.");
        _registry = registry;
        _entries = entries ?? new BootloaderEntryRegistry();
        _entryOptions = entryOptions ?? new BootloaderEntryOptions();
        _converters = converters ?? new FirmwareConverterRegistry();
        _watcher = watcher ?? Devices.Watch();
        _maxFlashConcurrency = maxFlashConcurrency;
        _logger = logger ?? NullLogger.Instance;
        // Detection is push via a MultiDeviceTracker over the flashable filter (autoflash spec
        // Decision 1). The group folds appeared + activated + property-changed into a per-device
        // child tracker, so a device is recognized regardless of which raw OS event first carried
        // its full id - a DFU board's interface can arrive before its instance is readable - and it
        // survives the disconnect/reconnect of a reset. Its state stream drives detect/remove.
        // Match a device some provider can flash (already a bootloader) OR some entry can reboot into
        // one (running its application). The latter widens discovery to app-mode targets (DEC-004).
        _tracker = _watcher.AddMultiTracker(
            f => f.Where(d => _registry.Match(d) is not null || _entries.Match(d) is not null), "flashable");
        _trackerSub = _tracker.Subscribe(new TrackerObserver(this));
        // A bounded pool of identical workers drains the shared queue; the pool size is the cap on
        // how many boards flash at once. An idle worker simply blocks on the queue (cheap).
        _autoflashWorkers = new Task[maxFlashConcurrency];
        for (int i = 0; i < maxFlashConcurrency; i++)
            _autoflashWorkers[i] = Task.Run(() => RunAutoflashQueueAsync(_cts.Token));
    }

    /// <summary>
    /// Whether arming this family requires a fixture to be bound first. True for probe-identified
    /// families: their bridge's VID/PID names the bridge, never the part behind it, so autoflash
    /// has no way to know which fixture the operator meant (adr.md Decision 8). A front-end uses
    /// this to require a port before it offers to arm, rather than letting the arm be refused.
    /// </summary>
    public bool FamilyNeedsPort(string family) => IsProbeFamily(family);

    /// <summary>The registered provider + entry family names (for a front-end autoflash family picker).</summary>
    public IReadOnlyList<string> KnownFamilies =>
        _registry.Providers.Select(p => p.Name)
            .Concat(_entries.Entries.Select(e => e.Name))
            .Distinct()
            .ToList();

    private volatile AppState _state = AppState.Empty;

    /// <summary>The latest folded state.</summary>
    public AppState State => _state;

    /// <summary>How many autoflash workers drain the queue.</summary>
    internal int AutoflashWorkerCount => _autoflashWorkers.Length;

    /// <summary>How many bound bridge probe loops are currently active.</summary>
    internal int ProbeLoopCount { get { lock (_gate) return _session.BoundBridges.Count; } }

    /// <summary>Raised after each event is folded — front-ends re-render on this.</summary>
    public event Action<AppState>? StateChanged;

    /// <summary>Folds an event into <see cref="State"/> and notifies. The only state mutator.</summary>
    private void Emit(AppEvent e)
    {
        // _emitGate serializes the whole fold-then-notify, so under concurrent flashing two threads
        // can't interleave and deliver an older snapshot after a newer one. The data lock (_gate) is
        // held only for the fold; subscriber handlers run outside it. Lock order is always
        // _emitGate -> _gate, and Emit is never called while _gate is held, so the pair can't deadlock.
        lock (_emitGate)
        {
            AppState next;
            lock (_gate) { next = AppReducer.Reduce(_state, e); _state = next; }
            StateChanged?.Invoke(next);
        }
    }

    /// <summary>Atomically updates <see cref="_session"/> and folds <paramref name="e"/> into <see cref="State"/>.</summary>
    private TResult EmitWithSession<TResult>(AppEvent e, Func<FlashSessionState, (FlashSessionState State, TResult Result)> updateSession)
    {
        lock (_emitGate)
        {
            AppState next;
            TResult result;
            lock (_gate)
            {
                (_session, result) = updateSession(_session);
                next = AppReducer.Reduce(_state, e);
                _state = next;
            }
            StateChanged?.Invoke(next);
            return result;
        }
    }

    /// <summary>Folds and notifies <paramref name="e"/> only when <paramref name="armGeneration"/> is still the active armed session.</summary>
    private void EmitIfCurrentArm(int armGeneration, AppEvent e)
    {
        lock (_emitGate)
        {
            AppState next;
            lock (_gate)
            {
                if (!FlashSessionCore.CanRecordAutoflashOutcome(_session, armGeneration))
                    return;
                next = AppReducer.Reduce(_state, e);
                _state = next;
            }
            StateChanged?.Invoke(next);
        }
    }

    /// <summary>Front-end entry point: execute a user intent.</summary>
    public async Task DispatchAsync(AppIntent intent, CancellationToken ct = default)
    {
        switch (intent)
        {
            case AppIntent.Refresh:
                await RefreshAsync(ct).ConfigureAwait(false);
                break;
            case AppIntent.SelectTarget s:
                Emit(new AppEvent.SelectionChanged(s.Id));
                break;
            case AppIntent.LoadFirmware lf:
                await LoadFirmwareAsync(lf.Path, lf.BinBaseAddress, ct).ConfigureAwait(false);
                break;
            case AppIntent.Flash f:
                await FlashOneAsync(f.Id, FlashOptions.Default, ct).ConfigureAwait(false);
                break;
            case AppIntent.FlashAll:
                await FlashAllAsync(ct: ct).ConfigureAwait(false);
                break;
            case AppIntent.ArmAutoflash arm:
                await ArmAutoflashAsync(arm).ConfigureAwait(false);
                break;
            case AppIntent.DisarmAutoflash:
                await DisarmAutoflashAsync().ConfigureAwait(false);
                break;
        }
    }

    // ── Discovery ──────────────────────────────────────────────────────────

    /// <summary>
    /// Starts watcher-driven discovery (idempotent). Starting the watcher fires
    /// <see cref="AppEvent.TargetDetected"/> for every present flashable device (the Start
    /// snapshot), then keeps the target list current from live hotplug; a manual call after the
    /// first start is a no-op (the watcher is already live). The OS-event handlers cache each
    /// <see cref="DeviceInfo"/> for opening and reconcile the target list.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_started) return;
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started) return;
            _logger.LogInformation("Discovery: starting watcher (initial snapshot of present devices).");
            await _watcher.StartAsync(ct).ConfigureAwait(false);
            _started = true;
            _logger.LogInformation(
                "Discovery: watcher started; {Count} flashable target(s) in the initial snapshot.",
                State.Targets.Length);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // The GUI starts discovery fire-and-forget, so without this the snapshot failure is
            // invisible: present devices simply never appear, while hotplug still works (the monitor
            // is subscribed before the snapshot runs). Log, then rethrow — the contract is unchanged.
            _logger.LogError(ex,
                "Discovery: watcher start / initial snapshot FAILED. Present devices will be missed until a hotplug event.");
            throw;
        }
        finally { _startGate.Release(); }
    }

    // Driven by the MultiDeviceTracker's state stream (thread-pool threads). A present/active child
    // is a detected target; an absence triggers a reconcile against the group's children (an absent
    // state carries no DeviceInfo, so we diff the cached set against children no longer present).
    private void OnTrackerState(DeviceTrackerState state)
    {
        if (state.Device is { } device && state.ActivityStatus != DeviceActivityStatus.Absent)
        {
            // A device an in-flight app-mode flash has claimed (the bootloader it rebooted into) is
            // driven by that orchestration's own tracker subscription; don't surface it as a separate
            // target or autoflash it (ADR-0063 slice 4: no transient target, no double-flash).
            if (IsClaimed(device))
            {
                _logger.LogDebug("Discovery: {Id} is claimed by an in-flight app-mode flash; not surfacing it as a separate target.", device.Id);
                return;
            }

            // A flashable target is a device a provider can flash (already a bootloader) or an entry
            // can reboot into one (running its application). Bootloader mode wins if both match.
            string family;
            IdentificationMode identification;
            DeviceMode mode;
            BridgeIdentity? bridge = null;
            if (_registry.Match(device) is { } provider)
            {
                (family, identification, mode) = (provider.Name, provider.Identification, DeviceMode.Bootloader);

                // Only probe families need one. A passive target identifies itself, so binding it
                // to a bridge would add a constraint that buys nothing.
                if (provider.Identification != IdentificationMode.Passive)
                {
                    if (BridgeIdentity.TryFrom(device, out var identified, out string? why))
                        bridge = identified;
                    else
                        _logger.LogDebug(
                            "Discovery: {Id} is probe-identified but its bridge cannot be bound: {Why}", device.Id, why);
                }
            }
            else if (_entries.Match(device) is { } entry)
                // An app device is identified passively by its USB VID/PID, so it is autoflash-eligible.
                (family, identification, mode) = (entry.Name, IdentificationMode.Passive, DeviceMode.Application);
            else
            {
                _logger.LogDebug("Discovery: tracker state for {Id} (status={Status}) matched no provider or entry; ignoring.",
                    device.Id, state.ActivityStatus);
                return;
            }
            bool isNew;
            bool armedOnBridge;
            lock (_gate)
            {
                isNew = !_devices.ContainsKey(device.Id);
                _devices[device.Id] = device;
                armedOnBridge = bridge is { } b && FlashSessionCore.IsArmedOnBridge(_session, b);
            }

            // Detection ownership (adr.md Decision 9). While a probe family is armed on this
            // bridge, the loop is the only thing that may say a target is present — it is the only
            // thing that has actually asked. Letting the watcher emit as well would produce two
            // detections for one physical target, and MaybeAutoflash fires on the first: a double
            // flash, a flash dispatched before the probe established there is an STM32 there at
            // all, or two opens of one port.
            if (armedOnBridge)
            {
                _logger.LogDebug("Discovery: {Id} is on bound bridge {Bridge}; its probe loop owns detection.", device.Id, bridge);
                return;
            }
            _logger.LogInformation("Discovery: detected {Kind} {Mode} target {Id} '{Name}' [{Family}] status={Status}.",
                isNew ? "new" : "existing", mode, device.Id, DisplayName(device), family, state.ActivityStatus);
            Emit(new AppEvent.TargetDetected(
                device.Id, DisplayName(device), family, identification, mode, bridge, device.PortName));
            // Autoflash fires on activity, never on presence (ADR-0088 D1): a devnode in the tree
            // whose driver has not started cannot be opened, and a wasted open eats the recovery
            // budget on healthy hardware. The presence tick still surfaces the target above (D2,
            // inventory). MaybeAutoflash dedupes within the armed session (_flashedThisSession), so
            // firing it on each Active tick still flashes at most once, and a device that
            // deactivates and reactivates while present re-evaluates against that one gate.
            if (state.IsActive) MaybeAutoflash(device.Id);
        }
        else
        {
            ReconcileRemovals();
        }
    }

    private void ReconcileRemovals()
    {
        List<DeviceId> gone = new();
        lock (_gate)
        {
            foreach (var id in _devices.Keys)
            {
                // A target mid-flash is never removed: an application-mode device disappears by design
                // while it reboots into its bootloader, and its row must persist through the flash.
                if (FlashSessionCore.ShouldRetainDuringRemoval(_session, id)) continue;
                if (!_tracker.Trackers.TryGetValue(id, out var child) || !child.IsPresent)
                    gone.Add(id);
            }
            foreach (var id in gone) _devices.Remove(id);
        }
        foreach (var id in gone)
        {
            _logger.LogInformation("Discovery: target {Id} removed (no longer present).", id);
            Emit(new AppEvent.TargetRemoved(id));
        }
    }

    // ── Firmware ───────────────────────────────────────────────────────────

    /// <summary>
    /// Loads (parses, once) the firmware image at <paramref name="path"/> so subsequent
    /// flashes reuse it. The format is detected from the extension and verified against the
    /// content (<see cref="FirmwareImage.Load"/>); <paramref name="binBaseAddress"/> places a
    /// raw <c>.bin</c> and is ignored for Intel HEX. A load failure clears any prior image and
    /// surfaces the real reason via <see cref="AppEvent.FirmwareLoadFailed"/> (visible to both
    /// front-ends), instead of a misleading "no firmware loaded" later at flash time.
    /// </summary>
    public async Task LoadFirmwareAsync(string path, uint binBaseAddress = 0x08000000, CancellationToken ct = default)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var payload = FirmwarePayload.Load(bytes, path, binBaseAddress);
            lock (_gate) { _payload = payload; _rawContent = bytes; }
            Emit(new AppEvent.FirmwareLoaded(new FirmwareSelection(path, Path.GetFileName(path), payload.ByteLength)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            lock (_gate) { _payload = null; _rawContent = null; }
            Emit(new AppEvent.FirmwareLoadFailed($"Failed to load '{Path.GetFileName(path)}': {ex.Message}"));
        }
    }

    // ── Flashing ───────────────────────────────────────────────────────────

    /// <summary>
    /// Flashes the loaded firmware to every detected target, isolating per-target failures.
    /// Returns a summary; no-ops (returns all-skipped) when no firmware is loaded.
    /// </summary>
    public async Task<FleetFlashSummary> FlashAllAsync(FlashOptions? options = null, CancellationToken ct = default)
    {
        if (CurrentPayload() is null)
            return new FleetFlashSummary(0, 0, State.Targets.Length);

        var opts = options ?? FlashOptions.Default;
        var ids = State.Targets.Select(t => t.Id).ToList(); // snapshot ids; Emit mutates State
        int ok = 0, failed = 0, skipped = 0;
        // Flash up to _maxFlashConcurrency boards at once. Per-target failures are isolated inside
        // FlashOneAsync (only cancellation throws out, aborting the fleet); the counters are folded
        // atomically since the body runs on several threads.
        await Parallel.ForEachAsync(
            ids,
            new ParallelOptions { MaxDegreeOfParallelism = _maxFlashConcurrency, CancellationToken = ct },
            async (id, token) =>
            {
                var (outcome, _, _) = await FlashOneAsync(id, opts, ct).ConfigureAwait(false);
                switch (outcome)
                {
                    case FlashOutcome.Succeeded: Interlocked.Increment(ref ok); break;
                    case FlashOutcome.Failed: Interlocked.Increment(ref failed); break;
                    default: Interlocked.Increment(ref skipped); break;
                }
            }).ConfigureAwait(false);
        return new FleetFlashSummary(ok, failed, skipped);
    }

    /// <summary>Flashes the loaded firmware to one target with the given options; true on success.</summary>
    public async Task<bool> FlashAsync(DeviceId id, FlashOptions? options = null, CancellationToken ct = default)
        => (await FlashOneAsync(id, options ?? FlashOptions.Default, ct).ConfigureAwait(false)).Outcome == FlashOutcome.Succeeded;

    private async Task<(FlashOutcome Outcome, string? Detail, bool RecordOutcome)> FlashOneAsync(
        DeviceId id, FlashOptions options, CancellationToken ct,
        int? armGeneration = null, Action? onQueueConsumed = null)
    {
        // A bound probe fixture is probed on a cadence while it is armed, and a serial port is an
        // exclusive open. Hold the bridge gate for the whole flash so the next probe cycle waits
        // rather than colliding with it (adr.md Decision 11). Gates are never disposed, so waiting
        // and releasing across probe-loop teardown cannot throw ObjectDisposedException.
        if (GateFor(id) is { } bridgeGate)
        {
            await bridgeGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await FlashOneCoreAsync(id, options, armGeneration, onQueueConsumed, ct).ConfigureAwait(false); }
            finally { bridgeGate.Release(); }
        }

        return await FlashOneCoreAsync(id, options, armGeneration, onQueueConsumed, ct).ConfigureAwait(false);
    }

    private async Task<(FlashOutcome Outcome, string? Detail, bool RecordOutcome)> FlashOneCoreAsync(
        DeviceId id, FlashOptions options, int? armGeneration, Action? onQueueConsumed, CancellationToken ct)
    {
        if (armGeneration is { } gen)
        {
            bool stillCurrent;
            lock (_gate) stillCurrent = FlashSessionCore.CanRecordAutoflashOutcome(_session, gen);
            if (!stillCurrent)
                return (FlashOutcome.Skipped, null, false);
        }

        if (_state.Find(id) is not { } target)
            return (FlashOutcome.Skipped, null, armGeneration is not null);

        if (CurrentPayload() is null)
        {
            Emit(new AppEvent.OperationFailed(id, "No firmware loaded."));
            return (FlashOutcome.Skipped, "No firmware loaded.", armGeneration is not null);
        }
        if (GetDevice(id) is not { } device)
        {
            Emit(new AppEvent.OperationFailed(id, "Target is no longer connected."));
            return (FlashOutcome.Skipped, "Target is no longer connected.", armGeneration is not null);
        }

        // Atomically check exclusivity against FlashingNow (preventing manual + autoflash double-flash)
        // and transition autoflash items from QueuedAutoflash into FlashingNow.
        FlashBeginDecision begin;
        lock (_gate)
        {
            (_session, begin) = FlashSessionCore.TryBeginFlash(_session, id, armGeneration);
            if (armGeneration is not null)
                onQueueConsumed?.Invoke();
        }

        switch (begin)
        {
            case FlashBeginDecision.Stale:
                return (FlashOutcome.Skipped, null, false);
            case FlashBeginDecision.AlreadyFlashing:
                _logger.LogInformation("Flash {Id}: skipped because a flash is already in progress for this target.", id);
                return (FlashOutcome.Skipped, "Target is already being flashed.", armGeneration is not null);
        }

        FlashOutcome outcome;
        bool recordOutcome;
        try
        {
            outcome = target.Mode == DeviceMode.Application
                ? await FlashApplicationAsync(id, device, options, ct).ConfigureAwait(false)
                : await FlashBootloaderAsync(id, device, options, ct).ConfigureAwait(false);
        }
        finally
        {
            EndFlashResult ended;
            lock (_gate)
            {
                (_session, ended) = FlashSessionCore.EndFlash(_session, id, armGeneration);
            }
            recordOutcome = ended.RecordAutoflashOutcome;
            if (ended.ReopenedForRepeat)
                _logger.LogInformation("Autoflash: {Id} left the fixture during its flash; it may flash again (--repeat).", id);
        }
        return (outcome, null, recordOutcome);
    }

    // Flash a device already in its bootloader: open its programmer and run the shared flash body.
    // No automatic post-flash verification here (entry.CanVerify's re-entry needs an IBootloaderEntry
    // to get back INTO the bootloader after a leave, which a device already sitting in one — with no
    // app-mode identity or entry resolved for it at all — has no equivalent of). Scoped to the
    // app-mode path below, which is what periphery#246 actually surfaced.
    private async Task<FlashOutcome> FlashBootloaderAsync(DeviceId id, DeviceInfo device, FlashOptions options, CancellationToken ct)
    {
        if (_registry.Match(device) is not { } provider)
        {
            Emit(new AppEvent.OperationFailed(id, "No bootloader provider for this device."));
            return FlashOutcome.Skipped;
        }
        try
        {
            await using var programmer = await provider.OpenAsync(device, ct).ConfigureAwait(false);
            var (result, _) = await RunProgrammerAsync(id, programmer, options, ct).ConfigureAwait(false);
            return result.Success ? FlashOutcome.Succeeded : FlashOutcome.Failed;
        }
        catch (OperationCanceledException) { throw; } // cancellation is not a per-target failure; abort the fleet
        catch (Exception ex)
        {
            Emit(new AppEvent.FlashFinished(id, FlashResult.Fail(ex)));
            return FlashOutcome.Failed;
        }
    }

    // Flash an application-mode device: run the shared orchestration (reboot -> wait -> safety gate ->
    // flash). The phase callback surfaces the Entering / WaitingForBootloader stages on this row; the
    // flash callback opens the re-enumerated bootloader's programmer and runs the same flash body,
    // emitting the flash events on this id. No app-return wait — discovery re-detects the returned app.
    private async Task<FlashOutcome> FlashApplicationAsync(DeviceId id, DeviceInfo device, FlashOptions options, CancellationToken ct)
    {
        if (_entries.Match(device) is not { } entry)
        {
            Emit(new AppEvent.OperationFailed(id, "No bootloader entry for this application device."));
            return FlashOutcome.Skipped;
        }

        // Serialize no-serial families: only one board of a shared-id family may be in its reboot →
        // correlate → flash window at a time (see _familyGates). Gating the whole window — not just the
        // write — is what prevents two boards being live on the shared bus together. A serial-bearing
        // family gets no gate (null) and flashes concurrently.
        var serializationGate = SerializationGateFor(entry.Name);
        if (serializationGate is not null)
            await serializationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RebootAndFlashApplicationAsync(id, device, entry, options, ct).ConfigureAwait(false);
        }
        finally
        {
            serializationGate?.Release();
        }
    }

    // The reboot → wait-for-bootloader → safety-gate → flash body for one app-mode device, run under
    // the family serialization gate (when the family is no-serial) by FlashApplicationAsync.
    private async Task<FlashOutcome> RebootAndFlashApplicationAsync(
        DeviceId id, DeviceInfo device, IBootloaderEntry entry, FlashOptions options, CancellationToken ct)
    {
        var phase = new SyncProgress<BootloaderEntryPhase>(p => Emit(p == BootloaderEntryPhase.Entering
            ? new AppEvent.EnteringBootloader(id)
            : new AppEvent.WaitingForBootloader(id)));
        // Claim the bootloader this entry reboots into for the whole flash, so its transient
        // appearance is neither surfaced as a separate target nor autoflashed.
        long claimToken;
        lock (_gate) (_session, claimToken) = FlashSessionCore.ClaimBootloader(_session, entry.ExpectedBootloader);
        try
        {
            // Captured across flash attempts by the closure below: RunWithVerificationAsync's verify
            // callback needs the SAME, possibly-converted payload the device actually just received,
            // not the originally loaded one - and a retry re-flashes, so this must reflect whichever
            // attempt most recently ran, not just the first.
            FirmwarePayload? lastPayload = null;
            Func<DeviceInfo, CancellationToken, Task<FlashResult>> flash = async (bootDevice, token) =>
            {
                if (_registry.Match(bootDevice) is not { } provider)
                    return FlashResult.Fail($"No bootloader provider for the re-enumerated device {bootDevice.Id}.");
                await using var programmer = await provider.OpenAsync(bootDevice, token).ConfigureAwait(false);
                // Under entry.CanVerify, defer FlashFinished until the independent verification
                // completes so the UI never sees a premature Verified: false or stale success message.
                var (result, payload) = await RunProgrammerAsync(
                    id, programmer, options, token, emitFinished: !entry.CanVerify).ConfigureAwait(false);
                lastPayload = payload;
                return result;
            };

            FlashResult finalResult;
            if (entry.CanVerify)
            {
                // periphery#246: this family's flasher has no in-session read-back proof, so
                // independently confirm the write in a genuinely separate, later bootloader session
                // and retry automatically on a mismatch - the durable fix, not an operator's manual
                // "run verify after flash" discipline.
                var verified = await BootloaderEntryOrchestrator.RunWithVerificationAsync<FlashResult>(
                    entry,
                    device,
                    flash,
                    verify: (bootDevice, token) => entry.VerifyAsync(bootDevice, lastPayload!, token),
                    flashSucceeded: static r => r.Success,
                    options: _entryOptions,
                    phase: phase,
                    waitSource: f => new TrackerDeviceWaitSource(_tracker, f),
                    ct: ct).ConfigureAwait(false);

                // verified.Verified, not just verified.FlashResult.Success, decides the outcome - a
                // persistent mismatch across every retry must be reported as a failure, not silently
                // accepted because the underlying write's own (unverified) ack happened to say OK.
                finalResult = verified.Verified
                    ? verified.FlashResult with { Verified = true }
                    : new FlashResult(
                        Success: false,
                        BytesWritten: verified.FlashResult.BytesWritten,
                        Verified: false,
                        Error: verified.FlashResult.Success
                            ? "The write appeared to succeed, but an independent, later "
                              + "bootloader-session check could not confirm it landed (or the board "
                              + "never confirmed returning to its application) after every retry attempt."
                            : verified.FlashResult.Error);

                // Emit the single, independently-confirmed final result.
                Emit(new AppEvent.FlashFinished(id, finalResult));
            }
            else
            {
                var outcome = await BootloaderEntryOrchestrator.RunAsync<FlashResult>(
                    entry,
                    device,
                    flash,
                    options: _entryOptions,
                    flashSucceeded: static r => r.Success,
                    phase: phase,
                    // Ride the service's MultiDeviceTracker instead of starting a second watcher; the
                    // tracker already sees the re-enumerated bootloader (ADR-0063 slice 4).
                    waitSource: f => new TrackerDeviceWaitSource(_tracker, f),
                    ct: ct).ConfigureAwait(false);
                finalResult = outcome.FlashResult;
            }
            return finalResult.Success ? FlashOutcome.Succeeded : FlashOutcome.Failed;
        }
        catch (OperationCanceledException) { throw; } // cancellation is not a per-target failure; abort the fleet
        catch (Exception ex)
        {
            // A BootloaderEntryException (the bootloader never appeared / the gate refused) or any
            // reboot-stage fault lands here, before the flash body emitted anything — surface it as a
            // finished failure on the row, with the whole cause chain (the wrapper alone reads
            // "Treehopper reconcile failed." and hides the USB error underneath).
            Emit(new AppEvent.FlashFinished(id, FlashResult.Fail(ex)));
            return FlashOutcome.Failed;
        }
        finally
        {
            lock (_gate) _session = FlashSessionCore.ReleaseBootloader(_session, claimToken);
        }
    }

    // The per-programmer flash body, shared by both modes: resolve the payload to a format the
    // programmer accepts (converting if needed), identify, flash, and emit the flash events on `id`.
    // Returns the payload actually flashed alongside the result — a caller doing automatic
    // post-flash verification (RebootAndFlashApplicationAsync, when entry.CanVerify) needs the
    // SAME, possibly-converted bytes the device actually received, not the originally loaded one.
    private async Task<(FlashResult Result, FirmwarePayload? Payload)> RunProgrammerAsync(
        DeviceId id, IFirmwareProgrammer programmer, FlashOptions options, CancellationToken ct,
        bool emitFinished = true)
    {
        var (payload, error) = PayloadFor(programmer);
        if (payload is null)
        {
            var failed = FlashResult.Fail(error ?? "No firmware loaded.");
            if (emitFinished) Emit(new AppEvent.FlashFinished(id, failed));
            return (failed, null);
        }

        var identity = await programmer.IdentifyAsync(ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Flash {Id}: identified {Family} (bootloader {Boot}); transfer size {TransferSize} bytes.",
            id, identity.Family, identity.BootloaderVersion ?? "?", identity.TransferSize);
        Emit(new AppEvent.TargetIdentified(id, identity));

        Emit(new AppEvent.FlashStarted(id));
        // Synchronous sink: System.Progress<T> marshals callbacks asynchronously, which can deliver a
        // tick *after* FlashFinished and rewind the stage. Reporting inline keeps the emitted event
        // order deterministic (progress strictly before finish).
        var progress = new SyncProgress<FlashProgress>(p => Emit(new AppEvent.FlashProgressed(id, p)));
        var result = await programmer.FlashAsync(payload, options, progress, ct).ConfigureAwait(false);

        // FlashAsync leaves the bootloader itself when options.LeaveAfterFlash (its final plan step),
        // so we must NOT leave again here — a second leave hits the already-reset device.
        if (emitFinished) Emit(new AppEvent.FlashFinished(id, result));
        return (result, payload);
    }

    // Resolve the loaded firmware to a payload `programmer` accepts: the loaded payload directly when
    // its format is accepted, else converted via a registered IFirmwareConverter. (null, reason) if
    // neither is possible (e.g. an EFM8 target but only an unconvertible format loaded).
    private (FirmwarePayload? Payload, string? Error) PayloadFor(IFirmwareProgrammer programmer)
    {
        FirmwarePayload? payload;
        byte[]? raw;
        lock (_gate) { payload = _payload; raw = _rawContent; }
        if (payload is null) return (null, "No firmware loaded.");
        if (programmer.AcceptedFormats.Contains(payload.Format))
            return (payload, null);

        if (raw is null || _converters.Find(payload.Format, programmer.AcceptedFormats) is not { } converter)
            return (null,
                $"The loaded {payload.Format} firmware can't be flashed to this target " +
                $"(it accepts {string.Join(", ", programmer.AcceptedFormats)}), and no converter is registered.");
        try
        {
            return (converter.Convert(raw), null);
        }
        catch (Exception ex)
        {
            return (null, $"Converting {payload.Format} to {converter.Target} failed: {ex.Message}");
        }
    }

    // ── Autoflash ────────────────────────────────────────────────────────────

    /// <summary>
    /// Arms autoflash: matching, passively-identified targets are flashed automatically as they
    /// appear (and any already present at arm time), up to <c>_maxFlashConcurrency</c> at once, each
    /// at most once this armed session. Requires a loaded image. The per-device decision is the pure
    /// <see cref="AutoflashPolicy"/>.
    /// </summary>
    private async Task ArmAutoflashAsync(AppIntent.ArmAutoflash arm)
    {
        // Every refusal below disarms as well as reporting, which AutoflashArmFailed does. A failed
        // re-arm that left the previous session running would be the worst of both: the operator is
        // told the arm failed while the old family, options and bindings keep flashing whatever
        // appears. It also leaves the loaded image alone — a port that is absent or unidentifiable
        // says nothing about the firmware.
        if (CurrentPayload() is null)
        {
            await StopProbeLoopsAsync().ConfigureAwait(false);
            EmitWithSession<object?>(
                new AppEvent.AutoflashArmFailed("Load a firmware image before arming autoflash."),
                s => (FlashSessionCore.Disarm(s), null));
            return;
        }
        if (!TryBindBridges(arm, out var bridges, out string? bindError))
        {
            await StopProbeLoopsAsync().ConfigureAwait(false);
            EmitWithSession<object?>(
                new AppEvent.AutoflashArmFailed(bindError),
                s => (FlashSessionCore.Disarm(s), null));
            return;
        }

        await StopProbeLoopsAsync().ConfigureAwait(false);

        var config = new AutoflashConfig(arm.Family, arm.Options)
        {
            Bridges = bridges,
            Repeat = arm.Repeat,
            BoundPorts = arm.Ports.IsDefault ? ImmutableArray<SerialPortName>.Empty : arm.Ports,
        };
        int armGeneration = EmitWithSession(
            new AppEvent.AutoflashArmed(config),
            s => FlashSessionCore.Arm(s, config));

        StartProbeLoops(bridges, arm.Family);

        // Evaluate targets already present at arm time (arming a bench with boards already
        // connected) — but only passively-identified ones. A probe row exists as soon as the
        // watcher sees the bridge, before anything has asked what is behind it, so flashing it here
        // would act on a fixture that might be empty. Only a positive probe makes a probe target
        // eligible, and that arrives through OnProbeAction.
        foreach (var id in _state.Targets
                     .Where(t => t.Identification == IdentificationMode.Passive)
                     .Select(t => t.Id).ToList())
        {
            // Only targets that are active now (ADR-0088). One that is present but not started is
            // flashed later, by OnTrackerState on its first Active tick.
            if (!_tracker.Trackers.TryGetValue(id, out var child) || !child.IsActive)
                continue;
            MaybeAutoflash(id, armGeneration);
        }
    }

    /// <summary>
    /// Resolves the ports named at arm time to the identities of the bridges currently behind them
    /// (adr.md Decision 8). A COM name is not an identity — Windows recycles them, so a bind
    /// against the string would follow the number to whatever device inherits it next.
    /// </summary>
    /// <remarks>
    /// Every named port must resolve, and every resolved bridge must be identifiable. A partial
    /// bind is refused rather than silently arming for a subset: the operator named a bench, and
    /// arming for part of it while reporting success is how a fixture gets left unattended and
    /// unflashed.
    /// </remarks>
    private bool TryBindBridges(
        AppIntent.ArmAutoflash arm, out ImmutableHashSet<BridgeIdentity> bridges, out string? error)
    {
        bridges = ImmutableHashSet<BridgeIdentity>.Empty;
        error = null;

        if (arm.Ports.IsDefaultOrEmpty)
        {
            // A probe family with nothing bound is not dangerous — the policy's scope check fails
            // closed, so such a session skips every target it ever sees. It is useless, which is its
            // own hazard: an operator who armed a fixture and walked away would come back to a bench
            // that never flashed anything and never said why. Refuse at arm time instead.
            if (IsProbeFamily(arm.Family))
            {
                error = $"cannot arm '{arm.Family}' without naming a port: it is probe-identified, so " +
                        "autoflash has no way to know which fixture was meant, and an unbound arm " +
                        "would skip every target it saw.";
                return false;
            }

            return true;
        }

        var builder = ImmutableHashSet.CreateBuilder<BridgeIdentity>();
        foreach (var port in arm.Ports)
        {
            DeviceInfo? device;
            lock (_gate) device = _devices.Values.FirstOrDefault(d => d.PortName == port);

            if (device is null)
            {
                error = $"cannot arm on {port.Value}: no device is present on that port.";
                return false;
            }

            if (!BridgeIdentity.TryFrom(device, out var identity, out string? why))
            {
                error = $"cannot arm on {port.Value}: {why}";
                return false;
            }

            builder.Add(identity);
            _logger.LogInformation("Autoflash: bound {Port} to bridge {Bridge}.", port.Value, identity);
        }

        bridges = builder.ToImmutable();
        return true;
    }

    /// <summary>Whether the named family identifies its targets by probing rather than by VID/PID.</summary>
    private bool IsProbeFamily(string family) =>
        _registry.Providers.FirstOrDefault(p => string.Equals(p.Name, family, StringComparison.Ordinal))
            is { Identification: not IdentificationMode.Passive };

    private async Task DisarmAutoflashAsync()
    {
        lock (_gate) _session = FlashSessionCore.Disarm(_session);
        await StopProbeLoopsAsync().ConfigureAwait(false);
        Emit(new AppEvent.AutoflashDisarmed());
    }

    /// <summary>
    /// Starts one loop per bound bridge. Cancellation is the operator disarming, and it is the
    /// stop — a fixture sitting empty is the normal resting state, so a loop slows down rather
    /// than giving up. Callers stop existing loops first via <see cref="StopProbeLoopsAsync"/>.
    /// </summary>
    private void StartProbeLoops(ImmutableHashSet<BridgeIdentity> bridges, string family)
    {
        // Probe families only. A passive family armed with ports would otherwise get a loop poking
        // its targets while detection ownership suppressed the watcher events those targets are
        // actually identified by — the family would stop working in exchange for nothing.
        if (bridges.IsEmpty || !IsProbeFamily(family)
            || _registry.Providers.FirstOrDefault(
                p => string.Equals(p.Name, family, StringComparison.Ordinal)) is not { } provider)
        {
            return;
        }

        List<(BridgeIdentity Bridge, ProbeLoopHandle Handle, SerialProbeLoop Loop)> toStart;
        lock (_gate)
        {
            if (_session.Armed is not { } armed || !string.Equals(armed.Family, family, StringComparison.Ordinal))
                return;

            (_session, int generation) = FlashSessionCore.StartProbeLoops(_session, bridges);
            toStart = new List<(BridgeIdentity, ProbeLoopHandle, SerialProbeLoop)>(bridges.Count);
            foreach (var bridge in bridges)
            {
                if (!_probeGates.TryGetValue(bridge, out var gate))
                    _probeGates[bridge] = gate = new SemaphoreSlim(1, 1);

                var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                var handle = new ProbeLoopHandle(cts);
                var loop = new SerialProbeLoop(
                    bridge, ResolveBoundBridge, provider,
                    action => OnProbeAction(bridge, generation, action),
                    (delay, token) => Task.Delay(delay, TimeProvider, token), ProbeCadence, StalledProbeCadence)
                {
                    Gate = gate,
                };
                _probeLoops.Add(handle);
                toStart.Add((bridge, handle, loop));
            }
        }

        foreach (var (bridge, handle, loop) in toStart)
        {
            handle.Task = Task.Run(() => loop.RunAsync(handle.Cts.Token), CancellationToken.None);
            _logger.LogInformation("Autoflash: probing {Bridge} every {Cadence}.", bridge, ProbeCadence);
        }
    }

    /// <summary>
    /// Cancels every probe loop and asynchronously awaits its completion before disposing its
    /// <see cref="CancellationTokenSource"/>. Bridge semaphores are intentionally kept alive so
    /// active or racing flashes never observe <see cref="ObjectDisposedException"/>.
    /// </summary>
    private async Task StopProbeLoopsAsync()
    {
        ProbeLoopHandle[] running;
        lock (_gate)
        {
            _session = FlashSessionCore.StopProbeLoops(_session);
            if (_probeLoops.Count == 0)
                return;
            running = _probeLoops.ToArray();
            _probeLoops.Clear();
        }

        foreach (var handle in running)
            handle.Cts.Cancel();

        try
        {
            await Task.WhenAll(running.Select(r => r.Task)).ConfigureAwait(false);
        }
        catch
        {
            // A loop that faulted on the way out has already reported through OnProbeAction.
        }
        finally
        {
            foreach (var handle in running)
                handle.Cts.Dispose();
        }
    }

    /// <summary>
    /// The bridge gate a flash on this device must hold, or null when it is not a bound probe
    /// target. A serial port is an exclusive open (ADR-0062 section 1), so a probe cycle and a
    /// flash on the same fixture must not overlap: otherwise either open can lose, faulting the row
    /// or failing the flash partway through a write. adr.md Decision 11 calls for one state machine
    /// per bridge; this is that exclusion.
    /// </summary>
    private SemaphoreSlim? GateFor(DeviceId id)
    {
        lock (_gate)
        {
            return _state.Find(id)?.Bridge is { } bound && _probeGates.TryGetValue(bound, out var gate)
                ? gate
                : null;
        }
    }

    /// <summary>Finds the device currently behind a bound bridge, or null if it is no longer present.</summary>
    private DeviceInfo? ResolveBoundBridge(BridgeIdentity bridge)
    {
        lock (_gate)
        {
            foreach (var device in _devices.Values)
            {
                if (device.PortName is not null
                    && BridgeIdentity.TryFrom(device, out var identity, out _)
                    && identity == bridge)
                {
                    return device;
                }
            }
        }
        return null;
    }

    /// <summary>Turns one probe row action into the app's existing target lifecycle.</summary>
    private void OnProbeAction(BridgeIdentity bridge, int generation, ProbeRowAction action)
    {
        DeviceInfo? device = ResolveBoundBridge(bridge);
        ProbeActionDecision decision;
        lock (_gate)
        {
            (_session, decision) = FlashSessionCore.HandleProbeAction(_session, bridge, generation, action, device?.Id);
        }

        switch (decision)
        {
            case ProbeActionDecision.Detected detected when device is not null:
                Emit(new AppEvent.TargetDetected(
                    detected.Id, DisplayName(device), detected.Family,
                    IdentificationMode.Probe, DeviceMode.Bootloader, bridge, device.PortName));
                Emit(new AppEvent.TargetIdentified(detected.Id, detected.Identity));
                MaybeAutoflash(detected.Id, detected.ArmGeneration);
                break;

            // Removal and faults still have to be reported when the bridge itself has gone — that
            // is exactly when they matter most. FlashSessionCore remembers the last device seen.
            case ProbeActionDecision.Removed removed:
                if (removed.DeferredForRepeat)
                    _logger.LogDebug("Autoflash: {Id} went quiet mid-flash; deferring its repeat until that flash finishes.", removed.Id);
                else if (removed.ReopenedForRepeat)
                    _logger.LogInformation("Autoflash: {Id} left the fixture; it may flash again (--repeat).", removed.Id);
                Emit(new AppEvent.TargetRemoved(removed.Id));
                break;

            case ProbeActionDecision.Faulted faulted:
                _logger.LogWarning("Autoflash: probe loop for {Bridge} stopped: {Message}", bridge, faulted.Message);
                if (faulted.DeviceId is { } faultedId)
                    Emit(new AppEvent.OperationFailed(faultedId, faulted.Message));
                break;
        }
    }

    /// <summary>
    /// Runs the pure policy for one target and acts: enqueue it for flashing (the worker pool drains
    /// the queue, up to <c>_maxFlashConcurrency</c> at once), or record a surfaced skip. Called on
    /// every detection (no-op unless armed) and for present targets on arm. The decide-and-mark is
    /// atomic under <c>_gate</c>, so a racing re-detection of the same id is deduped (never double-enqueued).
    /// </summary>
    private void MaybeAutoflash(DeviceId id, int? expectedArmGeneration = null)
    {
        AutoflashSessionDecision decision;
        lock (_gate)
        {
            if (_state.Find(id) is not { } target)
                return;
            (_session, decision) = FlashSessionCore.DecideAutoflash(_session, target, expectedArmGeneration);
        }

        // Capture the label and arm generation now, not when the outcome lands. A fixture reuses one
        // DeviceId across boards and a re-arm replaces the session; both must belong to this operation.
        switch (decision)
        {
            case AutoflashSessionDecision.Enqueue enq:
                _autoflashQueue.Writer.TryWrite((enq.Id, enq.Label, enq.ArmGeneration));
                break;
            case AutoflashSessionDecision.Skip skip:
                EmitIfCurrentArm(skip.ArmGeneration,
                    new AppEvent.AutoflashOutcome(skip.Id, AutoflashOutcomeKind.Skipped, skip.Reason, skip.Label));
                break;
        }
    }

    // An autoflash worker: one of _maxFlashConcurrency identical workers draining the shared queue.
    // Each pulls a queued device, validates its arm generation, flashes it, and folds the outcome
    // into that session's tally. Several run at once, so up to _maxFlashConcurrency boards flash
    // concurrently; dedupe-before-enqueue and FlashingNow exclusion guarantee no two workers flash
    // the same device. Runs for the service's lifetime.
    private async Task RunAutoflashQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (id, label, armGeneration) in _autoflashQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // Re-check activity before the flash opens the device (ADR-0088 D1). The enqueue
                // happened on an Active tick, but a Deactivated can land before the worker reaches
                // the target — it stays present, so the removal path does not fire and the cached
                // DeviceInfo is stale-active. Skipping here turns a target that is already inactive
                // at pickup into a clean skip rather than a failed open.
                bool isActive = _tracker.Trackers.TryGetValue(id, out var child) && child.IsActive;
                AutoflashDequeueDecision decision;
                lock (_gate)
                {
                    (_session, decision) = FlashSessionCore.DequeueAutoflash(_session, id, armGeneration, isActive);
                }

                switch (decision)
                {
                    case AutoflashDequeueDecision.RejectStale:
                        _logger.LogDebug("Autoflash: dropping stale queued target {Id} (arm generation {Gen}).", id, armGeneration);
                        continue;

                    case AutoflashDequeueDecision.Skip skip:
                        EmitIfCurrentArm(armGeneration,
                            new AppEvent.AutoflashOutcome(id, AutoflashOutcomeKind.Skipped, skip.Reason, label));
                        continue;

                    case AutoflashDequeueDecision.Proceed proceed:
                        bool queueConsumed = false;
                        try
                        {
                            var (outcome, detail, recordOutcome) = await FlashOneAsync(
                                id, proceed.Options, ct, armGeneration, () => queueConsumed = true).ConfigureAwait(false);
                            if (recordOutcome)
                            {
                                var (kind, outcomeDetail) = outcome switch
                                {
                                    FlashOutcome.Succeeded => (AutoflashOutcomeKind.Flashed, (string?)null),
                                    FlashOutcome.Failed => (AutoflashOutcomeKind.Failed, detail ?? _state.Find(id)?.LastError),
                                    _ => (AutoflashOutcomeKind.Skipped, detail ?? _state.Find(id)?.LastError ?? "skipped"),
                                };
                                EmitIfCurrentArm(armGeneration,
                                    new AppEvent.AutoflashOutcome(id, kind, outcomeDetail, label));
                            }
                        }
                        finally
                        {
                            if (!queueConsumed)
                            {
                                bool reopened;
                                lock (_gate)
                                {
                                    (_session, reopened) = FlashSessionCore.AbandonQueuedAutoflash(_session, id, armGeneration);
                                }
                                if (reopened)
                                    _logger.LogInformation("Autoflash: {Id} left the fixture before its queued flash started; it may flash again (--repeat).", id);
                            }
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) { /* service disposing */ }
    }

    // The one-at-a-time gate for the given family, or null when app-mode flashes may run concurrently.
    // The decision turns on whether the correlation mode has a per-board *distinguisher* that survives
    // the mode switch (FlashSessionCore.RequiresFamilySerialization).
    internal SemaphoreSlim? SerializationGateFor(string family)
    {
        if (!FlashSessionCore.RequiresFamilySerialization(_entryOptions.Correlation))
            return null; // has a distinguisher (BySerial / ByLocationPath): concurrent app-mode flashing is safe.
        lock (_gate)
        {
            if (!_familyGates.TryGetValue(family, out var gate))
                _familyGates[family] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    private DeviceInfo? GetDevice(DeviceId id)
    {
        lock (_gate) return _devices.TryGetValue(id, out var device) ? device : null;
    }

    // True if some in-flight app-mode flash has claimed this device (it is the bootloader that flash
    // rebooted into, driven by the orchestration rather than surfaced as its own target).
    private bool IsClaimed(DeviceInfo device)
    {
        lock (_gate) return FlashSessionCore.IsClaimed(_session, device);
    }

    // The loaded payload, read under _gate: it's written by LoadFirmwareAsync on a dispatch thread and
    // read by flash workers, so a plain field read could miss the latest write under parallelism.
    private FirmwarePayload? CurrentPayload()
    {
        lock (_gate) return _payload;
    }

    private static string DisplayName(DeviceInfo d) => d.Name ?? d.Id;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _trackerSub.Dispose();

        // Before _cts.Cancel: the loops hold linked sources, and awaiting their stop here ensures
        // every loop task has exited before _cts is disposed below.
        await StopProbeLoopsAsync().ConfigureAwait(false);

        _cts.Cancel();
        _autoflashQueue.Writer.TryComplete();
        try { await Task.WhenAll(_autoflashWorkers).ConfigureAwait(false); } catch { /* shutdown */ }
        await _watcher.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
        _startGate.Dispose();
        // Do not dispose _probeGates or _familyGates: SemaphoreSlim allocates no OS handle unless
        // AvailableWaitHandle is touched (it never is here), preventing ObjectDisposedException for
        // active or racing waiters during teardown.
    }

    /// <summary>Bridges the MultiDeviceTracker's IObservable to <see cref="OnTrackerState"/>.</summary>
    private sealed class TrackerObserver(FlashAnythingService service) : IObserver<DeviceTrackerState>
    {
        public void OnNext(DeviceTrackerState state) => service.OnTrackerState(state);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    /// <summary>Reports progress inline (no async marshaling), preserving emitted event order.</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private enum FlashOutcome { Succeeded, Failed, Skipped }
}

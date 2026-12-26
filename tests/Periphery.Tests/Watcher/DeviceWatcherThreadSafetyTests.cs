namespace Periphery.Tests;

/// <summary>
/// Thread-safety tests for <see cref="DeviceWatcher"/> lifecycle operations.
/// All tests use fake providers — no OS APIs required.
/// </summary>
public class DeviceWatcherThreadSafetyTests
{
    private static DeviceWatcher FakeWatcher()
        => new(FakeDeviceProvider.Empty(), new FakeDeviceMonitorProvider());

    // ── Concurrent StartAsync ──────────────────────────────────────────

    [Fact]
    public async Task ConcurrentStartAsync_OnlyOneSucceeds()
    {
        await using var watcher = FakeWatcher();

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () =>
            {
                try
                {
                    await watcher.StartAsync();
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1,  results.Count(r => r));
        Assert.Equal(9, results.Count(r => !r));
    }

    [Fact]
    public async Task ConcurrentStartAndDispose_NoDeadlock()
    {
        // One start holds the lifecycle lock inside the provider while four more starts and a
        // dispose queue behind it, in that order. The lock serves waiters in the order they
        // queued, so the losing starts run before the dispose. A start queued behind the dispose
        // is #262.
        var monitor = new FakeDeviceMonitorProvider();
        var holdStart = new TaskCompletionSource();
        monitor.HoldStartUntil = holdStart.Task;
        var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);

        var winner = watcher.StartAsync();
        await monitor.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var losers = Enumerable.Range(0, 4).Select(_ => watcher.StartAsync()).ToArray();
        var dispose = watcher.DisposeAsync().AsTask();
        holdStart.SetResult();

        await winner.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var loser in losers)
            await Assert.ThrowsAsync<InvalidOperationException>(() => loser.WaitAsync(TimeSpan.FromSeconds(10)));
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, monitor.StartAttempts);
        Assert.Equal(1, monitor.DisposeCount);
    }

    [Fact]
    public async Task StartQueuedBehindDispose_ThrowsWatcherObjectDisposedException_AndDoesNotRestart()
    {
        // Regression test for #262:
        // 1. Start #1 enters provider, holding _lifecycleLock.
        // 2. DisposeAsync queues behind Start #1.
        // 3. Start #2 passes the pre-lock check and queues behind DisposeAsync.
        // 4. Release Start #1. Start #1 and DisposeAsync succeed; Start #2 must observe
        //    WatcherPhase.Disposed inside the lock, throw ObjectDisposedException naming
        //    DeviceWatcher (not SemaphoreSlim), and never touch the provider.
        var monitor = new FakeDeviceMonitorProvider();
        var holdStart = new TaskCompletionSource();
        monitor.HoldStartUntil = holdStart.Task;
        var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);

        var start1 = watcher.StartAsync();
        await monitor.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var dispose = watcher.DisposeAsync().AsTask();
        var start2 = watcher.StartAsync();
        holdStart.SetResult();

        await start1.WaitAsync(TimeSpan.FromSeconds(10));
        await dispose.WaitAsync(TimeSpan.FromSeconds(10));

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => start2.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(nameof(DeviceWatcher), ex.ObjectName);
        Assert.Equal(1, monitor.StartAttempts);
        Assert.Equal(1, monitor.DisposeCount);
    }

    // ── Ordered effect drain across concurrent callbacks ────────────────

    private static DeviceInfo MakeDevice(string id = "USB\\1", bool isActive = true) => new()
    {
        Id = id,
        Name = "Test Device",
        Category = DeviceCategory.Usb,
        IsActive = isActive,
        Status = DeviceStatus.OK,
    };

    [Fact]
    public async Task ConcurrentDisappearDuringActivated_PreservesCommitOrder_AndDoesNotResurrectTracker()
    {
        var monitor = new FakeDeviceMonitorProvider();
        await using var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);
        var tracker = watcher.AddTracker(f => f.OfCategory(DeviceCategory.Usb), "USB");
        var device = MakeDevice();

        var enteredActivated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActivated = new ManualResetEventSlim();
        var orderLock = new object();
        var order = new List<string>();

        void Record(string step)
        {
            lock (orderLock) order.Add(step);
        }

        watcher.Activated += (_, _) =>
        {
            Record("activated:enter");
            enteredActivated.SetResult();
            Assert.True(releaseActivated.Wait(TimeSpan.FromSeconds(10)));
            Record("activated:exit");
        };
        watcher.Deactivated += (_, _) => Record("deactivated");
        watcher.Disappeared += (_, _) => Record("disappeared");

        await watcher.StartAsync();

        var connectTask = Task.Run(() => monitor.SimulateConnect(device));
        await enteredActivated.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Second thread commits LiveDisappeared while Activated is paused.
        // Because the effect drain is serialized FIFO, SimulateDisconnect enqueues
        // its effects behind Activated and returns without delivering them out of order.
        await Task.Run(() => monitor.SimulateDisconnect(device)).WaitAsync(TimeSpan.FromSeconds(10));

        // Happens-before: SimulateDisconnect already returned, yet the active drainer
        // has not exited Activated, so neither Deactivated nor Disappeared may have run.
        lock (orderLock)
        {
            Assert.Equal(["activated:enter"], order);
        }

        releaseActivated.Set();
        await connectTask.WaitAsync(TimeSpan.FromSeconds(10));

        lock (orderLock)
        {
            Assert.Equal(["activated:enter", "activated:exit", "deactivated", "disappeared"], order);
        }

        Assert.Equal(DeviceActivityStatus.Absent, tracker.ActivityStatus);
        Assert.False(tracker.IsPresent);
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public async Task ConcurrentDeactivateDuringActivated_PreservesCommitOrder_AndLeavesTrackerInactive()
    {
        var monitor = new FakeDeviceMonitorProvider();
        await using var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);
        var tracker = watcher.AddTracker(f => f.OfCategory(DeviceCategory.Usb), "USB");
        var device = MakeDevice(isActive: true);

        var enteredActivated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActivated = new ManualResetEventSlim();
        var orderLock = new object();
        var order = new List<string>();

        void Record(string step)
        {
            lock (orderLock) order.Add(step);
        }

        watcher.Activated += (_, _) =>
        {
            Record("activated:enter");
            enteredActivated.SetResult();
            Assert.True(releaseActivated.Wait(TimeSpan.FromSeconds(10)));
            Record("activated:exit");
        };
        watcher.Deactivated += (_, _) => Record("deactivated");

        await watcher.StartAsync();

        var connectTask = Task.Run(() => monitor.SimulateConnect(device));
        await enteredActivated.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Task.Run(() => monitor.SimulateStatusChange(device with { IsActive = false }))
            .WaitAsync(TimeSpan.FromSeconds(10));

        lock (orderLock)
        {
            Assert.Equal(["activated:enter"], order);
        }

        releaseActivated.Set();
        await connectTask.WaitAsync(TimeSpan.FromSeconds(10));

        lock (orderLock)
        {
            Assert.Equal(["activated:enter", "activated:exit", "deactivated"], order);
        }

        Assert.Equal(DeviceActivityStatus.Present, tracker.ActivityStatus);
        Assert.True(tracker.IsPresent);
        Assert.False(tracker.IsActive);
    }

    [Fact]
    public async Task ThrowingActivatedHandler_DoesNotStrandQueuedEffectsOrDrainFlag()
    {
        var monitor = new FakeDeviceMonitorProvider();
        await using var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);
        var tracker = watcher.AddTracker(f => f.OfCategory(DeviceCategory.Usb), "USB");
        var device = MakeDevice(id: "USB\\1", isActive: true);

        var enteredActivated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseActivated = new ManualResetEventSlim();
        var disappearedDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool shouldThrow = true;

        watcher.Activated += (_, _) =>
        {
            if (shouldThrow)
            {
                enteredActivated.SetResult();
                Assert.True(releaseActivated.Wait(TimeSpan.FromSeconds(10)));
                throw new InvalidOperationException("consumer fault");
            }
        };
        watcher.Disappeared += (_, e) =>
        {
            if (e.Device.Id == "USB\\1")
                disappearedDelivered.SetResult();
        };

        await watcher.StartAsync();

        var connectTask = Task.Run(() => monitor.SimulateConnect(device));
        await enteredActivated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Run(() => monitor.SimulateDisconnect(device)).WaitAsync(TimeSpan.FromSeconds(10));

        releaseActivated.Set();
        await connectTask.WaitAsync(TimeSpan.FromSeconds(10));
        await disappearedDelivered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DeviceActivityStatus.Absent, tracker.ActivityStatus);

        // Drain flag must not have leaked true: subsequent events still deliver.
        shouldThrow = false;
        var second = MakeDevice(id: "USB\\2", isActive: true);
        monitor.SimulateConnect(second);
        Assert.Equal(DeviceActivityStatus.Active, tracker.ActivityStatus);
        Assert.Equal("USB\\2", tracker.Device?.Id);
    }

    [Fact]
    public async Task QueuedAppeared_WhenDisappearedBeforeDrainResumes_SkipsTrackerFanOut()
    {
        // Hold the drain loop busy inside Activated for device A, then queue
        // Appeared(B) followed by Disappeared(B) from a second thread. Because
        // LiveAppearedAfterRaise runs inside DrainEffects strictly after
        // RaiseAppeared(B), the tracker for B must never see Appeared or Activated.
        var monitor = new FakeDeviceMonitorProvider();
        await using var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);
        var trackerB = watcher.AddTracker(f => f.WithId("USB\\B"), "B");
        var deviceA = MakeDevice(id: "USB\\A", isActive: true);
        var deviceB = MakeDevice(id: "USB\\B", isActive: false);

        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseA = new ManualResetEventSlim();
        var trackerBAppeared = 0;
        var trackerBActivated = 0;
        trackerB.Appeared += (_, _) => Interlocked.Increment(ref trackerBAppeared);
        trackerB.Activated += (_, _) => Interlocked.Increment(ref trackerBActivated);

        var disappearedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Activated += (_, e) =>
        {
            if (e.Device.Id == "USB\\A")
            {
                enteredA.SetResult();
                Assert.True(releaseA.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        watcher.Disappeared += (_, e) =>
        {
            if (e.Device.Id == "USB\\B")
                disappearedB.SetResult();
        };

        await watcher.StartAsync();

        var connectA = Task.Run(() => monitor.SimulateConnect(deviceA));
        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Task.Run(() =>
        {
            monitor.SimulateConnect(deviceB);    // queues Appeared(B) + AfterAppeared(B)
            monitor.SimulateDisconnect(deviceB); // queues Disappeared(B) and prunes cache
        }).WaitAsync(TimeSpan.FromSeconds(10));

        releaseA.Set();
        await connectA.WaitAsync(TimeSpan.FromSeconds(10));
        await disappearedB.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, trackerBAppeared);
        Assert.Equal(0, trackerBActivated);
        Assert.Equal(DeviceActivityStatus.Absent, trackerB.ActivityStatus);
        Assert.False(trackerB.IsPresent);
        Assert.False(trackerB.IsActive);
    }

    [Fact]
    public async Task QueuedAppeared_WhenDisappearedInsideItsOwnAppearedHandler_SkipsTrackerFanOut()
    {
        // Hold the drain loop busy inside Activated for device A, then queue
        // Appeared(B) from a second thread. When the drainer later raises Appeared(B),
        // that handler itself fires Disappeared(B). The queued AfterAppeared(B)
        // marker runs strictly after RaiseAppeared(B), observes B removed from the
        // cache, and skips tracker fan-out.
        var monitor = new FakeDeviceMonitorProvider();
        await using var watcher = new DeviceWatcher(FakeDeviceProvider.Empty(), monitor);
        var trackerB = watcher.AddTracker(f => f.WithId("USB\\B"), "B");
        var deviceA = MakeDevice(id: "USB\\A", isActive: true);
        var deviceB = MakeDevice(id: "USB\\B", isActive: false);

        var enteredA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseA = new ManualResetEventSlim();
        var trackerBAppeared = 0;
        var trackerBActivated = 0;
        trackerB.Appeared += (_, _) => Interlocked.Increment(ref trackerBAppeared);
        trackerB.Activated += (_, _) => Interlocked.Increment(ref trackerBActivated);

        var disappearedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Activated += (_, e) =>
        {
            if (e.Device.Id == "USB\\A")
            {
                enteredA.SetResult();
                Assert.True(releaseA.Wait(TimeSpan.FromSeconds(10)));
            }
        };
        watcher.Appeared += (_, e) =>
        {
            if (e.Device.Id == "USB\\B")
                monitor.SimulateDisconnect(deviceB);
        };
        watcher.Disappeared += (_, e) =>
        {
            if (e.Device.Id == "USB\\B")
                disappearedB.SetResult();
        };

        await watcher.StartAsync();

        var connectA = Task.Run(() => monitor.SimulateConnect(deviceA));
        await enteredA.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Task.Run(() => monitor.SimulateConnect(deviceB)).WaitAsync(TimeSpan.FromSeconds(10));

        releaseA.Set();
        await connectA.WaitAsync(TimeSpan.FromSeconds(10));
        await disappearedB.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, trackerBAppeared);
        Assert.Equal(0, trackerBActivated);
        Assert.Equal(DeviceActivityStatus.Absent, trackerB.ActivityStatus);
        Assert.False(trackerB.IsPresent);
        Assert.False(trackerB.IsActive);
    }

    [Fact]
    public async Task StressTest_ManyWatchers_ConcurrentOperations()
    {
        var watchers = Enumerable.Range(0, 3)
            .Select(_ => FakeWatcher())
            .ToArray();

        try
        {
            await Task.WhenAll(watchers.Select(w => w.StartAsync()));
        }
        finally
        {
            await Task.WhenAll(watchers.Select(w => w.DisposeAsync().AsTask()));
        }
    }

    [Fact]
    public async Task RapidCreateStartDisposeCycles_NoRaceConditions()
    {
        for (int i = 0; i < 20; i++)
        {
            await using var watcher = FakeWatcher();
            await watcher.StartAsync();
        }
    }
}

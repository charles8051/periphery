// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace Periphery.Camera.Avalonia.Tests;

public sealed class PreviewSurfaceSlotsTests
{
    private sealed class FakeSurface(string name, int key = 1)
    {
        public string Name { get; } = name;
        public int Key { get; } = key;
        public override string ToString() => $"{Name}(k={Key})";
    }

    [Fact]
    public void Empty_HasZeroCountersAndNoSurfaces()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty;

        Assert.Null(slots.Pending);
        Assert.Null(slots.Front);
        Assert.Null(slots.RetireRecycle);
        Assert.Null(slots.DropRecycle);
        Assert.Equal(0, slots.StreamGeneration);
        Assert.False(slots.Disposed);
        Assert.False(slots.HasPending);
        Assert.Equal(0, slots.FramesRendered);
        Assert.Equal(0, slots.FramesDropped);
    }

    [Fact]
    public void SteadyState_ReusesExactlyTwoSurfaces()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var allocated = new List<FakeSurface>();

        FakeSurface RentOrCreate(int key)
        {
            var recycle = slots.TakeRecycle(s => s.Key == key);
            slots = recycle.State;
            Assert.Empty(recycle.SurfacesToDispose);
            if (recycle.Surface is not null)
                return recycle.Surface;

            var created = new FakeSurface($"S{allocated.Count + 1}", key);
            allocated.Add(created);
            return created;
        }

        for (int frame = 0; frame < 10; frame++)
        {
            var surface = RentOrCreate(key: 1);
            var publish = slots.Publish(gen, surface, reusable: true);
            slots = publish.State;
            Assert.Empty(publish.SurfacesToDispose);
            Assert.True(slots.HasPending);

            var render = slots.ClaimForRender();
            slots = render.State;
            Assert.Empty(render.SurfacesToDispose);
            Assert.False(slots.HasPending);
            Assert.Same(surface, slots.Front);
        }

        Assert.Equal(2, allocated.Count);
        Assert.Equal(10, slots.FramesRendered);
        Assert.Equal(0, slots.FramesDropped);
        Assert.NotSame(slots.Front, slots.RetireRecycle);
        Assert.Null(slots.DropRecycle);
    }

    [Fact]
    public void Overwrite_CountsDrops_KeepsLatest_AndPrefersDropRecycle()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        var s2 = new FakeSurface("S2");
        var s3 = new FakeSurface("S3");
        var s4 = new FakeSurface("S4");

        // Publish S1, render it to Front, then publish S2 and render S2 so S1 moves to RetireRecycle.
        slots = slots.Publish(gen, s1).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, s2).State;
        slots = slots.ClaimForRender().State;
        Assert.Same(s2, slots.Front);
        Assert.Same(s1, slots.RetireRecycle);

        // Publish S3, then overwrite with S4 before render claims S3.
        var p3 = slots.Publish(gen, s3);
        slots = p3.State;
        Assert.Empty(p3.SurfacesToDispose);

        var p4 = slots.Publish(gen, s4);
        slots = p4.State;
        Assert.Empty(p4.SurfacesToDispose);
        Assert.Same(s4, slots.Pending);
        Assert.Same(s3, slots.DropRecycle);
        Assert.Same(s1, slots.RetireRecycle);
        Assert.Equal(1, slots.FramesDropped);

        // TakeRecycle must prefer DropRecycle (never seen by compositor) over RetireRecycle.
        var taken = slots.TakeRecycle(_ => true);
        slots = taken.State;
        Assert.Same(s3, taken.Surface);
        Assert.Null(slots.DropRecycle);
        Assert.Same(s1, slots.RetireRecycle);
        Assert.Empty(taken.SurfacesToDispose);
    }

    [Fact]
    public void Overwrite_WhenDropRecycleFull_ReturnsDisplacedSurfaceForDisposal()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        var s2 = new FakeSurface("S2");
        var s3 = new FakeSurface("S3");

        slots = slots.Publish(gen, s1).State;
        var p2 = slots.Publish(gen, s2);
        slots = p2.State;
        Assert.Empty(p2.SurfacesToDispose);
        Assert.Same(s1, slots.DropRecycle);

        var p3 = slots.Publish(gen, s3);
        slots = p3.State;
        Assert.Single(p3.SurfacesToDispose);
        Assert.Same(s1, p3.SurfacesToDispose[0]);
        Assert.Same(s2, slots.DropRecycle);
        Assert.Same(s3, slots.Pending);
        Assert.Equal(2, slots.FramesDropped);
    }

    [Fact]
    public void ClaimForRender_WhenPendingNull_IsNoOp()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        var s1 = new FakeSurface("S1");
        slots = slots.Publish(slots.StreamGeneration, s1).State;
        slots = slots.ClaimForRender().State;

        var second = slots.ClaimForRender();
        Assert.Same(slots, second.State);
        Assert.Empty(second.SurfacesToDispose);
        Assert.Equal(1, second.State.FramesRendered);
    }

    [Fact]
    public void ClaimForRender_WhenRetireRecycleFull_DisposesDisplacedSurface()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        var s2 = new FakeSurface("S2");
        var s3 = new FakeSurface("S3");

        slots = slots.Publish(gen, s1).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, s2).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, s3).State;
        var r3 = slots.ClaimForRender();
        slots = r3.State;

        Assert.Single(r3.SurfacesToDispose);
        Assert.Same(s1, r3.SurfacesToDispose[0]);
        Assert.Same(s2, slots.RetireRecycle);
        Assert.Same(s3, slots.Front);
        Assert.Equal(3, slots.FramesRendered);
    }

    [Fact]
    public void NonReusableSurfaces_AreImmediatelyMarkedForDisposalOnDropAndRetire()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var j1 = new FakeSurface("J1");
        var j2 = new FakeSurface("J2");
        var j3 = new FakeSurface("J3");

        slots = slots.Publish(gen, j1, reusable: false).State;
        var p2 = slots.Publish(gen, j2, reusable: false);
        slots = p2.State;
        Assert.Equal([j1], p2.SurfacesToDispose);
        Assert.Null(slots.DropRecycle);
        Assert.Equal(1, slots.FramesDropped);

        var r1 = slots.ClaimForRender();
        slots = r1.State;
        Assert.Empty(r1.SurfacesToDispose);
        Assert.Same(j2, slots.Front);

        slots = slots.Publish(gen, j3, reusable: false).State;
        var r2 = slots.ClaimForRender();
        slots = r2.State;
        Assert.Equal([j2], r2.SurfacesToDispose);
        Assert.Null(slots.RetireRecycle);
        Assert.Same(j3, slots.Front);
    }

    [Fact]
    public void TakeRecycle_DisposesNonMatchingSurfacesAndFallsBackToRetireRecycle()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var oldDrop = new FakeSurface("oldDrop", key: 1);
        var matchingRetire = new FakeSurface("matchingRetire", key: 2);
        var front = new FakeSurface("front", key: 2);
        var pending = new FakeSurface("pending", key: 2);

        slots = slots.Publish(gen, matchingRetire).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, front).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, oldDrop).State;
        slots = slots.Publish(gen, pending).State;

        var take = slots.TakeRecycle(s => s.Key == 2);
        slots = take.State;

        Assert.Same(matchingRetire, take.Surface);
        Assert.Equal([oldDrop], take.SurfacesToDispose);
        Assert.Null(slots.DropRecycle);
        Assert.Null(slots.RetireRecycle);
        Assert.Same(front, slots.Front);
        Assert.Same(pending, slots.Pending);
    }

    [Fact]
    public void TakeRecycle_WhenNeitherMatches_DisposesBothAndReturnsNull()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var s1 = new FakeSurface("S1", key: 1);
        var s2 = new FakeSurface("S2", key: 1);
        var s3 = new FakeSurface("S3", key: 1);
        var s4 = new FakeSurface("S4", key: 1);

        slots = slots.Publish(gen, s1).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, s2).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, s3).State;
        slots = slots.Publish(gen, s4).State;

        var take = slots.TakeRecycle(s => s.Key == 99);
        Assert.Null(take.Surface);
        Assert.Equal([s3, s1], take.SurfacesToDispose);
        Assert.Null(take.State.DropRecycle);
        Assert.Null(take.State.RetireRecycle);
    }

    [Fact]
    public void ClearRecycleSlots_DisposesOnlyReturnSlots_PreservesPendingAndFront()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var retire = new FakeSurface("retire");
        var front = new FakeSurface("front");
        var drop = new FakeSurface("drop");
        var pending = new FakeSurface("pending");

        slots = slots.Publish(gen, retire).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, front).State;
        slots = slots.ClaimForRender().State;
        slots = slots.Publish(gen, drop).State;
        slots = slots.Publish(gen, pending).State;

        var cleared = slots.ClearRecycleSlots();
        Assert.Equal([drop, retire], cleared.SurfacesToDispose);
        Assert.Null(cleared.State.DropRecycle);
        Assert.Null(cleared.State.RetireRecycle);
        Assert.Same(pending, cleared.State.Pending);
        Assert.Same(front, cleared.State.Front);
    }

    [Fact]
    public void Publish_AfterEndStream_ImmediatelyReturnsIncomingSurfaceForDisposal()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        var late = new FakeSurface("Late");

        slots = slots.Publish(gen, s1).State;
        var ended = slots.EndStream(gen);
        slots = ended.State;

        Assert.True(slots.Disposed);
        Assert.Equal([s1], ended.SurfacesToDispose);

        var postDispose = slots.Publish(gen, late);
        Assert.Same(slots, postDispose.State);
        Assert.Equal([late], postDispose.SurfacesToDispose);
        Assert.Null(postDispose.State.Pending);
        Assert.Equal(0, postDispose.State.FramesDropped);
    }

    [Fact]
    public void Publish_And_EndStream_WithStaleGeneration_DoNotMutateOrLeak()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen1 = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        slots = slots.Publish(gen1, s1).State;

        // Next stream starts before gen1's cleanup or late publish runs.
        slots = slots.BeginStream();
        long gen2 = slots.StreamGeneration;
        var s2 = new FakeSurface("S2");
        slots = slots.Publish(gen2, s2).State;

        var staleEnd = slots.EndStream(gen1);
        Assert.Same(slots, staleEnd.State);
        Assert.Empty(staleEnd.SurfacesToDispose);
        Assert.False(staleEnd.State.Disposed);
        Assert.Same(s2, staleEnd.State.Pending);

        var staleSurface = new FakeSurface("StaleFromGen1");
        var stalePublish = slots.Publish(gen1, staleSurface);
        Assert.Same(slots, stalePublish.State);
        Assert.Equal([staleSurface], stalePublish.SurfacesToDispose);
        Assert.Same(s2, stalePublish.State.Pending);
    }

    [Fact]
    public void BeginStream_AfterDispose_ReArmsSlotsAndPreservesCounters()
    {
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long gen1 = slots.StreamGeneration;
        var s1 = new FakeSurface("S1");
        var s2 = new FakeSurface("S2");

        slots = slots.Publish(gen1, s1).State;
        slots = slots.Publish(gen1, s2).State;
        slots = slots.ClaimForRender().State;
        var disposed = slots.Dispose();
        slots = disposed.State;

        Assert.True(slots.Disposed);
        Assert.Equal([s2, s1], disposed.SurfacesToDispose);

        slots = slots.BeginStream();
        long gen2 = slots.StreamGeneration;
        Assert.False(slots.Disposed);
        Assert.True(gen2 > gen1);
        Assert.Equal(1, slots.FramesRendered);
        Assert.Equal(1, slots.FramesDropped);

        var s3 = new FakeSurface("S3");
        var p3 = slots.Publish(gen2, s3);
        Assert.Empty(p3.SurfacesToDispose);
        Assert.Same(s3, p3.State.Pending);
    }

    [Fact]
    public void DeterministicRandomSequence_NeverLeaksASurface()
    {
        // Conservation invariant: every allocated surface is either currently
        // held in one of the four slots or has been returned in SurfacesToDispose.
        var rng = new Random(379);
        var slots = PreviewSurfaceSlots<FakeSurface>.Empty.BeginStream();
        long currentGen = slots.StreamGeneration;
        var allocated = new HashSet<FakeSurface>(ReferenceEqualityComparer.Instance);
        var disposed = new HashSet<FakeSurface>(ReferenceEqualityComparer.Instance);
        var heldByProducer = new List<FakeSurface>();
        int nextId = 0;

        void RecordDispose(IReadOnlyList<FakeSurface> list)
        {
            foreach (var s in list)
            {
                Assert.True(disposed.Add(s), $"Surface {s} was disposed more than once.");
            }
        }

        for (int step = 0; step < 500; step++)
        {
            switch (rng.Next(7))
            {
                case 0:
                case 1:
                {
                    // Publish with either current or stale generation.
                    long gen = rng.Next(4) == 0 ? currentGen - 1 : currentGen;
                    bool reusable = rng.Next(3) != 0;
                    FakeSurface surface;
                    if (reusable && heldByProducer.Count > 0)
                    {
                        surface = heldByProducer[^1];
                        heldByProducer.RemoveAt(heldByProducer.Count - 1);
                    }
                    else
                    {
                        surface = new FakeSurface($"S{++nextId}", key: rng.Next(1, 3));
                        allocated.Add(surface);
                    }

                    var res = slots.Publish(gen, surface, reusable);
                    slots = res.State;
                    RecordDispose(res.SurfacesToDispose);
                    break;
                }
                case 2:
                {
                    var res = slots.ClaimForRender();
                    slots = res.State;
                    RecordDispose(res.SurfacesToDispose);
                    break;
                }
                case 3:
                {
                    int wantedKey = rng.Next(1, 3);
                    var res = slots.TakeRecycle(s => s.Key == wantedKey);
                    slots = res.State;
                    RecordDispose(res.SurfacesToDispose);
                    if (res.Surface is not null)
                        heldByProducer.Add(res.Surface);
                    break;
                }
                case 4:
                {
                    var res = slots.ClearRecycleSlots();
                    slots = res.State;
                    RecordDispose(res.SurfacesToDispose);
                    break;
                }
                case 5:
                {
                    var res = slots.EndStream(currentGen);
                    slots = res.State;
                    RecordDispose(res.SurfacesToDispose);
                    break;
                }
                case 6:
                {
                    slots = slots.BeginStream();
                    currentGen = slots.StreamGeneration;
                    break;
                }
            }
        }

        // Final teardown accounts for every single surface ever allocated.
        var finalDispose = slots.Dispose();
        RecordDispose(finalDispose.SurfacesToDispose);
        foreach (var s in heldByProducer)
            Assert.True(disposed.Add(s));

        Assert.Equal(allocated.Count, disposed.Count);
        Assert.True(allocated.SetEquals(disposed));
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace Periphery.Camera.Avalonia;

/// <summary>
/// Result of a pure transition on <see cref="PreviewSurfaceSlots{TSurface}"/>.
/// </summary>
/// <typeparam name="TSurface">Surface reference type managed by the slots.</typeparam>
/// <param name="State">The next immutable slot state.</param>
/// <param name="SurfacesToDispose">Surfaces displaced, rejected, or cleared by the transition. The shell disposes these outside any lock.</param>
internal readonly record struct PreviewSlotTransition<TSurface>(
    PreviewSurfaceSlots<TSurface> State,
    IReadOnlyList<TSurface> SurfacesToDispose)
    where TSurface : class;

/// <summary>
/// Result of claiming a reusable surface from <see cref="PreviewSurfaceSlots{TSurface}"/>.
/// </summary>
/// <typeparam name="TSurface">Surface reference type managed by the slots.</typeparam>
/// <param name="State">The next immutable slot state.</param>
/// <param name="Surface">A matching reusable surface, or <see langword="null"/> if the caller must allocate one.</param>
/// <param name="SurfacesToDispose">Non-matching recycled surfaces discarded during the claim. The shell disposes these outside any lock.</param>
internal readonly record struct PreviewRecycleResult<TSurface>(
    PreviewSurfaceSlots<TSurface> State,
    TSurface? Surface,
    IReadOnlyList<TSurface> SurfacesToDispose)
    where TSurface : class;

/// <summary>
/// Pure, immutable state machine for the 4-slot preview surface handoff
/// (<see cref="Pending"/>, <see cref="Front"/>, <see cref="RetireRecycle"/>,
/// and <see cref="DropRecycle"/>), stream generation tracking, and frame
/// render/drop counters.
/// </summary>
/// <remarks>
/// <para>
/// Functional core: zero locks, zero <see cref="Task"/>, zero Avalonia
/// controls or bitmaps, and zero disposal side effects. Every transition is
/// total and returns the surfaces the caller must dispose outside its lock,
/// guaranteeing that a <see cref="Publish"/> arriving after
/// <see cref="EndStream"/> or <see cref="Dispose"/> (or from a stale stream
/// generation) immediately surfaces its bitmap for disposal instead of leaking
/// it.
/// </para>
/// <para>
/// Two return slots feed the producer's steady-state two-surface rotation:
/// <see cref="DropRecycle"/> holds a surface superseded in <see cref="Pending"/>
/// before the UI thread ever saw it (safest first choice), and
/// <see cref="RetireRecycle"/> holds a surface retired from <see cref="Front"/>
/// during <see cref="ClaimForRender"/> (second choice). Non-reusable surfaces
/// (such as decoded JPEG bitmaps) are never placed in the return slots and are
/// returned in <see cref="PreviewSlotTransition{TSurface}.SurfacesToDispose"/>
/// as soon as they are superseded or retired.
/// </para>
/// </remarks>
/// <typeparam name="TSurface">Surface reference type managed by the slots.</typeparam>
internal sealed record PreviewSurfaceSlots<TSurface>
    where TSurface : class
{
    /// <summary>Empty initial state with generation 0 and no surfaces.</summary>
    public static PreviewSurfaceSlots<TSurface> Empty { get; } = new();

    /// <summary>Latest published surface waiting to be claimed by the render pass.</summary>
    public TSurface? Pending { get; init; }

    /// <summary>Whether <see cref="Pending"/> may be returned to a recycle slot when superseded or retired.</summary>
    public bool PendingReusable { get; init; }

    /// <summary>Currently displayed surface owned by the render pass.</summary>
    public TSurface? Front { get; init; }

    /// <summary>Whether <see cref="Front"/> may be returned to <see cref="RetireRecycle"/> when retired.</summary>
    public bool FrontReusable { get; init; }

    /// <summary>Reusable surface retired from <see cref="Front"/> on a render claim.</summary>
    public TSurface? RetireRecycle { get; init; }

    /// <summary>Reusable surface superseded in <see cref="Pending"/> before reaching render.</summary>
    public TSurface? DropRecycle { get; init; }

    /// <summary>Current stream generation. Incremented by <see cref="BeginStream"/>.</summary>
    public long StreamGeneration { get; init; }

    /// <summary>
    /// <see langword="true"/> after <see cref="EndStream"/> (for the current
    /// generation) or <see cref="Dispose"/> until the next <see cref="BeginStream"/>.
    /// </summary>
    public bool Disposed { get; init; }

    /// <summary>Total distinct frames claimed into <see cref="Front"/> by <see cref="ClaimForRender"/>.</summary>
    public long FramesRendered { get; init; }

    /// <summary>Total frames superseded in <see cref="Pending"/> before render claimed them.</summary>
    public long FramesDropped { get; init; }

    /// <summary><see langword="true"/> when a frame is waiting in <see cref="Pending"/>.</summary>
    public bool HasPending => Pending is not null;

    /// <summary>
    /// Advances <see cref="StreamGeneration"/> and clears <see cref="Disposed"/>,
    /// re-arming the slots for a new capture loop.
    /// </summary>
    /// <remarks>
    /// Existing <see cref="Pending"/> and <see cref="Front"/> surfaces are left
    /// intact to avoid flashing blank while the new stream produces its first
    /// frame; they are reclaimed naturally by the next publish, render claim,
    /// or recycle take.
    /// </remarks>
    public PreviewSurfaceSlots<TSurface> BeginStream() => this with
    {
        StreamGeneration = StreamGeneration + 1,
        Disposed = false,
    };

    /// <summary>
    /// Publishes <paramref name="surface"/> into <see cref="Pending"/> for
    /// <paramref name="generation"/>.
    /// </summary>
    /// <remarks>
    /// If the slots are disposed or <paramref name="generation"/> does not match
    /// <see cref="StreamGeneration"/>, <paramref name="surface"/> is returned
    /// immediately in <see cref="PreviewSlotTransition{TSurface}.SurfacesToDispose"/>
    /// without mutating state.
    /// </remarks>
    public PreviewSlotTransition<TSurface> Publish(
        long generation, TSurface surface, bool reusable = true)
    {
        ArgumentNullException.ThrowIfNull(surface);

        if (Disposed || generation != StreamGeneration)
            return new PreviewSlotTransition<TSurface>(this, [surface]);

        var stale = Pending;
        if (stale is null)
        {
            return new PreviewSlotTransition<TSurface>(
                this with
                {
                    Pending = surface,
                    PendingReusable = reusable,
                },
                []);
        }

        if (!PendingReusable)
        {
            return new PreviewSlotTransition<TSurface>(
                this with
                {
                    Pending = surface,
                    PendingReusable = reusable,
                    FramesDropped = FramesDropped + 1,
                },
                [stale]);
        }

        var displaced = DropRecycle;
        IReadOnlyList<TSurface> toDispose = displaced is null ? [] : [displaced];
        return new PreviewSlotTransition<TSurface>(
            this with
            {
                Pending = surface,
                PendingReusable = reusable,
                DropRecycle = stale,
                FramesDropped = FramesDropped + 1,
            },
            toDispose);
    }

    /// <summary>
    /// Moves <see cref="Pending"/> into <see cref="Front"/> if one is waiting,
    /// incrementing <see cref="FramesRendered"/> and retiring the previous front
    /// surface into <see cref="RetireRecycle"/> (when reusable) or returning it
    /// for disposal.
    /// </summary>
    public PreviewSlotTransition<TSurface> ClaimForRender()
    {
        if (Pending is null)
            return new PreviewSlotTransition<TSurface>(this, []);

        var newest = Pending;
        var newestReusable = PendingReusable;
        var retired = Front;
        var retiredReusable = FrontReusable;

        if (retired is null)
        {
            return new PreviewSlotTransition<TSurface>(
                this with
                {
                    Pending = null,
                    PendingReusable = false,
                    Front = newest,
                    FrontReusable = newestReusable,
                    FramesRendered = FramesRendered + 1,
                },
                []);
        }

        if (!retiredReusable)
        {
            return new PreviewSlotTransition<TSurface>(
                this with
                {
                    Pending = null,
                    PendingReusable = false,
                    Front = newest,
                    FrontReusable = newestReusable,
                    FramesRendered = FramesRendered + 1,
                },
                [retired]);
        }

        var displaced = RetireRecycle;
        IReadOnlyList<TSurface> toDispose = displaced is null ? [] : [displaced];
        return new PreviewSlotTransition<TSurface>(
            this with
            {
                Pending = null,
                PendingReusable = false,
                Front = newest,
                FrontReusable = newestReusable,
                RetireRecycle = retired,
                FramesRendered = FramesRendered + 1,
            },
            toDispose);
    }

    /// <summary>
    /// Takes a surface satisfying <paramref name="canReuse"/> from the return
    /// slots, preferring <see cref="DropRecycle"/> over
    /// <see cref="RetireRecycle"/>. Any non-matching surface encountered is
    /// removed and returned in <see cref="PreviewRecycleResult{TSurface}.SurfacesToDispose"/>.
    /// </summary>
    public PreviewRecycleResult<TSurface> TakeRecycle(Func<TSurface, bool> canReuse)
    {
        ArgumentNullException.ThrowIfNull(canReuse);

        var drop = DropRecycle;
        var retire = RetireRecycle;
        List<TSurface>? toDispose = null;

        if (drop is not null)
        {
            if (canReuse(drop))
            {
                return new PreviewRecycleResult<TSurface>(
                    this with { DropRecycle = null },
                    drop,
                    []);
            }

            toDispose ??= new List<TSurface>(2);
            toDispose.Add(drop);
            drop = null;
        }

        if (retire is not null)
        {
            if (canReuse(retire))
            {
                return new PreviewRecycleResult<TSurface>(
                    this with { DropRecycle = drop, RetireRecycle = null },
                    retire,
                    toDispose is null ? [] : toDispose);
            }

            toDispose ??= new List<TSurface>(2);
            toDispose.Add(retire);
            retire = null;
        }

        return new PreviewRecycleResult<TSurface>(
            this with { DropRecycle = drop, RetireRecycle = retire },
            null,
            toDispose is null ? [] : toDispose);
    }

    /// <summary>
    /// Clears only <see cref="DropRecycle"/> and <see cref="RetireRecycle"/>
    /// (for format changes), leaving <see cref="Pending"/> and
    /// <see cref="Front"/> on screen until the new format delivers a frame.
    /// </summary>
    public PreviewSlotTransition<TSurface> ClearRecycleSlots()
    {
        if (DropRecycle is null && RetireRecycle is null)
            return new PreviewSlotTransition<TSurface>(this, []);

        var toDispose = new List<TSurface>(2);
        if (DropRecycle is not null) toDispose.Add(DropRecycle);
        if (RetireRecycle is not null) toDispose.Add(RetireRecycle);

        return new PreviewSlotTransition<TSurface>(
            this with
            {
                DropRecycle = null,
                RetireRecycle = null,
            },
            toDispose);
    }

    /// <summary>
    /// Ends the stream identified by <paramref name="generation"/>. If it is
    /// still the current stream, clears all four slots, marks
    /// <see cref="Disposed"/> <see langword="true"/>, and returns every held
    /// surface for disposal. A stale generation is ignored.
    /// </summary>
    public PreviewSlotTransition<TSurface> EndStream(long generation)
    {
        if (generation != StreamGeneration)
            return new PreviewSlotTransition<TSurface>(this, []);

        return Dispose();
    }

    /// <summary>
    /// Unconditionally clears all four slots, marks <see cref="Disposed"/>
    /// <see langword="true"/>, and returns every held surface for disposal.
    /// Preserves <see cref="StreamGeneration"/>, <see cref="FramesRendered"/>,
    /// and <see cref="FramesDropped"/>.
    /// </summary>
    public PreviewSlotTransition<TSurface> Dispose()
    {
        var toDispose = new List<TSurface>(4);
        if (Pending is not null) toDispose.Add(Pending);
        if (Front is not null) toDispose.Add(Front);
        if (DropRecycle is not null) toDispose.Add(DropRecycle);
        if (RetireRecycle is not null) toDispose.Add(RetireRecycle);

        if (Disposed && toDispose.Count == 0)
            return new PreviewSlotTransition<TSurface>(this, []);

        return new PreviewSlotTransition<TSurface>(
            this with
            {
                Pending = null,
                PendingReusable = false,
                Front = null,
                FrontReusable = false,
                DropRecycle = null,
                RetireRecycle = null,
                Disposed = true,
            },
            toDispose);
    }
}

# M2D+ (experimental) visibility engine

Our own hidden-line engine, approved by the owner on 2026-12-22 as an option. Choose
**Visibility engine > M2D+ (experimental)** or wire `visibility = m2d`. Rhino HLD stays
the default, and its output, settings text and keys are unchanged.

**Status:** tested in Core and in Rhino 8.36 on .NET 8 and .NET 10. Not tried on a Mac.

## How it works

1. `ProjectionRoute` receives the same complete, prepared batch as HLD: culled, normalised,
   cut and capped, with clear glass already replaced by its lines.
2. `ProjectionBatch` meshes it and collects edges, tangent silhouettes and points. Raster uses the same code.
3. `IntervalEngine` (Core) computes where triangles hide each line. A triangle hides a straight
   segment where four linear conditions hold, so each hidden stretch is solved directly. There
   are no pixels and no samples. The work is divided over boxes of the drawing plane, and stops
   at the first solid layer in each box. Two cuts in a row that leave most of the pairs of a line and a triangle end it
   too: lines stacked at one height, such as a floor seen edge-on, never come apart.
4. The pieces are cut from the true curves and go through the ordinary crop, Cut precedence,
   min visible, tree/Key, placement, preview and Bake.

The result does not depend on the number of threads: ties are broken on index. Whether a triangle hides
a line is decided from those two alone, and boxes only leave out what a kept triangle hides as well.
One more surface in front therefore never brings a line back. A test checks this on random scenes,
and another compares the engine with the plain rule, every line against every triangle.

## Flush surfaces

A surface up to the drawing tolerance in front of a line that runs along it hides nothing. Where a line sinks into a
surface at an angle, that would leave a visible stub past the crossing at most corners, so the tolerance shrinks with
the angle: by the depth the line gains over four tolerances of its length. At slopes above about 1:4 nothing is left of it.

- Only the line and the plane of one triangle count. The answer is the same however a flat face is cut into
  triangles, and whatever else stands in front of the line.
- The price: a line that sinks at a very flat angle stays visible until it is almost the tolerance deep. With a tolerance
  of 0.5 mm that is about 4 mm of line at 1:12, 8 mm at 1:20 and 48 mm at 1:100.
- Four is measured on the public house. 1 leaves stubs at many corners, 4 to 10 score the same, and from 15 up
  visible edges of nearly flush roof tiles are lost.

## Curved faces

Flat facets stand in for curved faces, and short straight segments for curved lines. Both are
slightly off the true shape, so a line can end up just behind the facets of the face it lies on.
In the prototype this caused almost all wrongly hidden length: of 869 mm in one view of the public
house, 848 mm were the rims and outlines of round parts, hidden by their own face.

- **Mesh:** within 0.1 mm, or the drawing tolerance if that is smaller. Planar faces need no refinement.
- **Lines:** within a tenth of the mesh tolerance. The two errors add up, so the lines must be much finer.
- **Own faces:** a line's own faces hide it only when they are further in front than mesh error,
  line error and the edge's own tolerance together, measured square to the facet. A silhouette
  gets the drawing tolerance instead of an edge tolerance, because Rhino computes it to that.
  A full turn of a face, such as the near side of a pipe, still hides lines on its far side.
- **Steep facets:** near an outline, 0.1 mm sideways can be many millimetres in depth. The allowance therefore
  applies only as deep as the facet itself goes. A line below the facet's lowest corner is hidden.
- **Own faces keep the whole flush tolerance**, at any angle, because a facet's angle is not that of the true face.
- **Mesh inputs** are exact, so their edges get no allowance.

Checked outside Rhino with exact rays on the public house, with the mesh deliberately shifted
against the reference (mm of line, of about 1,831 m in jh-iso):

| View | Wrongly hidden | Wrongly visible | Lost ink | Not scored |
| --- | --- | --- | --- | --- |
| jh-iso | 21.5 | 268.0 | 0 | 39 m |
| jh-top | 10.1 | 29.8 | 0 | 408 m |
| jh-plan | 0.6 | 20.1 | 0.1 | 697 m |

The prototype, without the own-face rule, wrongly hid 868.7, 423.9 and 0.1 mm, and lost 412.0, 60.1 and 0.1 mm of ink.

"Not scored" is line too close to another surface or outline for the reference to call, so these
figures say nothing about it. That is a large part of jh-top and jh-plan. Exact rays (2 million per view) agree with
the table where they can decide, and leave out the same places.

Known limits:

- A line can still be wrong by about the mesh error where **another** round part touches or grazes it.
  This is the remaining wrongly visible length above.
- A round wall made of two half cylinders has two faces, and the second does not know the rim of
  the first. In a steep view of 16 holes, 71 mm of 7,056 mm stayed wrongly hidden, in stretches up to 6.9 mm.
- Within about 0.1 mm of the outline of a long, tilted round part, a line on its far side can stay visible.
  Measuring the distance to the sides of each facet instead broke the outline of a plain sphere into short
  pieces, because a facet does not know its neighbours.
- Sites of hundreds of kilometres: the rounding allowance grows with the drawing, so a steep, narrow wall may hide nothing.
- Lines that coincide can be drawn twice, as in Raster.

## When HLD takes over

The engine draws the whole view or none of it. Unknown geometry, bounds that are not finite, a face
that cannot be meshed, or any ordinary failure sends the complete batch to HLD with a grey remark.
Cancellation and critical failures (out of memory, access violation) propagate and never start HLD.
Cut-only and zero-depth views keep their path without projection.

## Memory

The reservation, worker sizing and macOS check are Raster's (`RasterPolicy`). If the fine mesh does
not fit, one coarser mesh is tried (8 times, and never finer than 0.1 mm), with a grey remark. If that
does not fit either, HLD draws the view. A coarser drawing is not kept for reuse. The engine counts its own tables against the same budget, in 64 bits.
These are estimates, not hard limits; the worker's Job Object is the hard limit.

## Keys and transport

`IntervalPolicy.Identity` enters only the keys of `m2d` drawings. Change it whenever the same
input may draw differently. The engine is recorded in `Report.Route`, which already travels with
a drawing, so there is no new stored member and the worker schema is unchanged. The mesh tolerance, counts and
estimated bytes are in Info.

The name shown to users is defined once, in `IntervalPolicy`.

## Native calls

Meshing, topology and silhouettes run one after another in Rhino's process and in parallel only in
our own workers. Sampling and cutting lines runs in parallel everywhere, on owned curve copies. This
is Raster's documented exception (owner, 2026-11-30), used here in the same way.

## Tests and bench

- `IntervalVisibilityTests`, `IntervalRuleTests`, `IntervalSettingTests`, `EngineKeyTextTests` (Core): no Rhino needed.
- `IntervalVisibilityRhinoTests` (licensed): see the [test instructions](../../../../tests/M2DPlus.Rhino.Tests/README.md).
- `tools/worker-bench/Run-M2DBench.ps1`: see the [bench instructions](../../../../tools/worker-bench/README.md).

Drawing times on 2026-12-22, .NET 10, 16 threads, median of three (HLD once), in seconds:

| View | M2D+ in a worker | M2D+ in Rhino's process | Raster | HLD |
| --- | --- | --- | --- | --- |
| jh-iso | 1.2 | 2.7 | 4.0 | 16.9 |
| jh-top | 1.2 | 4.3 | 1.2 | 6.6 |
| jh-plan (section) | 3.5 | 4.0 | 2.9 | 3.5 |
| owner-2 Plan A (section) | 18.2 | 45.7 | 14.8 | 40.0 |
| owner-2 Top | 8.6 | 48.1 | 9.5 | 73.9 |

Both owner-2 views fell back to the coarser mesh (0.8 mm): the fine one does not fit the memory reserved for them.
They are therefore drawn again each time instead of being reused.

Most of the time is Rhino's meshing. In Rhino's own process that runs one face after another, which is why it is
so much slower there.

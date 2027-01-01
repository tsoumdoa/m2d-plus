# M2D+ (experimental) visibility engine

Our own hidden-line engine, approved by the owner on 2026-12-22 as an option. Choose
**Visibility engine > M2D+ (experimental)** or wire `visibility = m2d`. Rhino HLD stays
the default, and its output, settings text and keys are unchanged.

**Status:** tested in Core and in Rhino 8.36 on .NET 8 and .NET 10. Not tried on a Mac.

## How it works

1. `ProjectionRoute` receives the same complete, prepared batch as HLD: culled, normalised,
   cut and capped, with clear glass already replaced by its lines.
2. `ProjectionBatch` meshes it and collects edges, tangent silhouettes and points. Raster uses the same code, except for
   [the mesher](#the-mesher).
3. `IntervalEngine` (Core) computes where triangles hide each line. A triangle hides a straight
   segment where four linear conditions hold, so each hidden stretch is solved directly. There
   are no pixels and no samples. The work is divided over boxes of the drawing plane, and stops
   at the first solid layer in each box. Two cuts in a row that leave most of the pairs of a line and a triangle end it
   too: lines stacked at one height, such as a floor seen edge-on, never come apart.
4. The pieces are cut from the true curves and go through the ordinary crop, Cut precedence,
   min visible, tree/Key, placement, preview and Bake.

The result does not depend on the number of threads: ties are broken on index. Whether a triangle hides
a line is decided from those two alone (for an outline and its own face, from that whole face), and boxes only leave out what a kept triangle hides as well.
One more surface in front therefore never brings a line back. A test checks this on random scenes,
and another compares the engine with the plain rule, every line against every triangle.

## The mesher

Inside Rhino's process its mesher does one face after another, which took most of the time of a large drawing. So M2D+ asks
Rhino only for the numbers: `BrepReader` copies every surface, edge and trim into plain records (`BodyData`), and `BodyMesher`
(Core) turns those into triangles on all threads, in any host. Reading stays serial in Rhino's process and is parallel in our workers.

- Spheres, cylinders and everything else made by turning an arc run by angle, and so do their trims. Their NURBS form does not.
  `BrepReader` rebuilds those trims in the parameters of the NURBS form, within about a tenth of the mesh tolerance.
- A body that cannot be read or that `BodyMesher` refuses goes to Rhino's mesher, whole. Info says how many did.
- Raster keeps Rhino's mesher for everything.
- `mesh-check` in the [bench](../../../../tools/worker-bench/README.md) measures both meshers against the real faces.

## Flush surfaces

A surface up to the drawing tolerance in front of a line that runs along it hides nothing. Where a line sinks into a
surface at an angle, that would leave a visible stub past the crossing at most corners, so the tolerance shrinks with
the angle: by the depth the line gains over four tolerances of its length. At slopes above about 1:4 nothing is left of it.

- Only the line and the plane of one triangle count. The answer is the same however a flat face is cut into
  triangles, and whatever else stands in front of the line. The exception is the allowance for own faces and free
  curves, see steep facets below.
- The price: a line that sinks at a very flat angle stays visible until it is almost the tolerance deep. With a tolerance
  of 0.5 mm that is about 4 mm of line at 1:12, 8 mm at 1:20 and 48 mm at 1:100.
- Four is measured on the public house. 1 leaves stubs at many corners, 4 to 10 score the same, and from 15 up
  visible edges of nearly flush roof tiles are lost.

## Curved faces

Flat facets stand in for curved faces, and short straight segments for curved lines. Both are
slightly off the true shape, so a line can end up just behind the facets of the face it lies on.
In the prototype this caused almost all wrongly hidden length: of 869 mm in one view of the public
house, 848 mm were the rims and outlines of round parts, hidden by their own face.

- **Mesh:** within 0.1 mm, or the drawing tolerance if that is smaller, but never finer than 0.01 mm. Planar faces need no refinement. A scene too large
  for that gets a coarser mesh, see [Memory](#memory).
- **Long facets:** a facet may be as long and thin as its face. Our mesher works that way, and Rhino's does with
  `GridAspectRatio = 0`. Its default of 6 slices a pipe into rings, which took 17 times the triangles on the public house and 14 times
  on owner-2. On strips bent like a hairpin it also cut straight across the bend, up to 152 mm off the face, and a large number
  is no better than the default: with 1000 it was up to 204 mm. With 0 those faces are within 0.2 mm, and with our mesher within 0.1 mm.
- **Lines:** within a tenth of the mesh tolerance. The two errors add up, so the lines must be much finer.
- **Own faces:** a line's own faces hide it only when they are further in front than mesh error,
  line error and the edge's own tolerance together, measured square to the facet. A silhouette
  gets the drawing tolerance instead of an edge tolerance, because Rhino computes it to that.
  A full turn of a face, such as the near side of a pipe, still hides lines on its far side.
- **Steep facets:** near an outline, 0.1 mm sideways can be many millimetres in depth. The allowance therefore
  ends below the facet's lowest corner, the same errors further down: what lies deeper is hidden. With long facets that corner can be
  far down: under a face at 100:1, a free curve 0.15 mm from the face shows although it is 15 mm behind it in the view.
- **Outlines** have a rule of their own. Their face hides them where it is more than the drawing tolerance in front, and only if it is so on
  both sides of them too, those errors away (0.21 mm at a drawing tolerance of 0.1). Next to an outline its face lies on one side only, but a
  facet there can reach 0.1 mm over the line and end well above it. By the rule for edges a ring (major radius 330, minor 110) tilted by
  1 degree lost 7 % of its outline, and owner-2 Top 1.8 m that HLD draws. On 7,952 random bent sheets that rule lost 2,152 of 26,160 m of
  visible outline, this one 1.9 m. Of 12,963 m that are hidden 2.3 m showed. Either needs another part of the same face that ends, turns or
  passes within about 0.4 mm of the line, or further with a mesh coarser than 0.1 mm.
  No test of a single facet does the same. Its height, its lowest corner and the distance to its plane were tried, and each let a fold show
  30 mm below a sheet 1 m high and 2 mm out of plumb, or below the same sheet sloping along its length.
  An outline along a sharp edge is judged like that edge, which is drawn as well. Seen exactly from the side, both halves of a pipe's end
  are outlines, and with its face on one side only the far half would show under the near one.
- **Own faces keep the whole flush tolerance**, at any angle, because a facet's angle is not that of the true face.
- **Free curves:** a curve object, or a line left by clear glass, names no face, but is often drawn on one. Any face may
  be the one, so all of them get the own-face allowance: 2.5 times the finest mesh (0.25 mm) square to the face, or mesh and
  line error if that is more. With 0.22 mm owner-2 Top lost 8 m of line that HLD draws, and with 0.3 mm it gained 10 m that HLD hides.
  In two views of a private model with many such curves on pipes, HLD shows them up to about 0.2 mm below the surface and
  hides them from about 0.3 mm. Measured along the view, as for edges, no single distance separates the two.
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
- An edge that three or more faces share gets the own-face allowance for two of them only.
- A free curve 0.2 to 0.3 mm below a curved surface can come out differently from HLD, either way: HLD is not consistent there.
- A free curve that passes behind a face at a flat angle shows until it is 0.25 mm deep, so it can leave a short stub at a joint.
  That is with the usual 0.1 mm mesh. A finer drawing tolerance makes it less, a coarser one or a coarser mesh more.

## Where it draws

M2D+ draws in Rhino's own process when the job fits in memory (owner, 2027-01-01). Starting a worker, sending it the scene and taking the
drawing back is more than half of [what a user waits for](#tests-and-bench). The price: a crash in Rhino's own code closes Rhino, and Rhino itself
grows while it draws, by about 2.5 GB for a large building.

- All views of the request must be M2D+, and at most one of them a section. Uncut views share the kept meshes, so they are quick one after
  another. Sections share nothing and are cut on one thread, so workers finish two of them sooner, side by side.
- [`IntervalMemory`](#memory) decides, with the memory that is free: before the job waits for Rhino's native slot, and again when it has it.
- Only the finest mesh is tried. If memory refuses it, or anything ordinary fails, the whole job is handed on to
  [the route of the other engines](../../../../docs/design/drawing-workers.md#which-drawings-come-here), and Info says why. Coarser meshes and HLD exist
  only there. Of uncut views the number of triangles stays known, so the next try can end before it meshes anything.

## When HLD takes over

The engine draws the whole view or none of it. Unknown geometry, bounds that are not finite, a face
that cannot be meshed, or any ordinary failure sends the complete batch to HLD with a grey remark. A job in Rhino's process is
[handed on](#where-it-draws) first. Cancellation and critical failures (out of memory, access violation) propagate: they are not handed on and never start HLD.
Cut-only and zero-depth views keep their path without projection.

## Memory

**In Rhino's process** nothing enforces a limit, so a job starts only when it fits. It may take 35 % of the RAM, but no more than 60 % of what is
free (`InProcessPolicy`). The estimate for preparing the scene comes off first, and the engine may count a third of the rest, at least
64 MiB. A third, because its tables are not all: Rhino's own memory, the capture and the finished drawing come on top. In a first drawing the process
grew by 2.3 (jh-iso), 2.6 (jh-plan), 3.1 (owner-2 Plan A) and 3.0 times (owner-2 Top) what the engine counted. Each further view of a set
adds its finished drawing, about 0.5 GB for owner-2. So owner-2 Top is drawn here with 4.2 GiB free and jh-iso with 1.0. A worker for owner-2 Top,
sized for HLD and with room for its reply, asks for about 12 GiB: what memory refuses here seldom fits there.

**In a worker**, and wherever else a job is handed on to, the reservation, worker sizing and macOS check are Raster's (`RasterPolicy`). The view
gets the finest mesh that fits: 0.1, 0.2, 0.4 or 0.8 mm, after the drawing tolerance itself (at least 0.01 mm) where that is finer, with a
grey remark when it is not the first. If none fits, HLD draws the view.
Triangles are charged as each body is finished, and a mesh that goes over the budget stops there.

A coarser drawing can be reused after an edit when it had the full reservation: that follows from the scene's cost, which
is in the view's key. With less memory free it is drawn again next time. The number of triangles decides the size, the same
in every run. Only when a scene is within a few megabytes of the limit can the timing of threads tip it, because their
working lists count too.

The engine counts its own tables against the same budget, in 64 bits. Rhino's meshes are released before its triangle table
is made, so the two are not added up. Between a 0.1 and a 0.2 mm mesh the measured peak grew by about 300 bytes per triangle; 320 are charged. That was with
the old, much larger meshes. Now Rhino's own memory while it meshes weighs more, and this count does not see it: a first drawing
of owner-2 Top grows the process by 2.0 GiB, of which the engine counts 0.7. Before it was 4.7 and 3.2 GiB. Nor does it see what our
own mesher holds while it works, about 15 KB for a plain box: 0.45 GiB for 32,000 of them.
These are estimates, not hard limits; the worker's Job Object is the hard limit.

## Drawing geometry and incremental visibility

For uncut views with more than its 192 MiB to spend, each scene cache or worker retains managed world-space Brep mesh vertices, indices and local face IDs across solves. The source identity, definition fingerprint, exact placement and tolerances must match. Face IDs are rebased to the current batch and vertices are projected from world coordinates on each solve. Bounds can be reused for the same transform. Changed bodies, cuts and temporary geometry without a matching prepared source take the normal path. Mesh inputs still need native topology for their edges.

The engine always rebuilds the grid, covers, clipped stroke segments and triangle membership. It compares each occupied cell against the previous completed grid using SHA-256 over its ordered triangle IDs and coordinates, segment indices, clipped ranges, segment coordinates, face IDs, error allowances, origin and tolerances. Only matching cells reuse hidden intervals. The engine recomputes the remaining cells and merges intervals into new pieces from current curves. A different grid or ordering can reduce reuse. The cached intervals never hold Rhino objects or published output.

The 192 MiB allowance includes 152 MiB of geometry, 8 MiB of triangle counts and two 16 MiB grids. Old geometry is trimmed under pressure. Recorded per-body counts can skip a fine attempt when their total exceeds the full budget. Every decision uses the current budget. A refusal due to cache pressure retries the same tolerance without the cache before considering coarser meshes. Clearing the scene cache or closing a tracked document retires the store. A view with less to spend, or a set with a section in it, releases retained geometry before drawing. A worker restart loses it. There is no disk cache or cross-process sharing.

See [the real-model measurements](../../../../docs/research/incremental-drawing.md).

## Keys and transport

`IntervalPolicy.Identity` enters only the keys of `m2d` drawings. Change it whenever the same
input may draw differently. The engine is recorded in `Report.Route`, which already travels with
a drawing, so there is no new stored member and the worker schema is unchanged. The mesh tolerance, counts and
estimated bytes are in Info.

The name shown to users is defined once, in `IntervalPolicy`.

## Native calls

Reading Breps, Rhino's mesher, topology and silhouettes run one after another in Rhino's process and in parallel only in
our own workers. All components share one native slot, so only one drawing at a time calls Rhino there. Cancel waits for the call that is running,
at most 0.1 s in owner-2. Sampling and cutting lines runs in parallel everywhere, on owned curve copies. This
is Raster's documented exception (owner, 2026-11-30), used here in the same way.

## Tests and bench

- `IntervalVisibilityTests`, `IntervalRuleTests`, `IntervalMemoryTests`, `IntervalSettingTests`, `EngineKeyTextTests` (Core): no Rhino needed.
  `SurfaceMeshingOutlineTests` compares outlines of random bent sheets, level and sloping, and of rings with what is truly in front of them.
- `IntervalVisibilityRhinoTests`, `IntervalVisibilityRouteTests` and `SurfaceMeshingRhinoTests` (licensed): see the [test instructions](../../../../tests/M2DPlus.Rhino.Tests/README.md).
- `tools/worker-bench/Run-M2DBench.ps1`: see the [bench instructions](../../../../tools/worker-bench/README.md).

Drawing times on .NET 10, 16 threads, in seconds. M2D+ on 2027-01-01, in brackets before long facets and our own mesher: the
first drawing in a fresh process, median of three. Raster (median of three) and HLD (once) on 2026-12-23:

| View | M2D+ in a worker | M2D+ in Rhino's process | Raster | HLD |
| --- | --- | --- | --- | --- |
| jh-iso | 1.2 (1.3) | 1.9 (3.2) | 4.4 | 18.8 |
| jh-top | 1.3 (1.5) | 3.3 (4.4) | 1.5 | 8.6 |
| jh-plan (section) | 3.2 (3.3) | 3.9 (4.5) | 3.3 | 4.7 |
| owner-2 Plan A (section) | 17.4 (18.5) | 19.2 (31.5) | 19.3 | 47.9 |
| owner-2 Top | 4.7 (7.0) | 9.7 (33.8) | 10.6 | 82.3 |

Compare the two M2D+ figures in a cell, not the dates: a run on another day can differ by a third. With the geometry kept:
the whole drawing again, and the hidden-line work alone after an edit of one body (medians of three):

| View | Drawn again, worker | Drawn again, Rhino | Edit, worker | Edit, Rhino |
| --- | --- | --- | --- | --- |
| jh-iso | 0.7 (0.8) | 1.3 (1.2) | 0.4 (0.5) | 0.7 (0.8) |
| owner-2 Top | 2.6 (4.8) | 6.3 (16.8) | 2.0 (5.2) | 5.4 (15.0) |

Peak memory of the process in the first drawing, in GiB, of which Rhino and the open model take 0.5 to 0.6:

| View | Worker | Rhino's process |
| --- | --- | --- |
| jh-iso | 0.8 (1.2) | 0.8 (1.2) |
| owner-2 Plan A | 1.5 (3.7) | 1.5 (3.7) |
| owner-2 Top | 2.6 (5.4) | 2.6 (5.4) |

In Rhino's process the largest part is now Rhino's silhouettes, one body after another: 4.1 of 9.7 s for owner-2 Top. Meshing takes 1.7 s, before 26.3.
In a section it is the cutting, which all engines share.

**What a user waits for** is longer than the drawing. In a worker, starting it, sending the scene and taking the drawing back weigh more than
the engine, which is why M2D+ [draws in Rhino's process](#where-it-draws) when it can. From a change in the document to the component's new
output, in Rhino's process and in brackets through a worker:

| View | First drawing, s | One object moved, s | Longest hold of the UI, s | Rhino's peak memory, GiB |
| --- | --- | --- | --- | --- |
| jh-iso | 4.8 (10.7) | 2.5 (5.1) | 0.16 (0.20) | 0.8 (1.6) |
| jh-plan (section) | 4.6 (8.5) | 4.5 (5.1) | 0.13 (0.14) | 0.4 (0.6) |
| owner-2 Plan A (section) | 25.2 (28.3) | 17.2 (18.5) | 0.12 (0.14) | 1.6 (1.8) |
| owner-2 Top | 11.6 (19.0) | 10.2 (11.7) | 0.22 (0.22) | 2.9 (3.5) |

Medians of three rounds on a busy PC with 32 threads, two for Plan A, one route right after the other. With only 8 threads the UI was not held
longer either. After an edit the worker is already running, so less is won, and Rhino's silhouettes take some of it back: they run on one thread
here and on all of them in a worker, 4.1 against 0.5 s for owner-2 Top.

Sets of views in seconds, one after another in Rhino's process and in brackets side by side in workers, one run each:

| Set | First drawing | One object moved |
| --- | --- | --- |
| jh, four uncut views | 9.0 (12.2) | 7.8 (10.3) |
| jh, eight uncut views | 15.1 (21.3) | 13.9 (21.5) |
| owner-2, four uncut views | 25.2 (27.9) | 24.5 (21.2) |
| jh, two sections | 7.4 (8.2) | 6.2 (6.1) |
| owner-2, two sections | 40.1 (29.5) | 32.7 (21.5) |

That was with up to four workers at once, each with 2.5 GB for owner-2. With fewer than 32 threads there are
[one or two](../../../../docs/design/drawing-workers.md#pool-and-admission).

The drawings of 2027-01-01 against HLD, in metres of line, in brackets before long facets, the rule for free curves and our own
mesher. HLD makes mistakes too, and its own result moves by a metre or two from run to run, so this is a difference and not an error:

| View | Mesh | Visible, HLD hides it | Hidden, HLD shows it | Raster: the same two |
| --- | --- | --- | --- | --- |
| jh-iso | 0.1 mm | 25.9 (25.8), 0.94 % | 31.1 (31.1), 1.73 % | 34.6, 27.8 |
| jh-top | 0.1 mm | 1.8 (1.8), 0.05 % | 10.9 (10.9), 0.73 % | 4.3, 10.0 |
| jh-plan | 0.1 mm | 2.7 (2.7), 0.23 % | 0.1 (0.1), 0.02 % | 2.7, 1.1 |
| owner-2 Plan A | 0.1 mm | 12.5 (6.7), 0.96 % | 24.3 (31.6), 2.17 % | 7.7, 46.0 |
| owner-2 Top | 0.1 mm | 32.4 (31.1), 0.97 % | 73.4 (77.2), 2.58 % | 19.2, 117.0 |

The referee without Rhino (true visibility, public house) finds no false and no lost ink in jh-iso and jh-top.

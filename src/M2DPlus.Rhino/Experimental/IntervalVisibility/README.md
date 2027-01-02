# M2D+ (experimental) visibility engine

Our own drawing engine, approved by the owner on 2026-12-22 as an option. Choose
**Visibility engine > M2D+ (experimental)** or wire `visibility = m2d`. Rhino HLD stays
the default, and its output, settings text and keys are unchanged.

**Status:** tested in Core and in Rhino 8.36 on .NET 8 and .NET 10. Not tried on a Mac.

## How it works

Plans, sections, elevations and 3D views take one path. Rhino reads the objects out and makes the finished curves. It does not cut, outline or
hide anything.

1. **The object.** `ShapeReader` turns each object that is not known yet into plain numbers, and [our mesher](#the-mesher) does the rest. The result
   is an `ObjectShape` (Core): triangles with shared corners, which of them meet, which way is out, and the edges. It depends on nothing but the
   object, so one serves every view and every place where a block puts it.
2. **The object in a view.** `ShapeInView` (Core) finds where the plane cuts it (`CutRegion`), which triangles can hide something, and which lines
   may be seen. It knows no other object.
3. **What is hidden.** `IntervalEngine` (Core) computes where triangles hide each line. A triangle hides a straight
   segment where four linear conditions hold, so each hidden stretch is solved directly. There
   are no pixels and no samples. Every line is solved on its own. It goes down a tree of boxes to the triangles near it, large ones
   first, and stops when nothing of it is left. Up to 16 segments in a row go together, and one instruction tests a segment
   against four triangles on most processors. Threads share only the finished tree.
4. **Every line once.** `SingleLines` (Core) takes away what lies on another line.
5. **The drawing.** `KeptDrawing` (Core) holds the result, which [stays for the next one](#what-is-kept). `IntervalDrawing` makes curves and regions
   of it. From there on they go the way of every engine: fade and Beyond, min visible, tree/Key, placement, preview and Bake.

The hidden part of a line is the union of what each triangle hides, so neither the number of threads nor the order of the triangles
changes a single bit of it. Whether a triangle hides a line is decided from those two alone (for an outline and its own face, from that
whole face), and the tree only leaves out triangles that do not reach the line. One more surface in front therefore never brings a line
back. A test checks this on random scenes, another compares the engine with the plain rule, every line against every triangle, and a
third keeps every bit as it is.

## What is drawn

- **Cuts.** The plane is followed from triangle to triangle. What it cuts of a closed part of an object is a region with its holes. Of anything else it
  is a line without a fill. The corners lie on the edges themselves. Between them the line is straight through a flat face, and
  [a true curve](#true-curves) through a round one. What lies in the plane is not cut but seen from above, and a body that only stands on the plane
  keeps its foot. A cut hides what is under it.
- **Parts.** One object may have several, such as the pieces of a joined mesh, and each is cut by itself. The smallest part around one decides: it is
  a hollow there, unless the one around it is a hollow itself. In a mesh it must also look the other way, or it is a solid in a solid, such as a post
  in a wall. A part with an edge where more than two faces meet is not closed. In a mesh that can also be two boxes that touch along an edge: they
  are cut, but not filled.
- **The crop** takes each region with its holes by itself, because parts of an object may overlap. A hollow that ends at the crop is open there: a view
  of a room that ends at its walls shows nothing of them.
- **Edges.** Where faces meet at an angle, and where a face ends. With `tangents` and `seams` the smooth ones too.
- **Outlines.** An edge with only one of its faces turned to the viewer is always drawn. On a round face the outline runs where the surface turns
  away, and [`FaceTracer`](#true-curves) follows it there. It ends on an edge, and where the outline goes on along that edge, both have the same
  place to change over.
- **Mesh objects** are drawn as by Rhino HLD: there is an edge where neighbours meet at an angle and do not share their vertices, and where the mesh
  ends. Everywhere else a mesh shows only its outline.
- **Clear glass** (`glass = clear`) can be cut and is drawn, but hides nothing, not even itself.
- **The far end.** With `farclip = line` there is a line where the back plane cuts an object, as far as it is seen.
- **What the clipping plane leaves alone** is drawn whole. A cut behind it gets no fill and its outline is Unresolved, as with the other engines.
- **Cuts that overlap** in different styles are all filled, as by HLD. Info does not say so here: looking for them takes longer than the drawing.
- **Where one object runs into another** there is no line, as in HLD: no edge of either lies there. But HLD often still shows an edge that is sunk into
  something by a few millimetres, such as the back of a thin slat on a wall. Here it is hidden.

Each line is drawn once in the whole drawing. Things that touch share an edge, and things in a row show the same outline. A cut line stays, then a
visible line goes before a hidden one, then the nearer one, then the longer one. Lines count as one where they run in the same direction within the
mesh tolerance of each other. The sides of round lines may differ a little in direction.

## True curves

What is round comes out as one curve that can be snapped to, dimensioned and exported, and not as a chain of short lines. That goes for edges,
outlines, cuts and the far end:

- a **line** where it is straight in the drawing, also when it is an arc that is seen from its side. Where such an arc runs back over itself, each
  place is drawn once.
- an **arc** or a circle where it is one in the drawing too,
- else a **NURBS curve**: the edge itself, or for an outline or a cut a smooth curve of degree 3 with few points.

`FaceTracer` (Core, `SurfaceTracing`) finds on the surface where a round face turns away, and where a plane cuts it. The triangles only say which way
the line goes. Every place of it is then found on the surface, and `CurveFitter` lays a line, an arc or a curve through them, within a hundredth of a
millimetre (a tenth of the mesh tolerance). A curve has a corner only where the truth has one.

What is hidden is worked out with points on these curves. A piece of a line remembers where on its curve it starts and ends, and that part of the
curve is drawn. So the curve is true, and its ends are where the triangles hide it, within about the mesh tolerance.

The curve of a cut starts and ends exactly on the corners that the cut has on the edges of the face. So a border is always closed, and two faces share
the place where they meet. Where the crop ends a curve, its straight side goes on from there. The area of a region is that inside its curves.

Still approximate:

- A line ends on the edge of its face. In a model whose edges lie beside their surfaces an outline is off the surface by as much as the edge, and the
  last piece of a cut runs over to it.
- An outline that stands out by less than the triangles can miss, 0.1 mm, can be left out. In the same way a cut that leaves its face for less than
  that follows the edge.
- Where a plane goes exactly through a saddle of a surface, two lines cross. There the cut can turn off up to 2 mm early.
- Two curves of a border can cross by a few thousandths of a millimetre where a body touches itself.
- A curve that passes the crop by less than the drawing tolerance is not cropped.
- Mesh objects, and bodies that our mesher refuses, have no surface to follow. Their outline runs along the sides of triangles, and their cut is
  straight from one side to the next.

## The mesher

Inside Rhino's process its mesher does one face after another, which took most of the time of a large drawing. So M2D+ asks
Rhino only for the numbers: `BrepReader` copies every surface, edge and trim into plain records (`BodyData`), and `BodyMesher`
(Core) turns those into triangles on all threads, in any host. Reading is serial everywhere: the same Brep on two threads takes Rhino down.

- Spheres, cylinders and everything else made by turning an arc run by angle, and so do their trims. Their NURBS form does not.
  `BrepReader` rebuilds those trims in the parameters of the NURBS form, within about a tenth of the mesh tolerance.
- A body that cannot be read or that `BodyMesher` refuses goes to Rhino's mesher, whole, and keeps its own edges. Info says how many did.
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

While the engine looks for what is hidden, flat facets stand in for curved faces, and short straight segments for curved lines. Both are
slightly off the true shape, so a line can end up just behind the facets of the face it lies on.
Without the rules below, 848 mm of the rims and outlines of round parts in one view of the public house were hidden by their own face.

- **Mesh:** within 0.1 mm, or the drawing tolerance if that is smaller, but never finer than 0.01 mm. Planar faces need no refinement. A scene too large
  for that gets a coarser mesh, see [Memory](#memory).
- **Long facets:** a facet may be as long and thin as its face. Our mesher works that way, and Rhino's does with
  `GridAspectRatio = 0`. Its default of 6 slices a pipe into rings, which took 17 times the triangles on the public house and 14 times
  on owner-2. On strips bent like a hairpin it also cut straight across the bend, up to 152 mm off the face, and a large number
  is no better than the default: with 1000 it was up to 204 mm. With 0 those faces are within 0.2 mm, and with our mesher within 0.1 mm.
- **Lines:** an edge has the points of the triangles beside it. Free curves are followed within a tenth of the mesh tolerance, outlines within a fifth:
  the two errors add up, so what may run anywhere on a face must be finer than its facets.
- **Own faces:** a line's own faces hide it only when they are further in front than mesh error,
  line error and the edge's own tolerance together, measured square to the facet. An outline
  gets the drawing tolerance instead of an edge tolerance.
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
- **Free curves:** a curve object names no face, but is often drawn on one. Any face may
  be the one, so all of them get the own-face allowance: 2.5 times the finest mesh (0.25 mm) square to the face, or mesh and
  line error if that is more. With 0.22 mm owner-2 Top lost 8 m of line that HLD draws, and with 0.3 mm it gained 10 m that HLD hides.
  In two views of a private model with many such curves on pipes, HLD shows them up to about 0.2 mm below the surface and
  hides them from about 0.3 mm. Measured along the view, as for edges, no single distance separates the two.
- **Mesh inputs** are exact, so their edges get no allowance.

Known limits:

- A line can still be wrong by about the mesh error where **another** round part touches or grazes it.
  It is a part of what the [judge](#tests-and-bench) finds in owner-2.
- A round wall made of two half cylinders has two faces, and the second does not know the rim of
  the first. In a steep view of 16 holes, 71 mm of 7,056 mm stayed wrongly hidden, in stretches up to 6.9 mm.
- Within about 0.1 mm of the outline of a long, tilted round part, a line on its far side can stay visible.
  Measuring the distance to the sides of each facet instead broke the outline of a plain sphere into short
  pieces, because a facet does not know its neighbours.
- Sites of hundreds of kilometres: the rounding allowance grows with the drawing, so a steep, narrow wall may hide nothing.
- Some lines are still drawn twice, such as round ones that run beside each other: about 20 of 8,752 m in jh-iso and 83 of 10,173 m in owner-2 Top.
- An edge that three or more faces share gets the own-face allowance for two of them only.
- A free curve 0.2 to 0.3 mm below a curved surface can come out differently from HLD, either way: HLD is not consistent there.
- A free curve that passes behind a face at a flat angle shows until it is 0.25 mm deep, so it can leave a short stub at a joint.
  That is with the usual 0.1 mm mesh. A finer drawing tolerance makes it less, a coarser one or a coarser mesh more.

## What is kept

`KeptDrawings` keeps the last drawing of each view of each component, and the shapes in it, which all views share. Whether a triangle hides a line
depends on those two alone, and whether a line is drawn twice only on the lines at that place. So after an edit only what changed is read and meshed
again, and only the lines at its old and new places are looked at again, all in one go. The result is the same as from scratch. Tests compare the
two on random edits.

- A drawing never changes. The next one shares what stayed the same with it, so an update that is cancelled or fails leaves the last one as it was.
- A shape belongs to the stable name of its object, the fingerprint of its content, a scale that a block gives it, and the mesh and angle tolerance.
- A view with an automatic depth stays the same when the model grows. A plane that moves is another view: it is drawn anew, from the kept shapes.
- It may take a 32nd of the memory, and at least 256 MB. Then the views that were not used for longest go first.
- It goes with the scene cache, when the component or the document closes, when another engine needs the memory, and when a job is handed on. A worker that restarts
  has lost it. There is no disk cache, and processes share nothing.
- How many triangles each shape takes stays known, so a try that cannot fit ends before anything is meshed.

## Where it draws

M2D+ draws in Rhino's own process when the job fits in memory (owner, 2027-01-01). Starting a worker, sending it the scene and taking the
drawing back takes longer than the drawing itself. The price: a crash in Rhino's own code closes Rhino, and Rhino itself grows while it draws, by
about 0.9 GB for a large building.

- All views of the request must be M2D+. They are drawn one after the other, and share their shapes: four sections of the house take 1.9 s, and
  0.3 to 0.5 s after an edit. Side by side in workers they took 5.8 s, and 1.7 to 3.1 s.
- [`IntervalMemory`](#memory) decides, with the memory that is free: before the job waits for Rhino's native slot, again when it has it, and before
  each further view, because the drawings that are done stay in memory.
- Only the finest mesh is tried. If memory refuses it, or anything ordinary fails, the whole job is handed on to
  [the route of the other engines](../../../../docs/design/drawing-workers.md#which-drawings-come-here), and Info says why. Coarser meshes and HLD exist
  only there.

## When HLD takes over

The engine draws the whole view or none of it. An unknown unit, a body that neither mesher can do, or any other ordinary failure sends the view to
Rhino HLD, with a grey remark. A job in Rhino's process is [handed on](#where-it-draws) first. Cancellation and critical failures (out of memory,
access violation) propagate: they are not handed on and never start HLD.

## Memory

**In Rhino's process** nothing enforces a limit, so a job starts only when it fits. It may take 35 % of the RAM, but no more than 60 % of what is
free (`InProcessPolicy`). The estimate for preparing the scene comes off first, and the engine may count a third of the rest, at least
64 MiB. A third, because it counts its own tables only. In a first drawing of owner-2 Top they take 0.3 GB, and with what was read, the finished
curves and the component's outputs the process grew by 0.9. So owner-2 Top is drawn here with 2.0 GB free and jh-iso with 0.6. A worker for owner-2
Top, sized for HLD and with room for its reply, asks for about 12 GB: what memory refuses here seldom fits there.

**In a worker**, and wherever else a job is handed on to, the reservation, worker sizing and macOS check are Raster's (`RasterPolicy`). The view
gets the finest mesh that fits: 0.1, 0.2, 0.4 or 0.8 mm, after the drawing tolerance itself (at least 0.01 mm) where that is finer, with a
grey remark when it is not the first. If none fits, HLD draws the view.

What is counted: 200 bytes for each triangle of a new shape, which is its share of the corners and of the mesher's working memory, as soon as its body
is finished, so a mesh that goes over the budget stops there. Then 80 bytes for each triangle that is looked at, and the tree and the
working lists by their size. Shapes that are kept are paid for already. These are estimates, not hard limits. Only a worker has one, its Job Object.

A coarser drawing can be reused after an edit when it had the full reservation: that follows from the scene's cost, which
is in the view's key. With less memory free it is drawn again next time. The number of triangles decides the size, the same
in every run. Only when a scene is within a few megabytes of the limit can the timing of threads tip it, because their
working lists count too.

## Keys and transport

`IntervalPolicy.Identity` enters only the keys of `m2d` drawings. Change it whenever the same
input may draw differently. The engine is recorded in `Report.Route`, which already travels with
a drawing, so there is no new stored member and the worker schema is unchanged. The mesh tolerance, counts and
estimated bytes are in Info.

The name shown to users is defined once, in `IntervalPolicy`.

## Native calls

Reading objects runs on one thread, and so does Rhino's mesher where it has to help. All components share one native slot, so only one drawing at a
time calls Rhino there. Cancel waits for the call that is running. Finished curves are made in parallel, each from numbers of its own.

## Tests and bench

- `KeptDrawingTests`, `JudgedDrawingTests`, `ShapeCutTests`, `CutRegionTests`, `IntervalVisibilityTests`, `IntervalRuleTests`,
  `IntervalMemoryTests`, `IntervalSettingTests` and `EngineKeyTextTests` (Core) need no Rhino. `SurfaceMeshingOutlineTests` compares outlines of random bent sheets, level and
  sloping, and of rings with what is truly in front of them. `SurfaceTracingTests` compares outlines and cuts with surfaces
  where they are known.
- `IntervalDrawingTests` compares what the component hands out with Rhino's way, for everything that can be asked of a view. `IntervalVisibilityCurveTests`
  looks at every curve of round things: what kind it is, and how far it is from its surface. With `IntervalVisibilityRhinoTests`,
  `IntervalVisibilityRouteTests` and `SurfaceMeshingRhinoTests` they need a licence: see the [test instructions](../../../../tests/M2DPlus.Rhino.Tests/README.md).
- `component-bench` and `m2d-bench`: see the [bench instructions](../../../../tools/worker-bench/README.md).
  `tools/interval-lab` times `IntervalEngine` alone, without Rhino, on what it was given for a view.

**What a user waits for**, from a change in the document to the component's new output, on 2027-01-02 in Rhino's process (.NET 10, 32 threads):

| View | First drawing, s | One object moved, s | Without hidden lines, s | With HLD, s | Longest hold of the UI, s | Rhino's memory before and at the peak, GB |
| --- | --- | --- | --- | --- | --- | --- |
| jh-iso | 1.6 | 0.3 | 1.5, then 0.2 | 16, then 16 | 0.05 | 0.3, 0.6 |
| jh-plan | 1.1 | 0.1 | 1.0, then 0.1 | 4.9, then 4.0 | 0.05 | 0.4, 0.4 |
| owner-2 Plan A | 2.4 | 0.4 | 2.2, then 0.3 | 50, then 43 | 0.05 | 0.4, 1.0 |
| owner-2 Top | 3.5 | 0.5 | 3.0, then 0.3 | 72, then 71 | 0.05 | 0.4, 1.3 |

**The judge.** `component-bench --judge` looks at the drawing that the component hands out. [`DrawingJudge`](../../../../tools/measurement/DrawingJudge.cs)
knows the model, meshed five times as fine, and looks at every triangle at a place. It shares the mesher with the engine, and nothing of how a
drawing is made. In metres of line, the same for the first drawing and after one object moved:

| View | Not drawn | of what is seen | Drawn as visible, and is not | of what is drawn as visible |
| --- | --- | --- | --- | --- |
| jh-iso | 0.0 | 1,389.5 | 0.0 | 1,801.7 |
| jh-plan | 0.0 | 600.6 | 0.0 | 626.3 |
| jh, a section along | 0.0 | 324.1 | 0.0 | 288.4 |
| jh, a section across | 0.0 | 325.4 | 0.0 | 273.2 |
| jh, one side | 0.0 | 471.2 | 0.0 | 622.5 |
| jh, another side | 0.0 | 696.6 | 0.0 | 1,005.2 |
| owner-2 Plan A | 0.2 | 1,292.5 | 1.5 | 1,098.6 |
| owner-2 Top | 2.2 | 2,334.2 | 1.6 | 2,477.5 |

In owner-2 what is drawn and is not visible is nearly all of one kind: curves 0.2 to 0.35 mm under the surface they are drawn on, which count as on it up
to 0.25. What is not drawn in Top is mostly edges of five small parts whose own faces pass through each other. The rest is on the one body that goes to
Rhino's mesher.

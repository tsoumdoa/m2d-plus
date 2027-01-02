# Worker benchmark

Build the solution and this project in Debug or Release; use an existing compatible
Rhino.Inside resolver. All Rhino processes are owned by the harness. Models/evidence
stay outside git under `~/.t3/m2d-plus-models`; never overwrite existing evidence.

Current commands (see Program.cs for the complete replay/transport arguments):

- `pipe-gate <resolver> [--repeats 3] [--baseline path] [--update-baseline]`
  measures Pipes wrong-visible and wrong-hidden against repeated HLD on the
  owner/copy matrix.
  See [fixture definitions, receipts and baseline limits](PipePoc/README.md#regression-gate).
- `mesh-check <resolver> <label> [tolerance in mm = 0.1] [--ours]` measures our own mesher against the real faces, then Rhino's mesher as
  Raster uses it, as the baseline. It reports reading and meshing time, triangles, why bodies failed, the furthest a triangle lies from
  its surface and on which face, faces with too little or too much area, and cracks in closed bodies. Rhino answers where a surface is and how large a face is.
  It asks at most 150 triangles per face, so a single bad one on a large face can be missed. `--ours` leaves out the baseline. Holds the timing mutex.
- `mesh-export <resolver> <label> <file>` writes the Breps the engine sees for `tools/mesh-lab`, after checking what was read against
  Rhino. The files hold model geometry: keep them outside git. Both commands use `jh-iso` for the public house and Top for other models.
- `outline-export <resolver> <label> <bodies file> <new file>` writes what Rhino finds as the outlines of those bodies, asked as the engine asks,
  in five directions. `tools/mesh-lab <bodies file> outlines=<new file>` compares our own outlines with them without Rhino. Keep this file outside git too.
- `m2d-bench <resolver> <label> <view> <new-output-folder> [--repeats=3] [--no-hld] [--view-request=<external-json>]` draws one view with
  M2D+ (with a worker's settings, and in Rhino's process as the product does it), Raster and HLD. It records projection
  time split into reading, meshing and classification, whole-drawing time, peak memory, the difference
  from HLD, and the drawings side by side as pictures. `Run-M2DBench.ps1 -Resolver <resolver> -Output <new-folder>
  -PlanARequest <request.json>` runs jh-iso, jh-top, jh-plan, owner-2 Plan A and owner-2 Top, one process each.
  Set `DOTNET_ROLL_FORWARD=LatestMajor` for .NET 10. Plan A comes from an archived request, as in Raster's bench.
  Use `--m2d-only` to skip both comparison engines. The two M2D+ modes each write a SHA-256 digest
  of the ordered class, source and geometry keys to compare between builds. The digest excludes metadata and hatches.
  Use `--export` to write what the engine is given for the view, and again after moving the object that `component-bench` moves, as
  `first.bin` and `edit.bin` for `tools/interval-lab`. The files hold model geometry: keep them outside git.
- `component-bench <resolver> <label> <view> <worker-directory> <new-file.json> [--edits=3] [--settings=visibility=m2d] [--view-request=<external-json>] [--digest=<new-file.txt>] [--judge]`
  measures what a user waits for: the real component, from a change in the document to the new output. It draws once and then moves one
  object at a time, in a section one that is cut. It records the seconds, how long it takes until the engine starts and with what (Rhino's events,
  Grasshopper's solution, the pause, reading, preparing), the longest time the UI thread was held, by garbage collection too, where the view was
  drawn, the component's own timings and the private memory of Rhino before, at the peak and after. A headless document raises no events, so the
  bench raises them (`tools/measurement/RhinoEvents.cs`), and the component does what it does in Rhino with a window. Build the solution in Release first;
  the worker directory is `src/M2DPlus.Worker/bin/Release/net10.0-windows`. Holds the timing mutex. `--digest` also writes what every run published.
  Several views, for one component, are joined by `+`; `--judge` takes one.
  `--judge` says for every run how many of the curves handed out are of no use, and how much line is missing, wrong, hidden although it is seen,
  and drawn twice, and where the worst of it is:
  `tools/measurement/DrawingJudge.cs` looks at the model itself, meshed five times as fine. It works for every engine, and takes up to half a minute per run.
- `output-digest <resolver> <worker-directory> <new-folder> [--engines=hld,raster,m2d,pipes]` draws the small fixtures with the real component and writes
  what it published, in order: every piece with its source, key, depth curve, depths and intensity, every cut region with its loops, edges, area,
  hatch and style, and every Grasshopper output with its path. The settings cover `tree`, `beyond`, `fade`, `min visible`, `cuts = merge`, `hidden = off`,
  a turned Target and a moved object. Two builds publish the same when the printed digests are equal; the files say where they differ. Run it from
  the repository root. Times, the build and where a view was drawn are left out, and so are a region's edges and area (the lines that start with `cut`):
  they are evidence of the solve, and nothing published reads them. HLD runs on one thread here, because on several it does not repeat.
- `engine <resolver> <model> <new-output-folder>` profiles threaded HLD, hidden on/off.
- `hld <resolver> <model> <new-output-folder> <variant>` retains raw native controls;
  native audit is removed and native compute remains threaded.
- `cutonly <resolver> <model> <new-output-folder> [building|long|offset:<mm>|pool:<mm>]`
  checks independently certified Cut/Hatch and zero HLD calls for cut-only. Fresh
  normal-result hashes are observations, not equality gates.
- `export`, `workers`, `pool`, `dump`, `restore`, `identity`, `load` and memory probes
  retain owned scene/request/result archives, strict handshake and resource checks.
  Native restoration of one result stays a strict lossless byte gate.

Independent threaded solves may differ. Use the licensed fixture gates for classed
loci at declared tolerances, topology/area, ordered inputs and policy/fingerprints.
`engine-fast-report.py <evidence-root>` summarizes the current hidden-on/off records.
Kernel, exact/fast comparison, planar-kernel generation and verifier/dense-audit
commands are retired at `archive/exact-engine`, `0cfc171` (beta.8). Historical findings
retain their original fingerprints and do not certify the HLD-only policy.

Scope-first capture replay (all generated models and output folders stay under `M2D_MODELS`):

- `scope <resolver> <model> <new-output> <case:n[:count]|storey|warm-storey|elevation|warm-elevation|warm-tenth|tenth|ninety|full|building|section|sectionbox|terrain>`.
  `SCOPE_BENCH_REPEATS` defaults to 2, `SCOPE_BENCH_WARMUPS` to 1; `SCOPE_BENCH_INPUTS=1`
  records exact ordered HLD input hashes. Identity archives include both quarantine flags.
- `scope-conversions <resolver> <new-model.3dm>` generates 2,500 extrusions and 25 SubDs.
  Warm modes seed capture and drawing in the same SceneCache, edit a top-storey extrusion outside the box, then measure the rerun.
  Results separate UI active capture time, wall capture time, max Step time and initial enumeration.
- `scope-terrain <resolver> <new-model.3dm>` generates a small 256-tile control; never campus.
- `scope-export <resolver> <new-output>` exits its licensed exporter before
  `scope-worker <output> <matching-worker-directory>` starts one persistent worker for two views.
  The coordinator never initializes Rhino. A second batch supplies no scene bytes to verify scene reuse;
  sequential crash/cancel/deadline/stale/runtime/memory/idle checks follow after that worker exits.
  Export afresh after a build/fingerprint change.

- `scope-storeys <resolver> <new-model.3dm>` generates ten storeys with slabs, columns, facade openings,
  interiors and a Brep/Extrusion/SubD mix. `storey` and `elevation` use authored finite boxes.
- `scope-corpus <resolver> <models-root> <section-fixtures> <output>` replays all view-box descriptors
  except curved-M and the section fixtures with an explicit-depth rectangle. Use one measured run, zero warmups.
- `scope-compare <resolver> <main-output> <branch-output> <output>` runs bidirectional RTree locus sampling
  at 1.25 x tolerance, with class/Profile/SolvedClass agreement, exact cut/hatch archives and fixed frames.
  It permits engine fingerprint differences only in this research reader; native/runtime fingerprints must match.
  Drawing archives accompany each timing row, so the same comparator can check benchmark outputs.

V2 measurements include CPU time and lifetime peak commit/working set (startup and warmup
are included in the peaks). `SCOPE_BENCH_RESUME=1` skips completed result folders during
corpus recovery. The locus tool returns nonzero when any pair fails; preserve that result.
Its short-curve parameter fallback and per-case mismatch examples are documented in
`docs/research/scope-first.md`; it never widens the 1.25 x matching tolerance.

Attribution controls are research-only (internal `NativeSettings`, never parsed from product settings):
`SCOPE_BENCH_SINGLE_THREAD=1` passes `multipleThreads: false` to HLD and preserves the flag in archives.
`SCOPE_BENCH_PIN_MAIN=<main corpus root>` with `SCOPE_BENCH_OUTPUT_ROOT=<candidate corpus root>`
uses each matching main row's whole-scene bounds only for the HLD viewport camera/frustum radius.
`SCOPE_BENCH_CHEAP_RADIUS=1` instead uses the union of live drawable objects' non-tight cached
geometry bounds, without conversion or copies. Its enumeration time is `cheapBoundsMilliseconds`,
recorded outside the capture interval; it must be added when assessing this proposed extra UI work.
Defaults remain threaded HLD and survivor camera bounds. One owned Rhino process at a time for
scope-first attribution, including comparison and licensed-test commands.

`scope-radius-cost <resolver> <model> <new-output>` measures that extra drawable/bbox
walk on the host thread, with a first pass, one additional warmup and 20 measured warmed
passes. It performs no HLD solve, conversion or owned geometry copy; startup and model
loading are outside the interval. Evidence includes every sample and the resulting radius.
The first pass does not promise that Rhino's file-loaded bbox caches were empty.

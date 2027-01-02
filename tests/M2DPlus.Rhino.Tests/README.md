# Licensed Rhino integration tests

Plain `dotnet test` discovers skipped integration tests and never initializes Rhino.
The pre-commit hook runs Core and GH UI-model tests; Pack-Yak runs Core tests only.
Neither initializes licensed Rhino. Integration tests are serial
and share one in-process RhinoCore on one STA host thread; they never attach
to or terminate an interactive Rhino session. A compatible Windows x64 runtime,
installed licensed Rhino 8 and McNeel Rhino.Inside resolver are required.

`--filter FullyQualifiedName~DrawingComparisonTests` runs the shared Pipes/HLD
comparator controls (self-match, 10 mm class swaps in both directions, self-overlap,
deletion, coincident classes, Unresolved, points and zero-length projections) and baseline boundary checks.
The geometry controls require the licensed host; the baseline check is managed.
Set `DOTNET_ROLL_FORWARD=LatestMajor` to exercise the installed .NET 10 host.

```powershell
$env:M2D_RHINO_TESTS = '1'
$env:M2D_RHINO_SYSTEM = 'C:/Program Files/Rhino 8/System'
$env:M2D_RHINO_INSIDE = 'C:/path/to/Rhino.Inside_v8_net8.0.dll'
try {
    dotnet test tests/M2DPlus.Rhino.Tests -c Debug --filter Category=RhinoIntegration
} finally {
    Remove-Item Env:M2D_RHINO_TESTS, Env:M2D_RHINO_SYSTEM, Env:M2D_RHINO_INSIDE -ErrorAction SilentlyContinue
}
```

The existing resolver on the M0 research machine is at
`~/.t3/scratch/2026-11-13-i-noticed-that-make2d-in-2f66c87c/.venv/Lib/site-packages/rhinoinside/Rhino.Inside_v8_net8.0.dll`.
No resolver binary or licence is redistributed. The smoke test constructs a solid
box, independently checks its volume, and reads the frozen `brep_box.3dm` fixture.
M1a adds lifecycle races during a real HLD progress callback, independent analytic
interval/point/mirror oracles, filtering/normalization, shared preparation and live
GH async publication. See [implementation notes](../../docs/design/m1a-notes.md).
Section tests use frozen root/S2 fixtures and generated analytic geometry, rectangle
areas, circle integrals, loop/hole/region counts, containment and independent volume
checks. They cover crop, merge, contact, cap/provenance and embedded-pattern hatch
save/reopen. See [the API and supported-domain notes](../../docs/design/m2-sections.md).

`--filter FullyQualifiedName~PlatformSelfTestTests` runs the platform self-test fixture against the committed
Windows baseline (`tests/fixtures/platform/selftest-baseline.json`) and draws it again through the macOS
in-process-only route (forced internally) to show the signatures match. Set `M2DPLUS_WRITE_SELFTEST_BASELINE`
to a file path to regenerate the baseline after an intended engine change. See [macOS](../../docs/design/macos.md).

Run both native hosting runtimes **serially** with:

```powershell
./tools/Test-WalkingSkeleton.ps1 -Resolver 'C:/path/to/Rhino.Inside_v8_net8.0.dll'
```

The second run uses `DOTNET_ROLL_FORWARD=LatestMajor` and asserts runtime major 10
inside the GHA load/solve test. It does not change the owner's Rhino runtime
setting. TRX results are in `TestResults/m2-rhino-net8.trx` and `m2-rhino-net10.trx`.
The harness keeps a host document alive for GH's process-wide document witness,
and pumps scheduled GH solutions without showing an editor. Both runs load the
installed native Rhino build and the built GHA; no binaries are installed or
copied to Grasshopper Libraries. These checks do not certify a future worker or
replace an installed-Yak interactive check.

M1b adds all bundled uncut fixture property gates (P/F/U), primitive and Model
Object/View adapters through the actual GH component, named-view crop and
perspective partial failure, 80-level nonuniform/mirrored and 24-level linked
blocks, binary fingerprints, stable order, native extraction failure assertions,
estimate refusal, and 305-object/six-view and 5k-box smokes. Times are recorded,
never gated. Use `-BuildingFixture` (or `M2D_BUILDING_FIXTURE` for direct runs)
for an alternate research fixture path. See [M1b notes](../../docs/design/m1b-notes.md).

M2 wiring adds actual component Cut/Hatch tree/null alignment, adversarial retained
curve and point visibility, Box/source depth, near/far precedence, selected clipping
scope, flipped native parity, host style definitions/Parent chains, three-source
empty-slot extraction and bounded genuine Unset regressions. See
[M2 wiring notes](../../docs/design/m2-wiring.md) for the measured Unset classes,
extracted fixture provenance, conservative supported domain and render commands.

HLD-only acceptance (schema 7): exclude the 305-object and 5k-box smokes and the full
small-feature scoring sweep for short iteration runs. The small fixtures, section
regions/wiring, HLD section workers, glass/depth/scope, lifecycle, codec and GH/Bake
suites run on .NET 8 and .NET 10. Up to three owned headless Rhino processes may
coexist; never run curved-M or campus. No timing mutex is needed for correctness.

`TrimmedSlabTests` generates an exact saddle with a through-hole: its removed
surface tangency must not block the transverse material cut (analytic area 7.18).
Interior and trim-boundary tangencies must still be refused. `OwnerPipeSectionTests`
optionally reads private model `owner-1` (resolved by label through the local
`owner/manifest.json`) under `M2D_MODELS` (default
`~/.t3/m2d-plus-models`) and skips if absent. That model currently retains three
certified bodies and two honest refusals for loop direction/face association.
Closed/valid Brep topology alone is insufficient.

`SlabClipSectionTests` also retains the folded upper part of a synthetic prism
above a sound reversed cut. On Rhino 8.36, Route C succeeds both without a far
plane and with one beyond the fold: the analytic section/cap and separate rear
curve/point occlusion checks pass. A far plane through the fold refuses the whole
source, demotes affected background curves to Unresolved and suppresses uncertain
points under the existing point failure policy. The separate inward
cavity shell preserves one region with one hole and the analytic material/void
classification, with visible curve/point probes inside the opened void. These
fixtures do not certify general retained defective solids.
Additional gates cover mixed remote/shared-topology proofs in both parameter
directions (including the recursive-exclusion flag), rational multi-span interior
dips/boundary contact, translated oblique near/far signed boundaries and mirrored
normals, a native oblique analytic cut, and nonuniform block fallback. The block
frame test includes a cut near the scaled local fold at scaled tolerance, plus a
cut inside the fixed physical-tolerance slab. A borderline remote fold refuses
on a guard curve overlap: opposite-direction boundary sections coincide within
tolerance. Native section failure is not its mechanism.
A 300 mm curve parallel to an oblique slab with a 0.002 mm gap compares proof-node
counts against the former world-box proof; boundary/roundoff-band, translation,
reflection, in-plane frame changes and a nonparallel far plane remain covered.

`SlabOverlapGuardTests` promotes the overlap characterization controls: duplicate
cylinders and a connected folded revolution with aligned/rotated seams and
reversed orientation refuse on native seam curves; a bounded coplanar overlap also
refuses. A quadratic duplicated dome (same and opposite face normals) has remote
trims and no seam through the slab: it admits with the guard bypassed through an internal pair-fixture seam and
refuses on a boundary overlap with the guard. Section and overlap-extraction
failure injection uses exactly #73's pair fallback, which refuses the dome. A 200 mm
shared edge plus a remote shared intersection admits even with an unresolved
guard; split attribution must survive the fallback. Cached sections are reused,
and a real shared circular rim between axial cylinder bands remains admitted at near/far,
lower/upper outer boundaries. An opposite-direction shared outer section with a
remote shared intersection also admits, explicitly exercising decreasing OverlapB.
Full-closed singleton and seam-wrapping overlap extraction resolves both on shared
topology (admit) and off it (refuse); a 200 mm shared rim in the guard plane admits
through the #73 fallback when its proof is inconclusive; ambiguous or mismatched arc candidates remain
unresolved; a full singleton away from the original seam is re-seamed before
endpoint validation. Notched G1 cylinder halves have a shared edge crossing the
guard planes and remote shared pieces that demonstrably trigger the guard; they
pass both explicit guard.Check and the pair check. CurveCurve point events off
topology refuse, while shared point/edge crossings admit. The guard has no overlap-length exemption.

A nearly coincident shallow dome and a small closed coincident component record
native outcomes without claiming completeness. An exact outer-plane tangency
uses injected isolated native section points to test the point rule independently
of Rhino 8.36's point omissions; its native section outcome is also recorded.
These are positive-evidence controls, not a proof for shallow near coincidence,
omitted native overlap components or closed components inside the slab. The
optional pipe area assertion uses `max(16tol², area·1e-6)` across Rhino builds.

Fresh HLD solves are compared by ordered inputs/policy/fingerprints and declared
fixture geometry properties. Lossless single-result codec round trips remain exact.
Do not assert independent solve byte equality. Preserve discrepancy manifests rather
than widening fixture tolerances. `archive/exact-engine` at `0cfc171` is the old engine.

Section gate regressions must also run against the **Release** assembly; Debug
does not reproduce the optimized compiler's lock/filter local-slot alias.
Core's `ReleaseIlTests` checks Release Core/Rhino/GH filter/finally Boolean
lifetimes through PE metadata without loading Rhino; the hook runs it when
Release outputs exist and Pack-Yak requires it. `SectionExceptionFilterTests`
injects a real phase-lock failure. `SlabOverlapGuardTests` exercises escaping and
caught extraction failures. `SectionIntersectionGateTests` needs no licence and
checks nested scopes, dead owners, finite-owner recovery, same-owner refusal and
worker latching. `RhinoHost` fails any action whose static gate has failed. The licensed
`WorkerTests.OrphanedSectionGateFailsViewAndRetiresWorkerBeforeRequestDeadline`
abandons only its own contained worker's gate and confirms bounded failure and
process death. See [the cause and verification](../../docs/design/section-gate-leak.md).

`--filter FullyQualifiedName~PerViewReuseTests` exercises previous-completed-set
reuse, including single-thread piece/region archive and locus parity, style repair,
Raster transient fallback, duplicate slots, cancellation/Clear/presentation races,
worker crash/retry and realization reuse across host/worker routes. Run in Debug
and Release on both hosting runtimes. These tests own at most one worker plus
their host; no owner models are needed. See [the reuse design](../../docs/design/cross-edit-reuse.md#3a--per-view-results-implemented).

`--filter FullyQualifiedName~CrossRevisionSectionVerdictTests` checks the separate
completed-canonical store across scene edits, tolerance/units/slabs, explicit
refusal classification, gate/cancellation/OOM/native exceptions, Clear, document
close, worker scene replacement/restart, and single-thread host/worker archive
parity. Run on .NET 8 and .NET 10, including Release. These fixtures own one host
and at most one worker and need no owner models. `CompletedSectionVerdictsTests`
is managed-only and checks byte/entry bounds, LRU and concurrent Clear epochs.
See [3B](../../docs/design/cross-edit-reuse.md#3b--validation-across-scene-revisions).

`--filter FullyQualifiedName~SceneFreshnessTests` checks that a drawing is never made from something old. It changes a document at random: blocks in
blocks, layers under layers, section styles, materials, undo, several changes at once, changes while the scene is read. After each change the scene
the component would draw from must be the one that a first reading gives, in every detail, and so must what is watched. A headless document
raises no events, so the test raises those that Rhino would. The sequences are the same in every run. It takes seconds.

`--filter FullyQualifiedName~IntervalVisibilityRhinoTests` covers the opt-in M2D+ engine: fixtures without HLD
calls, exact repeats across runs, threads, workers and the macOS route, unchanged HLD keys and output, points,
hidden, tangents and seams, sections, crop and glass, a round hole with a known answer, round outlines, whole-view
fallback, coarser meshes and their reuse, curves drawn on a pipe, and cancellation. First run 2026-12-22 on Rhino 8.36: all pass on .NET 8 and .NET 10.
Run `~RasterVisibilityTests` with it: Raster's extraction code moved to `Experimental/Shared` at the same time.

`--filter FullyQualifiedName~IntervalDrawingTests` compares whole M2D+ views with Rhino's way, line by line and fill by fill: plans and 3D views, mesh
objects, SubDs, parts of blocks, points, clear glass, far-end lines and what the clipping plane leaves alone. It also checks that random edits end in the
drawing one gets from scratch, that each component keeps its own, and that every curve is valid, has a length and can be divided. It takes about
a minute.

`--filter FullyQualifiedName~IntervalVisibilityCurveTests` looks at every curve that M2D+ draws of round things, outlines and cuts, also in a turned and
mirrored block, behind a wall, at the crop and far from the origin: what kind of curve it is, and how far it lies from its surface. The border of a cut
has to be closed and to enclose the area it says.

`--filter FullyQualifiedName~IntervalVisibilityRouteTests` covers where M2D+ draws: in Rhino's process with the lines a worker draws,
handed on with a reason and without HLD in this process when memory or a failure stops it. Cancelling half-way, and the kept geometry
of the next drawing, are checked on that route too.

`--filter FullyQualifiedName~SurfaceMeshingRhinoTests` covers the Breps read for M2D+'s own mesher: round, turned, extruded, lofted,
trimmed and united shapes against Rhino's own evaluation, bodies that cannot be read, those that go to Rhino's mesher, and equal
drawings in every route. It takes seconds.

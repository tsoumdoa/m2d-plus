# Cross-edit reuse — stage 1

2026-11-29; base `2a9adb8` (PR #80, default drawing tolerance 0.1 mm).
Stage-1 research and earlier implementation cohorts are retained below. §3A is
on main. §3B adds a separate completed-canonical-verdict store above scene lifetime;
its uncommitted integration is based on main `7a3ce5c` with worker schema 6.
The latest integration gates are at the end of §3B.

## Evidence and current behaviour

Evidence: `~/.t3/m2d-plus-models/evidence/cross-edit-reuse-2026-11-29/`.
External probes reference the unchanged Release engine and record exact
worker/Rhino/runtime fingerprints. **owner-2**, threaded HLD, hidden on,
tangents/seams off, `farclip=noline`, tolerance **0.1 mm**. Archived Plan A/B
SourceDepth and captured/prepared source counts are asserted. Each timed run
separately holds `Local\M2DPlusLocalModelSuiteRhino`; setup/comparisons do not.
Maximum: one owned host plus two workers. No profiler or installation.

`DrawingCache` ([DrawingPresentation.cs](../../src/M2DPlus.Rhino/Services/DrawingPresentation.cs))
retains one **whole batch** keyed by every view revision/kind/visibility key,
scene visibility revision and engine policies. Changing one view's visibility
misses and resubmits all views. Presentation toggles already reuse visibility:
hatch/merge, beyond/fade, min-visible, scale/weights and placement. Hidden, depth,
farclip, crop, tangents, seams, glass, tolerance, cutonly and visibility invalidate
visibility. Returning to an older visibility key misses after replacement.

`SceneCache` ([Scene.cs](../../src/M2DPlus.Rhino/Services/Scene.cs)) already reuses
definition geometry/fingerprints across captures. View-only edits can retain the
scene; included geometry edits change its visibility revision. World preparation
and `SectionVerdicts` are scene-owned; the latter caches **validation strings only**.

Workers ([DrawingWorkerPool.cs](../../src/M2DPlus.Rhino/Services/DrawingWorkerPool.cs))
retain scenes, avoiding unchanged-scene transport, but not completed drawings.
Scene replacement disposes verdicts too. Worker history only schedules work.
Replies must match current identity/index; GH's generation gate publishes the
complete current drawing set together. Reuse must preserve that boundary.

### Measurements (medians of three)

| Case | Current, s | Reuse, s | Saving, s |
|---|---:|---:|---:|
| Three-view set; move only Plan A | 149.651 | 60.504 simulated reuse | 89.147 estimated |
| Plan A section preparation after an unrelated edit | 11.779 | 7.876 measured | 3.903 difference of medians |
| Plan A validation inside that preparation | 3.942 | 0.000427 measured | 3.941 |
| Plan A full edited redraw, fresh worker | 55.667 | ~51.7 estimated | ~4 estimated |

Fresh/reused preparation pairs alternate order, with a separate untallied warmup;
their **paired median saving is 3.960 s** (range 3.816–4.485 s).
Every edit replaces a small added curve, producing a fresh scene: **1598 captured
sources, 216 section sources, depth 4000 mm**. Reuse performs **zero** new canonical
or local verdict computations. All eight preparation digests match (including
warmups): clipped geometry/edges/contacts, loop/provenance geometry, membership,
areas/status, classifications and diagnostics/refusals; 145 regions, 12 refusals.
Full-redraw preparation is 12.812 s median, consistent with the earlier unprofiled
12.93 s reference. Redraws include capture, actual worker execution/transport and
whole-result presentation, excluding model open and GH canvas polling. Fresh
workers are used per observation because of the appendix's persistent-worker bug;
startup and scene transfer are included. The ~51.7 s after value subtracts the
paired stage saving while conservatively retaining those measured overheads; it
is **not** a measured warm-worker result. A restarted worker's empty verdict store
cannot hit. Measure the warm end-to-end improvement after the separate gate fix.

The drawing set is **Plan A, Plan B, Top**, 3280 sources. Move Plan A's plane and
crop by +20/+40/+60 mm along local X; preserve its 4000 mm depth. Current full
recomputation takes 142.179/149.651/190.255 s (actual admission **2/2/1 workers**).
The proposed path retains raw Plan B/Top, solves only changed Plan A, then presents
**all three**: 60.385/60.504/66.127 s, one worker each. This is measured orchestration
of a cache estimate, not a production implementation. Baselines precede the reuse
block; after a coordination pause, the third observation reseeds the two siblings
in a separate untallied 90.9 s run. Startup/transport are included on both sides.

## 3A — per-view results (implemented)

V1 retains **only the latest completed drawing set per component**. Each latest
set is **pinned without a byte or entry cap**, matching the old whole-batch cache:
presentation-only changes must never re-run visibility, even on large models.
The **512 MiB process-wide figure is an accounting/reporting target**, not a hard
limit. With no older history in v1 there are no unpinned retained entries to evict;
advisory `EvictAll` cannot discard a latest set. Explicit Clear, document close or
detach, component removal and replacement release owners (live leases still apply).
This supersedes the first bounded implementation following the independent review
and owner's confirmation. There is no
older-key/undo history, disk persistence, reopen or prewarming claim. The original
149.651 → 60.504 s result above remains a fixed-scene estimate. Production
measurements recapture every move and verify both survivor identities and
`VisibilityRevision`; evidence is outside git at
`evidence/per-view-reuse-2026-11-29` under the models root.

### Identity and styles

`ViewReuseKey` hashes a versioned sequence of typed, length-prefixed structural
fields (`SceneHash`, with JSON value records for compound fields): the **full
WorkerFingerprint**, HLD and section policies, the scene content the view depends
on (see [What a view depends on](#what-a-view-depends-on)), culling flag, threading control, document unit scale, all view
value fields (including kind, cut scope/depth/crop and named-view frame), and
`VisibilityKey()`. Neither generation nor slot index keys a realization.
The selected engine is included by `VisibilityKey`; experimental policy strings
are not separately added to HLD keys.
Duplicates can borrow one owner in different current slots. Source/Target planes
and presentation settings are reapplied to every slot.

For cut views (including inferred far-clipping volumes), each source the view depends on keys only
its **effective style admission outcome/refusal message**, the presence of the
fixed viewport-background remark, and its **style compatibility class**. Selection
uses the same `CutFrame.Style` resolver as clipping, including sectioner overrides
and source object-colour fallback. `StyleAdmission` is shared with `ValidateStyle`:
it checks finite/positive scale, finite rotation/origin, finite/positive boundary
width scale, finite boundary segments, and non-solid pattern line count,
angle/base/offset/nonzero-offset/dashes. Values themselves and pattern identity
are not hashed; only the outcome/message is.

The approved fallback for raw overlap remarks encodes the incompatible-source-pair
set as canonical compatibility classes (representative source IDs), rather than
materialising quadratic pairs or rerunning geometric overlap tests in Restyle.
Valid pattern A→B and colour/width edits make zero HLD calls when admission is
unchanged. A compatibility-class change misses the full key but borrows the same
previous raw owner through a fallback key omitting only compatibility classes.
Admission outcomes and viewport-background remarks remain in that fallback key.
The existing restyle refreshes overlap remarks when the raw realization's
compatibility classes differ. A successful refresh retains its immutable remark
array beside that full key and the same raw owner's lease in the latest completed
set. Later exact hits use those remarks without an overlap pass. Clear, cancelled
or failed presentation cannot publish new remark state; only the latest set's
full keys retain it. Returning to the original classes uses the raw remarks. An invalid→valid
admission repair must miss to restore withheld clips. No full style snapshot,
pattern name/definition identity, colour or weight value enters the key.

### What a view depends on

2026-12-22; replaces the whole-scene revision that stage 3A kept out of caution. A
missed dependency is a wrong drawing on screen, so anything not shown to be
independent stays in the key.

`ViewSourceCull.Dependencies` returns the sources a view can use. It leaves out a
source only when its world box is

- outside the crop, or beyond the far clip for a clipping participant. `ViewSourceCull.Filter`
  asks the same question before every route, with the same test on the same box; or
- for a clipping participant, wholly in front of the cut. `Filter` keeps these, but
  `SectionProjectionBounds` excludes such bodies, `ClipCurve` returns nothing for such
  curves, and such points are skipped, so none reaches sections or HLD. Bodies left out
  of the clipping scope are foreground occluders and always stay. Pipes eligibility
  inspects front bodies, so a Pipes view keeps them too.

The keyed set must be a superset of the used set. A solve decides each source from that
source and the view alone, so equal keyed content then gives an equal used set.

- The first test uses a box that encloses the source: the definition's non-tight box, placed
  in the world (`SceneLeaf.Enclosure`; preparation hands it on to the solve, and schema 7 to workers). Rhino's tight
  boxes will not do. On doubly curved surfaces they can be several percent small, by a
  different amount in each frame. Culling on them lost the lines of bodies that only just
  crossed a crop side or the far clip (fixed 2026-12-22).
- Placing a mesh rounds its vertices to single precision, even when they are stored in
  double, so they can leave that box. The margin adds float's epsilon, 2⁻²³ of the coordinate size (1.2 mm
  at 10⁷ mm); the error is at most half of that.
- The in-front test reads the same box as `SectionProjectionBounds`, from a copy placed
  as preparation places it. That box is not transformed, so
  it is exact and needs no extra margin.

Invalid boxes always stay. A view with neither
crop nor far clip, or with culling off, still keys `VisibilityRevision`, the whole scene.

Each kept source contributes identity, definition key, path, transforms, glass flag and
object/layer scope ids, in scene order. Still scene-wide in every key: tolerance, angle
tolerance, units, unsupported-type counts and the exact scene bounds (camera radius,
inferred far clip, automatic depth, Raster resolution). Raster and M2D+ views add the scene cost,
which sets their memory budget. A frame inferred from input boxes needs nothing more: only
box parts inside the view's depth count, and their sources are kept. For that reason a
source counts as in front only when its `FrameBounds` box is in front too.

Values that follow the whole scene without affecting the solve are not keyed:

- source ordinals (`SourceItem`), layer/colour/style metadata and conversion notes are
  taken from the current scene when a view is presented;
- "culled N sources" describes one solve and is dropped on reuse, like "Admission";
- the tolerance detail census now counts only sources the view can draw. It used to
  count the whole scene. In views that cull, the short-edge count can only fall; the gap
  count compares neighbours in sorted order, so leaving sources out can also raise it.

Known limit: a source that cannot be prepared (for example an unsupported nonuniform
transform) fails a solve even when it is out of view; a set served wholly from reuse does
not notice it until something redraws.

Moving one object 20 mm, over every object, weighted by measured view seconds:

| Set | Culled sources only | Also in front of the cut |
|---|---:|---:|
| owner-2: Plan A, Plan B, Top | 6.8% | 23.3% |
| japanese-house-v2.3dm: plan, section, top, south, iso | 0% | 17.2% |

The remaining misses are objects the view can draw, and views that cull nothing. Scene
bounds changed for at most three objects per model and direction.

One real edit each, on the warm product worker route (Release, .NET 8, two workers), one
observation per side. The time covers capture, lookup, workers and presentation:

| Set | Before | After | Redrawn |
|---|---:|---:|---|
| owner-2 | 129.7 s | 72.9 s | 3 → 1 (Top) |
| japanese-house-v2.3dm | 34.6 s | 27.2 s | 5 → 3 (top, south, iso) |

Each edit moves an object that no bounded view can draw, so this is the gain when reuse
applies, not an average. Keys for a whole set take about 0.05 s for 3280 sources (0.13 s
the first time). On both models the keyed set equalled the solve's used set in every
bounded view.

Tests: `ViewScopeKeyTests`. Evidence: `evidence/view-scope-key-2026-12-22` under the
models root.

### Explicit outcomes and routes

`ViewDrawing.Reuse` is an explicit `DrawingReuse` outcome (default non-reusable),
carried losslessly with `Reused` and `Realization` through the schema-6 worker
codec; exact assembly fingerprints prevent older engines sharing this wire state.
Successful solves and deterministic source/view refusals are explicitly reusable;
Unset alone does not prohibit reuse. Native execution/conversion/intersection
failures, projection quarantine, worker failure and transient Raster/Pipes fallback
are non-reusable at their origin. A scoped, thread-safe `ReuseScope` propagates
swallowed section failures; scene-local verdict values carry/replay their outcome.
Transient/faulted Lazy verdicts are evicted so a retry can recover.

Schema 5 also transports private overlap-only regions withheld by excluded
foreground occluders or refused during reusable post-overlap boundary/hatch construction.
They keep the complete raw overlap context available to
restyle, are included in retained-memory accounting, and are never copied to a
presented drawing, GH geometry output or Bake. Overlap refresh uses raw Styles
compatibility even when the current hatch override is black/colour/none, matching
a fresh raw solve. Published regions alone choose the local presentation origin;
a hidden-region copy/precision failure reports incomplete overlap refresh without
refusing published output, and that failed refresh is not retained. Exact hits
with successful remark state do no additional overlap geometry work.

Overlap remarks match a fresh solve as a **multiset**, including multiplicity,
not in placement or iteration order: a refreshed pass visits published faces then
private context, while a cold pass visits source candidates before publication.
Comparisons sort the remarks explicitly. Info also differs in its documented
execution/reuse provenance and timing; all remaining diagnostics and Info content
must agree after this normalization. No extra Style lines are emitted for private
context.
`SectionIntersectionGateException` is transient: typed verdict eviction subsumes
the gate fix's eviction without changing its ownership/recovery semantics.

Two completed geometry-verification refusals remain deterministic: planar region
nesting/area conservation and a completed trim/cap result failing validity or
solidity verification. Exact-repeat owner-2 source 1/2 outcomes (pieces, regions
and diagnostics) were bit-identical; section archives and diagnostics also matched.
The approval is limited to these checks: null native results, empty trim/cap joins,
thrown calls and the other execution failures remain non-reusable. Tests exercise
both completed verification refusals and missing native results without owner data.

Only misses execute. `DrawingExecution`, the native scheduler and the pool retain
the **full request's admission view count and experimental-engine policy**; a
one-miss drawing set stays on its worker route. Compact reply indices are validated
by the pool before mapping to current slots. Worker realizations can be reused on
a host route and vice versa; `Realization` preserves provenance. Reused views show
a reuse remark, omit old solve phases/timings/reservation diagnostics, and label
retained engine counters. Current presentation phases remain available.

### Ownership and publication

`CompletedSetCache<T>.Transaction` is the distinct borrowed/lease-owning aggregate;
**it is never a `DrawingBatch` of cached siblings**. Acquire hit leases first.
Stage every fresh owner/lease before atomically transferring a miss batch via
`DrawingBatch.TransferTo`; the original batch is emptied after transfer. Duplicate
hit slots hold separate leases on one owner. Oversize results remain pinned as
part of the latest completed set, preserving presentation-only reuse.

`ApplySnapshot` builds independent output copies for the whole set. Several threads
split, measure and move the lines, each on lines and depth curves of its own. Only the
intersections with `beyond` run one after the other, in the order of the lines, because
Rhino's do not repeat in parallel. A cut region that is not merged keeps the loops,
edges and area it was cut with, and only its hatch is made again. Its planar face is
made when a merge or an overlap report needs it.

Successful presentation and a current cancellation token commit the new set. Clear's epoch
is captured when the request starts, preventing queued/running jobs refilling a
cleared cache. Exceptions clean up fresh owners, borrowed leases and copies.
Cancelled/stale work never publishes or repopulates. A failed miss produces its
normal terminal failure slot in one complete set; siblings never publish early.
The existing GH generation gate publishes once. GH parked drawings use the
explicit outcome; document detach/close retires component owners. A transient
restyle failure prevents parking the presented output, while independently valid
raw visibility may remain retained.

### Memory and lock ordering

`CompletedSetBudget<T>` accounts entries across component caches under one lock.
Acquisition takes **accounting → entry**. Replacement, Clear and transaction
cleanup collect retired owners/leases under the accounting lock, then dispose
them **after leaving it**. Lease release leaves its entry lock before native
disposal and final accounting. No accounting callback takes a component lock or
solve semaphore. Retired entries drop their strong data reference when the final
lease ends. A callback test verifies disposal permits another accounting reader.

Accounting distinguishes **retained owners**, **retired-but-leased data**,
**pending fresh misses** and the pool's existing **serialized reply reservation**.
Presentation reserves no memory and never refuses for it. GH already owns
its independent copies. Estimates include native projection/depth geometry, regions/hatches/
provenance, 2 KiB per piece, strings, paths and source/style snapshots. A source
snapshot is counted once only when its actual reference is shared; worker-decoded
copies are counted separately.

One advisory `EvictAll` precedes native admission. Admission reads fresh RAM and
commit and never credits retirement as release. Reused siblings do not shrink the
Raster budget. Existing native/worker admission and hard worker limits remain;
presentation proceeds without a new post-solve headroom gate. Latest-set memory
can exceed 512 MiB in one or multiple components, as whole-batch caching could
before 3A. Clear/replacement/lifecycle release it; no total Rhino-memory bound is
claimed.

### Validation and measurement status

Core tests cover previous-set replacement, duplicate leases, atomic transfer
validation, Clear/cancellation epochs, cross-component accounting, retired/pending
accounting, pinned oversize/multiple-component sets, out-of-lock disposal and
concurrent Clear/acquisition. A licensed 34-view set with a one-byte accounting
target proves a scale/placement edit performs zero new HLD calls. Licensed tests cover one moved view, one visibility edit,
reorder/add/delete/duplicate slots, geometry edits, pattern repair, Raster transient
fallback, cancel/Clear during a miss, presentation failure, worker crash/retry and
host/worker reuse. Synthetic single-thread checks compare complete piece/region
archives and quality state against a fresh full solve, plus the existing classed
locus/topology comparator. The codec gate enumerates every stored field.

Production Release measurements against `ff62c77`, with three observations per
side, include capture, lookup, admission, fresh-worker startup/transport and the
whole-set presentation. Model open, seed, archive comparison and GH canvas/output
tree emission are excluded. Every observation holds the shared timing mutex;
there is one host and at most two owned workers. Fresh workers keep observations
comparable to stage 1; this is not a warm-worker latency claim.

| Three-view set and edit | Before median, s | Reuse median, s | Saving | Misses |
|---|---:|---:|---:|---|
| owner-2: move Plan A +20/+40/+60 mm | 129.573 | 54.683 | 74.890 s / 57.8% | 3 → 1 |
| japanese-house-v2.3dm: move jh-plan likewise | 18.466 | 7.424 | 11.041 s / 59.8% | 3 → 1 |

All six edited captures preserve survivor identities and `VisibilityRevision`:
3280 sources for owner-2 and 2361 for the public set (`jh-top`, `jh-plan`,
`jh-south`). The owner-2 timing block preceded the two-site classification
refinement; Plan B and Top were retained, and only changed Plan A ran. The
classification change affects reuse eligibility, not geometry. Single-thread
synthetic archive/state/locus parity is the correctness gate. Separately threaded
production solves have differing piece counts, extraction/Unset state and classed
loci, while their section-region archives match; these measurements do not claim
identical native HLD realizations across fresh solves.

Build/test counts, the final Plan B edit and cut-view audit are in the implementation
report and external evidence. The separate gate fix is the implementation base.
Stage-1 hang evidence below is historical.

The final owner-2 Plan B +20 mm observation took **68.715 s**, one miss: Plan A
(145 regions) and Top were reused; Plan B (163 regions) was fresh. Survivor
identities/revision remained unchanged. The previous full set retained about
417 MiB, with zero retired/pending bytes. After the approved verification-refusal
classification, both public cuts are reusable on repeat solves: `jh-plan` (261
regions) and `jh-section` (171 regions). Their honest refusal/uncertainty output is
preserved; no successful clip is substituted for a refused source.

After the independent review fixes, a fresh-worker **Plan A +20 mm** confirmation
took **54.356 s** including 0.307 s capture, with exactly one miss; Plan B and Top
were reused. All 3280 survivor identities and the visibility revision matched.
The final complete set retained 437,061,502 estimated bytes (~416.8 MiB), with
zero retired/pending bytes and no presentation reservation. This is one final
confirmation observation, separate from the initial three-run median above.
Debug/Release builds, the forced hook (625 Core, 149 GH UI-model) and 93 affected
tests in each Debug/Release × .NET 8/10 combination pass (372 affected checks).

After the final style-key correction, the 94-case affected matrix has 92 passes
and only the two acknowledged GH auto-depth baseline failures per runtime/build;
the fixture workaround was removed. The 14 final per-view/style/codec gates pass
in each of the four configurations. The original M3 zero-HLD layer colour/plot
weight assertion is restored unchanged. Source and sectioner pattern A→B edits
reuse visibility, and invalid→valid repairs miss.

The final owner-2 colour check changes 1012 object colours on the largest layer
(the first candidate; compatibility state unchanged). All three observations on
each build perform **zero host HLD calls and zero executed worker views**. Plan A
Restyle median is **0.933 s on ff62c77 → 0.872 s on 3A**; whole-set recapture/redraw
median is **3.486 → 3.379 s**. No measured slowdown; the small difference is not
claimed as a separate optimization. Existing geometric overlap work remains out
of Restyle. Per-observation logs and the restyle summary remain outside git.

## 3B — validation across scene revisions

The stage-1 **3.960 s** preparation saving motivated this experiment; it was not
an end-to-end worker measurement. The 2026-11-30 preflight separately retains
**only completed canonical values**, keeps local dedup scene-scoped, and measures
single-object edited redraws through the production worker/presentation path at
0.1 mm. Results and final gates are recorded in
`evidence/verdict-reuse-2026-11-30/implementation-report.md` under the models root.
The scope remains **validation verdicts**, not a cache of the whole section result.

The preflight passes the 2 s stop bar: three adjacent baseline/reuse edit pairs
save **4.129 / 3.974 / 6.704 s**, a **4.129 s paired median**. Full redraw medians
are **52.393 → 45.912 s** (difference of medians **6.481 s**, a distinct statistic).
Validation medians are **4.209301 → 0.000557 s**. Every reuse sample hits all
**216** canonical verdicts with zero canonical or local computations; all scenes
have **1598** captured sources and Plan A depth **4000 mm**. This temporary,
completed-canonical-only instrumentation is retained outside git. Each measured
capture/worker/presentation observation holds and separately releases the shared
timing mutex. A WPF quota error occurred at host process exit after all measured
replies/JSON rows completed; subsequent licensed fixture hosts ran normally.

`SectionRegionEngine.ComputeLocal` settles verdicts, then creates a `SharedSource`
per source. `SharedSource` shares conversion/component splits and near certificate
loops only between clip and region work in that **one pass**. A new solve rebuilds
stability certificates, physical near/far trim/cap, contact features, provenance,
planar regions/crop, overlap checks, merge and hatch. Promoting `SectionVerdicts`
alone does not skip these stages; nor does it skip global HLD.

Put a bounded completed-verdict store above scene lifetime: in `SceneCache` for
in-process jobs, and **in `DrawingWorkerServer` process state** for worker jobs.
Restored scenes borrow it; disposing/replacing a scene must not dispose the store.
The single native scheduler still serializes the validation calls. The host's
store cannot accelerate worker validation by itself. First scope: the same
persistent worker (notably one heavy Plan A view); a migrated/restarted worker is
cold. Do not add prep sharding, worker affinity or a verdict-transfer protocol just
to claim a guaranteed multi-worker hit rate.

`CompletedSectionVerdicts` is owned separately by each `SceneCache` and by each
`DrawingWorkerServer.Run` lifetime. `PreparedScene.SectionVerdicts` borrows it;
scene replacement/disposal never retires the completed store. The original
scene-local canonical/local dictionaries, `Lazy<CompletedVerdict>` execution,
`ReuseScope` failure propagation and identity-matched fault eviction remain.
Only `CompletedVerdict(Message, Reusable=true)` values enter the completed store.
An empty message does not imply cacheability. Noncanonical sources continue with
scene-local validation. No geometry, conversion, certificate, closure, pending
Lazy or worker reply is retained by the completed store.

Persistent keys hash typed, length-prefixed fields with SHA-256: the policy/unit/
full worker fingerprint namespace, canonical stable-identity/content key, exact
scale, tolerance, and local `SectionValidation.Key`. The latter includes the
oriented near/far plane equations, validation policy and margin. The namespace
also includes `normalise-v2`, certificate route, millimetres per unit, unit mode
and angle tolerance. Participation, opacity and style selection still run afresh.

Use the existing canonical verdict identity: document/session + definition-leaf
stable identity and full source content SHA-256 (`SceneLeaf.Key`), canonical scale,
exact local near/far oriented plane equations and validation margin, tolerance,
document unit scale, normalisation/conversion version, SectionValidation/certificate policy and full
engine/Rhino/runtime fingerprint. Source scope/style/opacity are resolved afresh
and determine which sources are queried; they do not turn a nonparticipant into a
cached participating source. No CRC, object GUID or runtime serial alone is a key.
Do not round keys to tolerance. Exact misses are safe, including transformed plane
roundoff. Initially refuse cross-revision reuse for non-similarity/noncanonical
sources, failed fingerprint/conversion/inverse/precision checks and transient native
failures. Retain completed validation verdicts (success or source refusal) under
the existing semantics, preserving every refusal message and quality consequence;
never persist an execution exception, partial result, cancellation or live geometry
closure. Explicit Clear cache must permit retrying a retained refusal.

Local centring is an arithmetic safeguard, not proof that moving an object leaves
its cut unchanged: moving through a plane changes the local slab. A changed scene
centering origin may also lose exact hits. Full preparation would additionally need
crop/frame/axes, orientation, styles/pattern origin, scope/provenance and all output
ownership keyed correctly; overlap/merge/foreground-occluder decisions remain
cross-source. Defer that larger native-geometry cache until measured separately.
The remaining 7.876 s is not a demonstrated per-source cache saving: aggregate
work and owned-copy costs would still apply.

Bound each completed-verdict store to **8 MiB and 8192 entries**, byte-accounting
keys/messages plus overhead. A separate document retirement map is capped at
8192 serials (conservatively <=1 MiB); new unknown documents do not persist values
at that capacity. Closed serial markers survive Clear until the store dies, so
late scenes cannot resurrect a closed document. Completed values are immutable strings/status codes;
pending computations hold the scene lease and are never retained. Eviction needs
no native disposal. Compute outside the store lock; insert only if its clear epoch
is still current. A worker's store stays inside its existing Job Object cap;
restart/crash/runtime mismatch starts empty. Document close, cache-clear epoch and
policy/build changes invalidate it. Explicit Clear cache must propagate to owned
workers under their batch/slot gates (or retire those workers), without touching
another process. No durable cache or verdict-transfer protocol is part of this stage.

Clear increments the completed-store epoch before retiring scene owners. Live
scenes lazily invalidate both scene-local dictionaries when that epoch changes;
their captured epoch cannot refill or borrow the cleared completed store.
Document close forgets only completed verdicts tagged with that document serial;
it preserves scene/geometry owners, other documents and worker PIDs. One static
handler holds weak store/pool registrations. DocumentWatch's host-thread headless
fallback calls the same idempotent handler; it has no cache collection. Unrelated
self-test documents cause no cache invalidation or worker traffic. Workers receive
a targeted `forgetdocument` message under batch then slot gates; no geometry or
verdicts are transferred. Clear still retires workers asynchronously. A queued,
still-current request reads the latest epoch after taking the batch gate and runs
on fresh workers, rather than being cancelled by another component's Clear.
An active batch finishes or is cancelled by its caller before retirement. All
background retirement/forget faults are observed and logged through Trace. No
worker process is killed on the UI thread. Mac retains only in-process invalidation.

For the single-thread correctness gate, worker requests now explicitly carry
`MultipleThreads`, preserving its true default. Older workers cannot accept the
changed engine fingerprint; drawing-result transport now uses schema 6. Execution
work counters and timings describe the current work and can shrink with reuse;
domain/refusal diagnostics and drawing geometry remain the parity targets.

The final Release single-thread worker gate passes on all four edited scenes.
Piece/region archives (including hatches and edge provenance), stored drawing
values and domain/refusal diagnostics are byte-identical with reuse versus a
fresh worker. Sections-only warmups seed verdicts; both compared drawings execute
full HLD, and the edited scene's visibility revision is asserted to change.

| Model/view | Pieces | Regions | Section refusals | Exact parity |
|---|---:|---:|---:|---|
| owner-2 Plan A | 24,027 | 145 | 12 | pass |
| owner-2 Plan B | 34,570 | 163 | 4 | pass |
| japanese-house-v2.3dm jh-plan | 2,679 | 261 | 0 | pass |
| japanese-house-v2.3dm jh-section | 4,495 | 171 | 0 | pass |

Debug/Release builds and the forced hook pass (625 Core, including the required
Release IL scan, plus 149 GH UI-model tests). The final 232-case Release section/
per-view/platform matrix has 231 passes and one existing exact-area failure on
each of .NET 8/10: ContactDrawingTests expects 6 but Rhino returns
6.0000000000000018. Unchanged `3668a28` reproduces that failure on both runtimes.
Its assertion remains intact; no existing assertion was changed or removed.
HldSectionAcceptanceTests now selects workers from the current configuration
instead of hardcoding Debug, preserving all geometry/codec assertions.

### Final 3B production gate (2026-11-30)

**NO-GO under the required gates.** The mandatory owner-2 Plan A preflight passed (4.1291272 s median paired saving), and the four edited-scene single-thread geometry/values/refusal gates pass. The production cold median gate fails; the licensed suites also retain the proven unchanged-base exact-area failure described above. No existing assertion was weakened.

Three Release observations per build, interleaved against unchanged 3668a28. Complete three-view DrawingCache sets run through one persistent worker, with a fresh capture after the same-identity small-object edit. Owner-2 uses Plan A/Plan B/Top (3281 sources); the public model uses jh-top/jh-plan/jh-south (2362). Capture, lookup, worker transport, native threaded HLD and whole-set presentation are timed. Host/model open, setup, IO and disposal are excluded; GH canvas/tree emission is not measured. Cold starts fresh. Every pair confirms the same worker; edits miss all three 3A whole-view results. Mutex ownership is limited to each observation, released between; other agents/processes are untouched. This claims no multi-worker affinity or migration guarantee.

Medians in seconds (positive cold change is slower; positive edit saving is faster):

| Dataset | Cold base, s | Cold reuse, s | Cold change, s | Edit base, s | Edit reuse, s | Edit saving, s |
|---|---:|---:|---:|---:|---:|---:|
| owner-2 | 193.717051 | 205.693752 | 11.976701 | 201.337092 | 190.866794 | 10.470298 |
| japanese-house | 30.179624 | 26.744191 | -3.435432 | 27.131711 | 24.206240 | 2.925471 |

owner-2: paired edit savings [-1.525754, 17.657948, 15.825582] s; median paired saving **15.825582 s**. japanese-house: paired edit savings [1.318116, 4.911714, -0.073549] s; median paired saving **1.318116 s**.

Validation-phase medians across the set fall from 12.463274 to 0.002328 s for owner-2 and 0.217983 to 0.001392 s for japanese-house. Native HLD variation also contributes to the total-latency differences. The fixed cohort does not establish no cold regression. All completed observations are retained. Full arrays, methodology, logs, runtime matrices and changed files are in the external evidence/verdict-reuse-2026-11-30/implementation-report.md. The implementation remains uncommitted for review; these results do not justify a passing optimization claim.

### Time-boxed 3B cold-path follow-up (2026-11-30)

**GO under the revised follow-up performance gate.** The original cohort and NO-GO decision above are retained. An independent alternating n=3 cohort uses the original uninstrumented harness and byte-identical engines. Cold passes when the absolute median difference is <=3 s or ranges overlap; edit passes at >=2 s median paired saving.

| Cohort | Cold base median, s | Cold reuse median, s | Cold change, s | Edit base median, s | Edit reuse median, s | Median paired edit saving, s |
|---|---:|---:|---:|---:|---:|---:|
| Original | 193.717051 | 205.693752 | 11.976701 | 201.337092 | 190.866794 | 15.825582 |
| Follow-up | 193.797208 | 190.147686 | -3.649522 | 186.436695 | 198.754342 | 6.342838 |

Raw edit medians worsened from 186.436695 to 198.754342 s (+12.317647 s); the declared paired-median saving is +6.342838 s. The follow-up GO applies to that paired criterion and does not claim consistent per-run latency improvement.

Fresh cold ranges are [190.032850, 216.035772] / [188.691575, 206.047624] s (overlap: True). All six pairs keep one persistent worker. All four exact single-thread parity gates use the same restored engine; no production-code optimization or assertion change was made.

Cold profiling counts 478 canonical validations on both builds, 2914 host geometry copies and 3759 worker copies on both, and identical 86571613-byte scene payloads. Added persistent key/lookup/insertion work totals 0.0050444 s and 863056 allocated managed bytes, retaining 478 entries /183806 accounted bytes. The full validation loop outside native canonical bodies is 0.0090698 s base /0.0160218 s reuse. Completed verdicts never enter transport DTOs. Capture, codec and GC show no seconds-level added work. The original cold gap is concentrated in native HLD/section execution; changing cache representation or offloading insertion would not address those measured seconds.

Temporary probes were removed and restored engine hashes match the prior parity/runtime evidence exactly. The known licensed exact-area baseline assertion remains unchanged. Full counts, phase tables, raw arrays, gate calculation and probe patch live in external evidence/verdict-reuse-2026-11-30/followup/implementation-report.md. No commit or push.

### Integration onto main ea34c1c (2026-11-30)

The uncommitted 3B change was transplanted onto current main ea34c1c, including #81/#83/#82/#84/#85/#86/#87, with no conflicts. The test README auto-merged; main effective-tolerance automatic depth, view-box back margin and privacy cleanup remain. No additional production-code change was needed. The earlier timing cohorts above remain historical evidence on the prior base; this integration makes no new timing claim.

Debug/Release builds have zero warnings/errors. The forced hook passes 638 Core (current Release IL scan required) plus 149 GH UI-model tests. The six requested classes plus contact control run on .NET 8 and 10: 40/42 pass on each. The only failures are the two pre-existing RerunTests recolour cases (+1 unexpected HLD call), left for the separate fix. Contact-area now passes on both runtimes. No existing assertion changed or removed.

All four current-engine single-thread worker parity gates pass exact archives/loci, values, regions/hatches/provenance and domain/refusal diagnostics:

| Model/view | Pieces | Regions | Exact archive / values / domain diagnostics |
|---|---:|---:|---|
| owner-2 Plan A | 24058 | 145 | pass |
| owner-2 Plan B | 34571 | 163 | pass |
| japanese-house jh-plan | 2680 | 261 | pass |
| japanese-house jh-section | 4494 | 171 | pass |

The correctness harness owns one coordinator and one contained worker, runs serially and takes no timing mutex. Detailed counts, conflict audit and final file list are in external evidence/verdict-reuse-2026-11-30/main-rebase/implementation-report.md. No commit or push.

### Independent-review fixes (2026-11-30)

Clear now lets current queued requests continue using the latest worker epoch. Document close invalidates only serial-tagged completed verdicts through one weak registry and a targeted `forgetdocument` worker message; scene/geometry caches and unrelated documents/workers survive. Background faults are observed/logged; CompletedStoreHits includes within-scene store reads. Bounded retirement metadata adds <=1 MiB /8192 serials beyond the 8 MiB value cap. Closed markers persist until store lifetime ends; at capacity unknown documents compute without persistent admission.

The forced hook passes 638 Core +149 GH. The expanded Worker/3B/reuse/rerun selection passes 90/92 on each of .NET 8 and 10, with only the two known recolour failures. Contact-area passes. All four fresh final-engine single-thread parity gates pass:

| Model/view | Pieces | Regions | Exact archive / values / domain diagnostics |
|---|---:|---:|---|
| owner-2 Plan A | 24066 | 145 | pass |
| owner-2 Plan B | 34569 | 163 | pass |
| japanese-house jh-plan | 2669 | 261 | pass |
| japanese-house jh-section | 4507 | 171 | pass |

WorkerNativeSettingsTests' exact Request-name assertion adds MultipleThreads (no weakening); numeric cache assertions only rename the property. That review phase retained schema 4 pending the recolour rebase; the combined wire shape now uses schema 6 after integration over main #92. Full changes, counts and file list: external evidence/verdict-reuse-2026-11-30/review-fixes/implementation-report.md. No commit or push.

### Main integration, schema 6 (2026-11-30)

Integrated without committing over origin/main 7a3ce5c (#92/#88/#90/#91). The sole text conflict, WorkerNativeSettingsTests, keeps the exact expanded Request shape and schema6. Main's recolour visibility, withheld overlap-region transport and boolean exception filters are retained; CompletedSetCache/ViewReuse are unchanged from main. Scene.DocumentSerial, Request.MultipleThreads and targeted document retirement now use worker schema6.

Final forced hook:640 Core +149 GH pass, including source/Release-IL filter guards. Requested selections:100 licensed Rhino +11 CompletedSetCache tests pass on each of .NET8 and10. Rerun and contact-area controls are all green. Full .NET8 solution:640 Core +149 GH +607 Rhino pass,2 optional profiling skips,0 failures. Its initial run found a second old schema5 assertion in ScopeFirstTests; both schema assertions now require6 and the complete run was repeated. Exact Request-shape assertion adds MultipleThreads; no assertion is weakened or removed.

All four fresh edited-scene worker parity gates pass with MultipleThreads=false. Exact archive comparison is strengthened to include main's private OverlapOnlyRegions alongside Pieces/Regions, report values and domain/refusal diagnostics.

| Model/view | Pieces | Regions | Exact archive / values / diagnostics |
|---|---:|---:|---|
| jh-plan | 2674 | 261 | pass |
| jh-section | 4480 | 171 | pass |
| owner-2 Plan A | 24054 | 145 | pass |
| owner-2 Plan B | 34555 | 163 | pass |

Detailed conflicts, counts, assertion list and final files: external evidence/verdict-reuse-2026-11-30/schema6-rebase/implementation-report.md. One owned licensed test/coordinator at a time, no new performance timing, no commit/push.

## Proof gates for a later implementation

- 3A: move/toggle one view; reorder/add/delete/duplicate/undo views; edit presentation
  settings and Source/Target placement. Assert hit/miss counts, current metadata/
  frames/slots and one complete-generation publication. Preserve original routing,
  including one-miss drawing sets. Cover workers and admitted in-process jobs.
- 3B: add/edit/delete an unrelated source, alter a definition/instance transform
  (rigid, mirrored, scaled and nonuniform), move a cut in/through a source, change
  near/far/depth/tolerance/units/policy, participation, opacity and style. Assert
  expected recomputation and unchanged admission/refusals. Include changed bounds/
  centering, same-GUID changed content and CRC collisions; identity alone never hits.
- Compare a reused raw realization and its copies/codec round trip exactly. Against
  an independent fresh threaded HLD solve use the existing declared-tolerance classed
  locus comparator, ordered source identity, frame, region topology/hole counts and
  analytic areas, hatch/null alignment, quality/refusals and edge provenance;
  independent threaded solve bytes are not an oracle. Run small section/worker/
  codec/lifecycle controls on .NET 8/10, then owner-2 Plan A/B, perf-M and curved-S.
- Race clear/eviction/document-close/new-generation/cancel with native work and
  presentation; mutate emitted geometry; crash/restart/migrate a worker; force
  low-memory admission, oversize entries and LRU eviction. No stale publish,
  double-disposal, unbounded retention, lost sibling hit or heavy host fallback.

The earlier lazy GeometricKey trial (~0.3 s), binary-transport experiment (S1a)
and stopped preparation sharding are not revived by this design.

## Appendix — persistent-worker gate leak (separate fix required)

Unmodified direct-pool replay stalled on subsequent scenes in all three attempts,
without cancellation/timeout. A Full dump shows `CurveIntersectionGate` owned by
a dead thread while another waits in validation. External logging first detects
ownership surviving the original `SlabOverlapGuard.cs:143` lock's exit, without an
enclosing acquisition. Same-thread reuse masks it: an immediate product-entry pair
succeeds, but the instrumented **DrawingCache product path hangs after 60 s idle**,
when the owner is reclaimed and another thread enters. The lost-release cause
remains unresolved; production code is unchanged.

The installed managed `CurveCurve` wrapper passes no explicit escape/progress
callback and contains no message pump; native internal re-entry is unproven, not
excluded. Evidence `triage-repro.md` links full dumps, SOS ownership/thread reports,
gate chronology and the recipe. Fix/test this separately, including idle/new-thread
cases, before warm-worker performance claims. Cache reuse is not its fix.

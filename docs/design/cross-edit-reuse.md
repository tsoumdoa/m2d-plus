# Cross-edit reuse — stage 1

2026-11-29; base `2a9adb8` (PR #80, default drawing tolerance 0.1 mm).
Stage-1 research is retained below. §3A documents the uncommitted implementation
on top of `ff62c77` (the section-gate fix), incorporating Astra's review. §3B
remains a separate design.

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
WorkerFingerprint**, HLD and section policies, scene
`VisibilityRevision`, culling flag, threading control, document unit scale, all view
value fields (including kind, cut scope/depth/crop and named-view frame), and
`VisibilityKey()`. Neither generation nor slot index keys a realization.
The selected engine is included by `VisibilityKey`; experimental policy strings
are not separately added to HLD keys.
Duplicates can borrow one owner in different current slots. Source/Target planes
and presentation settings are reapplied to every slot.

For cut views (including inferred far-clipping volumes), each source keys only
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
pattern name/definition identity, colour or weight value enters the key. The
whole-scene revision remains conservative: a changed pre-capture survivor
invalidates every sibling. Per-source/subset independence is not claimed.

### Explicit outcomes and routes

`ViewDrawing.Reuse` is an explicit `DrawingReuse` outcome (default non-reusable),
carried losslessly with `Reused` and `Realization` through the schema-5 worker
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

`ApplySnapshot` builds independent output copies for the whole set. Successful
presentation and a current cancellation token commit the new set. Clear's epoch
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
Whole-set presentation memory is estimated only for an advisory reclaim attempt;
there is no new reservation or hard presentation-memory refusal. GH already owns
its independent copies. Estimates include native projection/depth geometry, regions/hatches/
provenance, 2 KiB per piece, strings, paths and source/style snapshots. A source
snapshot is counted once only when its actual reference is shared; worker-decoded
copies are counted separately. Duplicate slots are counted again for output copies.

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

**GO for validation verdicts:** 3.960 s saved per unrelated edit exceeds the 2 s
bar. Full worker redraw saving is an estimate until implementation; the direct
preparation probe changes only verdict lifetime. Limit the first design to
**validation verdicts**, not a cache of the whole section result.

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
keys/messages plus overhead. Completed values are immutable strings/status codes;
pending computations hold the scene lease and are never retained. Eviction needs
no native disposal. Compute outside the store lock; insert only if its clear epoch
is still current. A worker's store stays inside its existing Job Object cap;
restart/crash/runtime mismatch starts empty. Document close, cache-clear epoch and
policy/build changes invalidate it. Explicit Clear cache must propagate to owned
workers under their batch/slot gates (or retire those workers), without touching
another process. No durable cache or transport format change is part of this stage.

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

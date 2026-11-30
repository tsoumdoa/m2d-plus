# Section intersection monitor leak

2026-11-29; base `2a9adb8`, beta.18. Private evidence and standalone repros:
`~/.t3/m2d-plus-models/evidence/section-gate-fix-2026-11-29/`.
The earlier product dump/logs are under `evidence/cross-edit-reuse-2026-11-29/`.
Owner geometry is identified only by `owner/manifest.json` labels.

## Proven cause

This is optimized C# compiler local-slot reuse, not an unbalanced source-level
`Monitor.Enter`, native re-entry, or skipped CLR exception unwinding.
The confirmed trigger is an `or` pattern combinator inside a `catch … when (…)`
filter whose protected try region contains a `lock`. The optimized compiler reuses
the hidden `lockTaken` local for the pattern temporary. The hazard is non-local: a
lock elsewhere in that try region can be affected.

Affected: SDK **9.0.312**, Roslyn **4.14.0-3.26064.1**, and
SDK **10.0.301**, compiler **5.6.0-2.26270.133**
(`96856fd726ffd058fb3dfef0851dbafc7ef3b011`). Both emit the same Boolean IL local
for `lockTaken` and the result temporary of the surrounding filter
`error is ArgumentException or InvalidOperationException`.

In the original Release `SlabOverlapGuard.Check`, local **15** is passed by
reference to `Monitor.Enter`, read by the lock's `finally`, and overwritten by the
filter. Filters run before unwind. An ordinary `SectionFailure` makes the filter
write `false`, then the lock's `finally` sees `false` and skips `Monitor.Exit`.
Other resource finalizers and the outer `finally` still run. A later source's
refusal can therefore leave recursion 1 while the drawing completes normally.

A standalone console program containing only a `lock`, managed throw, pattern
filter and outer `finally` reproduces without Rhino references or initialization.
It reproduces on .NET **8.0.34** and **10.0.15**. The initial unoptimized Debug
control balances the monitor; `DOTNET_LegacyExceptionHandling=1` does not repair
the Release assembly. The emitted IL itself aliases the locals, so this is not a
JIT stack-slot allocation problem. The upstream report is
[dotnet/roslyn#86658](https://github.com/dotnet/roslyn/issues/86658).
The SDK 9.0.312 optimized control also reproduces the leak. Simple `is A`,
`e is A || e is B`, manual `Monitor.Enter(obj, ref taken)` and Debug builds
do not reproduce it.

The production `DrawingCache` repro completed scene 0 while owning the gate,
waited 60 seconds, then blocked scene 1 on a different pool thread after the first
thread retired. The full dump records the orphaned monitor, recursion 1 and the
new waiter. This affects shipped beta.17 and beta.18 section work when a rejected
exception leaves the guard's lock. Same-thread reuse masks it; a subsequent
different compute thread exposes it. In-process work has the same vulnerable IL;
the macOS route has not been manually exercised here.

## Audit and fix

Slab guard handling now uses plain typed catches. A textual scan also found
local **10** reused between `SectionRegionEngine.ComputeLocal`'s `Process`
phase-timing lock and a pattern filter. The actual exception regions prove this
reuse is safe: that filter protects a later component try region, after the
phase lock has ended. The real phase Add call is tested with a throwing dictionary
comparer; the baseline and fixed assemblies both release that monitor after a
rejected exception. Those filters were initially left unchanged; the source rule
below now replaces them too.

The Core, Rhino and GH Release assemblies were audited for filter writes that
alias finally reads while the enclosing protected region is live. No other
unsafe collisions were found. `SectionIntersectionCache`
uses a predicate call and has no filter-local stores; escaping source refusal and
cancellation tests also verify its monitor can be acquired by another thread.

There are **six** section gate acquisition sites (seven references including the
declaration): provenance splitting, loop self-intersections, loop relationships,
cropped outlines, slab overlap guarding, and certificate nesting. Their managed
callees introduce no further acquisition; `Extract` and
`CoveredBySharedTopology` perform geometry/proof/disposal work only. Reentrancy
is nevertheless preserved, including exception unwinding through nested scopes.
The native intersection, events, proof and disposal scopes keep their old order.

All six sites now use `SectionIntersectionGate.Enter()` and a value-type scope.
The helper has no ref-Boolean acquisition flag or pattern filter. Acquisition
uses reentrant `Monitor.TryEnter` with a **30-second** bound. It never steals or
replaces the monitor or proceeds concurrently with an old owner. The gate records
the owning `Thread` and its own nesting depth under that same monitor.

Workers keep the execution-failure latch and retire. In-process timeouts fail only
the current view. While failed, later attempts use `TryEnter(0)`: a busy/dead owner
fails immediately. A successful acquisition clears failure only at tracked depth
zero and on a different thread from the recorded owner. This proves ownership
transfer instead of merely reentering a leaked monitor. A legitimately slow owner
can finish and permit later section work without a session restart. Both routes
use the neutral remark: "Section work stopped: the section intersection gate
stayed busy for 30 s. Restart Rhino if this repeats."

Route selection uses `HostPlatform` and the pool's existing private
`M2DPLUS_WORKER_BUDGET` bootstrap indicator, not a new global route setting.
The canonical and local verdict dictionaries evict an entry faulted by this
execution exception, with identity-matched removal. A faulted `Lazy<string>` must
not keep rethrowing an old timeout before a later view can reach the recovered
gate. Completed admitted/refused verdict strings retain their existing behavior.

The worker checks gate failure even when source/view error handling caught the
original exception. It sends an error instead of a partial drawing and exits the
server. The existing client/pool error path kills and confirms death of that
owned process before slot reuse. Request deadlines, hard cancellation, scene
leases and generation publication remain unchanged. Ordinary geometry/refusal
semantics, policies and transport schema are unchanged.

The timeout is over 1600 times the largest observed hold in one mutex-protected
owner-2 Plan B preparation: **18.246 ms**, **20,583 acquisitions**, 2292 captured
sources and 262 section sources. This is headroom evidence, not a universal native
duration guarantee. Instrumentation is confined to the external source snapshot;
it is not shipped.

## Source rule (2026-11-30)

Do not use pattern `or`, `and` or `not` combinators in any exception filter under
`src/` or `tools/`. Use typed catches or Boolean operators (`||`, `&&`, `!`)
with simple type tests. This intentionally bans more than the confirmed `or`/lock
trigger: the hazard depends on a non-local try region and compiler optimization.
`ExceptionFilterSourceTests` is a plain Core `[Fact]` that parses every C# source
in both trees with Roslyn syntax APIs and reports offending file/line locations.
Its Roslyn package is test-only. Existing filters use equivalent Boolean tests.
The structural `ReleaseIlTests` scan remains an independent emitted-code guard.
Recursive and declaration patterns (`e is X { P: … }`, `e is X x`) are still allowed
by the source rule; if one ever triggers the same slot reuse, only `ReleaseIlTests`
catches it, and that check needs the Release outputs (`Pack-Yak` requires them).

## Verification

Regression coverage includes managed nested scopes and a rejected filter; dead
and live stuck owners; guard extraction exceptions caught or propagated; real
section refusal controls; the phase-timing lock failure; cache monitor release;
and a structural check of Release Core, Rhino and GH IL (both platform builds).
`ReleaseIlTests` lives in the Core test project and uses `PEReader`,
`MethodBodyBlock`, decoded local signatures and real EH regions, with no inspected
assembly/type loading or Rhino installation/licence. It uses Boolean local use
and protected-region containment, not names, local numbers or fixed IL offsets.
The checked-in negative control stores the original slab method's IL/EH/local
data from the baseline, with source and IL/assembly hashes.

The default Core suite and hook run the scan when Release files exist. Missing
files give a discovery-time skip with a clear build instruction (a minimal Fact
subclass supplies the skip because xUnit v2 has no runtime skip support).
`Pack-Yak.ps1` requires the inputs after its Release build and runs the guard in
its Core tests: packaging cannot skip it. Missing-output controls verify ordinary
skip and packaging-mode failure. The licensed test host checks the static gate's
failure before and after every action, failing loudly before later tests can be
silently poisoned.

The licensed worker fault test deliberately abandons only its contained worker's
gate. With a 120-second request deadline it fails the view in about 31 seconds,
publishes no geometry/regions, and confirms the process is gone. No interactive
Rhino process is accessed.

Final Debug and Release builds have zero warnings/errors, and the forced local
hook passes. Core **615/615** and GH UI-model **149/149** pass in Debug and
Release. `Pack-Yak.ps1 -AllowDirty -StageOnly` also passes the mandatory IL guard;
no Yak archive is built or installed. The **46/46 Release
gate/guard/cache regressions pass on each of .NET 8 and .NET 10**. The new emitted
IL test fails against the baseline at the slab guard's local 15; its phase-lock
control passes there, as intended.

Before the recovery/metadata hardening, the broad licensed section selection
(`Section|Slab|Trimmed`) ran **193 cases
on each runtime** in Debug: **192 pass**, and the existing contact area test fails
on exact equality of `6` versus `6.0000000000000018`. The identical failure was
reproduced on the untouched base production code on both runtimes. Its assertion
and fixture tolerance were not changed.

Owner-2 Plan A, `MultipleThreads=false`: **24,072 pieces and 145 regions**, with
every piece/region archive and its state identical to baseline, identical quality
reports, and a passing bidirectional classed-locus comparison at the existing
0.25 mm spacing / 0.05 mm distance. The section-preparation digest is identical:
`DAEFEA6890F87259A1C6EFE486828DA2DE5F145771FFEF28D098772C5298D9F5`
(216 section sources, 12 refusals). Comparison tooling rewraps only the baseline
envelope's expected changed engine fingerprint in memory to decode it; original
archives/receipts and production fingerprint validation remain untouched.

The owner-2 product `DrawingCache` run completes both changed scenes on the same
persistent worker, with exactly 60 seconds idle. Compute thread 10 finishes scene
0 with the gate released; thread 30 finishes scene 1 with the gate released.
Completion logging and hold measurements exist only in external source snapshots.
The re-run in-process synthetic-box controls fail the first section view after
the 30-second bound. A finite owner then releases and the next view succeeds with
failure cleared; a dead owner continues to fast-fail. Uncut drawing still works.
Failed section views emit no geometry or regions and do not claim HLD projection
quarantine. These changes do not alter normal section output processing; the
parity evidence above/below is retained without another geometry rerun.

The copyright-free `public/japanese-house-v2.3dm` (SHA-256 prefix `f265f839`)
also matches baseline exactly on its README-defined `jh-plan` and `jh-section`
cuts, at 0.5 mm tolerance and with native threading off:

| View | Pieces | Regions | Section digest |
|---|---:|---:|---|
| jh-plan | 2663 | 261 | `9C31B611DF2591ABD6E25307027BEFF0CC864ED9D7AF6EC41FB95ACE96B2DDF4` |
| jh-section | 4517 | 171 | `B66F57BA4BE48D1B3D546BBDFE736DFA9747E775E9B0E3476872D08BCB256B40` |

Both piece/region archives and state, quality reports and section digests match.
The baseline fires **zero slab-guard refusals**, and its monitor is released after
each preparation and after the full two-view solve. This building does not trigger
the bug on these cuts. Its `jh-plan` product `DrawingCache` check also completes
both changed scenes with exactly 60 seconds idle and the gate released at both
completions. Normal admission selects the in-process route for this model; the
two solves happen on thread 19. The heavier owner-2 check above supplies the
persistent-worker/different-thread control.

Changed production files: `SectionIntersectionGate.cs`, the six acquisition sites
in `EdgeProvenance.cs`, `SectionGeometry.cs`, `SectionRegionEngine.cs`,
`SlabOverlapGuard.cs`, `StableSectionCertificate.cs`, `HostPlatform.cs`, `SectionReuse.cs`
and `DrawingWorkerServer.cs`.
Tests are in `SectionIntersectionGateTests.cs`, `SectionExceptionFilterTests.cs`,
`SlabOverlapGuardTests.cs`, `SectionIntersectionCacheTests.cs`, `SectionReuseTests.cs` and `WorkerTests.cs`;
`ReleaseIlTests.cs`, its baseline fixture, `RhinoHost.cs`, the hook and packaging
script enforce the new default checks. The test README and worker design describe
the new failure boundary. No Yak archive, installation, commit or push is performed
by this implementation.

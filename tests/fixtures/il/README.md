# Filter/finally negative control

`slab-guard-baseline.json` contains the unchanged `SlabOverlapGuard.Check` method
body, Boolean local indices and EH regions read with `PEReader` from the Release
Rhino assembly at `2a9adb8` (SDK 10.0.301). The JSON records the original assembly
and method-IL SHA-256 hashes. It contains no model geometry or Rhino binaries.

`ReleaseIlTests.BaselineSlabGuardIlIsRejected` must detect the live local-15 alias.
The production scan uses the same instruction/EH-region analysis on Release PE
files without loading their assemblies or resolving Rhino/GH types.

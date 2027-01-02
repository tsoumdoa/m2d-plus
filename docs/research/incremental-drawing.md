# Incremental M2D+ projection over real models

2 January 2027, Windows, Rhino 8, .NET 10 host, Release. These are local timings on a workstation also running development tools. Use the ratios as indicative measurements.

## One object changed

On a prepared uncut scene the harness translates the middle Brep in input order along frame X by 1%, 2% and 3% of the original scene diagonal. Each edit starts with the original geometry and receives its own fingerprint. Each position is projected both from scratch and with the same in-memory store, alternating order. All nine pairs agreed on ordered source, line class and geometric keys. Every edit changed the output. These checks measure agreement with the existing experimental engine, not accuracy against native HLD.

| Model and view | Cold ms | Full median ms | Edited median ms | Speedup | Mesh hits per edit |
|---|---:|---:|---:|---:|---:|
| Japanese house, isometric | 2143 | 1671 | 1029 | 1.62× | 2360/2361 |
| Japanese house, Top | 5244 | 3885 | 3224 | 1.21× | 2360/2361 |
| owner-1 pipe junction, Top | 244 | 72 | 55 | 1.31× | 4/5 |

Projection includes tessellation, edge and silhouette generation, classification and new drawing pieces. It excludes document capture, preparing the scene, edit fingerprinting, final crop and presentation, Grasshopper and worker startup. Native calls are serial with up to 16 managed threads. Only meshes are kept, so only meshing gets shorter: from 0.66 to 0.01 s for the house from Top. Most of what is left there are silhouettes, 2.6 of 3.2 s, which Rhino computes one body after another.

A separate complete drawing run on the unchanged isometric house took 1.81 s cold and 1.09 and 0.98 s warm with worker settings. The same process then took 1.46, 1.47 and 1.72 s with in-process settings and an already warm cache. These times exclude capture and worker launch.

## Reproduction

Use the [benchmark setup](../../tools/worker-bench/README.md) and [licensed Rhino environment](../../tests/M2DPlus.Rhino.Tests/README.md). Use a new evidence directory per run. Keep private models and results outside Git.

```powershell
dotnet build tools/worker-bench -c Release
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
$bench = 'tools/worker-bench/bin/Release/net8.0-windows/M2DPlus.WorkerBench.dll'
$out = Join-Path $HOME ('.t3/m2d-plus-models/evidence/reuse-' + [guid]::NewGuid())
foreach ($v in @(@('owner-1','Top'),@('japanese-house-v2','jh-iso'),@('japanese-house-v2','jh-top'))) {
    dotnet $bench m2d-bench $env:M2D_RHINO_INSIDE $v[0] $v[1] "$out/$($v[1])" --edits --repeats=3
    if ($LASTEXITCODE) { throw 'Projection comparison failed' }
}
dotnet $bench m2d-bench $env:M2D_RHINO_INSIDE japanese-house-v2 jh-iso "$out/product" --m2d-only --repeats=3
```

See [ownership and memory limits](../../src/M2DPlus.Rhino/Experimental/IntervalVisibility/README.md#drawing-geometry).

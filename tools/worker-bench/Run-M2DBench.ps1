# Times M2D+, Raster and Rhino HLD on the five agreed views, one owned Rhino process per view.
# Rhino must be able to start. HLD on owner-2 takes minutes; -NoHld leaves it out.
# owner-2 Plan A is no named view: -PlanARequest is the archived request.json with its box, kept outside git.
param([Parameter(Mandatory)][string]$Resolver, [Parameter(Mandatory)][string]$Output, [Parameter(Mandatory)][string]$PlanARequest,
    [int]$Repeats = 3, [switch]$NoHld)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'bin/Release/net8.0-windows/M2DPlus.WorkerBench.dll'
$views = @(('japanese-house-v2', 'jh-iso'), ('japanese-house-v2', 'jh-top'), ('japanese-house-v2', 'jh-plan'), ('owner-2', 'Plan A'), ('owner-2', 'Top'))
$env:M2D_RHINO_TESTS = '1'
try {
    foreach ($v in $views) {
        $folder = Join-Path $Output ("{0}-{1}" -f $v[0], $v[1].Replace(' ', '-'))
        $options = @("--repeats=$Repeats"); if ($NoHld) { $options += '--no-hld' }
        if ($v[1] -eq 'Plan A') { $options += "--view-request=$PlanARequest" }
        & dotnet $exe m2d-bench $Resolver $v[0] $v[1] $folder @options
        if ($LASTEXITCODE -ne 0) { Write-Warning "$($v[0]) $($v[1]) failed; see $folder/failure.json" }
    }
} finally { Remove-Item Env:M2D_RHINO_TESTS -ErrorAction SilentlyContinue }

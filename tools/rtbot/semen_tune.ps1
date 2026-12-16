# Semen parameter tuning by eye (the skin line, 2026-11-04). The coagulum's elastic modulus was never measured and no
# real-world reference can be had, so tune the unknown parameters by common experience in KKS: high-speed bursts, parameter
# variants, and whether the result looks strange at a glance. H / fluids only (see docs/bot H与射精.md); nothing here runs unless
# called.
#   1. installs the test rule pack tools\rtbot\semen_tune\ (liquid types semen.tune.*: only the rheology differs from semen) into
#      the test copy's BepInEx\config\kks.rtbridge.materials\semen-tune\ under the render lock (never into the default pack)
#   2. runs semen_test.ps1 once per variant (the same regions, jet and bursts: high speed 0.1 - 3 s, steady 5 - 20 s)
#   3. takes the pack out again, and draws one sheet: per region a row per variant, the keyframes across
#      (kp-style sheet at renders\<time>_semen_tune.jpg; the steady statistics in each run's semen_steady.txt)
#   .\semen_tune.ps1                                   -> default semen and the five variants on the belly and the breast
#   .\semen_tune.ps1 -Variants semen,semen.tune.g20    -> some of them
#   .\semen_tune.ps1 -Gentle                           -> laid on gently (0.3 m/s from 3 cm): the network's own holding, not the impact
param(
    [string[]]$Variants = @("semen", "semen.tune.g5", "semen.tune.g20", "semen.tune.g50", "semen.tune.g20b15", "semen.tune.g20y"),
    [ValidateSet("nipple", "areola", "breast", "belly", "vulva")]
    [string[]]$Regions = @("belly", "breast"),
    [switch]$Gentle,
    [string]$Set = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
$Game = $KksTestCopy
Assert-KksTestCopy $Game
Assert-KksGameRoot $Game
$packSource = Join-Path $PSScriptRoot "semen_tune"
$packTarget = Join-Path $Game "BepInEx\config\kks.rtbridge.materials\semen-tune"
$started = Get-Date

function WithLock([scriptblock]$work) {
    $lock = $null
    while ($null -eq $lock) {
        try { $lock = [System.IO.File]::Open("$KksStateRoot\.rtbot_run.lock", 'OpenOrCreate', 'ReadWrite', 'None') } catch { Start-Sleep -Seconds 10 }
    }
    try {
        if (Get-Process -Name KoikatsuSunshine -ErrorAction SilentlyContinue | Where-Object { -not $_.HasExited }) { throw "a game is running: the tuning pack was not changed" }
        & $work
    }
    finally { $lock.Dispose() }
}

if ($Gentle -and $Regions -contains "areola") { throw "-Gentle sets one jet offset for all regions; the areola's is off the nipple: leave it out" }
$extra = @()
if ($Gentle) { $extra += "Liquid|Test emitter speed (m per s)|0.3 ; Liquid|Test emitter offset|0 0.03 0" }
if ($Set) { $extra += $Set }
$extraSet = $extra -join " ; "

WithLock { New-Item -ItemType Directory -Force $packTarget | Out-Null; Copy-Item "$packSource\*" $packTarget -Force; "tuning pack in: $packTarget" }
$runs = @()
try {
    foreach ($v in $Variants) {
        $tag = ($v -replace '^semen\.tune\.', '' -replace '[^A-Za-z0-9]', '') + $(if ($Gentle) { "gentle" } else { "" })
        if (-not $tag -or $v -eq "semen") { $tag = "base" + $(if ($Gentle) { "gentle" } else { "" }) }
        "== $v ($tag)"
        if ($extraSet) { & "$PSScriptRoot\semen_test.ps1" -Regions $Regions -Liquid $v -Tag $tag -Set $extraSet }
        else { & "$PSScriptRoot\semen_test.ps1" -Regions $Regions -Liquid $v -Tag $tag }
        $dir = Get-ChildItem "$root\renders" -Directory | Where-Object { $_.Name -like "*_semen_$tag" -and $_.CreationTime -ge $started } |
               Sort-Object CreationTime -Descending | Select-Object -First 1
        if ($dir) { $runs += "$v=$($dir.FullName)" }
    }
}
finally {
    WithLock { if (Test-Path $packTarget) { Remove-Item -Recurse -Force $packTarget }; "tuning pack out" }
}
$sheet = "$root\renders\" + $started.ToString("yyyyMMdd_HHmmss") + "_semen_tune" + $(if ($Gentle) { "_gentle" } else { "" }) + ".jpg"
& python -I "$PSScriptRoot\semen_sheet.py" $sheet ($Regions -join ",") @runs
"sheet: $sheet"

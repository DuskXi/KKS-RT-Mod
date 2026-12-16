# Build the KKS Unified shader bundle (Unity 2019.4.9f1 in batch mode, the game's own Unity version).
#   .\build_shaders.ps1   -> unity\KKSUnified (Unity project) -> bin\KKS_RTBridge\kks_unified.unity3d
# Then .\build.ps1 -Install copies it into the test copy with the rest of the plugin.
# Needs the editor activated once (Unity ID, Personal license) by the user; batch mode then uses that license.
#   .\build_shaders.ps1 -Install -> also copy the bundle into the test copy's plugin folder; allowed while the game runs
#                                  (0.4.2+ reads it into memory, Ctrl+Shift+Home in game loads the new one)
#   .\build_shaders.ps1 -Workers 1 -> one Unity only, as before 0.10.81
#   .\build_shaders.ps1 -Release   -> the release bundle (docs/release/发布计划.md) -> bin\release\KKS_RTBridge\kks_unified.unity3d
#                                    (2026-12-16: with the liquid simulation's shaders, as the release has the liquid)
#   .\build_shaders.ps1 -NoLiquid  -> without the liquid simulation's shaders (Shaders\Liquid\; SkinLiquidOverlay stays:
#                                    SkinEffects' painted liquids on the skin), for build.ps1 -NoLiquid
#
# 0.10.81, the compile in parallel: Unity compiles one shader after another (each shader's programs at once), so a change
# to a header every shader includes took 6 - 9 minutes on 32 cores. Now copies of this project (obj\unity_workers\w1..wN,
# each its own Library) compile groups of the shaders at the same time, balanced by how long each took last time
# (obj\unity_shader_costs.txt); their compiled programs are copied into this project's shader cache (Library\ShaderCache:
# files named by their content, the same in any copy), and the bundle is then built here as before, from the cache.
# Everything runs below normal priority by default (Unity's shader compilers inherit it): the game in front stays smooth.
param(
    [string]$Unity = "",
    [string]$Game = "",
    [switch]$Install,
    # 2026-11-13: the one integration build that closes a hold (BUILD_HOLD.md; see the check at -Install below)
    [switch]$IgnoreHold,
    [int]$Workers = 4,
    [switch]$Release,
    [switch]$NoLiquid,
    [ValidateSet("Idle", "BelowNormal", "Normal")] [string]$Priority = "BelowNormal"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
# 2026-11-01: the checkout's own test copy (local.game.txt, see build.ps1) when -Game is not given
. "$PSScriptRoot\tools\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
if (-not $PSBoundParameters.ContainsKey('Unity')) { $Unity = $KksUnity }
"== test copy: $Game"
. "$root\tools\rtbot\user_first.ps1" # 2026-12-13: no compiling beside the user's own KKS
Wait-UserFirst "build"
$project = "$root\unity\KKSUnified"
$out = "$root\bin\KKS_RTBridge"
$log = "$root\obj\unity_build.log"
$stage = "$root\obj\unity_bundle"
# the release bundle: its own output and stage. -NoLiquid: the liquid simulation's shaders left out (they draw nothing without it)
$releaseLeftOut = '^Assets/KKSUnified/Shaders/Liquid/'
$releaseList = $null
if ($Release) {
    $out = "$root\bin\release\KKS_RTBridge"
    $log = "$root\obj\unity_build_release.log"
    $stage = "$root\obj\unity_bundle_release"
}
if ($NoLiquid) {
    $shaderRootAll = "$project\Assets\KKSUnified\Shaders"
    $releaseList = "$root\obj\release_shaders.txt"
    New-Item -ItemType Directory -Force "$root\obj" | Out-Null
    $kept = @(Get-ChildItem -LiteralPath $shaderRootAll -Recurse -Filter *.shader | ForEach-Object {
        "Assets/KKSUnified/Shaders/" + $_.FullName.Substring($shaderRootAll.Length + 1).Replace('\', '/') } | Where-Object { $_ -notmatch $releaseLeftOut })
    [IO.File]::WriteAllLines($releaseList, [string[]]$kept)
    "== bundle without the liquid: $($kept.Count) shaders"
}
New-Item -ItemType Directory -Force $out, $stage, "$root\obj" | Out-Null
if (-not (Test-Path $Unity)) { throw "Unity not found: $Unity" }
(Get-Process -Id $PID).PriorityClass = $Priority
# 2026-12-12: onto the E cores while a game runs, and fewer copies when memory is short (tools\build_affinity.ps1)
. "$root\tools\build_affinity.ps1"
$buildMask = Set-BuildAffinity
# 2026-12-12: the project copies on another drive when one is named (Get-BuildCacheRoot)
$cacheRoot = Get-BuildCacheRoot $root
$Workers = Get-BuildWorkers $Workers

function UnityBusy([string]$path) {
    $full = [regex]::Escape([System.IO.Path]::GetFullPath($path).TrimEnd([char]92)) + '\\?("|\s|$)'
    Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine -match "(?i)$full" }
}

# Wait for Unity itself only: Start-Process -Wait also waits for every process it started (the licensing client stays
# up), which held the second build for 10 minutes after Unity had finished
function StartUnity([string]$projectPath, [string]$outputDir, [string]$logFile, [string]$list) {
    $arguments = @("-batchmode", "-quit", "-nographics", "-projectPath", "`"$projectPath`"", "-executeMethod", "KKSUnifiedBuild.Build",
                   "-outputDir", "`"$outputDir`"", "-logFile", "`"$logFile`"")
    if ($list) { $arguments += @("-shaderList", "`"$list`"") }
    $started = Start-Process -FilePath $Unity -PassThru -WindowStyle Hidden -ArgumentList $arguments
    $null = $started.Handle # held now: a process that ends before it is waited for has no exit code otherwise
    Set-ProcessBuildAffinity $started $buildMask
    $started
}

# the shader errors and the build script's own lines of a Unity log; $true when it failed
function ReportLog([string]$logFile, $process, [string]$what) {
    # (Unity's licence lines: only when they say something went wrong; "failed to connect" is followed by "connected")
    $errors = Select-String -LiteralPath $logFile -Pattern "Shader error in|error CS\d+|\[KKSUnified\].*(failed|no shaders)|Compilation failed|LICENSE SYSTEM.*(error|invalid|expired)|License.*(error|invalid|expired|not activated)" -ErrorAction SilentlyContinue
    $errors | Select-Object -First 40 | ForEach-Object { Write-Host ("  $what " + $_.Line) }
    return ($process.ExitCode -ne 0 -or [bool]($errors | Where-Object { $_.Line -match "Shader error in|error CS" }))
}

# Unity ended with an error before building anything of ours: no shader or script error in its log
function StartupFailed([string]$logFile, $process) {
    if ($process.ExitCode -eq 0) { return $false }
    $ours = Select-String -LiteralPath $logFile -Pattern "Shader error in|error CS\d+|Compilation failed|\[KKSUnified\]" -ErrorAction SilentlyContinue
    return -not [bool]$ours
}

# 2026-11-01: only an editor on this project stops the build (the skin worktree's own project builds alongside)
if (UnityBusy $project) { throw "Unity 2019.4.9f1 is open on ${project}: close it first (one editor per project)" }
$sw = [Diagnostics.Stopwatch]::StartNew()

if ($Workers -gt 1) {
    # every shader of the bundle (asset paths, as KKSUnifiedBuild lists them) and the name it declares
    $shaderRoot = "$project\Assets\KKSUnified\Shaders"
    $shaders = @(Get-ChildItem -LiteralPath $shaderRoot -Recurse -Filter *.shader | ForEach-Object {
        $first = Select-String -LiteralPath $_.FullName -Pattern '^\s*Shader\s+"([^"]+)"' | Select-Object -First 1
        [pscustomobject]@{ Path = "Assets/KKSUnified/Shaders/" + $_.FullName.Substring($shaderRoot.Length + 1).Replace('\', '/');
                           Name = $(if ($first) { $first.Matches[0].Groups[1].Value } else { $_.BaseName }) }
    })
    if ($NoLiquid) { $shaders = @($shaders | Where-Object { $_.Path -notmatch $releaseLeftOut }) }
    # how long each took to compile when it last did (unknown: 20 s)
    $costFile = "$root\obj\unity_shader_costs.txt"
    $cost = @{}
    if (Test-Path $costFile) { foreach ($line in Get-Content $costFile) { $f = $line -split "`t"; if ($f.Count -eq 2) { $cost[$f[0]] = [double]$f[1] } } }
    elseif (Test-Path $log) {
        # the first time: the last single build's times
        foreach ($m in Select-String -LiteralPath $log -Pattern "Compiled shader '([^']+)' in ([\d.]+)s") { $cost[$m.Matches[0].Groups[1].Value] = [double]$m.Matches[0].Groups[2].Value }
    }
    # the slowest first, each to the copy with the least so far
    $groups = @(for ($k = 0; $k -lt $Workers; $k++) { [pscustomobject]@{ Seconds = 0.0; Paths = New-Object System.Collections.Generic.List[string] } })
    foreach ($s in ($shaders | Sort-Object { $(if ($cost.ContainsKey($_.Name)) { $cost[$_.Name] } else { 20.0 }) } -Descending)) {
        $g = $groups | Sort-Object Seconds | Select-Object -First 1
        $g.Paths.Add($s.Path)
        $g.Seconds += $(if ($cost.ContainsKey($s.Name)) { $cost[$s.Name] } else { 20.0 })
    }
    $groups = @($groups | Where-Object { $_.Paths.Count -gt 0 })
    "== compiling in $($groups.Count) copies of the project (obj\unity_workers), priority $Priority"
    $running = @()
    for ($k = 0; $k -lt $groups.Count; $k++) {
        $w = "$cacheRoot\unity_workers\w$($k + 1)"
        New-Item -ItemType Directory -Force $w | Out-Null
        if (UnityBusy $w) { throw "Unity is open on $w" }
        foreach ($d in "Assets", "ProjectSettings", "Packages") {
            robocopy "$project\$d" "$w\$d" /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
            if ($LASTEXITCODE -ge 8) { throw "robocopy $project\$d -> $w\$d failed ($LASTEXITCODE)" }
        }
        # what this project has compiled already, so a shader that moved to another copy is not compiled again (the first
        # time the whole cache, later only what is new)
        robocopy "$project\Library\ShaderCache" "$w\Library\ShaderCache" /E /XC /XN /XO /XF EditorEncounteredVariants* /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy of the shader cache into $w failed ($LASTEXITCODE)" }
        [IO.File]::WriteAllLines("$w\shaders.txt", [string[]]$groups[$k].Paths)
        "  w$($k + 1): {0} shaders, about {1:0} s last time" -f $groups[$k].Paths.Count, $groups[$k].Seconds
        $running += [pscustomobject]@{ Dir = $w; Log = "$w\build.log"; Process = (StartUnity $w "$w\out" "$w\build.log" "$w\shaders.txt") }
    }
    $failed = $false
    foreach ($r in $running) {
        if (-not $r.Process.WaitForExit(900000)) { throw "Unity did not finish within 15 minutes ($($r.Log))" }
        # 2026-11-04: Unity failing to start up (four at once: the licensing client's pipe timed out; the package manager's
        # local server could not bind its port, one in a range Windows had reserved) - no shader or script error in its log:
        # started again, at most twice
        for ($retry = 1; $retry -le 2 -and (StartupFailed $r.Log $r.Process); $retry++) {
            Write-Host "  $(Split-Path -Leaf $r.Dir): Unity did not start up (exit code $($r.Process.ExitCode), no shader errors): again ($retry)"
            Start-Sleep -Seconds (5 * $retry)
            $r.Process = StartUnity $r.Dir "$($r.Dir)\out" $r.Log "$($r.Dir)\shaders.txt"
            if (-not $r.Process.WaitForExit(900000)) { throw "Unity did not finish within 15 minutes ($($r.Log))" }
        }
        if (ReportLog $r.Log $r.Process (Split-Path -Leaf $r.Dir)) { $failed = $true }
        # what each shader took, when it was compiled (a cache hit takes well under a second)
        foreach ($m in Select-String -LiteralPath $r.Log -Pattern "Compiled shader '([^']+)' in ([\d.]+)s") {
            $seconds = [double]$m.Matches[0].Groups[2].Value
            if ($seconds -gt 1.0 -or -not $cost.ContainsKey($m.Matches[0].Groups[1].Value)) { $cost[$m.Matches[0].Groups[1].Value] = $seconds }
        }
        # its compiled programs into this project's cache: the files it lacks (the editor's own variant lists stay apart)
        robocopy "$($r.Dir)\Library\ShaderCache" "$project\Library\ShaderCache" /E /XC /XN /XO /XF EditorEncounteredVariants* /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy of $($r.Dir)'s shader cache failed ($LASTEXITCODE)" }
    }
    [IO.File]::WriteAllLines($costFile, [string[]]@($cost.Keys | Sort-Object | ForEach-Object { "$_`t$($cost[$_])" }))
    "compiled in {0:0} s" -f $sw.Elapsed.TotalSeconds
    if ($failed) { throw "shader build failed (see $cacheRoot\unity_workers\w*\build.log)" }
}

"== Unity batch build ($project)"
$p = StartUnity $project $stage $log $releaseList
if (-not $p.WaitForExit(900000)) { throw "Unity did not finish within 15 minutes (see obj\unity_build.log)" }
for ($retry = 1; $retry -le 2 -and (StartupFailed $log $p); $retry++) {
    Write-Host "  main: Unity did not start up (exit code $($p.ExitCode), no shader errors): again ($retry)"
    Start-Sleep -Seconds (5 * $retry)
    $p = StartUnity $project $stage $log $releaseList
    if (-not $p.WaitForExit(900000)) { throw "Unity did not finish within 15 minutes (see obj\unity_build.log)" }
}
"exit code $($p.ExitCode) after $([int]$sw.Elapsed.TotalSeconds) s (log: obj\unity_build.log)"
$failedMain = ReportLog $log $p "main"
Select-String -LiteralPath $log -Pattern "\[KKSUnified\]" | ForEach-Object { $_.Line }
# compiled here rather than taken from the cache (the copies should have left nothing)
Select-String -LiteralPath $log -Pattern "Compiled shader '([^']+)' in ([\d.]+)s" |
    Where-Object { [double]$_.Matches[0].Groups[2].Value -gt 1.0 } | ForEach-Object { "  compiled here: " + $_.Line }
if ($failedMain) { throw "shader build failed" }

$bundle = "$stage\kks_unified.unity3d"
if (-not (Test-Path $bundle)) { throw "no bundle produced" }
Copy-Item $bundle "$out\kks_unified.unity3d" -Force
Get-Item "$out\kks_unified.unity3d" | Select-Object Name, Length, LastWriteTime
if ($Install) {
    # 2026-11-13: the third install path. BUILD_HOLD.md holds this one too - a shader bundle installed on its own, against a
    # plugin built from different sources, is the stale-bundle failure that hung a Studio run, which is half of why the hold
    # exists. The bundle is still built above; only the copy into the game is held.
    $holdFile = "$root\BUILD_HOLD.md"
    if (-not $IgnoreHold -and (Test-Path $holdFile)) {
        ""
        "== INSTALL HELD: $holdFile =="
        Get-Content $holdFile -Encoding UTF8 | ForEach-Object { "   $_" }
        ""
        throw "BUILD_HOLD.md is present: the bundle is built at $out but not installed. Pass -IgnoreHold if that file names you."
    }
    $target = "$Game\BepInEx\plugins\KKS_RTBridge\kks_unified.unity3d"
    if (Test-Path -LiteralPath $target) {
        $backup = "$root\obj\installed_backup\" + (Get-Date -Format "yyyyMMdd_HHmmss")
        New-Item -ItemType Directory -Force $backup | Out-Null
        Copy-Item -LiteralPath $target $backup
    }
    Copy-Item "$out\kks_unified.unity3d" $target -Force
    if ((Get-FileHash "$out\kks_unified.unity3d").Hash -ne (Get-FileHash -LiteralPath $target).Hash) { throw "Copy mismatch: $target" }
    "== bundle installed -> $target (in game: Ctrl+Shift+Home reloads it)"
}

# robocopy leaves 1 - 7 in LASTEXITCODE on success: the script ends with 0 when it got here
$global:LASTEXITCODE = 0

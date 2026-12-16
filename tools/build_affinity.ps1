# 2026-12-12 (docs/bot/双实例.md "E 核编译"): builds on the E cores, game instances on the P cores, so that a build
# no longer waits for the games. Dot-sourced by build.ps1 and build_shaders.ps1.
#
# This machine (i9-14900K): 8 P cores = logical processors 0..15, 16 E cores = 16..31.
#   - while a game runs (KoikatsuSunshine / CharaStudio, ours or the user's): the build and every process it starts stay on
#     the first 15 E cores, logical 16..30 (0x7FFF0000);
#   - with no game running: the P cores too, 0..30 (0x7FFFFFFF);
#   - logical 31, the last E core, is never used: it stays for the user's other software.
# KKS_BUILD_AFFINITY overrides the mask (hex or decimal; 0 = leave the affinity alone). On another processor count nothing is
# set unless the variable says so: the layout is not known there.
#
# Measured 2026-12-12 (one run, a 10-character scene at 4K beside a cold shader build of four copies on the E cores): the build
# succeeded; the game's mean frame time +0..18 %; the only stutters came where memory ran short - four copies took 12 GB. So
# the number of copies beside a game goes by the free memory (Get-BuildWorkers), not by the cores.

function Test-GameRunning {
    [bool](Get-Process -Name KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue)
}

function Get-BuildAffinityMask {
    $text = "$env:KKS_BUILD_AFFINITY".Trim()
    if ($text) {
        try { return [long]([Convert]::ToInt64($text, $(if ($text -match '^0x') { 16 } else { 10 }))) }
        catch { Write-Host "== KKS_BUILD_AFFINITY='$text' is not a number: the affinity is left alone"; return [long]0 }
    }
    if ([Environment]::ProcessorCount -ne 32) { return [long]0 }
    if (Test-GameRunning) { return [long]0x7FFF0000 }
    return [long]0x7FFFFFFF
}

# sets this process's affinity (what it starts inherits it) and says so; returns the mask (0: nothing set)
function Set-BuildAffinity {
    $mask = Get-BuildAffinityMask
    if ($mask -eq 0) { return [long]0 }
    try {
        (Get-Process -Id $PID).ProcessorAffinity = [IntPtr]$mask
        $where = if ($mask -eq 0x7FFF0000) { "the E cores 16..30 (a game is running)" } elseif ($mask -eq 0x7FFFFFFF) { "every core but the last E core (no game running)" } else { "KKS_BUILD_AFFINITY" }
        Write-Host ("== build affinity 0x{0:X}: {1}" -f $mask, $where)
    } catch { Write-Host "== build affinity not set: $($_.Exception.Message)"; return [long]0 }
    return $mask
}

# a started process onto the build's processors too (Start-Process may not hand the affinity down)
function Set-ProcessBuildAffinity($process, [long]$mask) {
    if ($mask -eq 0 -or -not $process) { return }
    try { $process.ProcessorAffinity = [IntPtr]$mask } catch { }
}

# how many copies of Unity compile at once: beside a game by the free memory (3 GB a copy, 8 GB kept free), at most $wanted.
# 2026-12-12 (16:21: a build beside four instances, 1.8 GB free): with less than one copy's room it waits for memory, up to
# 30 minutes, and then goes on with one copy and says so.
function Get-BuildWorkers([int]$wanted) {
    if (-not (Test-GameRunning)) { return $wanted }
    $waited = 0
    while ($true) {
        $freeGB = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
        $byMemory = [int][Math]::Floor(($freeGB - 8) / 3)
        if ($byMemory -ge 1 -or -not (Test-GameRunning)) { break }
        if ($waited -ge 1800) { Write-Host ("== still only {0:0.0} GB free after 30 min: going on with one copy" -f $freeGB); break }
        if ($waited -eq 0) { Write-Host ("== a game is running and only {0:0.0} GB is free: waiting for 11 GB before compiling" -f $freeGB) }
        Start-Sleep -Seconds 20; $waited += 20
    }
    if (-not (Test-GameRunning)) { return $wanted }
    $n = [Math]::Max(1, [Math]::Min($wanted, $byMemory))
    Write-Host ("== a game is running, {0:0.0} GB free: {1} of {2} copies" -f $freeGB, $n, $wanted)
    return $n
}

# 2026-12-12 (build caches on a drive other than C: and G:, internal drives only): where the shader build keeps its
# copies of the Unity project (each with its own Library; 6 GB and most of the build's disk traffic). C: carries the page file
# and G: the games, so a build writing there competes with paging and with scene loading.
# The folder comes from KKS_BUILD_CACHE, else the first line of local.buildcache.txt in the checkout, else of
# kks_build_cache.txt beside the checkouts (one file for every line's worktree); none of them: obj\ in the checkout, as before.
# Each checkout gets its own folder under it. A drive that is missing, removable or C: / G: is refused with the reason.
function Get-BuildCacheRoot([string]$root) {
    $base = "$env:KKS_BUILD_CACHE".Trim()
    foreach ($file in @("$root\local.buildcache.txt", (Join-Path (Split-Path $root -Parent) "kks_build_cache.txt"))) {
        if (-not $base -and (Test-Path -LiteralPath $file)) { $base = "$(Get-Content -LiteralPath $file -TotalCount 1)".Trim() }
    }
    if (-not $base) { return "$root\obj" }
    $letter = $base.Substring(0, 2).ToUpper()
    $disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$letter'" -ErrorAction SilentlyContinue
    $why = if (-not $disk) { "the drive is not there" } elseif ($disk.DriveType -ne 3) { "not an internal fixed drive" } elseif ($letter -in 'C:', 'G:') { "C: and G: are what it is to stay off" } else { "" }
    if ($why) { Write-Host "== build cache '$base' not used ($why): obj\ in the checkout instead"; return "$root\obj" }
    $dir = Join-Path $base (Split-Path $root -Leaf)
    New-Item -ItemType Directory -Force $dir | Out-Null
    Write-Host "== build cache: $dir"
    return $dir
}

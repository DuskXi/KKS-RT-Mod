# Builds the standalone renderer's own plugins (docs/standalone/系统设计.md section 1):
#   bin\KKSR_Probe\KKSR.Probe.dll  + globals.txt, keywords.txt (the global shader names and keywords the probe reads)
#   bin\KKSR_Host\KKSR.Host.dll    (when standalone\host has sources)
# Compiled against a test copy's assemblies (read only). Installs nothing: the probe goes into a test copy through
# tools\standalone\kksr\install_probe.py (render lock held, that copy's game closed), the host into instances.
#   .\standalone\build_host.ps1 [-Game "<test copy>"]
# Waits while a KoikatsuSunshine / CharaStudio runs (no compiling beside a game: a build once hit a live test).
param(
    [string]$Game = "",
    [int]$WaitMinutes = 120
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot\..\tools\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
$csc = "$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
$managed = "$Game\KoikatsuSunshine_Data\Managed"

# What it waits for: the user's own game (a KoikatsuSunshine / CharaStudio without -rtbot / -kksr: a live test must not share the
# CPU) and a heavy run holding the render lock (timings). Beside the bot's light runs (no figures taken from them) the few seconds
# of one csc at below-normal priority are allowed: other lines run games nearly without pause. That allowance is for C# only
# (2026-11-17): native, dxc, Rust and Unity shader builds (build.ps1, build_shaders.ps1) still wait for no game.
$deadline = (Get-Date).AddMinutes($WaitMinutes)
while ($true) {
    $user = @(Get-CimInstance Win32_Process -Filter "Name='KoikatsuSunshine.exe' or Name='CharaStudio.exe'" | Where-Object { $_.CommandLine -notmatch '-rtbot|-kksr' })
    $heavy = $false
    try { $f = [System.IO.File]::Open("$KksStateRoot\.rtbot_run.lock", 'OpenOrCreate', 'ReadWrite', 'ReadWrite'); $f.Dispose() } catch { $heavy = $true }
    if ($user.Count -eq 0 -and -not $heavy) { break }
    if ((Get-Date) -gt $deadline) { throw "still busy after $WaitMinutes min (user's game: $($user.ProcessId -join ', '); heavy run: $heavy)" }
    "== waiting: " + $(if ($user.Count) { "the user's game runs (pids $($user.ProcessId -join ', '))" } else { "a heavy run holds the render lock" })
    Start-Sleep -Seconds 30
}
try { (Get-Process -Id $PID).PriorityClass = 'BelowNormal' } catch { }

function Build([string]$name, [string]$src, [string]$out, [string[]]$extraRefs) {
    New-Item -ItemType Directory -Force $out, "$root\obj" | Out-Null
    $rsp = New-Object System.Collections.Generic.List[string]
    $rsp.Add("/nologo /preferreduilang:en-US /nostdlib+ /target:library /langversion:latest /optimize+ /deterministic /warn:4 /codepage:65001 /unsafe")
    $rsp.Add("`"/out:$out\$name.dll`"")
    Get-ChildItem "$managed\*.dll" | ForEach-Object { $rsp.Add("`"/reference:$($_.FullName)`"") }
    $rsp.Add("`"/reference:$Game\BepInEx\core\BepInEx.dll`"")
    $rsp.Add("`"/reference:$Game\BepInEx\core\0Harmony.dll`"")
    foreach ($r in $extraRefs) { $rsp.Add("`"/reference:$r`"") }
    Get-ChildItem -LiteralPath $src -Recurse -File -Filter *.cs | ForEach-Object { $rsp.Add("`"$($_.FullName)`"") }
    [IO.File]::WriteAllLines("$root\obj\$name.rsp", $rsp, (New-Object System.Text.UTF8Encoding $false))
    & $csc /noconfig "@$root\obj\$name.rsp"
    if ($LASTEXITCODE -ne 0) { throw "${name}: csc failed ($LASTEXITCODE)" }
    "== $out\$name.dll"
}

# ---- the probe
$probeOut = "$root\bin\KKSR_Probe"
Build "KKSR.Probe" "$PSScriptRoot\probe" $probeOut @()
Copy-Item -LiteralPath "$PSScriptRoot\probe\timers.txt" -Destination "$probeOut\timers.txt" -Force  # 2026-11-17 (WP8): the load timing's list

# the names the probe reads back as globals: every shader global the mod sets (by name or through PropertyToID), the
# game's five (ChaShader), and Unity's own the unified shaders read; the keywords the mod and the game switch
$names = New-Object System.Collections.Generic.SortedSet[string]([StringComparer]::Ordinal)
$keywords = New-Object System.Collections.Generic.SortedSet[string]([StringComparer]::Ordinal)
foreach ($n in @("_RampG", "_KanoVerShift", "_ambientshadowG", "_LineColorG", "_linewidthG", "_ShadowMapTexture", "_CameraDepthTexture")) { [void]$names.Add($n) }
$sources = @(Get-ChildItem -LiteralPath "$root\managed" -Recurse -File -Filter *.cs) + @(Get-ChildItem -LiteralPath "$root\tools\rtbot" -File -Filter *.cs)
foreach ($f in $sources) {
    $text = [IO.File]::ReadAllText($f.FullName)
    foreach ($m in [regex]::Matches($text, 'SetGlobal\w*\(\s*"(_\w+)"')) { [void]$names.Add($m.Groups[1].Value) }
    foreach ($m in [regex]::Matches($text, 'PropertyToID\(\s*"(_\w+)"')) { [void]$names.Add($m.Groups[1].Value) }
    foreach ($m in [regex]::Matches($text, '"(_KKSU_\w+)"')) { [void]$names.Add($m.Groups[1].Value) }
    foreach ($m in [regex]::Matches($text, '(?:Enable|Disable)Keyword\(\s*"(\w+)"')) { [void]$keywords.Add($m.Groups[1].Value) }
}
foreach ($k in @("KKSU_CHARA_PHYSICAL", "KKSU_CHARA_REALISTIC")) { [void]$keywords.Add($k) }
$utf8 = New-Object System.Text.UTF8Encoding $false
[IO.File]::WriteAllLines("$probeOut\globals.txt", [string[]](@("# generated by standalone\build_host.ps1 from managed\ and tools\rtbot\") + @($names)), $utf8)
[IO.File]::WriteAllLines("$probeOut\keywords.txt", [string[]](@("# generated by standalone\build_host.ps1") + @($keywords)), $utf8)
"== $($names.Count) global names, $($keywords.Count) keywords"

# ---- the host (once it has sources)
if (Test-Path "$PSScriptRoot\host\*.cs") {
    Build "KKSR.Host" "$PSScriptRoot\host" "$root\bin\KKSR_Host" @("$Game\BepInEx\plugins\XUnity.ResourceRedirector\XUnity.ResourceRedirector.dll")  # 2026-12-12: Loader/Prefetch.cs
    # 2026-11-17: the texture cache's native part (Rust, standalone\texcache), built apart - a native build waits for no game
    # running at all (cargo build --release --target-dir obj\texcache in standalone\texcache); the last build is taken along
    $tc = "$root\obj\texcache\release\kksr_texcache.dll"
    if (Test-Path $tc) { Copy-Item -LiteralPath $tc -Destination "$root\bin\KKSR_Host\kksr_texcache.dll" -Force; "== $root\bin\KKSR_Host\kksr_texcache.dll" }
    # 2026-11-18: the parallel loader's native part (Rust, standalone\loader; WP9 T7), built the same way (obj\loader)
    $ld = "$root\obj\loader\release\kksr_loader.dll"
    if (Test-Path $ld) { Copy-Item -LiteralPath $ld -Destination "$root\bin\KKSR_Host\kksr_loader.dll" -Force; "== $root\bin\KKSR_Host\kksr_loader.dll" }
}

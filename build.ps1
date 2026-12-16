# Build the KKS RT Bridge test plugin.
#   .\build.ps1                  -> shaders (dxc) + native DLL (MSVC) + managed plugin (Roslyn) into bin\KKS_RTBridge\
#   .\build.ps1 -Analyze         -> additionally run MSVC's static analyser (/analyze) over the native code
#   .\build.ps1 -Install         -> also copy bin\KKS_RTBridge\ into <Game>\BepInEx\plugins\ (game must be closed)
#   .\build.ps1 -Game "E:\KKS"   -> another copy of the game (references and install target)
#   .\build.ps1 -Force           -> every step again (0.10.81: the shaders, the native DLL and BridgeTest are skipped when
#                                   what they are built from is older than what they made; build.ps1 itself counts)
#   .\build.ps1 -Release         -> the release build (docs/release/发布计划.md) into bin\release\KKS_RTBridge\, its own
#                                   objects in obj\release, no BridgeTest. Its shader bundle: build_shaders.ps1 -Release.
#                                   2026-12-16: the liquid simulation is in the release too
#   .\build.ps1 -NoLiquid        -> without the liquid simulation (C# and native KKSRT_NO_LIQUID: the Rust host neither built
#                                   nor linked; managed\Liquid, HLiquids, BodyFluids, SceneExport left out)
# The experiments run on the test copy <test copy>; D:\Koikatsu Party is the user's stable install.
param(
    [string]$Game = "",
    [switch]$Analyze,
    [switch]$Install,
    [switch]$Force,
    [switch]$Release,
    [switch]$NoLiquid,
    # 2026-11-13: the one integration build that closes a hold (see BUILD_HOLD.md below)
    [switch]$IgnoreHold,
    # 0.10.81: below the game the user may be playing (the compilers inherit it)
    [ValidateSet("Idle", "BelowNormal", "Normal")] [string]$Priority = "BelowNormal"
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
# 2026-11-01: a checkout's own test copy: local.game.txt in its root (not in git; the skin worktree's names
# <user game>) is the default when -Game is not given, so a second line of work never installs into the main copy
. "$PSScriptRoot\tools\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
"== test copy: $Game"
. "$root\tools\rtbot\user_first.ps1" # 2026-12-13: no compiling beside the user's own KKS
Wait-UserFirst "build"
# 2026-12-12 (no KKS copy lives on C:, and no line may mistake one): <user game> is the
# user's own game. -Install never targets it; the main line installs there by hand, only when the user asks
if ($Install -and (Test-KksUserGame $Game)) { throw "$Game is the user's own game (userGame in the paths configuration): -Install goes to the test copy (or an instance). Fix local.paths.json / local.game.txt." }
# 2026-11-13: a build hold. BUILD_HOLD.md in the checkout root stops -Install and nothing else - a branch
# state ships nothing, an installed build is what reaches the game, so holding the install is the whole of it. It is written
# when a branch is briefly in a state nobody should run: today, between the merge that makes the ray splat read the jittered
# matrix and the liquid line's matching composite fix, where a build carries one half of that pair and is worse than either
# whole state. The file says who may pass -IgnoreHold; it is deleted when the hold lifts. This check lives here, rather than
# in a message to each line, because a message reaches whoever reads it and this reaches whoever builds.
$holdFile = "$root\BUILD_HOLD.md"
if ($Install -and -not $IgnoreHold -and (Test-Path $holdFile)) {
    ""
    "== INSTALL HELD: $holdFile =="
    Get-Content $holdFile -Encoding UTF8 | ForEach-Object { "   $_" }
    ""
    throw "BUILD_HOLD.md is present, so this checkout must not be installed. Build without -Install, or pass -IgnoreHold if that file names you."
}
$out = "$root\bin\KKS_RTBridge"
$obj = "$root\obj"
# the managed sources -NoLiquid leaves out: the liquid simulation, semen and the H scene's liquids on it, the scene export
# for the liquid line's offline simulation (SkinEffects' painted liquids and Obi fluids' lighting stay: rendering for other mods)
$releaseLeftOut = '\\managed\\(Liquid\\|HLiquids\.cs$|BodyFluids\.cs$|SceneExport\.cs$)'
if ($Release) {
    $out = "$root\bin\release\KKS_RTBridge"
    $obj = "$root\obj\release"
    "== release build -> $out"
}
New-Item -ItemType Directory -Force $out, $obj, "$root\obj", "$root\native\gen" | Out-Null
(Get-Process -Id $PID).PriorityClass = $Priority
# 2026-12-12: onto the E cores while a game runs (tools\build_affinity.ps1); what the build starts inherits it
. "$PSScriptRoot\tools\build_affinity.ps1"
$null = Set-BuildAffinity

# 0.10.81: a source and the files it includes ("...", followed), for the up-to-date checks
function Sources([string]$file) {
    $seen = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
    $todo = New-Object System.Collections.Generic.Queue[string]
    $todo.Enqueue([IO.Path]::GetFullPath($file))
    while ($todo.Count -gt 0) {
        $f = $todo.Dequeue()
        if (-not $seen.Add($f) -or -not (Test-Path -LiteralPath $f)) { continue }
        foreach ($m in [regex]::Matches([IO.File]::ReadAllText($f), '(?m)^\s*#\s*include\s+"([^"]+)"')) {
            $todo.Enqueue([IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $f) $m.Groups[1].Value)))
        }
    }
    $seen + @($PSCommandPath)
}
# every output there and newer than every input
function UpToDate([string[]]$outputs, [string[]]$inputs) {
    if ($Force) { return $false }
    $oldest = $null
    foreach ($o in $outputs) {
        if (-not (Test-Path -LiteralPath $o)) { return $false }
        $t = (Get-Item -LiteralPath $o).LastWriteTimeUtc
        if ($null -eq $oldest -or $t -lt $oldest) { $oldest = $t }
    }
    foreach ($i in $inputs) {
        if ((Test-Path -LiteralPath $i) -and (Get-Item -LiteralPath $i).LastWriteTimeUtc -gt $oldest) { return $false }
    }
    return $true
}

$vcvars = "$KksVs\VC\Auxiliary\Build\vcvars64.bat"
$csc = "$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
# newest Windows SDK with dxc.exe; its dxil.dll signs the DXIL (D3D12 refuses unsigned shader libraries)
$sdkBin = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName "x64\dxil.dll") } | Sort-Object Name | Select-Object -Last 1
if (-not $sdkBin) { throw "No Windows SDK with dxc.exe + dxil.dll found" }
$dxc = Join-Path $sdkBin.FullName "x64\dxc.exe"

# ---- 1. ray tracing shader library -> native\gen\RtShaders.h (byte array g_RtShaders)
"== shaders ($($sdkBin.Name))"
# lib_6_5: the any-hit shader needs GeometryIndex() (DXR 1.1) to tell a mesh's submeshes apart
if (UpToDate @("$root\native\gen\RtShaders.h") (Sources "$root\native\RtShaders.hlsl")) { "  RtShaders.hlsl unchanged" }
else {
& $dxc -T lib_6_5 -O3 -WX -Fh "$root\native\gen\RtShaders.h" -Vn g_RtShaders -Fo "$root\obj\RtShaders.dxil" "$root\native\RtShaders.hlsl"
if ($LASTEXITCODE -ne 0) { throw "dxc failed ($LASTEXITCODE)" }
}
# 0.9.0: GPU skinning (compute) -> native\gen\SkinCS.h (g_SkinCS)
if (-not (UpToDate @("$root\native\gen\SkinCS.h") (Sources "$root\native\Skin.hlsl"))) {
& $dxc -T cs_6_0 -E SkinCS -O3 -WX -Fh "$root\native\gen\SkinCS.h" -Vn g_SkinCS -Fo "$root\obj\SkinCS.dxil" "$root\native\Skin.hlsl"
if ($LASTEXITCODE -ne 0) { throw "dxc failed for Skin.hlsl ($LASTEXITCODE)" }
}
# (the liquid line's kernels, native\Liquid.hlsl, are compiled by its Rust host's build.rs: step 1b)
# D3D11 composite (merges the ray-traced mask into Unity's screen-space shadow mask): DXBC from fxc
$fxc = Join-Path $sdkBin.FullName "x64\fxc.exe"
foreach ($stage in @(@{ Profile = "vs_5_0"; Entry = "VSMain"; Name = "g_CompositeVS"; File = "CompositeVS.h"; Source = "Composite.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "PSMain"; Name = "g_CompositePS"; File = "CompositePS.h"; Source = "Composite.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "AlphaPS"; Name = "g_AlphaPS"; File = "AlphaPS.h"; Source = "Alpha.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "RoomAOPS"; Name = "g_RoomAOPS"; File = "RoomAOPS.h"; Source = "RoomAO.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "CopyPS"; Name = "g_CopyPS"; File = "CopyPS.h"; Source = "Copy.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "PSMain"; Name = "g_HdrLayerPS"; File = "HdrLayerPS.h"; Source = "HdrLayer.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "TurnedPS"; Name = "g_HdrTurnedPS"; File = "HdrTurnedPS.h"; Source = "HdrLayer.hlsl" },
                     @{ Profile = "ps_5_0"; Entry = "RegionPS"; Name = "g_HdrRegionPS"; File = "HdrRegionPS.h"; Source = "HdrLayer.hlsl" },
                     # 2026-11-12: the BC7 encoder for card textures (TexCompress.h); about 7 s of fxc
                     @{ Profile = "cs_5_0"; Entry = "Bc7CS"; Name = "g_Bc7CS"; File = "Bc7CS.h"; Source = "Bc7.hlsl" })) {
    if (UpToDate @("$root\native\gen\$($stage.File)") (Sources "$root\native\$($stage.Source)")) { continue }
    & $fxc /nologo /O3 /WX /T $stage.Profile /E $stage.Entry /Vn $stage.Name /Fh "$root\native\gen\$($stage.File)" "$root\native\$($stage.Source)" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "fxc failed for $($stage.Entry) ($LASTEXITCODE)" }
}

# ---- 1b. the native parts in Rust (native\rust; docs/liquid, the Rust host): static libraries linked into the DLL below.
# kks_liquid is the liquid line's host; its build.rs compiles native\Liquid.hlsl with the same dxc. Static CRT like /MT
# (native\rust\.cargo\config.toml); products in obj\rust; no network (the windows crate comes from the local cache, Cargo.lock)
"== rust"
$rustLibs = ''
if ($NoLiquid) { "  not in this build (-NoLiquid: native\kks_liquid_stub.h answers its calls)" }
else {
# no Rust: stop here (a DLL built without the liquid would be hard to tell apart)
$cargo = Get-Command cargo -ErrorAction SilentlyContinue
if (-not $cargo) { throw "Rust 1.97 or newer is required to build the native DLL (cargo not found; https://rustup.rs, then see README)" }
$cargoVersion = (& cargo --version) -join " "
if ($cargoVersion -notmatch 'cargo (\d+)\.(\d+)' -or [int]$Matches[1] -lt 1 -or ([int]$Matches[1] -eq 1 -and [int]$Matches[2] -lt 97)) {
    throw "Rust 1.97 or newer is required to build the native DLL (found: $cargoVersion; rustup update)"
}
# the same dxc as the shaders above (its dxil.dll signs the DXIL): build.rs takes it from KKS_DXC
$env:KKS_DXC = $dxc
Push-Location "$root\native\rust"
# 2026-12-16: no path of the build machine in the DLL (the standard library's and the crates' sources, named in panic
# locations, sit under the user's folder): remapped. Passed with --config so they join the target's rustflags of
# .cargo\config.toml (RUSTFLAGS would replace those); the last matching prefix wins
$remap = @(("--remap-path-prefix=" + $env:USERPROFILE + "=~"), ("--remap-path-prefix=" + $root + "=kks_bridge")) | ForEach-Object { "'" + $_ + "'" }
$rustConfig = 'target.x86_64-pc-windows-msvc.rustflags=[' + ($remap -join ',') + ']'
& cmd /c "cargo build --release --offline --locked --config `"$rustConfig`" 2>&1"
$cargoExit = $LASTEXITCODE
Pop-Location
if ($cargoExit -ne 0) { throw "cargo build failed ($cargoExit)" }
# what the Rust standard library needs from Windows (rustc --print native-static-libs; the D3D calls are raw-dylib imports)
$rustLibs = ' "' + "$root\obj\rust\release\kks_liquid.lib" + '" kernel32.lib ntdll.lib userenv.lib ws2_32.lib dbghelp.lib'
}

# ---- 2. native DLL (static CRT: nothing extra to install next to the game)
"== native"
# 0.9.78: DirectX-Headers 1.619 (opacity micromaps, DXR 1.2) ahead of the Windows SDK's d3d12.h (third_party, MIT; not shipped)
$dxHeaders = "$root\third_party\DirectX-Headers\include\directx"
if (-not (Test-Path "$dxHeaders\d3d12.h")) {
    throw ("Missing $dxHeaders\d3d12.h: download DirectX-Headers 1.619.1 (https://github.com/microsoft/DirectX-Headers/releases, MIT) and " +
        "extract it so that this file exists (the Windows SDK's own d3d12.h is older and lacks the opacity micromaps)")
}
$defines = $(if ($NoLiquid) { ' /DKKSRT_NO_LIQUID' } else { '' })
# 2026-11-13 (a render event's access violation logged as dll+offset could not be named): the DLL's symbols
# in obj\KKS_RTBridgeNative.pdb (/Zi /DEBUG, the release linker's /OPT:REF /OPT:ICF /INCREMENTAL:NO kept), never shipped. The
# DLL names its PDB by file name only (/PDBALTPATH:%_PDB%, %% for the .cmd it runs in): no local path inside a shipped DLL
# /d1trimfile: __FILE__ (in the log of a failed D3D call) without the checkout's own path
$clArgs = '/nologo /std:c++17 /O2 /Zi /MT /EHsc /W4 /WX /permissive- /DUNICODE /D_UNICODE /d1trimfile:"' + $root + '"' + $defines + ' /I"' + $dxHeaders + '" /I"' + "$root\native" + '"' +
    ' "' + "$root\native\RTBridge.cpp" + '" /LD /Fo:"' + "$obj\RTBridge.obj" + '" /Fd:"' + "$obj\RTBridge.pdb" + '"' +
    ' /Fe:"' + "$out\KKS_RTBridgeNative.dll" + '" /link /NOLOGO /DEBUG /OPT:REF /OPT:ICF /INCREMENTAL:NO /PDB:"' + "$obj\KKS_RTBridgeNative.pdb" + '" /PDBALTPATH:%%_PDB%%' +
    ' /IMPLIB:"' + "$obj\KKS_RTBridgeNative.lib" + '"' + $rustLibs
$cmd = "$obj\build_native.cmd"
# vcvars prints a harmless "'vswhere.exe' is not recognized" to stderr on some installs: keep it out of PowerShell
# from the checkout's root: /d1trimfile cuts the /Fd path too, and cl then looks for it from the current folder
$lines = @("@echo off", "call `"$vcvars`" >nul 2>&1", "cd /d `"$root`"")
# relinked when RTBridge.cpp (with its includes) or the Rust host's library changed (the skip, 5183e0c; the Rust
# library is linked into the DLL, so it counts as a source)
$nativeInputs = @(Sources "$root\native\RTBridge.cpp")
if (-not $NoLiquid) { $nativeInputs += "$root\obj\rust\release\kks_liquid.lib" }
if (UpToDate @("$out\KKS_RTBridgeNative.dll") $nativeInputs) { "  RTBridge.cpp and the Rust library unchanged" }
else { $lines += @("cl $clArgs 2>&1", "if errorlevel 1 exit /b 1") }
# the DLL's exports, checked below (only RTB_*: nothing of the Rust code may leak out)
$lines += 'dumpbin /nologo /exports "' + "$out\KKS_RTBridgeNative.dll" + '" > "' + "$obj\exports.txt" + '"'
$lines += "if errorlevel 1 exit /b 1"
# stand-alone test program (plays Unity's part; build only, run it yourself: bin\test\BridgeTest.exe); not for the release
New-Item -ItemType Directory -Force "$root\bin\test" | Out-Null
if (-not $Release -and -not (UpToDate @("$root\bin\test\BridgeTest.exe") (Sources "$root\test\BridgeTest.cpp"))) {
$lines += 'cl /nologo /std:c++17 /O2 /MT /EHsc /W4 /WX /permissive- /DUNICODE /D_UNICODE "' + "$root\test\BridgeTest.cpp" +
    '" /Fo:"' + "$root\obj\BridgeTest.obj" + '" /Fd:"' + "$root\obj\BridgeTest.pdb" + '" /Fe:"' + "$root\bin\test\BridgeTest.exe" + '" /link /NOLOGO 2>&1'
$lines += "if errorlevel 1 exit /b 1"
}
if ($Analyze) {
    # static analysis pass: warnings only, not treated as errors, object discarded
    $lines += 'echo == static analysis (/analyze)'
    $lines += 'cl /nologo /std:c++17 /EHsc /W4 /permissive- /DUNICODE /D_UNICODE /analyze /analyze:external- /I"' + "$root\native" +
        '" /c "' + "$root\native\RTBridge.cpp" + '" /Fo:"' + "$root\obj\RTBridge_analyze.obj" + '" 2>&1'
}
[IO.File]::WriteAllLines($cmd, $lines, (New-Object System.Text.UTF8Encoding $false))
& cmd /c "`"$cmd`""
if ($LASTEXITCODE -ne 0) { throw "native build failed ($LASTEXITCODE)" }
$exports = @(Get-Content "$obj\exports.txt" | ForEach-Object { if ($_ -match '^\s+\d+\s+[0-9A-F]+\s+[0-9A-F]+\s+(\S+)') { $Matches[1] } })
$foreign = @($exports | Where-Object { $_ -notlike 'RTB_*' })
if ($exports.Count -eq 0 -or $foreign.Count -gt 0) { throw "KKS_RTBridgeNative.dll exports something besides RTB_*: $($foreign -join ', ')" }
"   $($exports.Count) exports, all RTB_*"
# the third-party code linked into the DLL (the Rust standard library, windows-rs): its notices ship next to it (-NoLiquid
# links none of it)
if (-not $NoLiquid) { Copy-Item "$root\native\rust\THIRD_PARTY_NOTICES.txt" "$out\THIRD_PARTY_NOTICES.txt" -Force }

# ---- 3. managed BepInEx plugin
"== managed"
# BepInEx throws in Awake (the whole plugin dead, nothing in the harness notices) on = \n \t \ " ' [ ] in config
# section / key names: check every Config.Bind("section", "key", ...) before compiling
foreach ($file in Get-ChildItem "$root\managed" -Recurse -Filter *.cs) {
    $text = [IO.File]::ReadAllText($file.FullName)
    foreach ($m in [regex]::Matches($text, 'Config\.Bind\(\s*"((?:[^"\\]|\\.)*)"\s*,\s*"((?:[^"\\]|\\.)*)"')) {
        foreach ($name in @($m.Groups[1].Value, $m.Groups[2].Value)) {
            if ($name -match '[=\\"''\[\]]') { throw "Config name not allowed by BepInEx in $($file.Name): `"$name`"" }
        }
    }
}
$managed = "$Game\KoikatsuSunshine_Data\Managed"
if (-not (Test-Path $managed)) { throw "Game assemblies not found: $managed" }
# 0.11: the material system's SDK (KKSRT.Sdk.dll: data models, rule engine, plugin interfaces; YamlDotNet 18.1.0, MIT, reads YAML)
$yaml = "$root\third_party\YamlDotNet\YamlDotNet.dll"
if (-not (Test-Path $yaml)) { throw "Missing $yaml (YamlDotNet 18.1.0 netstandard2.0 from nuget.org, see third_party\YamlDotNet\SOURCE.txt)" }
Copy-Item $yaml "$out\YamlDotNet.dll" -Force
# 0.10.71: its MIT licence text ships with it (the licence asks for the notice in copies)
Copy-Item "$root\third_party\YamlDotNet\LICENSE.txt" "$out\YamlDotNet.LICENSE.txt" -Force
$sdkRsp = New-Object System.Collections.Generic.List[string]
$sdkRsp.Add("/nologo /preferreduilang:en-US /nostdlib+ /target:library /langversion:latest /optimize+ /deterministic /warn:4 /codepage:65001")
$sdkRsp.Add("`"/out:$out\KKSRT.Sdk.dll`"")
$sdkRsp.Add("`"/doc:$out\KKSRT.Sdk.xml`"")
foreach ($n in @("mscorlib", "System", "System.Core", "netstandard")) { $sdkRsp.Add("`"/reference:$managed\$n.dll`"") }
$sdkRsp.Add("`"/reference:$yaml`"")
Get-ChildItem "$root\sdk\csharp\KKSRT.Sdk" -Recurse -Filter *.cs | ForEach-Object { $sdkRsp.Add("`"$($_.FullName)`"") }
[IO.File]::WriteAllLines("$obj\sdk.rsp", $sdkRsp, (New-Object System.Text.UTF8Encoding $false))
& $csc /noconfig "@$obj\sdk.rsp" /nowarn:1591
if ($LASTEXITCODE -ne 0) { throw "SDK build failed ($LASTEXITCODE)" }
$rsp = New-Object System.Collections.Generic.List[string]
$rsp.Add("/nologo /preferreduilang:en-US /nostdlib+ /target:library /langversion:latest /optimize+ /deterministic /warn:4 /codepage:65001")
$csDefines = @(); if ($NoLiquid) { $csDefines += 'KKSRT_NO_LIQUID' }; if ($Release) { $csDefines += 'KKSRT_RELEASE' }
if ($csDefines.Count -gt 0) { $rsp.Add("/define:" + ($csDefines -join ';')) }
$rsp.Add("`"/out:$out\KKS_RTBridge.dll`"")
Get-ChildItem "$managed\*.dll" | ForEach-Object { $rsp.Add("`"/reference:$($_.FullName)`"") }
$rsp.Add("`"/reference:$Game\BepInEx\core\BepInEx.dll`"")
# 0.10.69: HarmonyX (BepInEx's own, core\0Harmony.dll): the performance probe's texture makers (ProbeAttribution.cs)
$rsp.Add("`"/reference:$Game\BepInEx\core\0Harmony.dll`"")
# 2026-11-10: KKSAPI (the settings panel's maker / studio entries, the cards' extended data; a soft dependency at run time:
# Ui\KkapiEntries.cs, CardData.cs) and ExtensibleSaveFormat (the cards' data), from the test copy's plugins
foreach ($dll in @("$Game\BepInEx\plugins\KKSAPI.dll", "$Game\BepInEx\plugins\KKS_BepisPlugins\KKS_ExtensibleSaveFormat.dll")) {
    if (-not (Test-Path $dll)) { throw "Missing $dll (KKSAPI / BepisPlugins in the test copy: the build references them)" }
    $rsp.Add("`"/reference:$dll`"")
}
$rsp.Add("`"/reference:$out\KKSRT.Sdk.dll`"")
# 0.11: managed\Materials too; the default rule pack (rules\kksrt-default) compiled in as resources (the built-in rules)
Get-ChildItem "$root\managed" -Recurse -Filter *.cs | Where-Object { -not $NoLiquid -or $_.FullName -notmatch $releaseLeftOut } |
    ForEach-Object { $rsp.Add("`"$($_.FullName)`"") }
# release prep: every config entry's layer, category and Chinese name (managed\SettingLayers.cs; docs/release/设置分层.md)
$rsp.Add("`"/resource:$root\docs\release\settings_layers.json,KKSRT.SettingLayers.json`"")
foreach ($pack in Get-ChildItem "$root\rules" -Directory) {
    Get-ChildItem $pack.FullName -File | Where-Object { $_.Extension -in ".yaml", ".yml", ".json", ".jsonc" } |
        ForEach-Object { $rsp.Add("`"/resource:$($_.FullName),KKSRT.Rules.$($pack.Name)/$($_.Name)`"") }
}
[IO.File]::WriteAllLines("$obj\managed.rsp", $rsp, (New-Object System.Text.UTF8Encoding $false))
# /noconfig only counts on the command line (csc.rsp would add .NET Framework references next to Unity's mscorlib)
& $csc /noconfig "@$obj\managed.rsp"
if ($LASTEXITCODE -ne 0) { throw "managed build failed ($LASTEXITCODE)" }

# ---- 3b. the web controller's page (webui\: Vue + Vite, docs/release/发布计划.md §4) into $out\webui, served by the plugin
# (managed\Web\WebControl.cs). Built again (pnpm build) when its sources or the settings' layer list are newer than webui\dist;
# without pnpm the last dist\ ships.
$webSrc = "$root\webui"
$webDist = "$webSrc\dist"
$webInputs = @(Get-ChildItem "$webSrc\src", "$webSrc\public" -Recurse -File) +
    @(Get-Item "$webSrc\index.html", "$webSrc\vite.config.js", "$webSrc\package.json", "$root\docs\release\settings_layers.json" -ErrorAction SilentlyContinue)
$distStamp = if (Test-Path "$webDist\index.html") { (Get-Item "$webDist\index.html").LastWriteTimeUtc } else { [DateTime]::MinValue }
if ($Force -or ($webInputs | Where-Object { $_.LastWriteTimeUtc -gt $distStamp })) {
    if (-not (Test-Path "$webSrc\node_modules")) {
        "!! webui\node_modules is not there (in webui\: pnpm install): the web controller's page is not built"
    } elseif (Get-Command pnpm -ErrorAction SilentlyContinue) {
        "== web page (pnpm build)"
        Push-Location $webSrc
        # through cmd: Windows PowerShell turns a native program's stderr lines into errors, and "Stop" would end the build
        try { & cmd /c "pnpm build 2>&1" | Out-Host; if ($LASTEXITCODE -ne 0) { throw "web page build failed ($LASTEXITCODE)" } }
        finally { Pop-Location }
    } else { "!! webui\ sources newer than webui\dist and no pnpm: the old page ships" }
}
if (Test-Path "$out\webui") { Remove-Item -Recurse -Force "$out\webui" }
if (Test-Path "$webDist\index.html") { Copy-Item -Recurse $webDist "$out\webui" }
else { "!! no webui\dist (in webui\: pnpm install, pnpm build): the web controller serves its placeholder page" }

# ---- 3c. super resolution's vendor DLLs (not in git; docs/release/超分接入设计.md §4.0): AMD's signed FSR loader and
# upscaler (FidelityFX SDK v2.3.0, listed under the MIT terms of its licence) and NVIDIA Streamline's production DLLs for DLSS (v2.14.16; Streamline
# MIT, nvngx_dlss NVIDIA's licence), from the SDKs downloaded beside the checkout (or beside the main one, for a
# worktree elsewhere). 2026-12-12 (an installed copy had neither FSR nor DLSS: only -Install copied them, and
# that copy got bin\ by hand): into bin\ with every build, so whoever takes bin\ takes them.
# The release build (-Release) keeps the five whose licences allow redistribution - FSR's two and Streamline's three - so a
# release package always has FSR to upscale with, and leaves out nvngx_dlss.dll alone: NVIDIA's RTX SDKs licence does not go
# with an MIT package, and the settings panel fetches that file from NVIDIA on the player's click
# (managed\Ui\DlssRuntimeDownload.cs). It is taken out of bin\release if an earlier build left it there.
# The two MIT licence texts go beside the DLLs, at the top of the output folder like YamlDotNet's: a licence travels with the
# files it covers, and -Install copies the top level only.
# A release build that cannot find one of the five stops: a package without them would have no super resolution at all, or
# none to fall back on, and nothing in it would say so.
$vendorDlls = [ordered]@{
    "amd_fidelityfx_loader_dx12.dll"   = "fidelityfx_v2.3.0\extracted\Samples\Upscalers\FidelityFX_FSR\dx12\x64\Release"
    "amd_fidelityfx_upscaler_dx12.dll" = "fidelityfx_v2.3.0\extracted\Samples\Upscalers\FidelityFX_FSR\dx12\x64\Release"
    "sl.interposer.dll"                = "streamline_v2.14.16\extracted\bin\x64"
    "sl.common.dll"                    = "streamline_v2.14.16\extracted\bin\x64"
    "sl.dlss.dll"                      = "streamline_v2.14.16\extracted\bin\x64"
    "nvngx_dlss.dll"                   = "streamline_v2.14.16\extracted\bin\x64"
}
$vendorNotShipped = "nvngx_dlss.dll"
$vendorLicences = @("$root\native\third_party\ffx\license_fidelityfx_sdk_v2.3.0.md", "$root\native\third_party\streamline\license_streamline.txt")
$sdkParents = @(Split-Path -Parent $root)
try {
    $commonDir = & git -C $root rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($commonDir) { $sdkParents += Split-Path -Parent (Split-Path -Parent ($commonDir -replace '/', '\')) }
} catch { }
function Find-VendorDll([string]$name) {
    foreach ($parent in $sdkParents) {
        $path = Join-Path $parent ("sdk_downloads\" + $vendorDlls[$name] + "\" + $name)
        if (Test-Path -LiteralPath $path) { return $path }
    }
    return $null
}
$vendorMissing = @()
foreach ($dll in $vendorDlls.Keys) {
    $inBin = Join-Path $out $dll
    if ($Release -and $dll -eq $vendorNotShipped) {
        if (Test-Path -LiteralPath $inBin) { Remove-Item -LiteralPath $inBin -Force; "release: $dll taken out of the output (NVIDIA's RTX SDKs licence: not shipped)" }
        continue
    }
    $from = Find-VendorDll $dll
    if (-not $from) {
        $vendorMissing += $dll
        # an older copy in the output is not passed off as this build's
        if ($Release -and (Test-Path -LiteralPath $inBin)) { Remove-Item -LiteralPath $inBin -Force }
        "!! ${dll}: no SDK download beside the checkout: super resolution will lack it wherever this build goes"
        continue
    }
    if (-not (Test-Path -LiteralPath $inBin) -or (Get-FileHash -LiteralPath $inBin).Hash -ne (Get-FileHash -LiteralPath $from).Hash) {
        Copy-Item -LiteralPath $from -Destination $inBin -Force
    }
}
foreach ($licence in $vendorLicences) {
    if (-not (Test-Path -LiteralPath $licence)) { throw "Missing $licence (the licence text that ships with the vendor's DLLs)" }
    Copy-Item -LiteralPath $licence -Destination (Join-Path $out (Split-Path -Leaf $licence)) -Force
}
if ($Release -and $vendorMissing.Count -gt 0) {
    throw ("release build: " + ($vendorMissing -join ", ") + " not found. A release package carries FSR's two DLLs (the fallback every card can use) " +
        "and Streamline's three; download and extract AMD FidelityFX SDK v2.3.0 and NVIDIA Streamline SDK v2.14.16 into sdk_downloads\ beside the " +
        "checkout (fidelityfx_v2.3.0\extracted, streamline_v2.14.16\extracted) and build again.")
}

Get-ChildItem $out | Select-Object Name, Length, LastWriteTime

# ---- 4. install into the test copy
if ($Install) {
    "== install -> $Game"
    # 2026-11-01: only a game running from this copy locks its DLLs (the second test copy <user game> runs apart)
    if (Get-Process -Name KoikatsuSunshine, CharaStudio, KoikatsuSunshine_VR -ErrorAction SilentlyContinue |
        Where-Object { -not $_.HasExited -and $_.Path -and $_.Path.StartsWith($Game.TrimEnd([char]92) + [char]92, [System.StringComparison]::OrdinalIgnoreCase) }) {
        throw "The game is running: close it first (its DLLs are locked)"
    }
    $target = "$Game\BepInEx\plugins\KKS_RTBridge"
    New-Item -ItemType Directory -Force $target | Out-Null
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    # 2026-11-01: files copied with robocopy (two retries, a second apart): Copy-Item onto G: now and then never returned
    # (16:04 and 18:10, the file not locked; robocopy copied the same file at once)
    function Copy-One([string]$from, [string]$toDir) {
        & robocopy (Split-Path -Parent $from) $toDir (Split-Path -Leaf $from) /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $from -> $toDir" }
    }
    foreach ($f in Get-ChildItem $out -File) {
        $dest = Join-Path $target $f.Name
        # 2026-12-12: the same file already there is left alone (the vendor DLLs are 90 MB: no backup of them every install)
        if ((Test-Path -LiteralPath $dest) -and (Get-FileHash -LiteralPath $f.FullName).Hash -eq (Get-FileHash -LiteralPath $dest).Hash) { continue }
        if (Test-Path -LiteralPath $dest) {
            $backup = "$root\obj\installed_backup\$stamp"
            New-Item -ItemType Directory -Force $backup | Out-Null
            Copy-One $dest $backup
        }
        Copy-One $f.FullName $target
        if ((Get-FileHash -LiteralPath $f.FullName).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) { throw "Copy mismatch: $dest" }
    }
    # the web controller's page: the folder made the same as the build's (old page files removed)
    if (Test-Path "$out\webui") {
        & robocopy "$out\webui" "$target\webui" /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $out\webui -> $target\webui" }
    }
    # super resolution's vendor DLLs: in the output already (3c, copied above with the rest). A release build's output is without
    # nvngx_dlss.dll alone; its install into a test copy on this machine gets that one from the SDK download here, so the test
    # copy can run DLSS (the release package itself stays without it)
    if ($Release) {
        $from = Find-VendorDll $vendorNotShipped
        if ($from) { Copy-One $from $target }
    }
    # 0.11: the default rule pack as files: the example to copy. 2026-11-11: into _examples (folders starting with "_" are not
    # loaded): loaded from config it overrode the newer built-in rules after every update
    $packTarget = "$Game\BepInEx\config\kks.rtbridge.materials\_examples\kksrt-default"
    New-Item -ItemType Directory -Force $packTarget | Out-Null
    Get-ChildItem "$root\rules\kksrt-default" -File | ForEach-Object { Copy-One $_.FullName $packTarget }
    $global:LASTEXITCODE = 0
    Add-Content -LiteralPath "$target\_install_log.txt" -Encoding UTF8 -Value ("{0} installed from {1} (previous files, if any: obj\installed_backup\{2})" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $out, $stamp)
    Get-ChildItem $target | Select-Object Name, Length, LastWriteTime
}

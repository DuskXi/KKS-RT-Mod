# Build the material system's example plugins into bin\examples\.
#   .\tools\materials\build_examples.ps1             -> every example under sdk\examples\
#   .\tools\materials\build_examples.ps1 -Install    -> also copy them into <Game>\BepInEx\plugins\KKSRT_Examples\ (game closed)
#   -Game "<user game>"                    -> the game copy for references; the only copy -Install accepts
#
#   sdk\examples\cpp-<name>\*.cpp      -> bin\examples\cpp-<name>\Example<Name>.kksrt.dll      (MSVC: C ABI plugin)
#   sdk\examples\csharp-<name>\*.cs    -> bin\examples\csharp-<name>\Example<Name>.dll         (Roslyn: BepInEx plugin)
#     (*.yaml / *.yml / *.json next to the .cs files are embedded as resources named after the file)
# The C# examples reference the game's assemblies, BepInEx and bin\KKS_RTBridge\KKSRT.Sdk.dll (build.ps1 makes it).
param(
    [string]$Game = "",
    [switch]$Install
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
$examples = Join-Path $root "sdk\examples"
$include = Join-Path $root "sdk\cpp\include"
$binRoot = Join-Path $root "bin\examples"
$objRoot = Join-Path $root "obj\examples"
$vcvars = "$KksVs\VC\Auxiliary\Build\vcvars64.bat"
$csc = "$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
$installTarget = $KksTestCopy  # 2026-12-16: was RT2 (then a test copy, now the user's own game)
# refuse a wrong install target before building anything
if ($Install) {
    $gameFull = [IO.Path]::GetFullPath($Game).TrimEnd('\')
    if (-not [string]::Equals($gameFull, $installTarget, [StringComparison]::OrdinalIgnoreCase)) {
        throw "-Install only installs into $installTarget (not $gameFull)"
    }
}
New-Item -ItemType Directory -Force $binRoot, $objRoot | Out-Null

# "cpp-minimal" -> "ExampleMinimal", "csharp-default-rules" -> "ExampleDefaultRules"
function Get-ExampleName([string]$folder) {
    $rest = $folder -replace '^(cpp|csharp)-', ''
    $words = $rest -split '[-_ ]+' | Where-Object { $_ } | ForEach-Object { $_.Substring(0, 1).ToUpperInvariant() + $_.Substring(1) }
    return "Example" + ($words -join '')
}

$built = New-Object System.Collections.Generic.List[string]

# ---- C / C++ examples (static CRT: nothing to install next to the game)
$cppDirs = @(Get-ChildItem $examples -Directory -Filter "cpp-*" -ErrorAction SilentlyContinue |
    Where-Object { Get-ChildItem $_.FullName -File | Where-Object { $_.Extension -in ".cpp", ".c" } })
if ($cppDirs.Count -gt 0) {
    if (-not (Test-Path $vcvars)) { throw "Visual Studio 2022 not found: $vcvars" }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("@echo off")
    $lines.Add("call `"$vcvars`" >nul 2>&1")
    foreach ($dir in $cppDirs) {
        $name = Get-ExampleName $dir.Name
        $out = Join-Path $binRoot $dir.Name
        $obj = Join-Path $objRoot $dir.Name
        New-Item -ItemType Directory -Force $out, $obj | Out-Null
        $sources = (Get-ChildItem $dir.FullName -File | Where-Object { $_.Extension -in ".cpp", ".c" } | ForEach-Object { '"' + $_.FullName + '"' }) -join ' '
        $lines.Add("echo == $($dir.Name) -^> $name.kksrt.dll")
        $lines.Add('cl /nologo /std:c++17 /O2 /MT /EHsc /W4 /WX /permissive- /utf-8 /DUNICODE /D_UNICODE /I"' + $include + '" ' + $sources +
            ' /LD /Fo:"' + $obj + '\\" /Fd:"' + $obj + '\' + $name + '.pdb" /Fe:"' + $out + '\' + $name + '.kksrt.dll" /link /NOLOGO /IMPLIB:"' +
            $obj + '\' + $name + '.lib" 2>&1')
        $lines.Add("if errorlevel 1 exit /b 1")
        $built.Add((Join-Path $out "$name.kksrt.dll"))
    }
    $cmd = Join-Path $objRoot "build_examples.cmd"
    [IO.File]::WriteAllLines($cmd, $lines, (New-Object System.Text.UTF8Encoding $false))
    & cmd /c "`"$cmd`""
    if ($LASTEXITCODE -ne 0) { throw "C++ examples failed to build ($LASTEXITCODE)" }
}

# ---- C# examples (BepInEx plugins against KKSRT.Sdk)
$csDirs = @(Get-ChildItem $examples -Directory -Filter "csharp-*" -ErrorAction SilentlyContinue |
    Where-Object { Get-ChildItem $_.FullName -Recurse -File -Filter *.cs })
if ($csDirs.Count -gt 0) {
    $managed = "$Game\KoikatsuSunshine_Data\Managed"
    $bepinex = "$Game\BepInEx\core\BepInEx.dll"
    $sdk = Join-Path $root "bin\KKS_RTBridge\KKSRT.Sdk.dll"
    if (-not (Test-Path $managed)) { throw "Game assemblies not found: $managed" }
    if (-not (Test-Path $bepinex)) { throw "BepInEx not found: $bepinex" }
    if (-not (Test-Path $sdk)) { throw "Missing ${sdk}: build the bridge first (build.ps1)" }
    foreach ($dir in $csDirs) {
        $name = Get-ExampleName $dir.Name
        $out = Join-Path $binRoot $dir.Name
        $obj = Join-Path $objRoot $dir.Name
        New-Item -ItemType Directory -Force $out, $obj | Out-Null
        "== $($dir.Name) -> $name.dll"
        $rsp = New-Object System.Collections.Generic.List[string]
        $rsp.Add("/nologo /preferreduilang:en-US /nostdlib+ /target:library /langversion:latest /optimize+ /deterministic /warn:4 /codepage:65001")
        $rsp.Add("`"/out:$out\$name.dll`"")
        Get-ChildItem "$managed\*.dll" | ForEach-Object { $rsp.Add("`"/reference:$($_.FullName)`"") }
        $rsp.Add("`"/reference:$bepinex`"")
        $rsp.Add("`"/reference:$sdk`"")
        Get-ChildItem $dir.FullName -Recurse -File -Filter *.cs | ForEach-Object { $rsp.Add("`"$($_.FullName)`"") }
        Get-ChildItem $dir.FullName -Recurse -File | Where-Object { $_.Extension -in ".yaml", ".yml", ".json", ".jsonc" } |
            ForEach-Object { $rsp.Add("`"/resource:$($_.FullName),$($_.Name)`"") }
        $rspFile = Join-Path $obj "$name.rsp"
        [IO.File]::WriteAllLines($rspFile, $rsp, (New-Object System.Text.UTF8Encoding $false))
        & $csc /noconfig "@$rspFile"
        if ($LASTEXITCODE -ne 0) { throw "C# example $($dir.Name) failed to build ($LASTEXITCODE)" }
        $built.Add((Join-Path $out "$name.dll"))
    }
}

if ($built.Count -eq 0) { "No examples under $examples" }
foreach ($f in $built) { Get-Item $f | Select-Object FullName, Length, LastWriteTime }

# ---- install into the second test copy only
if ($Install) {
    $plugins = Join-Path $gameFull "BepInEx\plugins"
    if (-not (Test-Path $plugins)) { throw "Not a BepInEx game folder: $plugins missing" }
    # a game started from this copy locks the DLLs (and would not see them until restarted)
    $prefix = $gameFull + '\'
    $running = @(Get-Process -Name KoikatsuSunshine, CharaStudio, KoikatsuSunshine_VR -ErrorAction SilentlyContinue | Where-Object { -not $_.HasExited })
    foreach ($proc in $running) {
        $path = $null
        try { $path = $proc.Path } catch { }
        if (-not $path) { throw "A game process ($($proc.ProcessName), pid $($proc.Id)) is running and its folder cannot be read: close it first" }
        if ($path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "The game is running from $gameFull ($($proc.ProcessName), pid $($proc.Id)): close it first"
        }
    }
    $target = Join-Path $plugins "KKSRT_Examples"
    New-Item -ItemType Directory -Force $target | Out-Null
    "== install -> $target"
    foreach ($f in $built) {
        $dest = Join-Path $target (Split-Path $f -Leaf)
        Copy-Item -LiteralPath $f $dest -Force
        if ((Get-FileHash -LiteralPath $f).Hash -ne (Get-FileHash -LiteralPath $dest).Hash) { throw "Copy mismatch: $dest" }
    }
    Add-Content -LiteralPath (Join-Path $target "_install_log.txt") -Encoding UTF8 -Value ("{0} installed {1} from {2}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), (($built | ForEach-Object { Split-Path $_ -Leaf }) -join ", "), $binRoot)
    Get-ChildItem $target | Select-Object Name, Length, LastWriteTime
}

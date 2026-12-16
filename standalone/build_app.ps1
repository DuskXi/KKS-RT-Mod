# The standalone renderer's own program and what lets the plugins load in it (WP9 stage 2, 2026-12-13):
#   bin\KKSR_App\KKSR.exe, KKSRStudio.exe   the program (standalone\app, C++; the same file under two names: see its head)
#   bin\KKSR_App\KKSR.AppPatcher.dll        the BepInEx patcher (standalone\patcher)
# instance.py copies them into an instance; KKSR_APP=1 makes launch.py start them instead of the game's exe.
param([string]$Game = "")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot\..\tools\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
if (Test-Path "$root\tools\rtbot\user_first.ps1") { . "$root\tools\rtbot\user_first.ps1"; Wait-UserFirst "build" }
$out = "$root\bin\KKSR_App"
$obj = "$root\obj\app"
New-Item -ItemType Directory -Force $out, $obj | Out-Null
$vs = $KksVs
$src = "$root\standalone\app"
$line = "call `"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul 2>nul && cl /nologo /utf-8 /O2 /MT /EHsc /W4 /std:c++17 `"/Fo$obj\\`" `"/Fe$out\KKSR.exe`" `"$src\kksr_app.cpp`" /link /SUBSYSTEM:WINDOWS /MANIFEST:EMBED `"/MANIFESTINPUT:$src\kksr_app.manifest`" user32.lib shell32.lib"
[IO.File]::WriteAllText("$obj\build.cmd", "@echo off`r`n$line`r`nexit /b %errorlevel%`r`n", (New-Object Text.UTF8Encoding $false))
& cmd.exe /c "$obj\build.cmd"
if ($LASTEXITCODE -ne 0) { throw "kksr_app.cpp: cl failed ($LASTEXITCODE)" }
Copy-Item -LiteralPath "$out\KKSR.exe" "$out\KKSRStudio.exe" -Force
Remove-Item -LiteralPath "$out\KKSR.lib", "$out\KKSR.exp" -Force -ErrorAction SilentlyContinue # made for its two exported numbers
$managed = "$Game\KoikatsuSunshine_Data\Managed"
$core = "$Game\BepInEx\core"
$arguments = @("/nologo", "/preferreduilang:en-US", "/nostdlib+", "/target:library", "/langversion:latest", "/optimize+", "/deterministic", "/codepage:65001",
    "/out:$out\KKSR.AppPatcher.dll") + (@("$managed\mscorlib.dll", "$managed\System.dll", "$managed\System.Core.dll", "$core\BepInEx.dll", "$core\Mono.Cecil.dll") | ForEach-Object { "/reference:$_" })
& "$vs\MSBuild\Current\Bin\Roslyn\csc.exe" @arguments "$root\standalone\patcher\ProcessName.cs"
if ($LASTEXITCODE -ne 0) { throw "ProcessName.cs: csc failed ($LASTEXITCODE)" }
Get-ChildItem $out | ForEach-Object { "== $($_.FullName) ($($_.Length))" }

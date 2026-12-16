# Builds the render bot (KKS_RTBot.dll) and, with -Install, copies it into the test copy only.
# It does nothing in the game unless the game is started with -rtbot <run file> (run_jobs.ps1 does that).
#   .\build_bot.ps1            -> bin\KKS_RTBot\KKS_RTBot.dll
#   .\build_bot.ps1 -Install   -> also <test copy>\BepInEx\plugins\KKS_RTBot\ (game must be closed)
param(
    [string]$Game = "",
    [switch]$Install,
    # 2026-11-13: the one integration build that closes a hold (BUILD_HOLD.md, below)
    [switch]$IgnoreHold
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# 2026-11-13: the install hold reaches this path too (the review of that day's work found it uncovered: the bot DLL is
# installed into the shared test copy like the plugin). Checked before building, as build.ps1 does, so a held -Install fails
# at once; to compile only, leave -Install off.
$holdFile = "$root\BUILD_HOLD.md"
if ($Install -and -not $IgnoreHold -and (Test-Path $holdFile)) {
    ""
    "== INSTALL HELD: $holdFile =="
    Get-Content $holdFile -Encoding UTF8 | ForEach-Object { "   $_" }
    ""
    throw "BUILD_HOLD.md is present: build without -Install, or pass -IgnoreHold if that file names you."
}
# 2026-11-01: the checkout's own test copy (local.game.txt, see build.ps1) when -Game is not given
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
"== test copy: $Game"
. "$root\tools\rtbot\user_first.ps1" # 2026-12-13: no compiling beside the user's own KKS
Wait-UserFirst "build"
# 2026-12-12: <user game> is the user's own game - -Install never targets it (see build.ps1)
if ($Install -and (Test-KksUserGame $Game)) { throw "$Game is the user's own game (userGame in the paths configuration): -Install goes to the test copy (or an instance). Fix local.paths.json / local.game.txt." }
$csc ="$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
$out = "$root\bin\KKS_RTBot"
New-Item -ItemType Directory -Force $out, "$root\obj" | Out-Null
$managed = "$Game\KoikatsuSunshine_Data\Managed"
$rsp = New-Object System.Collections.Generic.List[string]
$rsp.Add("/nologo /preferreduilang:en-US /nostdlib+ /target:library /langversion:latest /optimize+ /deterministic /warn:4 /codepage:65001")
$rsp.Add("`"/out:$out\KKS_RTBot.dll`"")
Get-ChildItem "$managed\*.dll" | ForEach-Object { $rsp.Add("`"/reference:$($_.FullName)`"") }
$rsp.Add("`"/reference:$Game\BepInEx\core\BepInEx.dll`"")
$rsp.Add("`"/reference:$Game\BepInEx\core\0Harmony.dll`"")
# 0.7.0: every source of the bot (RtBot.cs, BotServer.cs: the scripted API)
Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -eq ".cs" } | ForEach-Object { $rsp.Add("`"$($_.FullName)`"") }
[IO.File]::WriteAllLines("$root\obj\rtbot.rsp", $rsp, (New-Object System.Text.UTF8Encoding $false))
& $csc /noconfig "@$root\obj\rtbot.rsp"
if ($LASTEXITCODE -ne 0) { throw "render bot build failed ($LASTEXITCODE)" }
Get-Item "$out\KKS_RTBot.dll" | Select-Object Name, Length, LastWriteTime

if ($Install) {
    Assert-KksGameRoot $Game
    # 2026-11-01: only a game running from this copy locks its DLLs (the second test copy <user game> runs apart)
    if (Get-Process -Name KoikatsuSunshine, CharaStudio, KoikatsuSunshine_VR -ErrorAction SilentlyContinue |
        Where-Object { -not $_.HasExited -and $_.Path -and $_.Path.StartsWith($Game.TrimEnd([char]92) + [char]92, [System.StringComparison]::OrdinalIgnoreCase) }) {
        throw "The game is running: close it first"
    }
    $target = "$Game\BepInEx\plugins\KKS_RTBot"
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item "$out\KKS_RTBot.dll" $target -Force
    Get-ChildItem $target | Select-Object Name, Length, LastWriteTime
}

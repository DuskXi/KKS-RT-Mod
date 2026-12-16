# Installs the KKSR probe (bin\KKSR_Probe: KKSR.Probe.dll with the probe and the stage, globals.txt, keywords.txt) into a test
# copy's BepInEx\plugins\KKSR_Probe. Run it through the render lock, heavy (no game of any copy runs then):
#   powershell -File tools\rtbot\with_lock.ps1 -Script tools\standalone\install_probe.ps1 -Arguments "-Game '<test copy>'"
# The probe and the stage do nothing in the game unless a request file appears in the session folder (Probe.cs, Stage.cs).
param(
    [string]$Game = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
$from = "$root\bin\KKSR_Probe"
$to = "$Game\BepInEx\plugins\KKSR_Probe"
foreach ($hold in @("$KksStateRoot\BUILD_HOLD.md", "$root\BUILD_HOLD.md")) {
    if (Test-Path $hold) { throw "install held: $hold" }
}
if (-not (Test-Path "$from\KKSR.Probe.dll")) { throw "not built: $from\KKSR.Probe.dll (standalone\build_host.ps1)" }
$exe = @("$Game\KoikatsuSunshine.exe", "$Game\CharaStudio.exe")
$running = @(Get-CimInstance Win32_Process -Filter "Name='KoikatsuSunshine.exe' or Name='CharaStudio.exe'" | Where-Object { $exe -contains $_.ExecutablePath })
if ($running.Count -gt 0) { throw "a game of $Game runs (pids $($running.ProcessId -join ', ')): not installing" }
New-Item -ItemType Directory -Force $to | Out-Null
# robocopy: Copy-Item onto G: has stalled for minutes before
& robocopy $from $to KKSR.Probe.dll globals.txt keywords.txt timers.txt /R:5 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
$global:LASTEXITCODE = 0
$h = (Get-FileHash "$to\KKSR.Probe.dll" -Algorithm SHA256).Hash.ToLowerInvariant()
"installed $to\KKSR.Probe.dll sha256 $h"

# The liquid line, 2026-12-06: the neural MPM (RTMPM v0.1) for the user's own test in the test copy.
# Real time is tested here: once the two-way sync is right, this starts the test build.
#
#   1. the checkout's built plugin into the test copy (the files it replaces kept in obj\installed_backup\<stamp>)
#   2. the test copy's game settings (UserData\config\system.xml) as the user's own copy's (RT2), the old one kept
#   3. the network's process (tools\liquid_neural\rtmpm_sidecar.py, no export: its lattice round each pour's first jet,
#      the body from the game's bricks), warmed up, on 127.0.0.1:47613
#   4. the game with LIQUID_AMPM_NEURAL set (the semen's "Adaptive MPM" switch in the bridge's config is the network)
#
#   powershell -File tools\liquid_neural\start_user_test.ps1 [-Game "<test copy>"] [-UserCopy "<user game>"]
#       [-NoInstall] [-SidecarArgs "--guard low"]
# The network's process stays after the game closes: stop it with -Stop.
param(
    [string]$Game = "",
    [string]$UserCopy = "",
    [int]$Port = 47613,
    [switch]$NoInstall,
    [string]$SidecarArgs = "",
    # (12-13) v2: RTMPM v0.2 (rtmpm_sidecar_v2.py: the sparse model, moving solids native, 15.6 ms windows in batches);
    # v1: v0.1 (rtmpm_sidecar.py, 125 ms windows)
    [ValidateSet("v2", "v1")][string]$Engine = "v2",
    [switch]$Stop
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
if (-not $PSBoundParameters.ContainsKey('UserCopy')) { $UserCopy = $KksUserGame }
$venvPy = if ($env:KKS_RTMPM_PYTHON) { $env:KKS_RTMPM_PYTHON } else { Join-Path (Split-Path $root) "RTMPM\.venv\Scripts\python.exe" }  # the neural MPM project beside this checkout
$sidecar = if ($Engine -eq "v2") { "$root\tools\liquid_neural\rtmpm_sidecar_v2.py" } else { "$root\tools\liquid_neural\rtmpm_sidecar.py" }

function Get-Sidecars {
    Get-CimInstance Win32_Process -Filter "Name='python.exe'" | Where-Object { $_.CommandLine -like '*rtmpm_sidecar*.py*' }
}
if ($Stop) {
    foreach ($p in Get-Sidecars) { Stop-Process -Id $p.ProcessId -Force; "stopped the network's process $($p.ProcessId)" }
    exit 0
}
$running = Get-Process KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($Game.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) }
if ($running) { throw "the test copy's game is running (pid $($running.Id -join ', ')): close it first" }

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$backup = "$root\obj\installed_backup\usertest_neural_$stamp"
New-Item -ItemType Directory -Force $backup | Out-Null

# 1. the plugin (robocopy: Copy-Item onto G: has hung for minutes)
if (-not $NoInstall) {
    foreach ($part in @(@{ From = "$root\bin\KKS_RTBridge"; To = "$Game\BepInEx\plugins\KKS_RTBridge" },
                        @{ From = "$root\rules\kksrt-default"; To = "$Game\BepInEx\config\kks.rtbridge.materials\kksrt-default" })) {
        if (-not (Test-Path -LiteralPath $part.From)) { continue }
        $keep = Join-Path $backup (Split-Path -Leaf $part.To)
        if (Test-Path -LiteralPath $part.To) { & robocopy $part.To $keep /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null }
        & robocopy $part.From $part.To /E /R:5 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "install failed: $($part.To) (robocopy $LASTEXITCODE; the old files in $keep)" }
        "installed: $($part.To)"
    }
}
# 2. the game settings as the user's own copy's
$mine = "$UserCopy\UserData\config\system.xml"
$copy = "$Game\UserData\config\system.xml"
if ((Test-Path -LiteralPath $mine) -and (Test-Path -LiteralPath $copy)) {
    if ((Get-FileHash -LiteralPath $mine).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
        Copy-Item -LiteralPath $copy (Join-Path $backup "system.xml") -Force
        Copy-Item -LiteralPath $mine $copy -Force
        "game settings: $copy as $mine (the old one in $backup)"
    } else { "game settings: already the user's" }
}
# the semen's adaptive MPM switched on in the bridge's config (the network takes its place)
$cfg = "$Game\BepInEx\config\kks.rtbridge.cfg"
if (Test-Path -LiteralPath $cfg) {
    $text = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8
    if ($text -match '(?m)^Adaptive MPM for semen = false') {
        Copy-Item -LiteralPath $cfg (Join-Path $backup "kks.rtbridge.cfg") -Force
        $text = $text -replace '(?m)^Adaptive MPM for semen = false', 'Adaptive MPM for semen = true'
        [System.IO.File]::WriteAllText($cfg, $text, (New-Object System.Text.UTF8Encoding($false)))
        "bridge config: Adaptive MPM for semen = true (the old one in $backup)"
    }
}

# 3. the network's process
foreach ($p in Get-Sidecars) { Stop-Process -Id $p.ProcessId -Force; "stopped an old network process $($p.ProcessId)" }
$run = "$root\renders\${stamp}_neural_usertest"
New-Item -ItemType Directory -Force $run | Out-Null
$log = "$run\sidecar.log"
$env:PYTHONDONTWRITEBYTECODE = "1"; $env:PYTHONUTF8 = "1"; $env:PYTHONIOENCODING = "utf-8"; $env:TRITON_DEFAULT_FP_FUSION = "1"
$sideArgs = @("-I", "`"$sidecar`"", "--port", "$Port", "--log", "`"$log`"") + ($SidecarArgs -split ' ' | Where-Object { $_ })
$side = Start-Process -FilePath $venvPy -ArgumentList $sideArgs -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput "$run\sidecar.out" -RedirectStandardError "$run\sidecar.err"
"the network's process: pid $($side.Id), log $log (warming up)"
$from = Get-Date
while (-not ((Test-Path -LiteralPath $log) -and (Select-String -LiteralPath $log -Pattern 'READY' -Quiet))) {
    if ($side.HasExited) { throw "the network's process ended: see $run\sidecar.out / sidecar.err" }
    if (((Get-Date) - $from).TotalSeconds -gt 600) { throw "the network's process not ready in 10 minutes: see $log" }
    Start-Sleep -Seconds 2
}
"the network is ready ({0:N0} s)" -f ((Get-Date) - $from).TotalSeconds

# 4. the game, with the neural MPM in AMPM's place
$env:LIQUID_AMPM_NEURAL = "127.0.0.1:$Port"
$g = Start-Process -FilePath "$Game\KoikatsuSunshine.exe" -WorkingDirectory $Game -PassThru
"the game: pid $($g.Id) ($Game). The network's log: $log; stop it after the test: powershell -File $PSCommandPath -Stop"

# The semen (ejaculation) experiment, and the only place it is fired from (2026-11-04: its high-speed photography
# kept as one script, never run when it is not wanted; the old jobs that fired semen are in jobs\semen_archive, out of the
# job list). The liquid line's test jet (Liquid|Test emitter: 4 mL/s for 0.5 s = 2 mL, 1.5 m/s, 3 degrees, from 15 cm
# straight above in world axes) lands on each region of a heroine lying on her back (aibu, night lamp, nude). Each region is
# shot as one burst from the moment the jet starts:
#   high speed:   0.1 - 0.5 s every 0.1 s, then 0.75, 1, 1.5, 2, 3 s (the semen still slides off)
#   steady state: 5, 10, 15, 20 s
# 1920x1080, in game time (the liquid simulation's clock). After the run the liquid's statistics at each moment (particles
# free and on surfaces, the films in the atlas with their mean height and speed, the volume's account) are read from
# game.log next to the bot's frame marks (bot 0.6.55): semen_moments.csv (every moment), semen_steady.txt (the steady ones).
#   .\semen_test.ps1                                -> the five regions: nipple, areola, breast, belly, vulva
#   .\semen_test.ps1 -Regions belly,vulva -Compare  -> two regions, each also with [Skin] Liquid layer with its surfaces off
#   .\semen_test.ps1 -Tag gel                       -> job names semen_gel_<region> (to tell one version's run from another)
#   .\semen_test.ps1 -Liquid semen.thin -Set "..."  -> another liquid; more settings for every job (a ; b, after its own)
# The checkout's test copy (local.game.txt) through run_jobs.ps1 (the render lock, the logs). Nothing is built or installed.
param(
    [ValidateSet("nipple", "areola", "breast", "belly", "vulva")]
    [string[]]$Regions = @("nipple", "areola", "breast", "belly", "vulva"),
    [switch]$Compare,
    [string]$Tag = "test",
    [string]$Liquid = "semen",
    [string]$Times = "0.1-0.5/0.1,0.75,1,1.5,2,3,5,10,15,20",
    [double[]]$Steady = @(5, 10, 15, 20),
    [string]$Heroine = "",
    [string]$Set = "",
    [switch]$Foreground
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
$Game = $KksTestCopy
Assert-KksTestCopy $Game
Assert-KksGameRoot $Game
if (-not $Heroine) {
    $found = Get-ChildItem -LiteralPath "$Game\UserData\chara\female" -Recurse -Filter "Vulpisfoglia.png" -File | Select-Object -First 1
    if (-not $found) { throw "Vulpisfoglia.png not found under $Game\UserData\chara\female: give -Heroine" }
    $Heroine = $found.FullName
}

# where the jet lands (its bone, and the offset from it in world axes, m) and the camera (bodyviews=)
$where = @{
    nipple = @{ Bone = "cf_j_bnip02_L"; Offset = "0 0.15 0"; View = "cf_j_bnip02_L@0.25@-50@40" }
    areola = @{ Bone = "cf_j_bnip02_L"; Offset = "0.015 0.15 0"; View = "cf_j_bnip02_L@0.25@-50@40" }
    breast = @{ Bone = "cf_s_bust02_L"; Offset = "0 0.15 0"; View = "cf_s_bust02_L@0.35@-50@35" }
    belly  = @{ Bone = "cf_j_spine01"; Offset = "0 0.15 0"; View = "cf_j_spine01@0.4@-45@40" }
    vulva  = @{ Bone = "cf_j_kokan"; Offset = "0 0.15 0"; View = "cf_j_kokan@0.3@-40@45" }
}

$RunDir = "$root\renders\" + (Get-Date -Format "yyyyMMdd_HHmmss") + "_semen_$Tag"
New-Item -ItemType Directory -Force $RunDir | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding $false
$jobs = New-Object System.Collections.Generic.List[string]
$jobs.Add("# semen_test.ps1 -Tag $Tag ($(Get-Date -Format s)): $Liquid, test jet 2 mL, bursts at $Times s")
$states = if ($Compare) { @($true, $false) } else { @($true) }
foreach ($r in $Regions) {
    $w = $where[$r]
    foreach ($on in $states) {
        $settings = "Skin|Debug view|0 ; Skin|Liquid layer with its surfaces|$($on.ToString().ToLower()) ; Liquid|Test emitter|false" +
            " ; Liquid|Test emitter bone|$($w.Bone) ; Liquid|Test emitter space|WorldAxes ; Liquid|Test emitter offset|$($w.Offset)" +
            " ; Liquid|Test emitter direction|0 -1 0 ; Liquid|Test emitter rate (litres per second)|0.004" +
            " ; Liquid|Test emitter speed (m per s)|1.5 ; Liquid|Test emitter spread (degrees)|3 ; Liquid|Test emitter liquid|$Liquid" +
            " ; Liquid|Test emitter duration (s)|0.5 ; Liquid|Statistics every (s)|0.5"
        if ($Set) { $settings += " ; " + $Set }
        $jobs.Add("")
        $jobs.Add("name=semen_$($Tag)_$r" + $(if ($on) { "" } else { "_old" }))
        $jobs.Add("mode=freeh")
        $jobs.Add("heroine=$Heroine")
        $jobs.Add("outfit=1")
        $jobs.Add("nude=1")
        $jobs.Add("timezone=3")
        $jobs.Add("shots=bodyonly")
        $jobs.Add("settle=8")
        $jobs.Add("pershot=1")
        $jobs.Add("holdeye=1")
        $jobs.Add("pose=aibu/1/kha_f_01")
        $jobs.Add("set=$settings")
        $jobs.Add("sweepburst=1")
        $jobs.Add("burstonly=1")
        $jobs.Add("burstsize=1920x1080")
        $jobs.Add("bursttimes=$Times")
        $jobs.Add("bodyviews=$($w.View)")
        $jobs.Add("sweep=Liquid|Test emitter|true")
    }
}
$jobFile = "$RunDir\semen_jobs.txt"
[IO.File]::WriteAllLines($jobFile, $jobs, $utf8)
"semen test: $($Regions -join ', ')$(if ($Compare) { ' (with the old optics too)' }), $Liquid -> $RunDir"

try {
    if ($Foreground) { & "$PSScriptRoot\run_jobs.ps1" -Jobs @($jobFile) -RunDir $RunDir -Foreground }
    else { & "$PSScriptRoot\run_jobs.ps1" -Jobs @($jobFile) -RunDir $RunDir }
}
finally {
    # the jet never stays on: the bot puts every set= back after its job, but a game that ended inside a job would leave it
    # in the config (backed up into the run folder first). Only with the game closed
    $cfg = "$Game\BepInEx\config\kks.rtbridge.cfg"
    if ((Test-Path -LiteralPath $cfg) -and -not (Get-Process -Name KoikatsuSunshine -ErrorAction SilentlyContinue)) {
        $bytes = [IO.File]::ReadAllBytes($cfg)
        $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $text = $utf8.GetString($bytes, $(if ($bom) { 3 } else { 0 }), $bytes.Length - $(if ($bom) { 3 } else { 0 }))
        $fixed = $text -replace '(?m)^Test emitter = true', 'Test emitter = false' -replace '(?m)^H liquids test finish = true', 'H liquids test finish = false'
        if ($fixed -ne $text) {
            Copy-Item -LiteralPath $cfg "$RunDir\kks.rtbridge.cfg.before_reset"
            [IO.File]::WriteAllText($cfg, $fixed, (New-Object System.Text.UTF8Encoding $bom))
            "the test jet was left on in the config: turned off (the config before: $RunDir\kks.rtbridge.cfg.before_reset)"
        }
    }
}

# the liquid's statistics at each frame: the first "Liquid: ..." line after the bot's mark (written every 0.5 s of play)
$log = "$RunDir\game.log"
if (-not (Test-Path -LiteralPath $log)) { "no game.log: no statistics"; return }
function Num([string]$line, [string]$pattern) { if ($line -match $pattern) { [double]$Matches[1] } else { $null } }
$rows = New-Object System.Collections.Generic.List[object]
$pending = New-Object System.Collections.Generic.List[object]
foreach ($line in [IO.File]::ReadLines($log)) {
    if ($line -match 'render bot: (\S+): burst (\S+): frame at ([\d.]+) s \(game time\)') {
        $pending.Add(@{ Job = $Matches[1]; T = [double]$Matches[3] })
        continue
    }
    if ($pending.Count -gt 0 -and $line -match '\] Liquid: (\d+) particles \((\d+) free, (\d+) on surfaces\)') {
        $particles = [int]$Matches[1]; $free = [int]$Matches[2]; $on = [int]$Matches[3]
        foreach ($p in $pending) {
            $rows.Add([pscustomobject]@{
                Job = $p.Job; T = $p.T; Particles = $particles; Free = $free; OnSurfaces = $on
                AtlasColumns = Num $line 'on the atlas (\d+) columns'
                MeanHeightMm = Num $line 'mean height ([\d.]+) mm'
                MeanSpeedMmS = Num $line 'mean speed ([\d.]+) mm/s'
                FastestMS = Num $line 'fastest ([\d.]+) m/s'
                LeftSurfaces = Num $line '(\d+) left surfaces'
                EmittedMl = Num $line 'emitted ([\d.]+) mL'
                ParticlesMl = Num $line '= particles ([\d.]+)'
                FilmsMl = Num $line '\+ films ([\d.]+)'
                ResidueMl = Num $line '\+ residue ([\d.]+)'
                LostMl = Num $line '\+ lost ([\d.]+)'
                UnaccountedPct = Num $line 'unaccounted [-\d.]+, ([-\d.]+) %'
                SimulatedS = Num $line 'simulated ([\d.]+) s'
            })
        }
        $pending.Clear()
    }
}
if ($rows.Count -eq 0) { "no frame marks with liquid statistics in game.log (bot older than 0.6.55, or [Liquid] Statistics off)"; return }
$rows | Export-Csv -LiteralPath "$RunDir\semen_moments.csv" -NoTypeInformation -Encoding UTF8
$steadyRows = foreach ($job in ($rows | Select-Object -ExpandProperty Job -Unique)) {
    $mine = @($rows | Where-Object { $_.Job -eq $job })
    foreach ($t in $Steady) {
        $best = $mine | Sort-Object { [math]::Abs($_.T - $t) } | Select-Object -First 1
        if ($best -and [math]::Abs($best.T - $t) -lt 0.5) { $best }
    }
}
$report = "steady state, $Liquid (2 mL test jet): the liquid at each moment (statistics written within 0.5 s after it)`r`n" +
    ($steadyRows | Format-Table Job, T, Particles, Free, OnSurfaces, AtlasColumns, MeanHeightMm, MeanSpeedMmS, FilmsMl, ResidueMl, LostMl, UnaccountedPct -AutoSize |
        Out-String -Width 250)
[IO.File]::WriteAllText("$RunDir\semen_steady.txt", $report, $utf8)
$report
"moments: $RunDir\semen_moments.csv"

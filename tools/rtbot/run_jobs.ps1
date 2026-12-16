# Runs render-bot scenes on the test copy in ONE game start: the bot goes back to the title between scenes and ends the
# game itself when the last shot is saved.
#   .\run_jobs.ps1                                   -> all scenes in jobs\ (01, 02, 03, 04)
#   .\run_jobs.ps1 -Jobs 03_minshuku,04_pool         -> some of them (a name in jobs\, or a job file's full path)
#   .\run_jobs.ps1 -Serve -RunDir <folder>           -> 0.7.0: the game serves scripts (the bot's scripted API, tools\rtbot\kksbot)
#                                                       from that session folder until a script says quit or none comes for -Idle s;
#                                                       the lock, the backups and the restores below hold for the whole session
# The semen (ejaculation) experiments have their own script, semen_test.ps1: no job in jobs\ fires the test jet for them.
# Output: kks_bridge\renders\<date_time>\ : <scene>_<shot>.png, run.log (the bot), game.log (the whole game log).
# FreeHDefaults remembers the heroine entered: its file is put back as it was. The saves folder is compared before and
# after (the bot skips the game's save functions; any change is reported).
param(
    [string[]]$Jobs = @("01_freeh_vulpisfoglia", "01b_freeh_vulpisfoglia_noon", "02_freeh_angelina", "05_freeh_vulpisfoglia_swim", "03_minshuku", "04_pool"),
    [string]$Game = "",
    [int]$Timeout = 1800,
    [string]$RunDir = "",
    # the game in front, full screen as the user has it (default: in the background, a borderless window under the others)
    [switch]$Foreground,
    # the comparison: the game as it is, without the ray-tracing bridge (its unified shaders too) and the Graphics port.
    # Their plugin folders wait in BepInEx\_vanilla_hold during the run and are always put back after it
    [switch]$Vanilla,
    # plugin folders to set aside for this run the same way (e.g. -Hold KKS_GraphicsPort: the bridge without the Graphics port)
    [string[]]$Hold = @(),
    # 0.7.0: serve scripts (BotServer.cs) instead of running job files; the session ends after -Idle s without a command
    [switch]$Serve,
    [int]$Idle = 600,
    # 2026-11-04: the checkout's built plugin and bot (bin\KKS_RTBridge, bin\KKS_RTBot) installed into the test copy once the
    # lock is held and this copy's game is closed, just before the game starts: an install cannot slip in under another run
    [switch]$Install,
    # 2026-11-11: the studio (CharaStudio.exe) instead of the game; the bot serves there too (studioscene loads a scene file)
    [switch]$Studio,
    # 2026-11-12: a fast look test: 1920 x 1080 (unless -Width / -Height say otherwise) and no MSAA (the bot's -rtbot-fast). The
    # lines queue for one game; a 4K picture with 8x MSAA took most of each run. Performance measurements: without it
    [switch]$Fast,
    [int]$Width = 0,
    [int]$Height = 0,
    # 2026-11-12 (docs/bot/超分默认.md): the bot's runs say their super resolution: native by default (the game's own
    # resolution and MSAA) until DLSS's picture is confirmed close to native; -Dlss: DLSS quality (no 4K 8x MSAA target for
    # the camera, 1.27 GB; the ray tracing's per-pixel buffers at the inner size; a 4K single character 32.5 -> about 19 ms).
    # -Native: native whatever else says. -Upscale / -UpscaleQuality: any mode ([Performance] Super resolution / quality)
    [switch]$Native,
    [switch]$Dlss,
    [ValidateSet("Dlss", "Fsr", "Bilinear", "Off")] [string]$Upscale = "Off",
    [ValidateSet("Quality", "Balanced", "Performance", "UltraPerformance")] [string]$UpscaleQuality = "Quality",
    # 2026-11-13: the one integration build that closes a hold (BUILD_HOLD.md; see the check at -Install below)
    [switch]$IgnoreHold,
    # 2026-11-13: timing runs: once the lock is held and no game runs, wait (up to 300 s) for the card to draw under this many
    # watts before the game starts, and record the result (power_gate.json). 0: no gate. See the gate below
    [int]$PowerGate = 0,
    # 2026-11-14 (every run declares its load; two light ones go at once, before heavy ones; docs/bot/双实例.md): the
    # run's load. heavy (the default, as every run so far): the machine to itself - no other game, build or measurement beside
    # it. light: two of them may run at once, one per test copy (<test copy>, <user game>), and two light runs
    # waiting go before a heavy one (for 30 min at most: a heavy run that has waited that long goes next). Light means: at most
    # two characters (an H room, a small studio scene), no timing or performance figures, no card census, no 17-character map
    [ValidateSet("heavy", "light")] [string]$Load = "heavy",
    # light runs only: either test copy, whichever is free (else the one -Game or local.game.txt names)
    [switch]$AnyCopy
)
$ErrorActionPreference = "Stop"
# 2026-11-04: "a,b" as one string (powershell -File passes a list that way): split
$Jobs = @($Jobs | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
# 2026-11-01: the checkout's own test copy (local.game.txt, see build.ps1) when -Game is not given
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
Assert-KksGameRoot $Game
# 2026-12-12 (no KKS copy lives on C: any more, and no line may mistake one): <user game> is
# the user's own game. No render run starts there and nothing is installed there from a line; the only test copy is
# <test copy> (and the instances built from it, <state root>\kksr_instances). A checkout whose local.game.txt still names RT2 stops here
if ((Test-KksUserGame $Game)) { throw "$Game is the user's own game (userGame in the paths configuration): render runs use the test copy or an instance (KKSBOT_INSTANCE=1). Fix local.paths.json / local.game.txt." }
"test copy: $Game"
# 2026-11-13: the install hold, checked first - before queueing for up to three hours and before taking the render lock, so a
# held run neither waits for nothing nor holds the lock while it refuses. (The first version checked after the lock was taken,
# and threw without letting it go; the review of that day's work caught both.) This path copies the plugin files itself and
# never calls build.ps1, so build.ps1's own check never covered it - and it is how the lines actually install.
$holdFile = "$root\BUILD_HOLD.md"
if ($Install -and -not $IgnoreHold -and (Test-Path $holdFile)) {
    ""
    "== INSTALL HELD: $holdFile =="
    Get-Content $holdFile -Encoding UTF8 | ForEach-Object { "   $_" }
    ""
    throw "BUILD_HOLD.md is present, so nothing may be installed into the test copy. Run without -Install against what is already there, or pass -IgnoreHold if that file names you."
}
if (-not $RunDir) { $RunDir = "$root\renders\" + (Get-Date -Format "yyyyMMdd_HHmmss") }
New-Item -ItemType Directory -Force $RunDir | Out-Null
# 2026-11-01: one render run at a time across the test copies (<test copy>, <user game>: the game runs as
# one instance and takes ~22 GB of video memory). The lock is a file held open for the whole run; Windows lets it go when
# this script's process ends however it ends. A second run waits its turn (up to 3 hours)
$lockPath = "$KksStateRoot\.rtbot_run.lock"
$runLock = $null
# 2026-11-14 (docs/bot/双实例.md): a read-write lock by the file's sharing. A heavy run (and every run_jobs / with_lock older
# than this) opens G:\.rtbot_run.lock alone (share None): it waits while anything else holds it, and holds everything off.
# A light run opens it shared (share ReadWrite), so two light runs can hold it together, plus its test copy's own lock alone
# (one game per copy). Two test copies: at most two light runs at once
$copyLock = $null
# 2026-12-12: RT2 is the user's game, no longer a second test copy (see above): one test copy
$copies = @($KksTestCopy)
function Get-CopyLockPath([string]$dir) { "$KksStateRoot\.rtbot_run_" + ((Split-Path -Leaf $dir) -replace '[^A-Za-z0-9]', '_') + ".lock" }
function Close-RunLocks {
    if ($script:copyLock) { try { $script:copyLock.Dispose() } catch { }; $script:copyLock = $null }
    if ($script:runLock) { try { $script:runLock.Dispose() } catch { }; $script:runLock = $null }
}
# the game processes this run must wait for: a heavy run, every one; a light run, the ones of its own test copy
function Get-BlockingGames {
    @(Get-Process -Name KoikatsuSunshine, CharaStudio, KoikatsuSunshine_VR -ErrorAction SilentlyContinue | Where-Object {
        -not $_.HasExited -and ($Load -eq 'heavy' -or -not $_.Path -or $_.Path.StartsWith($Game.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) })
}
$waitedFrom = Get-Date
# 2026-11-12: while waiting, a mark in G:\.rtbot_waiting (rewritten every 2 s): a session left idle for 2 min ends for this run
# (BotServer.RunWaiting); a mark not rewritten for 30 s counts no more. Checked every 2 s (was 10 s)
$waitMark = $null
# 2026-11-12: who holds the lock, in the log after a minute's wait and every 10 min (Windows Restart Manager, no admin): a line's
# own shell once held it open (a "wait for the lock" loop in the shell itself) and then waited for it in run_jobs - three lines
# queued behind a lock no run had
$nextHolderLog = (Get-Date).AddSeconds(60)
function Get-LockHolder([string]$path) {
    try {
        if (-not ("RtBot.LockHolder" -as [type])) {
            Add-Type -TypeDefinition @"
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
namespace RtBot { public static class LockHolder {
    [StructLayout(LayoutKind.Sequential)] struct UP { public int Pid; public System.Runtime.InteropServices.ComTypes.FILETIME Start; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct PI { public UP P;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string App; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Svc;
        public int Type; public uint Status; public uint Session; [MarshalAs(UnmanagedType.Bool)] public bool Restartable; }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint h, int f, string key);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint h);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint n, string[] f, uint na, IntPtr a, uint ns, string[] s);
    [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint h, out uint need, ref uint n, [In, Out] PI[] info, ref uint why);
    public static int[] Pids(string path) { var r = new List<int>(); uint h; if (RmStartSession(out h, 0, Guid.NewGuid().ToString()) != 0) return r.ToArray();
        try { if (RmRegisterResources(h, 1, new[] { path }, 0, IntPtr.Zero, 0, null) != 0) return r.ToArray(); uint need = 0, n = 0, why = 0;
            if (RmGetList(h, out need, ref n, null, ref why) == 234) { var info = new PI[need]; n = need; if (RmGetList(h, out need, ref n, info, ref why) == 0) for (int i = 0; i < n; i++) r.Add(info[i].P.Pid); } }
        finally { RmEndSession(h); } return r.ToArray(); } } }
"@
        }
        $holders = foreach ($id in [RtBot.LockHolder]::Pids($path)) {
            $p = Get-CimInstance Win32_Process -Filter "ProcessId=$id" -ErrorAction SilentlyContinue
            if ($p) { "{0} {1} (started {2:HH:mm:ss}): {3}" -f $id, $p.Name, $p.CreationDate, $(if ($p.CommandLine) { $p.CommandLine.Substring(0, [Math]::Min(160, $p.CommandLine.Length)) } else { "" }) }
            else { "$id" }
        }
        if ($holders) { return ($holders -join "; ") }
        return "nobody (between two runs)"
    } catch { return "unknown ($($_.Exception.Message))" }
}
# 2026-11-12 (a run that had waited two hours kept losing the lock to runs that came after it): first come,
# first served. A run that cannot have the lock at once takes a ticket in G:\.rtbot_queue - its name the time it came (UTC
# ticks) and its PID, rewritten every 2 s - and only the oldest live ticket tries the lock. A ticket not rewritten for 30 s, or
# whose process is gone, counts no more (removed by whoever sees it). Runs of an older run_jobs.ps1 take no ticket and still try
# every 2 s: they may still come first until every line has merged this
$queueDir = "$KksStateRoot\.rtbot_queue"
$ticket = $null
# 2026-11-14: a ticket says the run's load ("load=light", else heavy - as every older ticket) and whether any copy will do
$ticketText = "$Game, $RunDir, load=$Load" + $(if ($AnyCopy) { ", copy=any" } else { "" })
$heavyPatienceMin = 30
function Read-Tickets {
    $now = Get-Date
    @(foreach ($t in Get-ChildItem -LiteralPath $queueDir -Filter *.txt -ErrorAction Stop) {
        $owner = 0
        [void][int]::TryParse(($t.BaseName -split '_')[-1], [ref]$owner)
        if ($t.FullName -ne $ticket -and ((($now - $t.LastWriteTime).TotalSeconds -gt 30) -or -not (Get-Process -Id $owner -ErrorAction SilentlyContinue))) {
            Remove-Item -LiteralPath $t.FullName -Force -ErrorAction SilentlyContinue
            continue
        }
        $text = ""
        try { $text = [System.IO.File]::ReadAllText($t.FullName) } catch { }
        $ticks = 0L
        [void][long]::TryParse(($t.BaseName -split '_')[0], [ref]$ticks)
        $waited = 0.0
        if ($ticks -gt 0) { $waited = ([DateTime]::UtcNow - (New-Object DateTime($ticks, [DateTimeKind]::Utc))).TotalMinutes }
        [pscustomobject]@{ Path = $t.FullName; Name = $t.Name; Light = ($text -match 'load=light'); Any = ($text -match 'copy=any')
                           Game = (($text -split ',')[0]).Trim(); Waited = $waited }
    }) | Sort-Object Name
}
function Get-QueuePlace {
    # 0: this run's turn (or no queue readable); n: n runs go before this one
    try {
        $all = @(Read-Tickets)
        # 2026-11-13 (the liquid line, at the head of the queue since 21:55, lost the lock twice to runs started after it): a
        # run with no ticket yet has every live ticket before it. It used to count as first and try the lock at once, and a
        # chain that starts its next run the moment the last one lets go won the lock over everyone waiting (who look every 2 s)
        if (-not $ticket) { return $all.Count }
        $i = [array]::IndexOf(@($all | ForEach-Object { $_.Path }), $ticket)
        if ($i -lt 0) { return 0 }
        $ahead = @(if ($i -gt 0) { $all[0..($i - 1)] })
        # 2026-11-14: light runs go before heavy ones (two at once), unless a heavy one has waited 30 min
        $patientHeavy = @($ahead | Where-Object { -not $_.Light -and $_.Waited -gt $heavyPatienceMin }).Count
        if ($Load -eq 'light') {
            if ($patientHeavy -gt 0) { return 100 + $patientHeavy }
            # the light runs before this one that want what it wants (its copy; any copy: two can go at once)
            $rivals = @($ahead | Where-Object { $_.Light -and ($AnyCopy -or $_.Any -or $_.Game -eq $Game) }).Count
            if ($AnyCopy) { return [Math]::Max(0, $rivals - 1) }
            return $rivals
        }
        $heavyAhead = @($ahead | Where-Object { -not $_.Light }).Count
        $lightsWaiting = @($all | Where-Object { $_.Light }).Count
        if ($all[$i].Waited -le $heavyPatienceMin -and $lightsWaiting -gt 0) { return $heavyAhead + $lightsWaiting }
        return $heavyAhead
    } catch { return 0 }
}
# a light run's locks: its copy's alone, then the run lock shared (a heavy run holding it: nothing). Any copy: the named one
# first. Returns the copy it got, or $null
function Get-LightLocks {
    $want = if ($AnyCopy) { @($Game) + @($copies | Where-Object { $_ -ne $Game }) } else { @($Game) }
    # 2026-11-14 (the first pair test: the any-copy run took <test copy>, which the other light run had named, and the
    # two ran one after the other): a copy another waiting light run names goes last
    if ($AnyCopy) {
        $named = @()
        try { $named = @(Read-Tickets | Where-Object { $_.Light -and -not $_.Any -and $_.Path -ne $ticket } | ForEach-Object { $_.Game }) } catch { }
        $want = @($want | Where-Object { $named -notcontains $_ }) + @($want | Where-Object { $named -contains $_ })
    }
    foreach ($c in $want) {
        $cl = $null
        try { $cl = [System.IO.File]::Open((Get-CopyLockPath $c), 'OpenOrCreate', 'ReadWrite', 'None') } catch { }
        if (-not $cl) { continue }
        $rl = $null
        try { $rl = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'ReadWrite') } catch { }
        if ($rl) { $script:copyLock = $cl; $script:runLock = $rl; return $c }
        $cl.Dispose()
        return $null
    }
    return $null
}
. "$PSScriptRoot\user_first.ps1" # 2026-12-13: no run begins beside the user's own KKS; one going gives way and runs again
while ($null -eq $runLock) {
    if (Get-UserHold) {
        if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue; $ticket = $null }
        $heldFrom = Get-Date
        Wait-UserFirst "run_jobs"
        $waitedFrom = $waitedFrom + ((Get-Date) - $heldFrom)
    }
    if ($ticket) {
        try { [System.IO.File]::WriteAllText($ticket, $ticketText) } catch { }
    }
    $place = Get-QueuePlace
    if ($place -eq 0) {
        if ($Load -eq 'light') {
            $got = Get-LightLocks
            if ($got -and $got -ne $Game) { "light run: $Game was busy, this run takes $got"; $Game = $got }
        }
        else {
            try { $runLock = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') } catch { }
        }
    }
    if ($null -eq $runLock) {
        if (((Get-Date) - $waitedFrom).TotalHours -gt 3) {
            if ($waitMark) { Remove-Item -LiteralPath $waitMark -Force -ErrorAction SilentlyContinue }
            if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue }
            throw "Another render run has held $lockPath for 3 hours"
        }
        if (((Get-Date) - $waitedFrom).TotalSeconds -lt 1) { "another render run is going: waiting for it ($lockPath)" }
        if (-not $ticket) {
            try {
                New-Item -ItemType Directory -Force $queueDir | Out-Null
                $ticket = Join-Path $queueDir ("{0:D20}_{1}.txt" -f [DateTime]::UtcNow.Ticks, $PID)
                [System.IO.File]::WriteAllText($ticket, $ticketText)
                "queued: $ticket"
            } catch { $ticket = $null }
        }
        if ((Get-Date) -ge $nextHolderLog) {
            "{0:HH:mm:ss} still waiting ({1:N0} s, {2} before this run in the queue); the lock is held by: {3}" -f (Get-Date), ((Get-Date) - $waitedFrom).TotalSeconds, $place, (Get-LockHolder $lockPath)
            $nextHolderLog = (Get-Date).AddMinutes(10)
        }
        try {
            if ($null -eq $waitMark) {
                New-Item -ItemType Directory -Force "$KksStateRoot\.rtbot_waiting" | Out-Null
                $waitMark = "$KksStateRoot\.rtbot_waiting\$PID.txt"
            }
            [System.IO.File]::WriteAllText($waitMark, "$Game, $RunDir")
        } catch { }
        Start-Sleep -Seconds 2
    }
}
if ($waitMark) { Remove-Item -LiteralPath $waitMark -Force -ErrorAction SilentlyContinue }
if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue } # the next in the queue's turn
if (((Get-Date) - $waitedFrom).TotalSeconds -gt 5) { "waited {0:N0} s for the other render run" -f ((Get-Date) - $waitedFrom).TotalSeconds }
# who holds it: a heavy run writes into the run lock (it alone has it), a light run into its copy's lock
$noteLock = if ($copyLock) { $copyLock } else { $runLock }
$noteLock.SetLength(0)
$note = [System.Text.Encoding]::UTF8.GetBytes("$PID $Game $(Get-Date -Format s) load=$Load")
$noteLock.Write($note, 0, $note.Length)
$noteLock.Flush()
"render lock held: $Load run on $Game"
# 2026-11-12 (an install right after the last run let its lock go found the DLL still held): a game still on its
# way out (the run before ours released the lock as its game ended) is waited for, up to 60 s; one still there then is someone's.
# 2026-11-14: a light run waits only for a game of its own copy (the other copy may run the other light run)
$gameWaitFrom = Get-Date
while ((Get-BlockingGames).Count -gt 0) {
    if (((Get-Date) - $gameWaitFrom).TotalSeconds -gt 60) {
        Close-RunLocks
        throw "The game is running: close it first"
    }
    Start-Sleep -Seconds 2
}
if (((Get-Date) - $gameWaitFrom).TotalSeconds -gt 2) { "waited {0:N0} s for the last game to end" -f ((Get-Date) - $gameWaitFrom).TotalSeconds }
if ($Install) {
    # (the install hold is checked at the top of this script, before the queue and the lock)
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    # 2026-11-12 (KKS_RTBridgeNative.dll could not be copied seconds after the last game ended - still held, or the
    # virus scanner reading the new file - and the test copy was left half new, half old): each file is tried for 30 s (every
    # 2 s); one that still fails puts every file this install replaced back as it was (or removes the ones it added), then stops
    $installed = New-Object System.Collections.Generic.List[object]
    function Get-HashOrNull([string]$path) {
        try { if (Test-Path -LiteralPath $path) { return (Get-FileHash -LiteralPath $path -ErrorAction Stop).Hash } } catch { }
        return $null
    }
    function Undo-Install([string]$why) {
        for ($i = $installed.Count - 1; $i -ge 0; $i--) {
            $done = $installed[$i]
            try {
                if ($done.Backup) { & robocopy (Split-Path -Parent $done.Backup) (Split-Path -Parent $done.Dest) (Split-Path -Leaf $done.Dest) /R:5 /W:2 /NFL /NDL /NJH /NJS /NP | Out-Null }
                else { Remove-Item -LiteralPath $done.Dest -Force }
                "rolled back: $($done.Dest)"
            } catch { "ERROR rollback failed: $($done.Dest) ($_): the test copy is MIXED (part of this install, part of the last)" }
        }
        $global:LASTEXITCODE = 0
        Close-RunLocks
        throw "install failed: $why (rolled back; see the lines above)"
    }
    # 2026-11-12 (the skin line: the teeth's reflectance scale and the skin's blood by region did nothing in the test copy): the
    # default rule pack's file copy (BepInEx\config\kks.rtbridge.materials\kksrt-default, priority 200) overrides the rules built
    # into the DLL, and only build.ps1 -Install refreshed it - a bot install left the copy of whichever build last ran
    # build.ps1 -Install over this checkout's rules. Installed with the plugin, as build.ps1 -Install does
    foreach ($part in @(@{ From = "$root\bin\KKS_RTBridge"; To = "$Game\BepInEx\plugins\KKS_RTBridge" }, @{ From = "$root\bin\KKS_RTBot"; To = "$Game\BepInEx\plugins\KKS_RTBot" },
                        @{ From = "$root\rules\kksrt-default"; To = "$Game\BepInEx\config\kks.rtbridge.materials\kksrt-default" })) {
        if (-not (Test-Path -LiteralPath $part.From)) { continue }
        New-Item -ItemType Directory -Force $part.To | Out-Null
        foreach ($f in Get-ChildItem -LiteralPath $part.From -File) {
            $dest = Join-Path $part.To $f.Name
            $want = Get-HashOrNull $f.FullName
            # the whole step tried for 30 s, every 2 s: a file held (being read by the scanner, the last game on its way out)
            # cannot even be hashed or backed up at first. robocopy: Copy-Item onto G: now and then never returned (2026-11-01)
            $kept = $null
            $same = $false
            $ok = $false
            $tryFrom = Get-Date
            while ($true) {
                try {
                    $have = Get-HashOrNull $dest
                    if ($have -and $have -eq $want) { $same = $true; break }
                    if ((Test-Path -LiteralPath $dest) -and -not $kept) {
                        $backup = "$root\obj\installed_backup\$stamp\" + (Split-Path -Leaf $part.To)
                        New-Item -ItemType Directory -Force $backup | Out-Null
                        Copy-Item -LiteralPath $dest $backup -Force -ErrorAction Stop
                        $kept = Join-Path $backup $f.Name
                    }
                    if ($kept -or -not (Test-Path -LiteralPath $dest)) {
                        & robocopy $part.From $part.To $f.Name /R:0 /W:0 /NFL /NDL /NJH /NJS /NP | Out-Null
                        $ok = $LASTEXITCODE -lt 8 -and (Get-HashOrNull $dest) -eq $want
                    }
                } catch { $ok = $false }
                if ($ok -or ((Get-Date) - $tryFrom).TotalSeconds -ge 30) { break }
                Start-Sleep -Seconds 2
            }
            if ($same) { continue }
            if (-not $ok) { Undo-Install "$dest (still failing after 30 s)" }
            $installed.Add([pscustomobject]@{ Dest = $dest; Backup = $kept })
            "installed: $dest" + $(if (((Get-Date) - $tryFrom).TotalSeconds -ge 2) { " (after {0:N0} s of retries)" -f ((Get-Date) - $tryFrom).TotalSeconds } else { "" })
        }
    }
    # 2026-11-12 (the skin line: their rule changes did not take in bot runs): a copy of the default rule pack the game loads
    # (BepInEx\config\kks.rtbridge.materials\kksrt-default, priority 200: it overrides the rules built into the DLL, rule by
    # rule) is refreshed from rules\kksrt-default whenever it is there - another line's build may have put it there, and on
    # G: it was a day old (character-surface, map-optics, skin-profiles). The example copy (_examples) likewise
    foreach ($pack in @("$Game\BepInEx\config\kks.rtbridge.materials\kksrt-default", "$Game\BepInEx\config\kks.rtbridge.materials\_examples\kksrt-default")) {
        if (-not (Test-Path -LiteralPath $pack)) { continue }
        foreach ($f in Get-ChildItem -LiteralPath "$root\rules\kksrt-default" -File) {
            $dest = Join-Path $pack $f.Name
            if ((Test-Path -LiteralPath $dest) -and (Get-FileHash -LiteralPath $dest).Hash -eq (Get-FileHash -LiteralPath $f.FullName).Hash) { continue }
            & robocopy "$root\rules\kksrt-default" $pack $f.Name /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
            "rule pack refreshed: $dest"
        }
    }
    $global:LASTEXITCODE = 0
}
# 2026-11-03 (skin line): the game rewrites output_log.txt when it starts, so a log from the user's own play would be
# lost to this run. A log without the bot's lines ("render bot: ") is from a start without the bot: kept in renders\live,
# named by the time the game last wrote it (a run that stops before the game starts finds it again: no second copy)
$liveLog = "$Game\output_log.txt"
if ((Test-Path -LiteralPath $liveLog) -and -not (Select-String -LiteralPath $liveLog -SimpleMatch "render bot: " -Quiet)) {
    $liveDir = "$root\renders\live"
    New-Item -ItemType Directory -Force $liveDir | Out-Null
    $kept = "$liveDir\output_log_{0:yyyyMMdd_HHmmss}_before_bot.txt" -f (Get-Item -LiteralPath $liveLog).LastWriteTime
    if (-not (Test-Path -LiteralPath $kept)) { Copy-Item -LiteralPath $liveLog $kept; "the log of a start without the bot kept: $kept" }
}
$utf8 = New-Object System.Text.UTF8Encoding $false

# the display stays on while this script runs (no screensaver over the game; nothing in the settings changes), and a
# screensaver already running is ended
Add-Type -Namespace RtBot -Name Power -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);'
[RtBot.Power]::SetThreadExecutionState([uint32]"0x80000003") | Out-Null
Get-Process | Where-Object { $_.Path -and $_.Path -match '\.scr$' } | ForEach-Object { "screensaver running ($($_.ProcessName)): ended"; Stop-Process -Id $_.Id -Force }

# 2026-11-13 (kksbot/load.py gpu_quiet): the power gate for timing runs. The render lock keeps a second game off
# the card, but not other GPU work (training, offline renders): on 2026-11-12/13 frame times drifted 15-20 % and a 70 %
# slowdown was blamed on the wrong process, read off a process list while the card drew 285 W. So, with the lock held and no
# game running, the card must draw under -PowerGate watts for 3 readings running (one a second, up to 300 s). Power draw, not
# utilisation (utilisation reads 99 % for a kernel that does almost nothing: load.py). A reading that fails or hangs (5 s)
# counts as not quiet. The run goes on either way - the result is said here and kept in power_gate.json, and a run on a busy
# card is not a baseline (perf_m1.py and studio_check.py print it with their frame times)
if ($PowerGate -gt 0) {
    $gate = [ordered]@{ watts = $PowerGate; quiet = $false; waitedSeconds = 0; lastWatts = @() }
    $smi = Get-Command nvidia-smi -ErrorAction SilentlyContinue
    if (-not $smi) {
        $gate.quiet = $null
        "power gate: nvidia-smi not found, the card not checked"
    } else {
        $gateFrom = Get-Date
        $run = 0
        $seen = New-Object System.Collections.Generic.List[object]
        while (((Get-Date) - $gateFrom).TotalSeconds -lt 300) {
            $w = $null
            try {
                $psi = New-Object System.Diagnostics.ProcessStartInfo $smi.Source, "--query-gpu=power.draw --format=csv,noheader,nounits"
                $psi.UseShellExecute = $false
                $psi.RedirectStandardOutput = $true
                $psi.CreateNoWindow = $true
                $p = [System.Diagnostics.Process]::Start($psi)
                $text = $p.StandardOutput.ReadToEndAsync()
                if ($p.WaitForExit(5000)) {
                    $first = ($text.Result -split "`n" | Where-Object { $_.Trim() } | Select-Object -First 1)
                    $v = 0.0
                    if ($first -and [double]::TryParse($first.Trim(), [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$v)) { $w = $v }
                } else {
                    try { $p.Kill() } catch { }
                }
            } catch { }
            $seen.Add($(if ($null -eq $w) { "failed" } else { [math]::Round($w) }))
            $run = if ($null -ne $w -and $w -lt $PowerGate) { $run + 1 } else { 0 }
            if ($run -ge 3) { $gate.quiet = $true; break }
            Start-Sleep -Seconds 1
        }
        $gate.waitedSeconds = [math]::Round(((Get-Date) - $gateFrom).TotalSeconds)
        $gate.lastWatts = @($seen | Select-Object -Last 5)
        if ($gate.quiet) { "power gate: the card under {0} W after {1} s (last readings: {2})" -f $PowerGate, $gate.waitedSeconds, ($gate.lastWatts -join ", ") }
        else { "WARNING power gate: the card did not go under {0} W in 300 s (last readings: {1}): other GPU work is running; this run's timings are not a baseline" -f $PowerGate, ($gate.lastWatts -join ", ") }
    }
    [IO.File]::WriteAllText("$RunDir\power_gate.json", ($gate | ConvertTo-Json -Compress), $utf8)
}

# the run file: the whole run's settings, then the scenes one after another (a session: what the bot is to know of it)
if ($Serve) {
    $sessionJson = '{"background": ' + $(if ($Foreground) { 'false' } else { 'true' }) + ', "idle": ' + $Idle + ', "timeout": ' + $Timeout + '}'
    [IO.File]::WriteAllText("$RunDir\session.json", $sessionJson, $utf8)
}
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("out=$RunDir")
$lines.Add("timeout=$Timeout")
$lines.Add("quit=1")
if (-not $Foreground) { $lines.Add("background=1") }
foreach ($job in $(if ($Serve) { @() } else { $Jobs })) {
    $lines.Add("")
    # a name in jobs\, or (2026-11-04, semen_test.ps1's jobs written for one run) a job file's own path
    $jobFile = if ([IO.Path]::IsPathRooted($job)) { $job } else { "$PSScriptRoot\jobs\$job.txt" }
    foreach ($line in [IO.File]::ReadAllLines($jobFile, $utf8)) { $lines.Add((Expand-KksJobLine $line)) }  # 2026-12-16: %CARDS% and the like
}
$runFile = "$RunDir\run.txt"
[IO.File]::WriteAllLines($runFile, $lines, $utf8)

# 2026-11-12: the bridge's two super resolution lines as they were: the bot sets them for the session and puts them back itself;
# should the game not end its own way (killed, crashed) they are put back here too, so the test copy never keeps a run's mode
$bridgeCfg = "$Game\BepInEx\config\kks.rtbridge.cfg"
$upscaleLines = @{}
if (Test-Path -LiteralPath $bridgeCfg) {
    foreach ($l in [IO.File]::ReadAllLines($bridgeCfg)) { if ($l -match '^(Super resolution|Super resolution quality) = ') { $upscaleLines[$Matches[1]] = $l } }
}
# 2026-11-12 (docs/bot/卡死检测.md): why the game counts as hung, or $null. The bot's heartbeat (BotWatchdog.cs): its file's age
# against the stall it allows (at least 180 s), the running command against its limit; before the first heartbeat, 420 s from
# the start (the bot ends a game not ready in 300 s itself)
$StallFloor = 180
$BootLimit = 420
function Get-HungReason($proc, [datetime]$since) {
    $beatFile = "$RunDir\heartbeat.json"
    $now = Get-Date
    if (-not (Test-Path -LiteralPath $beatFile)) {
        $up = ($now - $since).TotalSeconds
        if ($up -gt $BootLimit) { return [ordered]@{ reason = ("no heartbeat {0:N0} s after the start (the bot never ran)" -f $up); stuckSeconds = [math]::Round($up) } }
        return $null
    }
    # 2026-11-13 (the creator line: 2 of 3 games ended "no heartbeat for 13,439,010,104 s"): the bot replaces the file, which
    # was gone for a moment between Test-Path and here - a missing file's time reads 1601-01-01. Then this check waits a beat
    $beatTime = $null
    try { $beatTime = (Get-Item -LiteralPath $beatFile -ErrorAction Stop).LastWriteTime } catch { return $null }
    if ($beatTime.Year -lt 2000) { return $null }
    $age = ($now - $beatTime).TotalSeconds
    $beat = $null
    try { $beat = [IO.File]::ReadAllText($beatFile) | ConvertFrom-Json } catch { }
    $allowed = $StallFloor
    if ($beat -and $beat.stallAllowed -gt $allowed) { $allowed = [double]$beat.stallAllowed }
    $last = if ($beat -and $beat.commandId -gt 0) { [ordered]@{ id = $beat.commandId; command = $beat.command; client = $beat.client; limit = $beat.commandLimit;
                                                             ranSeconds = [math]::Round([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000.0 - [double]$beat.commandStart) } } else { $null }
    if ($age -gt $allowed) {
        return [ordered]@{ reason = ("the game's main thread stood still: no heartbeat for {0:N0} s (allowed {1:N0} s; phase {2}, frame {3})" -f $age, $allowed, $beat.phase, $beat.frame)
                           stuckSeconds = [math]::Round($age); lastCommand = $last; heartbeat = $beat }
    }
    if ($last -and $beat.commandLimit -gt 0 -and $last.ranSeconds -gt [double]$beat.commandLimit) {
        return [ordered]@{ reason = ("command {0} '{1}' from {2} past its limit: {3} s (limit {4:N0} s)" -f $last.id, $last.command, $last.client, $last.ranSeconds, [double]$beat.commandLimit)
                           stuckSeconds = $last.ranSeconds; lastCommand = $last; heartbeat = $beat }
    }
    return $null
}
$freeHDefaults = "$Game\BepInEx\config\FreeHDefaults.xml"
$saved = "$RunDir\FreeHDefaults.xml.before"
if (Test-Path -LiteralPath $freeHDefaults) { Copy-Item -LiteralPath $freeHDefaults $saved -Force }
# the game rewrites a few small files next to the saves when it ends (read text, checked items): put back afterwards
$saveRoot = "$Game\UserData\save"
$smallBackup = "$RunDir\save_root_before"
New-Item -ItemType Directory -Force $smallBackup | Out-Null
Get-ChildItem -LiteralPath $saveRoot -File | Copy-Item -Destination $smallBackup -Force
function SaveState { Get-ChildItem -LiteralPath "$Game\UserData\save" -Recurse -File | ForEach-Object { "{0}|{1}|{2:o}" -f $_.FullName, $_.Length, $_.LastWriteTimeUtc } }
$before = @(SaveState)
# Unity keeps the window mode and size in the registry (shared with the D: copy): saved here, put back afterwards
$prefsKey = "HKCU\Software\illusion\KoikatsuSunshine"
$prefsBackup = "$RunDir\unity_prefs_before.reg"
# reg.exe reports success on stderr: through cmd, silenced (PowerShell 5 stops on native stderr under ErrorAction Stop)
# 2026-11-14 (two light runs at once share this key): the first run in saves the settings as they were (G:\.rtbot_prefs\
# original.reg) and the last one out puts them back; a run that comes while another is going would save that run's window
$prefsShared = "$KksStateRoot\.rtbot_prefs"
$prefsMark = $null
function Get-OtherPrefsRuns {
    @(Get-ChildItem -LiteralPath $prefsShared -Filter *.run -ErrorAction SilentlyContinue | Where-Object {
        # 2026-12-12: the run that wrote the mark, not a later process with its number (after a reboot)
        $o = 0; [void][int]::TryParse($_.BaseName, [ref]$o); $written = $_.LastWriteTime.AddSeconds(5)
        $o -ne $PID -and (Get-Process -Id $o -ErrorAction SilentlyContinue | Where-Object { -not $_.StartTime -or $_.StartTime -le $written }) })
}
try {
    New-Item -ItemType Directory -Force $prefsShared | Out-Null
    if ((Get-OtherPrefsRuns).Count -eq 0) { $null = cmd.exe /c "reg export `"$prefsKey`" `"$prefsShared\original.reg`" /y >nul 2>&1" }
    else { "Unity window settings: another run is going, the settings it saved are the ones put back" }
    $prefsMark = "$prefsShared\$PID.run"
    [IO.File]::WriteAllText($prefsMark, "$Game, $RunDir")
    if (Test-Path -LiteralPath "$prefsShared\original.reg") { Copy-Item -LiteralPath "$prefsShared\original.reg" $prefsBackup -Force }
}
catch { $prefsMark = $null; $null = cmd.exe /c "reg export `"$prefsKey`" `"$prefsBackup`" /y >nul 2>&1" }
Add-Type -Namespace RtBot -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hWnd);
[DllImport("user32.dll")] public static extern bool SetWindowPos(System.IntPtr hWnd, System.IntPtr after, int x, int y, int cx, int cy, uint flags);
[DllImport("user32.dll")] public static extern int GetWindowLong(System.IntPtr hWnd, int index);
[DllImport("user32.dll")] public static extern int SetWindowLong(System.IntPtr hWnd, int index, int value);
[DllImport("user32.dll")] public static extern bool IsHungAppWindow(System.IntPtr hWnd);
'@
# 2026-12-13 (a probe: a run here took the foreground and covered the screen after the instances no longer did): the
# game on a desktop of its own, as tools\standalone\kksr\desktop.py starts the instances - never on the user's screen, never in
# front, no "not responding" stand-in; BepInEx's splash, its child, goes with it. -Foreground: on the user's, as always
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace RtBot {
public static class Desk {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo { public int cb; public string reserved, desktop, title; public int x, y, w, h, cx, cy, fill, flags; public short show, r2; public IntPtr r3, stdin, stdout, stderr; }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr process, thread; public int pid, tid; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktopW(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr sa);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, System.Text.StringBuilder line, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref StartupInfo si, out ProcessInfo pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    static IntPtr desktop;
    // the process's id, or 0 (then the caller starts it as before; Marshal.GetLastWin32Error says why)
    public static int Start(string line, string cwd) {
        if (desktop == IntPtr.Zero) desktop = CreateDesktopW("kksr", IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero) return 0;
        StartupInfo si = new StartupInfo(); si.cb = Marshal.SizeOf(typeof(StartupInfo)); si.desktop = "WinSta0\\kksr";
        ProcessInfo pi;
        if (!CreateProcessW(null, new System.Text.StringBuilder(line, 32768), IntPtr.Zero, IntPtr.Zero, false, 0x00000400, IntPtr.Zero, cwd, ref si, out pi)) return 0;
        CloseHandle(pi.thread); CloseHandle(pi.process);
        return pi.pid;
    }
}
}
'@
$userWindow = [RtBot.Win]::GetForegroundWindow()
$holdDir = "$Game\BepInEx\_vanilla_hold"
$heldPlugins = @(@(if ($Vanilla) { "KKS_RTBridge", "KKS_GraphicsPort" }) + $Hold | Where-Object { $_ } | Select-Object -Unique)
try {
    if ($heldPlugins.Count -gt 0) {
        New-Item -ItemType Directory -Force $holdDir | Out-Null
        foreach ($p in $heldPlugins) {
            if (Test-Path -LiteralPath "$Game\BepInEx\plugins\$p") {
                Move-Item -LiteralPath "$Game\BepInEx\plugins\$p" "$holdDir\$p"
                "set aside for this run: $p"
            }
        }
    }
    # 2026-11-12: the watchdog's files of an earlier start in this folder would pass for this one's
    foreach ($stale in @("$RunDir\heartbeat.json", "$RunDir\hung.json")) { if (Test-Path -LiteralPath $stale) { Remove-Item -LiteralPath $stale -Force } }
    $started = Get-Date
    "{0:HH:mm:ss} starting the game: {1}" -f $started, $(if ($Serve) { "serving scripts from $RunDir" } else { $Jobs -join ", " })
    $gameArgs = if ($Serve) { @("-rtbot-serve", "`"$RunDir`"") } else { @("-rtbot", "`"$runFile`"") }
    $w = if ($Width -gt 0) { $Width } elseif ($Fast) { 1920 } else { 3840 }
    $h = if ($Height -gt 0) { $Height } elseif ($Fast) { 1080 } else { 2160 }
    if (-not $Foreground) { $gameArgs += @("-popupwindow", "-screen-fullscreen", "0", "-screen-width", "$w", "-screen-height", "$h") }
    if ($Fast) { $gameArgs += @("-rtbot-fast") }
    # 2026-11-12: the session's super resolution, set by the bot once the bridge is loaded and put back when it finishes
    $mode = if ($Native) { "Off" } elseif ($Dlss) { "Dlss" } else { $Upscale }
    $gameArgs += @("-rtbot-upscale", $mode, "-rtbot-upscale-quality", $UpscaleQuality)
    "super resolution for this run: {0}" -f $(if ($mode -eq "Off") { "Off (native, MSAA)" } else { "$mode $UpscaleQuality" })
    $exe = if ($Studio) { "CharaStudio.exe" } else { "KoikatsuSunshine.exe" }
    # 2026-11-14 (the skin line: a light run on RT2 stuck in ConvertChaFileScene, "Sharing violation" on a card the two copies
    # share by a hard link, held by the other game's start-up card scan): one game starting at a time. A light run waits (up
    # to 10 min) while another run's game is still starting - its mark in G:\.rtbot_starting, gone once its bot is ready
    $startDir = "$KksStateRoot\.rtbot_starting"
    if ($Load -eq 'light') {
        $startWait = Get-Date
        while ($true) {
            $others = @(Get-ChildItem -LiteralPath $startDir -Filter *.txt -ErrorAction SilentlyContinue | Where-Object {
                $o = 0; [void][int]::TryParse($_.BaseName, [ref]$o)
                $o -ne $PID -and (Get-Process -Id $o -ErrorAction SilentlyContinue) -and ((Get-Date) - $_.LastWriteTime).TotalMinutes -lt 10 })
            if ($others.Count -eq 0 -or ((Get-Date) - $startWait).TotalMinutes -gt 10) { break }
            Start-Sleep -Seconds 2
        }
        if (((Get-Date) - $startWait).TotalSeconds -gt 3) { "waited {0:N0} s for the other game's start-up (one start at a time: the copies share card files)" -f ((Get-Date) - $startWait).TotalSeconds }
    }
    $startMark = $null
    try { New-Item -ItemType Directory -Force $startDir | Out-Null; $startMark = "$startDir\$PID.txt"; [IO.File]::WriteAllText($startMark, "$Game, $RunDir") } catch { $startMark = $null }
    $started = Get-Date # the watchdog's boot allowance counts from the real start, not from before the wait above
    $process = $null
    if (-not $Foreground) {
        # 2026-12-13: one command line by the Windows rules (CommandLineToArgvW, the C runtime: what the game reads). An argument
        # quoted already for Start-Process loses its quotes first (the skin line, 4b987a6: quoted twice, the run folder reached the
        # game with quote marks in it); then, quoted when it holds a space or a quote or is empty: backslashes before a quote
        # doubled and the quote escaped, backslashes before the closing quote doubled (a folder ending in \ took the quote along)
        $line = (@("$Game\$exe") + $gameArgs | ForEach-Object {
            $one = "$_"
            if ($one.Length -ge 2 -and $one.StartsWith('"') -and $one.EndsWith('"')) { $one = $one.Substring(1, $one.Length - 2) }
            if ($one -ne '' -and $one -notmatch '[\s"]') { $one }
            else { '"' + [regex]::Replace([regex]::Replace($one, '(\\*)"', { param($m) $m.Groups[1].Value * 2 + '\"' }), '(\\+)$', { param($m) $m.Groups[1].Value * 2 }) + '"' }
        }) -join ' '
        $gamePid = [RtBot.Desk]::Start($line, $Game)
        if ($gamePid) { $process = Get-Process -Id $gamePid -ErrorAction SilentlyContinue; "the game on a desktop of its own (pid $gamePid)" }
        else { "no desktop of its own for the game (error $([Runtime.InteropServices.Marshal]::GetLastWin32Error())): on the user's, pushed under the others" }
    }
    if (-not $process) { $process = Start-Process -FilePath "$Game\$exe" -ArgumentList $gameArgs -WorkingDirectory $Game -PassThru }
    $deadline = (Get-Date).AddSeconds($Timeout + 120)
    $pushed = 0
    $gaveWay = ""
    while (-not $process.HasExited -and (Get-Date) -lt $deadline) {
        $gaveWay = Get-UserHold
        if ($gaveWay) {
            "{0:HH:mm:ss} {1}: this run's game is ended, the run is not whole" -f (Get-Date), $gaveWay
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            $process.WaitForExit(30000) | Out-Null
            try { [IO.File]::WriteAllText("$RunDir\GAVE_WAY.txt", "$(Get-Date -Format s) $gaveWay", $utf8) } catch { }
            break
        }
        # 2026-11-14: started (the bot ready after this start, or 5 min): the next game may start
        if ($startMark) {
            $readyFile = Get-Item -LiteralPath "$RunDir\ready.json" -ErrorAction SilentlyContinue
            if (($readyFile -and $readyFile.LastWriteTime -ge $started) -or ((Get-Date) - $started).TotalMinutes -gt 5) {
                Remove-Item -LiteralPath $startMark -Force -ErrorAction SilentlyContinue
                $startMark = $null
            }
        }
        # 2026-11-12 (hang detection; docs/bot/卡死检测.md): the watchdog. The bot writes heartbeat.json from the game's
        # main thread every second; too old (the allowed stall it names, at least 180 s) or its command past its limit: the
        # game's log kept, hung.json written, the game ended - the restores below run and the render lock goes to the next run.
        # First in the loop, and nothing below waits on the game's window: its first real test froze the game's main thread for
        # 300 s and the watchdog never ran - SetWindowPos on the hung window waited for its thread the whole time
        $why = Get-HungReason $process $started
        if ($why) {
            "{0:HH:mm:ss} WATCHDOG: {1}: the game is ended" -f (Get-Date), $why.reason
            if (Test-Path -LiteralPath "$Game\output_log.txt") { Copy-Item -LiteralPath "$Game\output_log.txt" "$RunDir\game_hung.log" -Force -ErrorAction SilentlyContinue }
            $why["time"] = (Get-Date -Format s)
            [IO.File]::WriteAllText("$RunDir\hung.json", ($why | ConvertTo-Json -Depth 6), $utf8)
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            $process.WaitForExit(60000) | Out-Null
            if (-not $process.HasExited) { & taskkill /F /T /PID $process.Id 2>&1 | Out-Null; $process.WaitForExit(30000) | Out-Null }
            "{0:HH:mm:ss} WATCHDOG: game ended ({1})" -f (Get-Date), $(if ($process.HasExited) { "exit " + $process.ExitCode } else { "STILL RUNNING" })
            break
        }
        if (-not $Foreground) {
            $process.Refresh()
            $window = $process.MainWindowHandle
            # a window not answering (its thread busy or frozen) is left alone: a call that sends it a message would wait for it
            if ($window -ne [IntPtr]::Zero -and -not [RtBot.Win]::IsHungAppWindow($window)) {
                # never activated (WS_EX_NOACTIVATE): clicks and the game itself cannot take the focus (and the mouse) from the user
                $ex = [RtBot.Win]::GetWindowLong($window, -20)
                if (($ex -band 0x08000000) -eq 0) { [RtBot.Win]::SetWindowLong($window, -20, $ex -bor 0x08000000) | Out-Null }
                # under every other window, without taking the focus (SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE), and posted
                # (SWP_ASYNCWINDOWPOS: this loop never waits for the game's thread); the focus back to the window the user had,
                # while the game holds it
                [RtBot.Win]::SetWindowPos($window, [IntPtr]1, 0, 0, 0, 0, 0x4013) | Out-Null
                if ([RtBot.Win]::GetForegroundWindow() -eq $window -and $userWindow -ne [IntPtr]::Zero) {
                    [RtBot.Win]::SetForegroundWindow($userWindow) | Out-Null
                }
                if ($pushed -eq 0) { "{0:HH:mm:ss} game window under the others (background rendering)" -f (Get-Date) }
                $pushed++
            }
        }
        Start-Sleep -Milliseconds 1000
    }
    if (-not $process.HasExited) {
        "still running after {0} s: stopped" -f ($Timeout + 120)
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(30000) | Out-Null
    }
    "{0:HH:mm:ss} game exited after {1:0} s" -f (Get-Date), ((Get-Date) - $started).TotalSeconds
    Start-Sleep -Seconds 2
    # BepInEx writes into Unity's log here (output_log.txt in the game folder)
    foreach ($gameLog in @("$Game\output_log.txt", "$Game\BepInEx\LogOutput.log")) {
        if (Test-Path -LiteralPath $gameLog) { Copy-Item -LiteralPath $gameLog "$RunDir\game.log" -Force; break }
    }
}
finally {
    if ($startMark) { Remove-Item -LiteralPath $startMark -Force -ErrorAction SilentlyContinue } # 2026-11-14: never left behind
    # the plugins set aside for a vanilla run: back first (the game has ended or was stopped)
    foreach ($p in $heldPlugins) {
        if (Test-Path -LiteralPath "$holdDir\$p") {
            if ((Get-BlockingGames).Count -gt 0) { Start-Sleep -Seconds 5 }
            if (Test-Path -LiteralPath "$Game\BepInEx\plugins\$p") { "NOT put back: $p (a folder of that name is there; held: $holdDir\$p)" }
            else { Move-Item -LiteralPath "$holdDir\$p" "$Game\BepInEx\plugins\$p"; "put back: $p" }
        }
    }
    if (Test-Path -LiteralPath $saved) { Copy-Item -LiteralPath $saved $freeHDefaults -Force }
    if ($upscaleLines.Count -gt 0 -and (Test-Path -LiteralPath $bridgeCfg) -and (Get-BlockingGames).Count -eq 0) {
        $cfgLines = [IO.File]::ReadAllLines($bridgeCfg)
        $changedCfg = $false
        for ($i = 0; $i -lt $cfgLines.Length; $i++) {
            if ($cfgLines[$i] -match '^(Super resolution|Super resolution quality) = ' -and $upscaleLines.ContainsKey($Matches[1]) -and $cfgLines[$i] -ne $upscaleLines[$Matches[1]]) {
                "put back in the bridge's config: $($upscaleLines[$Matches[1]]) (was $($cfgLines[$i]))"
                $cfgLines[$i] = $upscaleLines[$Matches[1]]
                $changedCfg = $true
            }
        }
        if ($changedCfg) { [IO.File]::WriteAllLines($bridgeCfg, $cfgLines, $utf8) }
    }
    Get-ChildItem -LiteralPath $smallBackup -File | ForEach-Object {
        $dest = Join-Path $saveRoot $_.Name
        if (-not (Test-Path -LiteralPath $dest) -or (Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $_.FullName).Hash) {
            Copy-Item -LiteralPath $_.FullName $dest -Force
            "put back: $($_.Name)"
        }
        (Get-Item -LiteralPath $dest).LastWriteTimeUtc = $_.LastWriteTimeUtc
    }
    # last, and never in the way of the restores above
    try {
        if ($prefsMark) { Remove-Item -LiteralPath $prefsMark -Force -ErrorAction SilentlyContinue }
        if ($prefsMark -and (Get-OtherPrefsRuns).Count -gt 0) { "Unity window settings: left to the run still going (it puts them back)" }
        elseif (Test-Path -LiteralPath $prefsBackup) {
            $null = cmd.exe /c "reg import `"$prefsBackup`" >nul 2>&1"
            "Unity window settings put back"
        }
    }
    catch { "Unity window settings NOT put back: $_ (backup: $prefsBackup)" }
}
$after = @(SaveState)
$changed = @(Compare-Object $before $after | ForEach-Object { "{0} {1}" -f $_.SideIndicator, ($_.InputObject -split '\|')[0] })
if ($changed.Count -gt 0) { "WARNING the saves folder changed:"; $changed } else { "saves folder unchanged" }
"output: $RunDir"
Get-ChildItem -LiteralPath $RunDir -Filter *.png | Select-Object Name, Length
# 2026-11-12: the lock goes only once this run's game has truly ended - the next run installs into the same
# folder at once (a DLL still held by a game on its way out made its install fail)
if ($process -and -not $process.HasExited) {
    $process.WaitForExit(60000) | Out-Null
    if (-not $process.HasExited) {
        "the game had not ended 60 s after the run: stopped"
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $process.WaitForExit(30000) | Out-Null
    }
}
Close-RunLocks
# 2026-12-13: a run ended for the user's own KKS goes back into the queue, from its beginning, once they have stopped. A serving
# session (-Serve) is its script's to start again: it was told the game ended
if ($gaveWay -and -not $Serve) {
    "this run starts again when the user has stopped"
    & $PSCommandPath @PSBoundParameters
    exit $LASTEXITCODE
}

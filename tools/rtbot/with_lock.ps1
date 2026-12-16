# Runs a script while holding the render lock (G:\.rtbot_run.lock), in its turn in the queue (G:\.rtbot_queue, first come first
# served, as run_jobs.ps1 waits). 2026-11-13: a shader build (four Unity copies at normal priority) takes the
# machine as a game does: built under the lock, no line's game or performance measurement runs beside it.
#   powershell -File tools\rtbot\with_lock.ps1 -Script .\build_shaders.ps1 -Arguments "-Priority Normal"
# -Arguments is one string, parsed as PowerShell parses what follows the script name (an array splatted into a script binds
# "-Priority" positionally: the first run built nothing and handed "Normal" to -Game).
# 2026-11-14 (docs/bot/双实例.md): -Load light for a short job that may run beside light game runs (a plugin build with
# build.ps1 alone, an offline script). Shader builds (build_shaders.ps1) and anything timed stay heavy, the default.
# 2026-12-12 (docs/bot/双实例.md "E 核编译"): a shader build may be light too - the build scripts keep to the E cores while a
# game runs and take fewer Unity copies when memory is short (tools\build_affinity.ps1). Anything timed stays heavy.
param(
    [Parameter(Mandatory = $true)] [string]$Script,
    [string]$Arguments = "",
    [double]$Hours = 3,
    [ValidateSet("heavy", "light")] [string]$Load = "heavy"
)
$ErrorActionPreference = "Stop"
# 2026-12-12 (no build waits with the machine's E cores idle): a build script with no -Load given runs light. As a
# heavy job it waited for every instance to let go of the lock (30 min and more with lines' instances one after another)
# while the E cores it would have used stood idle. Say -Load heavy for a build that must have the machine to itself.
if (-not $PSBoundParameters.ContainsKey('Load') -and [IO.Path]::GetFileName($Script) -in 'build.ps1', 'build_shaders.ps1', 'build_bot.ps1') {
    $Load = "light"
    "with_lock: $([IO.Path]::GetFileName($Script)) with no -Load given runs light (E cores beside the games)"
}
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
$lockPath = "$KksStateRoot\.rtbot_run.lock"
$queueDir = "$KksStateRoot\.rtbot_queue"
$ticket = $null
$runLock = $null
$from = Get-Date
$ticketText = "with_lock: $Script, , load=$Load, copy=any"
$heavyPatienceMin = 30
# the queue as run_jobs.ps1 reads it (keep the two alike): light runs go before heavy ones, two at once, unless a heavy one
# has waited 30 min; a ticket without "load=light" (every older one) is heavy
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
        [pscustomobject]@{ Path = $t.FullName; Name = $t.Name; Light = ($text -match 'load=light'); Waited = $waited }
    }) | Sort-Object Name
}
function Get-QueuePlace {
    try {
        $all = @(Read-Tickets)
        # 2026-11-13: a run with no ticket yet has every live ticket before it (it used to try the lock at once and could
        # take it, the moment it was let go, from runs that had waited for an hour; run_jobs.ps1 says more)
        if (-not $ticket) { return $all.Count }
        $i = [array]::IndexOf(@($all | ForEach-Object { $_.Path }), $ticket)
        if ($i -lt 0) { return 0 }
        $ahead = @(if ($i -gt 0) { $all[0..($i - 1)] })
        $patientHeavy = @($ahead | Where-Object { -not $_.Light -and $_.Waited -gt $heavyPatienceMin }).Count
        if ($Load -eq 'light') {
            if ($patientHeavy -gt 0) { return 100 + $patientHeavy }
            return [Math]::Max(0, @($ahead | Where-Object { $_.Light }).Count - 1)
        }
        $heavyAhead = @($ahead | Where-Object { -not $_.Light }).Count
        $lightsWaiting = @($all | Where-Object { $_.Light }).Count
        if ($all[$i].Waited -le $heavyPatienceMin -and $lightsWaiting -gt 0) { return $heavyAhead + $lightsWaiting }
        return $heavyAhead
    } catch { return 0 }
}
. "$PSScriptRoot\user_first.ps1" # 2026-12-13: nothing begins beside the user's own KKS, a timed run neither
try {
    while ($null -eq $runLock) {
        if (Get-UserHold) {
            # no ticket and no lock held meanwhile; what they took is no part of the hours this run would wait for a turn
            if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue; $ticket = $null }
            $heldFrom = Get-Date
            Wait-UserFirst "with_lock"
            $from = $from + ((Get-Date) - $heldFrom)
        }
        if ($ticket) {
            try { [System.IO.File]::WriteAllText($ticket, $ticketText) } catch { }
        }
        $place = Get-QueuePlace
        if ($place -eq 0) {
            # heavy: the lock alone; light: shared with other light runs (a heavy one holding it: wait)
            $share = if ($Load -eq 'light') { 'ReadWrite' } else { 'None' }
            try { $runLock = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', $share) } catch { }
        }
        if ($null -ne $runLock) { break }
        if (((Get-Date) - $from).TotalHours -gt $Hours) { throw "no turn at the render lock in $Hours h" }
        if (-not $ticket) {
            New-Item -ItemType Directory -Force $queueDir | Out-Null
            $ticket = Join-Path $queueDir ("{0:D20}_{1}.txt" -f [DateTime]::UtcNow.Ticks, $PID)
            [System.IO.File]::WriteAllText($ticket, $ticketText)
            "queued: $ticket"
        }
        Start-Sleep -Seconds 2
    }
    if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue; $ticket = $null }
    if ($Load -eq 'heavy') {
        $note = [System.Text.Encoding]::UTF8.GetBytes("$PID with_lock $Script $(Get-Date -Format s)")
        $runLock.SetLength(0)
        $runLock.Write($note, 0, $note.Length)
        $runLock.Flush()
    }
    "{0:HH:mm:ss} the lock is ours ({1}, waited {2:N0} s): {3} {4}" -f (Get-Date), $Load, ((Get-Date) - $from).TotalSeconds, $Script, $Arguments
    $global:LASTEXITCODE = 0
    & ([scriptblock]::Create("& '$Script' $Arguments"))
    "{0:HH:mm:ss} done: exit {1}" -f (Get-Date), $LASTEXITCODE
}
catch {
    "{0:HH:mm:ss} done: failed: {1}" -f (Get-Date), $_
    exit 1
}
finally {
    if ($ticket) { Remove-Item -LiteralPath $ticket -Force -ErrorAction SilentlyContinue }
    if ($runLock) { $runLock.Dispose() }
}

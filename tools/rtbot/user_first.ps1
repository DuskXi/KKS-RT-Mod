# The user's own KKS has the machine to itself (2026-12-13; tools/standalone/kksr/user_first.py has the whole rule): while a
# KoikatsuSunshine / CharaStudio that is not ours runs (neither -rtbot nor -kksr on its command line) and for 2 minutes after, no
# render run, no timed run and no build starts. Dot-sourced by with_lock.ps1, run_jobs.ps1, build.ps1, build_shaders.ps1 and
# build_bot.ps1. KKSR_USER_FIRST=0: for the one build the user waits for, with the user's word.
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
function Get-UserHold {
    if ($env:KKSR_USER_FIRST -eq '0') { return "" }
    $state = "$KksStateRoot\.kksr_slots\user_first_seen"
    if ($env:KKSR_USER_FIRST_TEST) { $state = Join-Path (Split-Path -Parent $env:KKSR_USER_FIRST_TEST) 'user_first_seen' }
    $after = if ($env:KKSR_USER_FIRST_AFTER_S) { [double]$env:KKSR_USER_FIRST_AFTER_S } else { 120 }
    $user = @()
    if ($env:KKSR_USER_FIRST_TEST) {
        # the stand-in: a file holding a pid
        $standIn = 0
        try { [void][int]::TryParse(([IO.File]::ReadAllText($env:KKSR_USER_FIRST_TEST)).Trim(), [ref]$standIn) } catch { }
        if ($standIn) { $user = @(Get-Process -Id $standIn -ErrorAction SilentlyContinue | Select-Object @{n = 'Name'; e = { $_.ProcessName } }, @{n = 'ProcessId'; e = { $_.Id } }) }
    }
    elseif (Get-Process -Name KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue) {
        $user = @(Get-CimInstance Win32_Process -Filter "Name='KoikatsuSunshine.exe' or Name='CharaStudio.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.CommandLine -and $_.CommandLine -notmatch '-rtbot|-kksr' })
    }
    $now = ([DateTime]::UtcNow - (New-Object DateTime(1970, 1, 1, 0, 0, 0, [DateTimeKind]::Utc))).TotalSeconds
    $inv = [Globalization.CultureInfo]::InvariantCulture
    if ($user.Count -gt 0) {
        try { [IO.File]::WriteAllText($state, [string]::Format($inv, "{0:F1} {1} {2}|用户的 KKS", $now, $user[0].ProcessId, $user[0].Name)) } catch { }
        return "用户在玩（" + $user[0].Name + "，进程 " + $user[0].ProcessId + "），全部等待"
    }
    # another game, for certain one: as the guard noted it (user_first.py: when pid name|why)
    $seen = 0.0; $name = ""
    try {
        $parts = ([IO.File]::ReadAllText($state)).Trim().Split([char[]]' ', 3)
        [void][double]::TryParse($parts[0], [Globalization.NumberStyles]::Float, $inv, [ref]$seen)
        $name, $why = $parts[2].Split([char[]]'|', 2)
        if ($why -and $why -notin '用户的 KKS', '测试替身' -and $now - $seen -lt 20 -and (Get-Process -Id ([int]$parts[1]) -ErrorAction SilentlyContinue)) {
            return "用户在玩（$name，进程 $($parts[1])，判断依据：$why），全部等待"
        }
    } catch { }
    $left = $after - ($now - $seen)
    if ($left -gt 0 -and $left -le $after) { return "用户刚退出游戏（$name），再等 {0:F0} 秒" -f $left }
    return ""
}

function Wait-UserFirst([string]$who) {
    $told = ""
    while ($true) {
        $hold = Get-UserHold
        if (-not $hold) { return }
        if (-not $told -or $hold.Substring(0, 4) -ne $told.Substring(0, 4)) { Write-Host ("{0:HH:mm:ss} {1}: {2}" -f (Get-Date), $who, $hold); $told = $hold }
        Start-Sleep -Seconds 3
    }
}

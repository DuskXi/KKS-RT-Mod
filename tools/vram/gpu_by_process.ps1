# VRAM line (2026-11-13 evening): whose dedicated VRAM is on the card, every few seconds, for the question why the game's
# budget dropped from ~23.4 GB to ~19-20 GB in a live test. Windows' own GPU Process Memory counters through WMI
# (class names do not change with the system language, the counter paths do). One row per process holding more than
# -MinMb dedicated, plus the adapter's total (ADAPTER_ rows), to a CSV. Per-process figures of dwm and overlays are not
# real (see below); trust the adapter total and the per-process rows of ordinary programs.
#
#   powershell -File tools\vram\gpu_by_process.ps1 -Out <csv> [-Seconds 5] [-MinMb 50] [-Minutes 30]
#
# DedicatedUsage is what the driver has resident for that process on the card; SharedUsage is system memory mapped for the
# GPU. The budget a process sees (QueryVideoMemoryInfo) is the OS's share of the card for it, which shrinks when other
# processes hold more - this shows who.
param([string]$Out, [int]$Seconds = 5, [int]$MinMb = 50, [double]$Minutes = 30)
$ErrorActionPreference = 'Continue'
# 2026-12-11: the executable's folder as a last column, so one instance among several KoikatsuSunshine.exe can be told apart
"time,pid,process,dedicated_mb,shared_mb,folder" | Out-File -FilePath $Out -Encoding utf8
$end = (Get-Date).AddMinutes($Minutes)
while ((Get-Date) -lt $end) {
    $now = (Get-Date).ToUniversalTime().ToString('HH:mm:ss')
    $rows = Get-CimInstance -ClassName Win32_PerfRawData_GPUPerformanceCounters_GPUProcessMemory -ErrorAction SilentlyContinue
    $byPid = @{}
    foreach ($r in $rows) {
        if ($r.Name -match '^pid_(\d+)_') {
            $p = [int]$Matches[1]
            if (-not $byPid.ContainsKey($p)) { $byPid[$p] = @(0.0, 0.0) }
            $byPid[$p][0] += [double]$r.DedicatedUsage / 1MB
            $byPid[$p][1] += [double]$r.SharedUsage / 1MB
        }
    }
    $total = 0.0
    $lines = @()
    foreach ($p in $byPid.Keys) {
        $d = $byPid[$p][0]; $total += $d
        if ($d -ge $MinMb) {
            $proc = Get-Process -Id $p -ErrorAction SilentlyContinue
            $name = if ($proc) { $proc.ProcessName } else { '?' }
            $folder = ''
            if ($proc -and $name -match 'Koikatsu|CharaStudio') { try { $folder = Split-Path -Parent $proc.Path } catch { } }
            $lines += ('{0},{1},{2},{3:F0},{4:F0},{5}' -f $now, $p, $name, $d, $byPid[$p][1], $folder)
        }
    }
    # the per-process sum double counts: a process that opens another's shared surface (dwm, overlays) is charged for it
    # too (NVIDIA Overlay showed 416 GB). The adapter's own figure is the real resident total.
    $lines += ('{0},0,SUM_OF_PROCESSES,{1:F0},0' -f $now, $total)
    foreach ($a in (Get-CimInstance -ClassName Win32_PerfRawData_GPUPerformanceCounters_GPUAdapterMemory -ErrorAction SilentlyContinue)) {
        if ([double]$a.DedicatedUsage -gt 0) {
            $lines += ('{0},0,ADAPTER_{1},{2:F0},{3:F0}' -f $now, ($a.Name -replace '^luid_0x00000000_', ''), ([double]$a.DedicatedUsage / 1MB), ([double]$a.SharedUsage / 1MB))
        }
    }
    $lines | Out-File -FilePath $Out -Encoding utf8 -Append
    Start-Sleep -Seconds $Seconds
}

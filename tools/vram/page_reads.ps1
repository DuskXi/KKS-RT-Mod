# Hard paging, sampled from outside the process (the DLSS line, 2026-11-13).
#
# PageFaultCount read from inside a process counts SOFT faults - a page already in memory, just not in this working set.
# Those are nearly free and they dominate the total, so an in-process counter looks like an answer without being one.
# What hurts is a page read from disk. These two counters say that, and they are machine-wide:
#   Page Reads/sec   - disk reads done to satisfy page faults (each may bring several pages)
#   Pages Input/sec  - pages brought in from disk
#
# What they cannot tell apart: a page read because memory ran short, and a page read because a program is loading a
# file through a mapping - an executable, a DLL, an asset file. Both are hard faults. At 14:09 on 2026-11-13, during a
# game's start-up and nothing else, this read 1434 page reads/s on average and up to 319338 pages input/s. So compare
# only settled stretches (well after a map has loaded) between two runs, never the raw peak, and never read a number from
# one run alone as memory pressure.
#
# Taken from Win32_PerfRawData_PerfOS_Memory rather than Get-Counter, because WMI class and property names are the same
# on every locale while performance-counter paths are translated ("\Memory\Pages Input/sec" does not exist on a Chinese
# Windows). The Raw counters are cumulative despite their names: the rate is the difference over the elapsed perf time.
#
#   .\page_reads.ps1 -Out run.csv -Seconds 1800        # stops early if run.csv.stop appears
param(
    [Parameter(Mandatory = $true)] [string]$Out,
    [int]$Seconds = 1800,
    [double]$Every = 2.0
)
$ErrorActionPreference = "Stop"
$stop = "$Out.stop"
if (Test-Path $stop) { Remove-Item $stop -Force }
"time,page_reads_per_s,pages_input_per_s,available_mb" | Out-File -FilePath $Out -Encoding utf8
$previous = Get-CimInstance Win32_PerfRawData_PerfOS_Memory
$deadline = (Get-Date).AddSeconds($Seconds)
$peakReads = 0.0; $peakInput = 0.0; $samples = 0; $sumReads = 0.0
while ((Get-Date) -lt $deadline -and -not (Test-Path $stop)) {
    Start-Sleep -Seconds $Every
    $now = Get-CimInstance Win32_PerfRawData_PerfOS_Memory
    $elapsed = ($now.Timestamp_PerfTime - $previous.Timestamp_PerfTime) / $previous.Frequency_PerfTime
    if ($elapsed -le 0) { $previous = $now; continue }
    $reads = ($now.PageReadsPersec - $previous.PageReadsPersec) / $elapsed
    $input = ($now.PagesInputPersec - $previous.PagesInputPersec) / $elapsed
    "{0},{1:N1},{2:N1},{3}" -f (Get-Date -Format HH:mm:ss), $reads, $input, $now.AvailableMBytes |
        Out-File -FilePath $Out -Encoding utf8 -Append
    if ($reads -gt $peakReads) { $peakReads = $reads }
    if ($input -gt $peakInput) { $peakInput = $input }
    $sumReads += $reads; $samples++
    $previous = $now
}
if (Test-Path $stop) { Remove-Item $stop -Force }
"hard paging over {0} samples: page reads/s mean {1:N1}, peak {2:N1}; pages input/s peak {3:N1}" -f `
    $samples, $(if ($samples) { $sumReads / $samples } else { 0 }), $peakReads, $peakInput

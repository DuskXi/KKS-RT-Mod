# 2026-11-12: install this checkout's build into the test copy and start the game,
# both inside one hold of the render lock G:\.rtbot_run.lock - installed and then launched by KKS_launch_with_lock.ps1, a render
# bot of another line could take the lock in between and install its own build. Waits its turn, installs (bin\KKS_RTBridge,
# bin\KKS_RTBot, the default rule pack), starts the game and keeps the lock until the game exits.
#   powershell -File tools\launch\KKS_install_and_launch.ps1 [-Exe CharaStudio.exe] [-Game "<test copy>"]
param([string]$Exe = "KoikatsuSunshine.exe", [string]$Game = "")
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
if (-not $PSBoundParameters.ContainsKey('Game')) { $Game = $KksTestCopy }
Assert-KksTestCopy $Game
$lockPath = "$KksStateRoot\.rtbot_run.lock"
try { $host.UI.RawUI.WindowTitle = "KKS 安装并启动（渲染锁）：$Game" } catch {}
$path = Join-Path $Game $Exe
if (-not (Test-Path -LiteralPath $path)) { Write-Host "找不到 $path"; Read-Host "按回车关闭"; exit 1 }
# 2026-11-13: 仓库根目录有 BUILD_HOLD.md 时，说明 full-test 正处在一个"不该装出去"的中间状态（某个修复只合进来一半）。
# 机器人那两条安装路径是直接拒绝的；这一条是用户自己启动实机用的，所以不拒绝，只把情况讲清楚，由用户决定。
# 问在等锁之前：等了几分钟再被拦住，比一开始就说明要难受得多。
$holdFile = "$root\BUILD_HOLD.md"
if (Test-Path -LiteralPath $holdFile) {
    Write-Host ""
    Write-Host "  ⚠ 现在这个构建被标记为【暂不应安装】" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "  仓库里有 BUILD_HOLD.md，意思是 full-test 正卡在一个中间状态：某一对修复只合进来了一半，"
    Write-Host "  装出去可能比现在更糟。各条线的机器人已经被挡住，不会装。"
    Write-Host ""
    Write-Host "  详情：$holdFile"
    Write-Host ""
    $answer = Read-Host "  仍然要安装并启动吗？（输入 y 继续，直接回车取消）"
    if ($answer -ne 'y' -and $answer -ne 'Y') { Write-Host "  已取消，什么都没装。"; exit 0 }
    Write-Host "  好，按你说的装。" -ForegroundColor Yellow
}
$lock = $null
$since = Get-Date
$told = $false
while ($null -eq $lock) {
    try { $lock = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch {
        if (-not $told) { Write-Host "渲染机器人正在出图：排队等它跑完。"; $told = $true }
        Write-Host ("`r  已等 {0:N0} 秒 " -f ((Get-Date) - $since).TotalSeconds) -NoNewline
        # every quarter second: the lock goes to whoever opens it first after it is let go, and the render bots try every
        # 1 - 2 s (a user waiting here at 5 s lost to every bot queued behind)
        Start-Sleep -Milliseconds 250
    }
}
if ($told) { Write-Host "" }
$note = [System.Text.Encoding]::UTF8.GetBytes("user $PID $Game $(Get-Date -Format s) (install and launch)")
$lock.SetLength(0)
$lock.Write($note, 0, $note.Length)
$lock.Flush()
try {
    $running = Get-Process -Name KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Game*" }
    if ($running) { Write-Host "游戏还开着（$($running[0].Path)）：先关掉它再运行这个脚本。"; Read-Host "按回车关闭"; exit 1 }
    foreach ($part in @(@{ From = "$root\bin\KKS_RTBridge"; To = "$Game\BepInEx\plugins\KKS_RTBridge" },
                        @{ From = "$root\bin\KKS_RTBot"; To = "$Game\BepInEx\plugins\KKS_RTBot" },
                        @{ From = "$root\rules\kksrt-default"; To = "$Game\BepInEx\config\kks.rtbridge.materials\kksrt-default" })) {
        if (-not (Test-Path -LiteralPath $part.From)) { continue }
        New-Item -ItemType Directory -Force $part.To | Out-Null
        # robocopy: Copy-Item onto G: now and then never returned (build.ps1, 2026-11-01)
        & robocopy $part.From $part.To /R:2 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { Write-Host "安装失败：$($part.From) -> $($part.To)"; Read-Host "按回车关闭"; exit 1 }
        Write-Host "已安装：$($part.To)"
    }
    $built = (Get-Item "$root\bin\KKS_RTBridge\KKS_RTBridge.dll").LastWriteTime.ToString("MM-dd HH:mm")
    $commit = (& git -C $root log -1 --format="%h %s" 2>$null)
    Write-Host "版本：$commit（插件编于 $built）"
    Write-Host "已拿到渲染锁，启动 $Exe。游戏关掉前别关这个窗口（关掉窗口锁就提前放开了）。"
    $process = Start-Process -FilePath $path -WorkingDirectory $Game -PassThru
    $process.WaitForExit()
    Write-Host "游戏已退出，渲染锁放开。"
}
finally {
    $lock.Close()
}
Start-Sleep -Seconds 3

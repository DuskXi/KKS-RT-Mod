# 启动恋活 Sunshine，并在游戏开着的整段时间里持有渲染锁 G:\.rtbot_run.lock（主线和皮肤线的渲染机器人
# tools\rtbot\run_jobs.ps1 用的同一把锁：一个整场独占打开的文件）。
# - 你玩或测试的时候，两边的机器人自动排队，等你关掉游戏再出图（它们最多等 3 小时，过了会放弃这一轮）；
# - 机器人正在出图时，这里先等它跑完再启动游戏，窗口里显示已经等了多久；
# - 游戏开着时别关这个窗口：关掉它锁就提前放开了。那时机器人一启动会发现游戏在运行，自己报错退出，不会同时开两个游戏。
# 用法：双击游戏文件夹里的 启动游戏（等渲染锁）.bat 或 启动Studio（等渲染锁）.bat（仓库里叫 launch.bat / launch_studio.bat）。
# 源文件在 kks_bridge\tools\launch\（主线，2026-11-03：不用再发消息让机器人停下、测完再说恢复）。
param([string]$Exe = "KoikatsuSunshine.exe")
$game = $PSScriptRoot
$path = Join-Path $game $Exe
$stateRoot = $env:KKS_STATE_ROOT  # 2026-12-16: the shared state root (tools\kks_paths.ps1 has the whole rule)
if (-not $stateRoot) { try { $stateRoot = ([IO.File]::ReadAllText("$env:USERPROFILE\.kksrt\paths.json", [Text.Encoding]::UTF8) | ConvertFrom-Json).stateRoot } catch { } }
if (-not $stateRoot) { throw "KKS_STATE_ROOT / %USERPROFILE%\.kksrt\paths.json (stateRoot) is not set: the render lock has no place" }
$lockPath = "$($stateRoot.TrimEnd('\'))\.rtbot_run.lock"
try { $host.UI.RawUI.WindowTitle = "KKS 渲染锁：$game" } catch {}
if (-not (Test-Path -LiteralPath $path)) {
    Write-Host "找不到 $path"
    Read-Host "按回车关闭"
    exit 1
}
$lock = $null
$since = Get-Date
$told = $false
while ($null -eq $lock) {
    try { $lock = [System.IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch {
        if (-not $told) {
            Write-Host "渲染机器人正在出图：等它跑完再启动游戏。不想等就关掉这个窗口，直接启动游戏（机器人发现游戏在运行会自己退出）。"
            $told = $true
        }
        Write-Host ("`r  已等 {0:N0} 秒 " -f ((Get-Date) - $since).TotalSeconds) -NoNewline
        Start-Sleep -Seconds 5
    }
}
if ($told) { Write-Host "" }
$note = [System.Text.Encoding]::UTF8.GetBytes("user $PID $game $(Get-Date -Format s)")
$lock.SetLength(0)
$lock.Write($note, 0, $note.Length)
$lock.Flush()
try {
    Write-Host "已拿到渲染锁，启动 $Exe。游戏关掉前别关这个窗口。"
    $process = Start-Process -FilePath $path -WorkingDirectory $game -PassThru
    $process.WaitForExit()
    # the game started again from inside itself (a restart) counts too: wait until none of this exe from this folder runs
    $name = [System.IO.Path]::GetFileNameWithoutExtension($Exe)
    while (Get-Process -Name $name -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($game, [System.StringComparison]::OrdinalIgnoreCase) }) {
        Start-Sleep -Seconds 5
    }
}
finally {
    $lock.Dispose()
}
Write-Host "游戏已关闭，渲染锁已放开。"
Start-Sleep -Seconds 2

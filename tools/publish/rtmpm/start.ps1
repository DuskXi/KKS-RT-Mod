# KKS_RTMPM：启动 RTMPM，再带着它启动游戏；游戏退出后关掉 RTMPM。由"Start_Game_with_RTMPM.cmd"调用。
#   -Studio：启动 CharaStudio 而不是主游戏
# RTMPM 只监听本机 127.0.0.1。游戏的设置文件里"精液：动态网格 MPM"会在这一局打开，游戏退出后改回原来的值。
param([switch]$Studio, [int]$Port = 47613)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$game = (Resolve-Path (Join-Path $here '..\..')).Path
$exe = Join-Path $game $(if ($Studio) { 'CharaStudio.exe' } else { 'KoikatsuSunshine.exe' })
$py = Join-Path $here 'rtmpm\.venv\Scripts\python.exe'
$cfg = Join-Path $game 'BepInEx\config\kks.rtbridge.cfg'
$logDir = Join-Path $here 'logs'
New-Item -ItemType Directory -Force $logDir | Out-Null
$sideLog = Join-Path $logDir 'sidecar.log'

function Stop-WithReason([string]$why, [string]$todo) {
    Write-Host "没有启动：$why" -ForegroundColor Red
    if ($todo) { Write-Host "可以这样做：$todo" -ForegroundColor Yellow }
    Read-Host '按回车关闭' | Out-Null
    exit 1
}
if (-not (Test-Path $exe)) { Stop-WithReason "找不到 $exe" '把 KKS_RTMPM 文件夹放在 游戏文件夹\BepInEx\ 下面（压缩包按原样解压到游戏文件夹就是这样）' }
if (-not (Test-Path $py)) { Stop-WithReason 'RTMPM 还没安装' '先运行"Install_RTMPM.cmd"' }
if (Get-Process KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue) { Stop-WithReason '游戏已经开着' '先关掉游戏，再用这个文件启动' }
$busy = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
if ($busy) { Stop-WithReason "本机端口 $Port 已被占用（进程 $($busy[0].OwningProcess)），可能是上一次的 RTMPM 还没退出" '在任务管理器里结束那个 python.exe，或重启电脑后再试' }

# 编译缓存也放在本文件夹里
$env:TRITON_CACHE_DIR = Join-Path $here 'cache\triton'
$env:WARP_CACHE_PATH = Join-Path $here 'cache\warp'

Write-Host '== 启动 RTMPM（第一次要编译显卡程序，可能要几分钟；之后约半分钟）'
Remove-Item $sideLog -ErrorAction SilentlyContinue
$side = Start-Process -FilePath $py -PassThru -WindowStyle Minimized -ArgumentList @(
    '-I', "`"$(Join-Path $here 'sidecar\rtmpm_sidecar_v2.py')`"", '--port', $Port,
    '--pkg', "`"$(Join-Path $here 'rtmpm')`"", '--rules', "`"$(Join-Path $here 'sidecar\rules')`"", '--log', "`"$sideLog`"")
$deadline = (Get-Date).AddMinutes(15)
while ($true) {
    Start-Sleep -Seconds 2
    if ($side.HasExited) { Stop-WithReason "RTMPM 启动时退出了（返回 $($side.ExitCode)）" "看 $sideLog 的最后几行；显存不够时先关掉别的程序" }
    if ((Test-Path $sideLog) -and (Select-String -Path $sideLog -Pattern 'ready in' -Quiet)) { break }
    if ((Get-Date) -gt $deadline) { Stop-Process -Id $side.Id -Force; Stop-WithReason 'RTMPM 15 分钟内没有准备好' "看 $sideLog" }
    $last = if (Test-Path $sideLog) { Get-Content $sideLog -Tail 1 } else { '' }
    if ($last) { Write-Host ("   " + $last) }
}
Write-Host '== RTMPM 已就绪'

# 这一局打开"精液：动态网格 MPM"（RTMPM 接在它下面），退出后改回
$key = 'Adaptive MPM for semen'
$was = $null
if (Test-Path $cfg) {
    $text = [IO.File]::ReadAllText($cfg)
    $m = [regex]::Match($text, "(?m)^$([regex]::Escape($key)) = (\w+)\r?$")
    if ($m.Success) {
        $was = $m.Groups[1].Value
        if ($was -ne 'true') { [IO.File]::WriteAllText($cfg, $text.Remove($m.Groups[1].Index, $m.Groups[1].Length).Insert($m.Groups[1].Index, 'true'), (New-Object Text.UTF8Encoding $false)) }
    }
}
if ($null -eq $was) { Write-Host "   设置文件里还没有""$key""：请进游戏后在 F7 → 液体 里打开""精液：动态网格 MPM""" -ForegroundColor Yellow }

Write-Host '== 启动游戏'
$env:LIQUID_AMPM_NEURAL = "127.0.0.1:$Port"
$g = Start-Process -FilePath $exe -WorkingDirectory $game -PassThru
$g.WaitForExit()
# 游戏的启动器可能另起一个进程：等所有游戏进程都退出
while (Get-Process KoikatsuSunshine, CharaStudio -ErrorAction SilentlyContinue) { Start-Sleep -Seconds 3 }

Write-Host '== 游戏已退出，关闭 RTMPM'
if (-not $side.HasExited) { Stop-Process -Id $side.Id -Force }
if ($was -and $was -ne 'true' -and (Test-Path $cfg)) {
    $text = [IO.File]::ReadAllText($cfg)
    [IO.File]::WriteAllText($cfg, [regex]::Replace($text, "(?m)^($([regex]::Escape($key)) = )true(\r?)$", "`${1}$was`${2}"), (New-Object Text.UTF8Encoding $false))
}

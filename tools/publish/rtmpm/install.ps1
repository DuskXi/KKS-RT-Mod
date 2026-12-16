# KKS_RTMPM：安装 RTMPM 运行环境（Python 3.12 + PyTorch 2.14.1 CUDA 13.0 + 依赖），全部装在本文件夹里。
# 由"Install_RTMPM.cmd"调用。只联网到三处：GitHub 上 astral-sh/uv 的固定版本（校验 SHA-256）、PyPI、download.pytorch.org；
# 装什么、装哪个版本由 rtmpm\uv.lock 锁定（每个文件都有哈希）。约 2.5 GB 下载、4 GB 磁盘。
# 卸载：删掉整个 KKS_RTMPM 文件夹。
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$uvVersion = '0.8.4'
$uvUrl = "https://github.com/astral-sh/uv/releases/download/$uvVersion/uv-x86_64-pc-windows-msvc.zip"
$uvSha = '817c50c80229f88de9699626ee3774c0cceed86099663e8fb00c5ffae7ea911c'
$uvDir = Join-Path $here 'tools\uv'
$uv = Join-Path $uvDir 'uv.exe'
$pkg = Join-Path $here 'rtmpm'
$logDir = Join-Path $here 'logs'
New-Item -ItemType Directory -Force $uvDir, $logDir | Out-Null
$log = Join-Path $logDir 'install.log'
Start-Transcript -Path $log -Append | Out-Null

function Stop-WithReason([string]$why, [string]$todo) {
    Write-Host ''
    Write-Host "安装没有完成：$why" -ForegroundColor Red
    if ($todo) { Write-Host "可以这样做：$todo" -ForegroundColor Yellow }
    Write-Host "详细记录在 $log"
    Stop-Transcript | Out-Null
    exit 1
}

# 一切都放在本文件夹里：uv 的缓存、它下载的 Python、编译缓存
$env:UV_CACHE_DIR = Join-Path $here 'cache\uv'
$env:UV_PYTHON_INSTALL_DIR = Join-Path $here 'python'
$env:UV_PYTHON_PREFERENCE = 'only-managed'
$env:UV_LINK_MODE = 'hardlink'
$env:UV_NO_PROGRESS = ''

Write-Host '== 1/4 检查显卡'
$nv = Get-CimInstance Win32_VideoController | Where-Object { $_.Name -match 'NVIDIA' }
if (-not $nv) { Stop-WithReason '没有找到 NVIDIA 显卡。RTMPM 用的是 PyTorch 的 CUDA 版，只能在 NVIDIA 显卡上运行' '不装 RTMPM，液体用插件自带的模拟' }
Write-Host ('   ' + (($nv | ForEach-Object { $_.Name }) -join '，'))

Write-Host "== 2/4 下载 uv $uvVersion（约 19 MB，来自 GitHub 上 astral-sh/uv 的官方发布）"
if (-not (Test-Path $uv)) {
    $zip = Join-Path $uvDir 'uv.zip'
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $uvUrl -OutFile $zip -UseBasicParsing
    } catch { Stop-WithReason "下载 uv 失败（$($_.Exception.Message)）" '检查网络能否访问 github.com，然后重新运行"Install_RTMPM.cmd"' }
    $got = (Get-FileHash -Algorithm SHA256 $zip).Hash.ToLower()
    if ($got -ne $uvSha) { Remove-Item $zip -Force; Stop-WithReason "下载到的 uv 校验不对（$got）" '重新运行"Install_RTMPM.cmd"；一直不对的话，可能是网络被代理改过内容' }
    Expand-Archive -Path $zip -DestinationPath $uvDir -Force
    Remove-Item $zip -Force
}
& $uv --version

Write-Host '== 3/4 安装 Python 3.12 和 PyTorch 等依赖（约 2.5 GB，来自 PyPI 和 download.pytorch.org；第一次要几分钟到几十分钟）'
Push-Location $pkg
& $uv sync --frozen --python 3.12
$code = $LASTEXITCODE
Pop-Location
if ($code -ne 0) { Stop-WithReason "安装依赖失败（uv 返回 $code）" '多半是网络中断：重新运行"Install_RTMPM.cmd"，已下载的部分不会重下' }

Write-Host '== 4/4 自检：PyTorch 能不能用这块显卡'
$py = Join-Path $pkg '.venv\Scripts\python.exe'
& $py -I -c "import torch,sys; ok=torch.cuda.is_available(); print('   PyTorch', torch.__version__, 'CUDA', torch.version.cuda, '可用' if ok else '不可用'); print('   显卡', torch.cuda.get_device_name(0)) if ok else None; sys.exit(0 if ok else 3)"
if ($LASTEXITCODE -eq 3) { Stop-WithReason 'PyTorch 装好了，但用不了显卡（CUDA 不可用）' '把 NVIDIA 显卡驱动更新到最新（CUDA 13.0 需要 580 版或更新的驱动），再运行一次"Install_RTMPM.cmd"' }
if ($LASTEXITCODE -ne 0) { Stop-WithReason "自检失败（返回 $LASTEXITCODE）" '把 logs\install.log 发给我们' }

@{ version = (Select-String -Path (Join-Path $pkg 'pyproject.toml') -Pattern '^version = "(.+)"').Matches[0].Groups[1].Value
   installed = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); uv = $uvVersion } | ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $here 'installed.json')
Write-Host ''
Write-Host '安装完成。以后用"Start_Game_with_RTMPM.cmd"启动游戏。' -ForegroundColor Green
Stop-Transcript | Out-Null

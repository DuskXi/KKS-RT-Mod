# Builds and runs test\DlssRuntimeVerifyTest.cs (the checks of managed\Ui\DlssRuntimeFile.cs on three inputs; no game).
#   .\test\run_dlss_verify_test.ps1 -Genuine <nvngx_dlss.dll 310.9.16> -Other <another NVIDIA-signed nvngx_dlss.dll>
# Without the parameters: the Streamline 2.14.16 download beside the checkout (sdk_downloads, as build.ps1 section 3c looks
# for it): bin\x64\nvngx_dlss.dll and bin\x64\development\nvngx_dlss.dll.
# Exit code: the test's (0 every input as expected).
param(
    [string]$Genuine = "",
    [string]$Other = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
. "$root\tools\kks_paths.ps1"
$sdk = Join-Path (Split-Path -Parent $root) "sdk_downloads\streamline_v2.14.16\extracted\bin\x64"
if (-not $Genuine) { $Genuine = Join-Path $sdk "nvngx_dlss.dll" }
if (-not $Other) { $Other = Join-Path $sdk "development\nvngx_dlss.dll" }
$csc = "$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) { throw "csc.exe not found: $csc" }
New-Item -ItemType Directory -Force "$root\obj" | Out-Null
$exe = "$root\obj\DlssRuntimeVerifyTest.exe"
& $csc /nologo /preferreduilang:en-US /langversion:latest /optimize+ /warn:4 /platform:x64 "/out:$exe" "$root\managed\Ui\DlssRuntimeFile.cs" "$root\test\DlssRuntimeVerifyTest.cs"
if ($LASTEXITCODE -ne 0) { throw "csc failed ($LASTEXITCODE)" }
& $exe $Genuine $Other
exit $LASTEXITCODE

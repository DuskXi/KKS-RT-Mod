# Builds tools\materials\KKSRT.Tool (the material system outside the game: validate packs, parity with 0.10.29, schema)
# into bin\tools\KKSRT.Tool.exe. Needs bin\KKS_RTBridge\KKSRT.Sdk.dll (run build.ps1 first). .NET Framework 4.7.2+.
#   .\tools\materials\build_tool.ps1
#   bin\tools\KKSRT.Tool.exe parity rules\kksrt-default "<user game>\BepInEx\plugins\KKS_GraphicsPort\material_dumps"
param()
$ErrorActionPreference = "Stop"
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. "$PSScriptRoot\..\kks_paths.ps1"  # 2026-12-16: the machine's own paths (tools\kks_paths.ps1: the test copy, the shared state, the user's game)
$csc = "$KksVs\MSBuild\Current\Bin\Roslyn\csc.exe"
$out = "$root\bin\tools"
New-Item -ItemType Directory -Force $out | Out-Null
$sdk = "$root\bin\KKS_RTBridge\KKSRT.Sdk.dll"
if (-not (Test-Path $sdk)) { throw "Build the bridge first (build.ps1): $sdk is missing" }
Copy-Item $sdk, "$root\third_party\YamlDotNet\YamlDotNet.dll" $out -Force
# the .NET Framework's netstandard facade, for YamlDotNet (netstandard2.0)
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$facade = Get-ChildItem "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.*\Facades\netstandard.dll" -ErrorAction SilentlyContinue |
    Sort-Object FullName | Select-Object -Last 1
$refs = @("/reference:$out\KKSRT.Sdk.dll", "/reference:$out\YamlDotNet.dll", "/reference:System.Core.dll")
if ($facade) { $refs += "/reference:$($facade.FullName)" }
& $csc /nologo /target:exe /langversion:latest /optimize+ /codepage:65001 /nowarn:1701,1702 "/out:$out\KKSRT.Tool.exe" @refs `
    "$root\tools\materials\KKSRT.Tool\Program.cs" "$root\managed\Materials\LegacyMaterialTables.cs" "$root\managed\Materials\BuiltinStages.cs" `
    "$root\managed\Materials\MaterialHooks.Core.cs"
if ($LASTEXITCODE -ne 0) { throw "KKSRT.Tool build failed ($LASTEXITCODE)" }
"built $out\KKSRT.Tool.exe"

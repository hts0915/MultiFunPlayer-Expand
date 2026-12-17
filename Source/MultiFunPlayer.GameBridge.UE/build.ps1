$ErrorActionPreference = 'Stop'
$srcDir = $PSScriptRoot
$repoRoot = Split-Path -Parent (Split-Path -Parent $srcDir)
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"

if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found" }
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) { throw "Visual Studio C++ tools not found" }
$vcvarsall = Join-Path $vsPath 'VC\Auxiliary\Build\vcvarsall.bat'

$objDir = Join-Path $srcDir 'obj\x64'
$outDir = Join-Path $repoRoot 'Source\MultiFunPlayer\Assets\GameBridge\payload-ue'
New-Item -ItemType Directory -Force -Path $objDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$outDll = Join-Path $outDir 'MultiFunPlayer.GameBridge.UE.dll'
$srcFile = Join-Path $srcDir 'ue_bridge_transport.cpp'
$cmd = "`"$vcvarsall`" x64 >nul && cl /nologo /utf-8 /std:c++17 /O2 /MT /W3 /EHsc /LD `"$srcFile`" /Fo`"$objDir\\`" /Fe`"$outDll`" /link /INCREMENTAL:NO kernel32.lib user32.lib ws2_32.lib winmm.lib"

Write-Host "Building Unreal bridge transport (x64) -> $outDll"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "MSVC build failed (exit=$LASTEXITCODE)" }

Remove-Item -ErrorAction SilentlyContinue (Join-Path $outDir 'MultiFunPlayer.GameBridge.UE.lib')
Remove-Item -ErrorAction SilentlyContinue (Join-Path $outDir 'MultiFunPlayer.GameBridge.UE.exp')

$fi = Get-Item $outDll
Write-Host "  OK: $($fi.Name) ($($fi.Length) bytes)"

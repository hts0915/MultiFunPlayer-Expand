param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$srcDir = $PSScriptRoot
$repoRoot = Split-Path -Parent (Split-Path -Parent $srcDir)
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"

if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found at $vswhere"
}

$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vsPath) {
    throw "Visual Studio with C++ x86/x64 tools not found"
}

$vcvarsall = Join-Path $vsPath 'VC\Auxiliary\Build\vcvarsall.bat'
if (-not (Test-Path $vcvarsall)) {
    throw "vcvarsall.bat not found at $vcvarsall"
}

$targets = @(
    @{ Arch = 'x64'; VcArch = 'x64'; OutDir = Join-Path $repoRoot 'Source\MultiFunPlayer\Assets\GameBridge\payload-x64' },
    @{ Arch = 'x86'; VcArch = 'amd64_x86'; OutDir = Join-Path $repoRoot 'Source\MultiFunPlayer\Assets\GameBridge\payload-x86' }
)

foreach ($t in $targets) {
    $objDir = Join-Path $srcDir "obj\$($t.Arch)"
    New-Item -ItemType Directory -Force -Path $objDir | Out-Null
    New-Item -ItemType Directory -Force -Path $t.OutDir | Out-Null

    $outDll = Join-Path $t.OutDir 'MultiFunPlayer.GameBridge.IL2CPP.dll'
    $srcFile = Join-Path $srcDir 'bridge_main.cpp'
    $cmd = "`"$vcvarsall`" $($t.VcArch) >nul && cl /nologo /utf-8 /std:c++17 /O2 /MT /W3 /EHa /LD `"$srcFile`" /Fo`"$objDir\\`" /Fe`"$outDll`" /link /INCREMENTAL:NO kernel32.lib user32.lib ws2_32.lib winmm.lib"

    Write-Host "Building IL2CPP bridge ($($t.Arch)) -> $outDll"
    cmd /c $cmd
    if ($LASTEXITCODE -ne 0) {
        throw "MSVC build failed for $($t.Arch) (exit=$LASTEXITCODE)"
    }

    # Remove intermediate .lib/.exp from Assets output folder
    Remove-Item -ErrorAction SilentlyContinue (Join-Path $t.OutDir 'MultiFunPlayer.GameBridge.IL2CPP.lib')
    Remove-Item -ErrorAction SilentlyContinue (Join-Path $t.OutDir 'MultiFunPlayer.GameBridge.IL2CPP.exp')

    $fi = Get-Item $outDll
    Write-Host "  OK: $($fi.Name) ($($fi.Length) bytes)"
}

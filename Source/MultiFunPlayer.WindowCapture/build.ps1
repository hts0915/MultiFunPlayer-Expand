$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..\..")
$outDir = Join-Path $repoRoot "Source\MultiFunPlayer\Assets\GameBridge"
$outDll = Join-Path $outDir "MultiFunPlayer.WindowCapture.dll"
$srcCpp = Join-Path $scriptDir "wgc_capture.cpp"
$objDir = Join-Path $scriptDir "obj"
New-Item -ItemType Directory -Force -Path $objDir | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$vcvars = "D:\Application\Microsoft\VisualStudio\2022\Community\VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) {
    throw "未找到 vcvars64.bat: $vcvars"
}

$cmd = "call `"$vcvars`" >nul && cl.exe /nologo /LD /std:c++20 /EHsc /O2 /MT /utf-8 /Fo:`"$objDir\\`" `"$srcCpp`" /link /OUT:`"$outDll`" /IMPLIB:`"$objDir\wgc_capture.lib`" d3d11.lib dxgi.lib dwmapi.lib windowsapp.lib user32.lib"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) {
    throw "编译 MultiFunPlayer.WindowCapture.dll 失败 (exit=$LASTEXITCODE)"
}

Get-Item $outDll | Select-Object FullName, Length, LastWriteTime

[CmdletBinding()]
param(
    [string]$MfpDir = 'D:\Application\OSR6\MultiFunPlayer 中文增强版'
)
$ErrorActionPreference='Stop'
$root = Split-Path $PSScriptRoot
$MfpDir = (Resolve-Path -LiteralPath $MfpDir).Path
$hostDll = Join-Path $MfpDir 'MultiFunPlayer.dll'
if (!(Test-Path -LiteralPath $hostDll)) { throw "未找到宿主 $hostDll" }
function Assert-PlayerClosed {
    if (Get-Process -Name MultiFunPlayer -ErrorAction SilentlyContinue) { throw '请先关闭 MultiFunPlayer，不支持热重载。' }
}
Assert-PlayerClosed
$native = Join-Path $root 'vendor\libmpv-2.dll'
if (!(Test-Path $native) -or (Get-FileHash $native).Hash -ne '0CDEA144D82472C0FA7B74E6184D30CBEA123D2BCAD9F4F8DEC9BDED4FCCB62A') {
    throw '缺少已校验的 libmpv，请运行 scripts\download-libmpv.ps1'
}
$publish = Join-Path $root 'artifacts\publish'
$project = Join-Path $root 'src\DouyinPlayer.Core\DouyinPlayer.Core.csproj'
& dotnet publish $project -c Release -r win-x64 --no-self-contained "-p:MfpDir=$MfpDir" -p:UseSharedCompilation=false -o $publish
if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }
Assert-PlayerClosed
$plugins = Join-Path $MfpDir 'Plugins'
$dest = Join-Path $plugins 'DouyinPlayer'
$null = New-Item -ItemType Directory -Path "$dest\native" -Force
foreach ($folder in @($plugins,$dest,"$dest\native")) {
    if ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "插件目录包含重解析点，已停止部署 $folder" }
}
$extras = @(Get-ChildItem -LiteralPath $dest -File -Filter '*.dll' | Where-Object Name -ne 'DouyinPlayer.Core.dll')
if ($extras.Count) {
    $backup = Join-Path $root ("artifacts\old-dll-" + [guid]::NewGuid())
    $null = New-Item -ItemType Directory $backup
    foreach ($file in $extras) { Move-Item -LiteralPath $file.FullName -Destination $backup }
}
Copy-Item -LiteralPath "$publish\DouyinPlayer.Core.dll" -Destination $dest -Force
Copy-Item -LiteralPath $native -Destination "$dest\native" -Force
(Get-FileHash -LiteralPath $hostDll).Hash | Set-Content -LiteralPath "$dest\host-fingerprint.txt" -Encoding ascii
Copy-Item -LiteralPath "$root\src\DouyinPlayer.PluginEntry\DouyinPlayer.cs" -Destination $plugins -Force
Write-Host "部署完成 $dest"
Write-Host '请启动 MultiFunPlayer，在右侧播放器栏选择「抖音」标签，点击「打开播放器」。'




$ErrorActionPreference = 'Stop'
$vendor = Join-Path (Split-Path $PSScriptRoot) 'vendor'
$null = New-Item $vendor -ItemType Directory -Force
$url = 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z'
$hash = '9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5'
$archive = Join-Path $vendor 'mpv-dev.7z'
if (!(Test-Path $archive) -or (Get-FileHash $archive).Hash -ne $hash) {
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive
}
if ((Get-FileHash $archive).Hash -ne $hash) { throw 'libmpv archive SHA256 mismatch' }
if (Get-Command 7z.exe -ErrorAction SilentlyContinue) {
    & 7z.exe e $archive "-o$vendor" -y 'libmpv-2.dll'
} else {
    & tar.exe -xf $archive -C $vendor libmpv-2.dll
}
if ($LASTEXITCODE -or !(Test-Path "$vendor\libmpv-2.dll")) { throw 'Extraction failed. Install 7-Zip and retry.' }
(Get-FileHash "$vendor\libmpv-2.dll").Hash | Set-Content "$vendor\libmpv.sha256" -Encoding ascii
Write-Host "Verified and extracted libmpv to $vendor"

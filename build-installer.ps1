#Requires -Version 5.1
param(
    [string]$Version = '3.2.0',
    [string]$FileVersion = '3.2.0.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$launcher = Join-Path $root 'Basalt控制台.exe'

if (-not (Test-Path -LiteralPath $launcher)) {
    & (Join-Path $root 'build.ps1')
    if ($LASTEXITCODE -ne 0) { throw '启动器编译失败。' }
}

$candidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Inno Setup 7\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe')
)
$iscc = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) {
    $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1).Source
}
if (-not $iscc) {
    throw '找不到 Inno Setup 6/7 的 ISCC.exe。请先安装 Inno Setup，或把 ISCC.exe 加入 PATH。'
}

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$script = Join-Path $root 'installer\BasaltControlPanel.iss'

& $iscc "/DMyAppVersion=$Version" "/DMyAppFileVersion=$FileVersion" $script
if ($LASTEXITCODE -ne 0) {
    throw "安装包编译失败，退出码 $LASTEXITCODE"
}

$output = Join-Path $dist "BasaltControlPanel-Setup-$Version.exe"
if (-not (Test-Path -LiteralPath $output)) {
    throw "安装包没有生成：$output"
}
$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
$checksumLines = @("$hash  $(Split-Path -Leaf $output)")
$portable = Join-Path $dist "BasaltControlPanel-$Version-portable.exe"
if (Test-Path -LiteralPath $portable) {
    $portableHash = (Get-FileHash -LiteralPath $portable -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines += "$portableHash  $(Split-Path -Leaf $portable)"
}
$checksum = Join-Path $dist 'SHA256SUMS.txt'
$checksumLines | Set-Content -LiteralPath $checksum -Encoding ascii
Write-Host "已生成安装包：$output"
Write-Host "SHA-256：$hash"
if ($checksumLines.Count -gt 1) {
    Write-Host "已写入便携版校验值：$portable"
}
Write-Host "校验文件：$checksum"



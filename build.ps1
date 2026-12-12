$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw '找不到 .NET Framework 4.x 的 csc.exe，请安装 .NET Framework 4.8 后重试。'
}

# csc.exe writes intermediate files to TEMP. Some machines point TEMP at a
# read-only RAM disk (G:\Temp on the reference box), and the compiler then
# fails with "拒绝访问" while writing the output. Fall back to a local folder.
$probe = Join-Path ([IO.Path]::GetTempPath()) ('basalt-probe-' + [guid]::NewGuid().ToString('N'))
try {
    [IO.File]::WriteAllText($probe, 'x')
    Remove-Item -LiteralPath $probe -ErrorAction SilentlyContinue
} catch {
    $fallback = Join-Path $root '.tmp'
    New-Item -ItemType Directory -Force -Path $fallback | Out-Null
    $env:TEMP = $fallback
    $env:TMP = $fallback
    Write-Host ('TEMP 不可写，已改用：' + $fallback)
}

$out = Join-Path $root 'Basalt控制台.exe'
$icon = Join-Path $root 'assets\Basalt512.ico'
$manifest = Join-Path $root 'src\BasaltControlPanel.manifest'
$windowIcon = Join-Path $root 'assets\basalt_icon_256.png'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' |
    Sort-Object Name |
    ForEach-Object { $_.FullName })

$args = @(
    '/nologo'
    '/target:winexe'
    '/optimize+'
    '/codepage:65001'
    ('/out:' + $out)
    ('/win32icon:' + $icon)
    ('/win32manifest:' + $manifest)
    ('/resource:' + $windowIcon + ',BasaltLauncher.icon.png')
    '/r:System.Web.Extensions.dll'
    '/r:System.Management.dll'
    '/r:System.Security.dll'
    '/r:System.Drawing.dll'
    '/r:System.Windows.Forms.dll'
    '/r:System.IO.Compression.dll'
    '/r:System.IO.Compression.FileSystem.dll'
)
$args += $sources

& $csc $args
if ($LASTEXITCODE -ne 0) {
    throw ('编译失败，退出码 ' + $LASTEXITCODE)
}

Write-Host ('已生成：' + $out)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
# The Cherry Studio runtime checks run against the committed mini database.
$env:CHERRY_TEST_FIXTURE = Join-Path $PSScriptRoot 'fixtures\cherrystudio-mini.sqlite'
$exe = Join-Path ([IO.Path]::GetTempPath()) ('basalt-check-' + [guid]::NewGuid().ToString('N') + '.exe')
$sources = (Get-ChildItem (Join-Path $root 'src') -Filter '*.cs').FullName
try {
    $buildLog = Join-Path ([IO.Path]::GetTempPath()) ('basalt-build-' + [guid]::NewGuid().ToString('N') + '.log')
    & $csc /nologo /codepage:65001 /main:RuntimeChecks /debug+ "/out:$exe" /r:System.Drawing.dll /r:System.Management.dll /r:System.Security.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll $sources (Join-Path $PSScriptRoot 'RuntimeChecks.cs') *> $buildLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $buildLog
        throw 'Test build failed'
    }
    if ($args.Count -gt 0) {
        # Forward to the harness modes (inspect/configs/launch) instead of the
        # full suite, e.g.  .\tests\check.ps1 launch D:\Basalt basalt_config.json D:\Basalt\models\x.basalt
        & $exe @args
        exit $LASTEXITCODE
    }
    # Capture stdout+stderr through a .NET Process so a non-zero exit or a
    # crash stack trace never gets swallowed by PowerShell's NativeCommandError
    # wrapper, and the log file is not held open between runs.
    $log = Join-Path ([IO.Path]::GetTempPath()) ('basalt-check-' + [guid]::NewGuid().ToString('N') + '.log')
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    $stdout = $outTask.Result
    $stderr = $errTask.Result
    $proc.WaitForExit()
    Set-Content -LiteralPath $log -Value ($stdout + "`n=== STDERR ===`n" + $stderr) -Encoding utf8
    [Console]::Out.WriteLine($stdout)
    if ($stderr) { [Console]::Out.WriteLine('=== STDERR ==='); [Console]::Out.WriteLine($stderr) }
    [Console]::Out.WriteLine("RUN_EXIT=$($proc.ExitCode)")
    if ($proc.ExitCode -ne 0) { throw 'Runtime checks failed' }
} finally {
    if (Test-Path -LiteralPath $exe) {
        if ($env:BASALT_KEEP_TEST_EXE) {
            Copy-Item -LiteralPath $exe -Destination (Join-Path ([IO.Path]::GetTempPath()) 'basalt-check-keep.exe') -Force
        } else {
            Remove-Item -LiteralPath $exe
        }
    }
}

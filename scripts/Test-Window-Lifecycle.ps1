param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\Clip-Windows-lifecycle'),
    [switch]$SkipPublish,
    [switch]$RealTimeout,
    [switch]$MeasureMemory
)
$ErrorActionPreference = 'Stop'
if (-not $SkipPublish) { & (Join-Path $PSScriptRoot 'Publish-Windows.ps1') -OutputDirectory $OutputDirectory }
$directory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$executable = Join-Path $directory 'Clipboard.App.exe'
$checks = [ordered]@{
    smoke = @('--smoke-test')
    settings = @('--smoke-test', '--settings-memory-test', '--settings-memory-natural')
    transfers = @('--smoke-test', '--file-transfer-test')
    lifecycle = @('--smoke-test', '--lifecycle-test')
}
if ($RealTimeout) { $checks.lifecycle += '--lifecycle-real-timeout' }
foreach ($name in $checks.Keys) {
    $result = Join-Path $directory 'smoke-result.json'
    if (Test-Path -LiteralPath $result) { Remove-Item -LiteralPath $result }
    $process = Start-Process -FilePath $executable -ArgumentList $checks[$name] -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(180000)) {
        Stop-Process -Id $process.Id
        throw "$name timed out in its isolated process"
    }
    if ($process.ExitCode -ne 0) { throw "$name exited abnormally (exit $($process.ExitCode))" }
    if (-not (Test-Path -LiteralPath $result)) { throw "$name exited without a result (exit $($process.ExitCode))" }
    Copy-Item -LiteralPath $result -Destination (Join-Path $directory "$name-check.json") -Force
    $record = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if ($record.passed -ne $true) { throw "$name failed: $($record.error)" }
    Write-Output "PASS $name"
}
if ($MeasureMemory) {
    # The first performance-provider query can take several seconds. Warm it before
    # launching the measured app so its background-only startup phase is sampled.
    Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess = $PID" | Out-Null
    $process = Start-Process -FilePath $executable -ArgumentList '--smoke-test', '--lifecycle-memory-test' -WindowStyle Hidden -PassThru
    $samples = Join-Path $directory "memory-samples-$($process.Id)"
    try {
        & (Join-Path $PSScriptRoot 'Measure-Memory.ps1') -TargetProcessId $process.Id -OutputDirectory $samples -DurationSeconds 150 -IntervalSeconds 1
        if (-not $process.HasExited -and -not $process.WaitForExit(10000)) { throw 'Memory diagnostic timed out' }
        if (-not (Test-Path -LiteralPath (Join-Path $samples 'result.json'))) { throw 'Memory diagnostic did not finish' }
        Write-Output "PASS natural memory measurement: $samples"
    } finally {
        if (-not $process.HasExited) { Stop-Process -Id $process.Id }
    }
}

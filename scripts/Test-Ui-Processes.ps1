param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\Clip-Windows-processes'),
    [switch]$SkipPublish,
    [switch]$RealTimeout,
    [switch]$MeasureMemory,
    [switch]$TraceStartup
)
$ErrorActionPreference = 'Stop'
if (-not $SkipPublish) { & (Join-Path $PSScriptRoot 'Publish-Windows.ps1') -OutputDirectory $OutputDirectory }
$directory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$result = Join-Path $directory 'process-lifecycle-result.json'
$smokeResult = Join-Path $directory 'smoke-result.json'
foreach ($file in @($result, $smokeResult)) {
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
}
$arguments = @('--smoke-test', '--process-lifecycle-test')
if ($RealTimeout) { $arguments += '--process-real-timeout' }
$sampler = $null
$previousMeasureDirectory = $env:CLIP_PROCESS_MEASURE_DIR
$previousStartupTrace = $env:CLIP_UI_STARTUP_TRACE
if ($TraceStartup) {
    $env:CLIP_UI_STARTUP_TRACE = Join-Path $directory ("startup-traces-" + [DateTime]::Now.ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $env:CLIP_UI_STARTUP_TRACE -Force | Out-Null
}
if ($MeasureMemory) {
    Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess = $PID" | Out-Null
    $env:CLIP_PROCESS_MEASURE_DIR = Join-Path $directory ("memory-processes-" + [DateTime]::Now.ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $env:CLIP_PROCESS_MEASURE_DIR -Force | Out-Null
}
$process = Start-Process -FilePath (Join-Path $directory 'Clipboard.App.exe') -ArgumentList $arguments -WindowStyle Hidden -PassThru
try {
    if ($MeasureMemory) {
        $sampler = Start-Job -ScriptBlock {
            param($script, $targetId, $output)
            & $script -TargetProcessId $targetId -OutputDirectory $output -DurationSeconds 240 -IntervalSeconds 1
        } -ArgumentList (Join-Path $PSScriptRoot 'Measure-Memory.ps1'), $process.Id, $env:CLIP_PROCESS_MEASURE_DIR
    }
    if (-not $process.WaitForExit(240000)) { throw 'UI process lifecycle check timed out' }
    if ($process.ExitCode -ne 0) { throw "Lifecycle check exited with $($process.ExitCode)" }
    if (-not (Test-Path -LiteralPath $result)) {
        $errorRecord = if (Test-Path -LiteralPath $smokeResult) { Get-Content -LiteralPath $smokeResult -Raw } else { 'No result' }
        throw "Lifecycle check failed: $errorRecord"
    }
    $record = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    if (-not $record.Passed) { throw 'Lifecycle check did not pass' }
    Write-Output "PASS UI processes: $($record.Children) rebuilds, real timeout=$($record.RealTimeout), crash recovery=$($record.CrashRecovery), parent cleanup=$($record.ParentExitCleanup)"
    Write-Output "Measurements: $result"
} finally {
    if (-not $process.HasExited) {
        # Only terminate the isolated test we started and its owned children.
        & taskkill.exe /PID $process.Id /T /F | Out-Null
    }
    if ($sampler) { $sampler | Wait-Job | Receive-Job; $sampler | Remove-Job }
    $env:CLIP_PROCESS_MEASURE_DIR = $previousMeasureDirectory
    $env:CLIP_UI_STARTUP_TRACE = $previousStartupTrace
    $process.Dispose()
}

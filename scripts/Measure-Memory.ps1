param(
    [Parameter(Mandatory = $true)][int]$TargetProcessId,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [ValidateRange(1, 86400)][int]$DurationSeconds = 1200,
    [ValidateRange(1, 60)][int]$IntervalSeconds = 2
)

# External counters only: does not trim working sets, force GC or read clipboard contents.
# Write the current scenario to phase.txt while sampling; CSV rows retain that label.
$ErrorActionPreference = 'Stop'
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$phasePath = Join-Path $outputRoot 'phase.txt'
$stopPath = Join-Path $outputRoot 'stop.request'
$csvPath = Join-Path $outputRoot 'samples.csv'
if (Test-Path -LiteralPath $csvPath) { throw "Samples already exist: $csvPath" }
$target = Get-Process -Id $TargetProcessId
$started = $target.StartTime.ToUniversalTime()
$metadata = [ordered]@{
    SchemaVersion = 1
    TargetProcessId = $TargetProcessId
    ProcessStartUtc = $started.ToString('o')
    ExecutablePath = $target.Path
    ExecutableSha256 = (Get-FileHash -LiteralPath $target.Path).Hash
    SamplingStartUtc = [DateTime]::UtcNow.ToString('o')
    IntervalSeconds = $IntervalSeconds
    LogicalProcessors = [Environment]::ProcessorCount
    OS = Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber, TotalVisibleMemorySize, FreePhysicalMemory
    CPU = Get-CimInstance Win32_Processor | Select-Object Name, NumberOfLogicalProcessors
    GitHead = (& git rev-parse HEAD)
    GitStatus = @(& git status --short)
    SamplerSha256 = (Get-FileHash -LiteralPath $PSCommandPath).Hash
    Metrics = @{
        WorkingSetBytes = 'Process.WorkingSet64: resident private + shared pages'
        PrivateWorkingSetBytes = 'Win32_PerfRawData_PerfProc_Process.WorkingSetPrivate: resident private pages'
        PrivateBytes = 'Process.PrivateMemorySize64: private committed memory, not total virtual address space'
        CpuMilliseconds = 'Process.TotalProcessorTime: cumulative CPU across all threads'
        PeakWorkingSetBytes = 'Process.PeakWorkingSet64: process lifetime high-water mark'
    }
}
$metadata | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $outputRoot 'metadata.json') -Encoding utf8
$timer = [Diagnostics.Stopwatch]::StartNew()
$sampleCount = 0
$lastPhase = 'unlabeled'
try {
    while ($timer.Elapsed.TotalSeconds -lt $DurationSeconds -and !(Test-Path -LiteralPath $stopPath)) {
        $target.Refresh()
        if ($target.HasExited) { break }
        if ($target.StartTime.ToUniversalTime() -ne $started) { throw 'Process identity changed' }
        $counterStarted = [Diagnostics.Stopwatch]::StartNew()
        $raw = Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess = $TargetProcessId"
        $phase = if (Test-Path -LiteralPath $phasePath) { (Get-Content -LiteralPath $phasePath -Raw).Trim() } else { 'unlabeled' }
        if ([string]::IsNullOrWhiteSpace($phase)) { $phase = $lastPhase }
        $lastPhase = $phase
        $target.Refresh()
        [pscustomobject][ordered]@{
            TimestampUtc = [DateTime]::UtcNow.ToString('o')
            ElapsedSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 3)
            Phase = $phase
            ProcessId = $TargetProcessId
            WorkingSetBytes = $target.WorkingSet64
            PrivateWorkingSetBytes = if ($null -ne $raw) { $raw.WorkingSetPrivate } else { $null }
            PrivateBytes = $target.PrivateMemorySize64
            PeakWorkingSetBytes = $target.PeakWorkingSet64
            CpuMilliseconds = $target.TotalProcessorTime.TotalMilliseconds
            Handles = $target.HandleCount
            Threads = $target.Threads.Count
            CounterReadMilliseconds = $counterStarted.ElapsedMilliseconds
        } | Export-Csv -LiteralPath $csvPath -Append -NoTypeInformation -Encoding utf8
        $sampleCount++
        Start-Sleep -Seconds $IntervalSeconds
    }
}
finally {
    [ordered]@{ SamplingEndUtc = [DateTime]::UtcNow.ToString('o'); Samples = $sampleCount; ElapsedSeconds = $timer.Elapsed.TotalSeconds } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $outputRoot 'completion.json') -Encoding utf8
    $target.Dispose()
}
Write-Output "Collected $sampleCount samples: $csvPath"

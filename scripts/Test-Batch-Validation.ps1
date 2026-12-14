param(
    [string]$OutputDirectory = 'artifacts/lan-file-transfer-v2-validation',
    [switch]$ReuseData,
    [switch]$SkipWindows,
    [switch]$KeepData
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$output = if ([IO.Path]::IsPathRooted($OutputDirectory)) { [IO.Path]::GetFullPath($OutputDirectory) } else { [IO.Path]::GetFullPath((Join-Path $repo $OutputDirectory)) }
$data = Join-Path $output 'data'
$fixture = Join-Path $output 'interop.json'
$dotnet = Join-Path $repo '.tools/dotnet/dotnet.exe'
$project = Join-Path $repo 'tests/Clipboard.SelfTest'
$dll = Join-Path $project 'bin/Debug/net8.0-windows10.0.19041.0/Clipboard.SelfTest.dll'
$process = $null
$oldFixture = $env:CLIP_INTEROP_FIXTURE
$oldJava = $env:JAVA_HOME; $oldSdk = $env:ANDROID_HOME; $oldGradle = $env:GRADLE_USER_HOME
New-Item -ItemType Directory -Force -Path $output | Out-Null
try {
    & $dotnet build $project --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Validation harness build failed' }
    if (-not $ReuseData -or -not (Test-Path -LiteralPath (Join-Path $data 'catalog.json'))) {
        & $dotnet $dll --batch-datasets $data
        if ($LASTEXITCODE -ne 0) { throw 'Dataset generation failed' }
    }
    Copy-Item -LiteralPath (Join-Path $data 'catalog.json') -Destination (Join-Path $output 'datasets.json') -Force
    if (-not $SkipWindows) {
        & $dotnet $dll --batch-validation $data (Join-Path $output 'windows.json')
        if ($LASTEXITCODE -ne 0) { throw 'Windows batch validation failed' }
    }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture }
    $process = Start-Process -FilePath $dotnet -ArgumentList @(('"' + $dll + '"'), '--batch-validation-server', ('"' + $fixture + '"'), ('"' + $data + '"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $output 'server.log') -RedirectStandardError (Join-Path $output 'server.error.log')
    for ($attempt=0; $attempt -lt 300 -and -not (Test-Path -LiteralPath $fixture); $attempt++) { Start-Sleep -Milliseconds 100 }
    if (-not (Test-Path -LiteralPath $fixture)) { throw 'Isolated validation server did not become ready' }
    [ordered]@{
        date = (Get-Date -Format 'yyyy-MM-dd')
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        sdk = (& $dotnet --version)
        java = (& 'D:/Java/Zulu/bin/java.exe' -version 2>&1 | Out-String).Trim()
        network = '127.0.0.1 HTTPS TLS; no physical LAN'
        codeVersion = (git -C $repo rev-parse HEAD)
    } | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $output 'environment.json')
    $env:CLIP_INTEROP_FIXTURE = $fixture
    $env:JAVA_HOME = 'D:\Java\Zulu'; $env:ANDROID_HOME = 'D:\Java\Android\Sdk'; $env:GRADLE_USER_HOME = 'D:\Java\Android\Gradle'
    & (Join-Path $repo 'apps/android/gradlew.bat') -p (Join-Path $repo 'apps/android') ':app:testDebugUnitTest' '--tests' 'com.clipboard.clip.BatchValidationInteropTest' --max-workers=4 --console=plain
    if ($LASTEXITCODE -ne 0) { throw 'Cross-language large batch validation failed' }
    $result = [xml](Get-Content -LiteralPath (Join-Path $repo 'apps/android/app/build/test-results/testDebugUnitTest/TEST-com.clipboard.clip.BatchValidationInteropTest.xml') -Raw)
    if ([int]$result.testsuite.tests -ne 1 -or [int]$result.testsuite.skipped -ne 0 -or [int]$result.testsuite.failures -ne 0) { throw 'Stage 5 interop was skipped or failed' }
    Copy-Item -LiteralPath (Join-Path $repo 'apps/android/app/build/test-results/testDebugUnitTest/TEST-com.clipboard.clip.BatchValidationInteropTest.xml') -Destination (Join-Path $output 'interop-test.xml') -Force
    & python (Join-Path $PSScriptRoot 'Summarize-Batch-Validation.py') $output
    if ($LASTEXITCODE -ne 0) { throw 'Batch evidence verification failed' }
    Write-Output "Batch validation evidence: $output"
} finally {
    $env:CLIP_INTEROP_FIXTURE = $oldFixture
    $env:JAVA_HOME = $oldJava; $env:ANDROID_HOME = $oldSdk; $env:GRADLE_USER_HOME = $oldGradle
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id }
    if (-not $KeepData) {
        $resolvedData = [IO.Path]::GetFullPath($data)
        if ($resolvedData -ne [IO.Path]::GetFullPath((Join-Path $output 'data')) -or -not $resolvedData.StartsWith($output + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected validation data path' }
        if (Test-Path -LiteralPath $resolvedData) { Remove-Item -LiteralPath $resolvedData -Recurse -Force }
    }
}

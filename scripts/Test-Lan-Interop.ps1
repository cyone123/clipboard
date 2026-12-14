param([switch]$AllTests)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$dotnet = Join-Path $repo '.tools/dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet).Source }
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('clip-lan-interop-' + [guid]::NewGuid().ToString('N') + '.json')
$process = $null
$oldFixture = $env:CLIP_INTEROP_FIXTURE
$oldJava = $env:JAVA_HOME; $oldSdk = $env:ANDROID_HOME; $oldGradle = $env:GRADLE_USER_HOME
try {
    & $dotnet build (Join-Path $repo 'tests/Clipboard.Lan.Tests') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Interop server build failed' }
    $dll = Join-Path $repo 'tests/Clipboard.Lan.Tests/bin/Debug/net8.0/Clipboard.Lan.Tests.dll'
    $process = Start-Process -FilePath $dotnet -ArgumentList @(('"' + $dll + '"'), '--interop-server', ('"' + $fixture + '"')) -WindowStyle Hidden -PassThru
    for ($attempt = 0; $attempt -lt 100 -and -not (Test-Path -LiteralPath $fixture); $attempt++) { Start-Sleep -Milliseconds 100 }
    if (-not (Test-Path -LiteralPath $fixture)) { throw 'Isolated interop server did not become ready' }
    $env:CLIP_INTEROP_FIXTURE = $fixture
    $env:JAVA_HOME = 'D:\Java\Zulu'; $env:ANDROID_HOME = 'D:\Java\Android\Sdk'; $env:GRADLE_USER_HOME = 'D:\Java\Android\Gradle'
    $tasks = @(':app:testDebugUnitTest')
    if (-not $AllTests) { $tasks += @('--tests', 'com.clipboard.clip.LanInteropTest') }
    & (Join-Path $repo 'apps/android/gradlew.bat') -p (Join-Path $repo 'apps/android') @tasks --max-workers=4 --console=plain
    if ($LASTEXITCODE -ne 0) { throw 'Cross-language LAN interop failed' }
    $report = Join-Path $repo 'apps/android/app/build/test-results/testDebugUnitTest/TEST-com.clipboard.clip.LanInteropTest.xml'
    $result = [xml](Get-Content -LiteralPath $report -Raw)
    if ([int]$result.testsuite.tests -lt 1 -or [int]$result.testsuite.failures -ne 0 -or
        [int]$result.testsuite.errors -ne 0 -or [int]$result.testsuite.skipped -ne 0) { throw 'LAN interop was skipped or failed' }
    $evidence = Join-Path $repo 'artifacts/Clip-Lan-Interop'
    New-Item -ItemType Directory -Force -Path $evidence | Out-Null
    Copy-Item -LiteralPath $report -Destination (Join-Path $evidence 'LanInteropTest.xml') -Force
} finally {
    $env:CLIP_INTEROP_FIXTURE = $oldFixture
    $env:JAVA_HOME = $oldJava; $env:ANDROID_HOME = $oldSdk; $env:GRADLE_USER_HOME = $oldGradle
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id }
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture }
    if (Test-Path -LiteralPath ($fixture + '.upload')) { Remove-Item -LiteralPath ($fixture + '.upload') }
    $batchOutput = [IO.Path]::GetFullPath($fixture + '.v2')
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (-not $batchOutput.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($batchOutput) -notlike 'clip-lan-interop-*.json.v2') { throw 'Unexpected interop output path' }
    if (Test-Path -LiteralPath $batchOutput) { Remove-Item -LiteralPath $batchOutput -Recurse -Force }
}

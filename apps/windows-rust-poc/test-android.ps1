$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$fixture = Join-Path ([IO.Path]::GetTempPath()) ("clip-rust-" + [guid]::NewGuid().ToString('N') + ".json")
$old = $env:CLIP_INTEROP_FIXTURE
$java = $env:JAVA_HOME
$sdk = $env:ANDROID_HOME
$gradle = $env:GRADLE_USER_HOME
try {
    $env:CLIP_INTEROP_FIXTURE = $fixture
    $env:JAVA_HOME = 'D:\Java\Zulu'
    $env:ANDROID_HOME = 'D:\Java\Android\Sdk'
    $env:GRADLE_USER_HOME = 'D:\Java\Android\Gradle'
    $line = & .\build.cmd test-binary | Where-Object { $_ -match '"executable":".+\.exe"' } | Select-Object -Last 1
    if ($LASTEXITCODE -ne 0) { throw 'Build the prototype with build.cmd verify first' }
    $test = Start-Process -FilePath ($line | ConvertFrom-Json).executable -ArgumentList @('--ignored','--exact','lan::tests::android_fixture') -WindowStyle Hidden -PassThru
    for ($i=0; $i -lt 100 -and !(Test-Path $fixture); $i++) { Start-Sleep -Milliseconds 100 }
    if (!(Test-Path $fixture)) { throw 'Rust LAN test host failed' }
    & ../android/gradlew.bat -p ../android :app:testDebugUnitTest --tests com.clipboard.clip.RustLanInteropTest --max-workers=4 --console=plain
    if ($LASTEXITCODE -ne 0) { throw 'Rust Android interop failed' }
    $report = [xml](Get-Content ../android/app/build/test-results/testDebugUnitTest/TEST-com.clipboard.clip.RustLanInteropTest.xml -Raw)
    if ($report.testsuite.tests -ne '1' -or $report.testsuite.skipped -ne '0') { throw 'Android test skipped' }
} finally {
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture }
    if ($test -and !$test.WaitForExit(3000)) { $test.Kill() }
    $env:CLIP_INTEROP_FIXTURE = $old
    $env:JAVA_HOME = $java
    $env:ANDROID_HOME = $sdk
    $env:GRADLE_USER_HOME = $gradle
    Pop-Location
}

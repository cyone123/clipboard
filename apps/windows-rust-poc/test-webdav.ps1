# The existing test host is only used for isolated cross-language protocol checks.
$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
$fixture=Join-Path $env:TEMP ("clip-rust-dav-"+[guid]::NewGuid().ToString('N')+".json")
$server=$null
$old=$env:CLIP_DAV_FIXTURE,$env:JAVA_HOME,$env:ANDROID_HOME,$env:GRADLE_USER_HOME
try {
    $line = & .\build.cmd test-binary | Where-Object { $_ -match '"executable":".+\.exe"' } | Select-Object -Last 1
    if ($LASTEXITCODE -ne 0) { throw 'Rust test build failed' }
    $test=($line | ConvertFrom-Json).executable
    $dll='../../tests/Clipboard.Lan.Tests/bin/Debug/net8.0/Clipboard.Lan.Tests.dll'
    if (!(Test-Path $dll)) {
        & dotnet build ../../tests/Clipboard.Lan.Tests --nologo
        if ($LASTEXITCODE -ne 0) {throw 'Fixture build failed'}
    }
    $server=Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList @($dll,'--dav-server',('"'+$fixture+'"')) -WindowStyle Hidden -PassThru
    for ($i=0; $i -lt 100 -and !(Test-Path $fixture); $i++) {Start-Sleep -Milliseconds 100}
    if (!(Test-Path $fixture)) {throw 'WebDAV fixture failed'}
    $env:CLIP_DAV_FIXTURE=$fixture
    $env:JAVA_HOME='D:\Java\Zulu'
    $env:ANDROID_HOME='D:\Java\Android\Sdk'
    $env:GRADLE_USER_HOME='D:\Java\Android\Gradle'
    & ../android/gradlew.bat -p ../android :app:testDebugUnitTest --tests com.clipboard.clip.DavEngineTest.realTlsTwoAndroidStoresConverge --max-workers=4 --console=plain
    if ($LASTEXITCODE -ne 0) {throw 'Android fixture failed'}
    $report=[xml](Get-Content ../android/app/build/test-results/testDebugUnitTest/TEST-com.clipboard.clip.DavEngineTest.xml -Raw)
    if ($report.testsuite.tests -ne '1' -or $report.testsuite.skipped -ne '0') {throw 'Android fixture skipped'}
    $result = & $test --ignored --exact dav::engine::tests::interop --nocapture | Out-String
    Write-Output $result
    if ($LASTEXITCODE -ne 0 -or $result -notmatch '1 passed') {throw 'WebDAV interop failed'}
} finally {
    if ($server -and !$server.HasExited) {$server.Kill()}
    foreach ($file in @($fixture,($fixture+'.verified'))) {
        if (Test-Path -LiteralPath $file) {Remove-Item -LiteralPath $file}
    }
    $env:CLIP_DAV_FIXTURE,$env:JAVA_HOME,$env:ANDROID_HOME,$env:GRADLE_USER_HOME=$old
    Pop-Location
}

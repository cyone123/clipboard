param([switch]$AllTests)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
$dotnet=Join-Path $repo '.tools/dotnet/dotnet.exe'
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('clip-dav-'+[guid]::NewGuid().ToString('N')+'.json')
$process=$null; $oldFixture=$env:CLIP_DAV_FIXTURE; $oldJava=$env:JAVA_HOME; $oldSdk=$env:ANDROID_HOME; $oldGradle=$env:GRADLE_USER_HOME
try {
    & $dotnet build (Join-Path $repo 'tests/Clipboard.Lan.Tests') --nologo
    if($LASTEXITCODE -ne 0){throw 'WebDAV host build failed'}
    $dll=Join-Path $repo 'tests/Clipboard.Lan.Tests/bin/Debug/net8.0/Clipboard.Lan.Tests.dll'
    $process=Start-Process -FilePath $dotnet -ArgumentList @(('"'+$dll+'"'),'--dav-server',('"'+$fixture+'"')) -WindowStyle Hidden -PassThru
    for($attempt=0;$attempt -lt 100 -and -not(Test-Path -LiteralPath $fixture);$attempt++){Start-Sleep -Milliseconds 100}
    if(-not(Test-Path -LiteralPath $fixture)){throw 'WebDAV host did not start'}
    $env:CLIP_DAV_FIXTURE=$fixture; $env:JAVA_HOME='D:\Java\Zulu'; $env:ANDROID_HOME='D:\Java\Android\Sdk'; $env:GRADLE_USER_HOME='D:\Java\Android\Gradle'
    if($AllTests) { & (Join-Path $PSScriptRoot 'Test-Lan-Interop.ps1') -AllTests }
    else { & (Join-Path $repo 'apps/android/gradlew.bat') -p (Join-Path $repo 'apps/android') :app:testDebugUnitTest --tests 'com.clipboard.clip.Dav*' --max-workers=4 --console=plain }
    if($LASTEXITCODE -ne 0){throw 'WebDAV Android TLS checks failed'}
    for($attempt=0;$attempt -lt 50 -and -not(Test-Path -LiteralPath ($fixture+'.verified'));$attempt++){Start-Sleep -Milliseconds 100}
    if(-not(Test-Path -LiteralPath ($fixture+'.verified'))){throw 'Dotnet did not verify Android journal and payload'}
    Write-Output 'Bidirectional .NET/Android WebDAV journal and UTF8 payload verified.'
} finally {
    $env:CLIP_DAV_FIXTURE=$oldFixture; $env:JAVA_HOME=$oldJava; $env:ANDROID_HOME=$oldSdk; $env:GRADLE_USER_HOME=$oldGradle
    if($process -and -not $process.HasExited){Stop-Process -Id $process.Id}
    if(Test-Path -LiteralPath $fixture){Remove-Item -LiteralPath $fixture}
    if(Test-Path -LiteralPath ($fixture+'.verified')){Remove-Item -LiteralPath ($fixture+'.verified')}
}

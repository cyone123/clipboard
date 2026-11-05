param([switch]$Verify, [switch]$RefreshLocks)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$android = Join-Path $repo 'apps/android'
$oldJava = $env:JAVA_HOME
$oldSdk = $env:ANDROID_HOME
$oldGradle = $env:GRADLE_USER_HOME
try {
    if (-not $env:ANDROID_HOME) { $env:ANDROID_HOME = 'D:\Java\Android\Sdk' }
    if (-not $env:GRADLE_USER_HOME) { $env:GRADLE_USER_HOME = 'D:\Java\Android\Gradle' }
    if (-not $env:JAVA_HOME) { $env:JAVA_HOME = 'D:\Java\Zulu' }
    $tasks = @(':app:assembleDebug')
    if ($Verify) { $tasks += @(':app:testDebugUnitTest', ':app:lintDebug') }
    if ($RefreshLocks) { $tasks += '--write-locks' }
    & (Join-Path $android 'gradlew.bat') -p $android @tasks --max-workers=4 --console=plain
    if ($LASTEXITCODE -ne 0) { throw "Android build failed ($LASTEXITCODE)" }
    $output = Join-Path $repo 'artifacts/Clip-Android'
    New-Item -ItemType Directory -Force $output | Out-Null
    $apk = Join-Path $output 'Clip-debug.apk'
    Copy-Item -LiteralPath (Join-Path $android 'app/build/outputs/apk/debug/app-debug.apk') -Destination $apk -Force
    (Get-FileHash -LiteralPath $apk -Algorithm SHA256).Hash.ToLowerInvariant() | Set-Content (Join-Path $output 'Clip-debug.apk.sha256')
    Copy-Item -LiteralPath (Join-Path $android 'app/build/outputs/apk/debug/output-metadata.json') -Destination $output -Force
    Write-Output "APK: $apk"
} finally {
    $env:JAVA_HOME = $oldJava
    $env:ANDROID_HOME = $oldSdk
    $env:GRADLE_USER_HOME = $oldGradle
}

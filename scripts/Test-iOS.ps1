# Run the shared Swift tests from a Windows PowerShell session without changing the installed toolchain.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$package = Join-Path $root 'apps\ios'
$swiftBin = Split-Path (Get-Command swiftc.exe).Source
$runner = Join-Path $swiftBin 'swift-test.exe'
$oldPath, $oldInclude, $oldLib, $oldSwift = $env:Path, $env:INCLUDE, $env:LIB, $env:SWIFT_EXEC
try {
    if (!$env:INCLUDE -or !$env:LIB) {
        $vc = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Tools\MSVC\*" -Directory |
            Sort-Object Name -Descending | Select-Object -First 1
        $kit = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
        $sdk = Get-ChildItem "$kit\Include\*" -Directory | Sort-Object Name -Descending | Select-Object -First 1
        if (!$vc -or !$sdk) { throw 'Run from a VS x64 developer shell with the Windows SDK installed.' }
        $vc = $vc.FullName
        $inc = $sdk.FullName
        $lib = "$kit\Lib\$($sdk.Name)"
        $env:INCLUDE = "$vc\include;$inc\ucrt;$inc\um;$inc\shared;$inc\winrt"
        $env:LIB = "$vc\lib\x64;$lib\ucrt\x64;$lib\um\x64"
        $env:Path = "$vc\bin\Hostx64\x64;$env:Path"
    }

    # Swift 6.4.4 for Windows can omit two side-by-side assemblies required by swift-test.
    if (!(Test-Path "$swiftBin\FoundationXML\FoundationXML.dll") -and
        ((& swiftc.exe --version) -match 'Swift version 6\.4\.4 ')) {
        $local = Join-Path $root '.tools\ios-tests\usr'
        $bin = New-Item -ItemType Directory -Force "$local\bin"
        $runtime = $env:Path.Split(';') | Where-Object { $_ -and (Test-Path "$_\FoundationXML.dll") } | Select-Object -First 1
        Copy-Item $runner $bin -Force
        foreach ($folder in Get-ChildItem $swiftBin -Directory) {
            if (!(Test-Path "$bin\$($folder.Name)")) { Copy-Item $folder.FullName $bin -Recurse }
        }
        foreach ($name in 'FoundationXML', 'swiftRegexBuilder') {
            $dir = New-Item -ItemType Directory -Force "$bin\$name"
            Copy-Item "$runtime\$name.dll" $dir -Force
        }
        Set-Content "$bin\swiftRegexBuilder\swiftRegexBuilder.manifest" -Encoding UTF8 -Value '<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0"><assemblyIdentity type="win32" name="swiftRegexBuilder" version="6.4.4.0" processorArchitecture="amd64"/><file name="swiftRegexBuilder.dll"/></assembly>'
        $pm = New-Item -ItemType Directory -Force "$local\lib\swift\pm"
        if (!(Test-Path "$pm\ManifestAPI")) { Copy-Item "$swiftBin\..\lib\swift\pm\ManifestAPI" $pm -Recurse }
        $env:SWIFT_EXEC = "$swiftBin\swiftc.exe"
        & "$bin\swift-test.exe" --build-system native --package-path $package
    } else {
        & $runner --package-path $package
    }
    if ($LASTEXITCODE) { throw "Swift tests failed ($LASTEXITCODE)." }
} finally {
    $env:Path, $env:INCLUDE, $env:LIB, $env:SWIFT_EXEC = $oldPath, $oldInclude, $oldLib, $oldSwift
}

param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\Clip-Windows-x64'))
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\apps\windows\Clipboard.App\Clipboard.App.csproj'
$sdk = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnet = if (Test-Path "D:\CS\clipboard\.tools\dotnet\dotnet.exe") { "D:\CS\clipboard\.tools\dotnet\dotnet.exe" } elseif ($sdk) { $sdk.Source } else { throw '请先安装 .NET SDK 8.0.427。' }
& $dotnet publish $project -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\docs\windows-mvp-user-guide.md') -Destination (Join-Path $OutputDirectory '使用说明.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\docs\lan-user-guide.md') -Destination (Join-Path $OutputDirectory '局域网同步说明.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\docs\webdav-user-guide.md') -Destination (Join-Path $OutputDirectory 'WebDAV同步说明.md')
Write-Output "测试包：$([IO.Path]::GetFullPath($OutputDirectory))"

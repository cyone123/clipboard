@echo off
setlocal
cd /d "%~dp0"
if defined VSCMD_VER goto build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
if not exist "%VSWHERE%" goto fallback
for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
:fallback
if not defined VSROOT if exist "%ProgramFiles%\Microsoft Visual Studio\2022\Community\Common7\Tools\VsDevCmd.bat" set "VSROOT=%ProgramFiles%\Microsoft Visual Studio\2022\Community"
if not defined VSROOT goto missing
call "%VSROOT%\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 -no_logo
if errorlevel 1 exit /b 1
:build
set "CARGO_TARGET_DIR=%CD%\target"
dotnet restore sync -r win-x64 --locked-mode
if errorlevel 1 exit /b 1
dotnet build sync -r win-x64 --no-restore -o target\debug\sync
if errorlevel 1 exit /b 1
cargo +1.100.1 build --locked -j 6
if errorlevel 1 exit /b 1
if /i "%~1"=="verify" (
    target\debug\sync\Clip.Sync.exe --self-test
    if errorlevel 1 exit /b 1
    cargo +1.100.1 test --locked -j 6
    if errorlevel 1 exit /b 1
    target\debug\clip-poc.exe --smoke-test 2>target\smoke.log
    if errorlevel 1 (
        type target\smoke.log
        exit /b 1
    )
    findstr /B "PASS:" target\smoke.log >nul || exit /b 1
    type target\smoke.log
)
echo Built %CD%\target\debug\clip-poc.exe
exit /b 0
:missing
echo Install Visual Studio C++ x64 tools and the Windows SDK.
exit /b 1

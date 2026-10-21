@echo off
rem HotHA one-shot release script: publishes build lanes and compiles the Inno Setup
rem installer with the version from Directory.Build.props.
rem
rem DELIVERABLE = ONE setup EXE for ALL target OSes (user decision 2026-10-14):
rem   dist\HotHA-Setup-x.y.z.exe  packs the net48 lane (framework-dependent, AnyCPU).
rem   One package covers Server 2008 R2 SP1 ~ Server 2025 (newer OSes ship .NET Fx 4.8+;
rem   older ones get a precheck message pointing to the NDP48 offline installer).
rem
rem The net10 lane is still published to dist\agent|gui|cli (single-file EXEs) but is
rem DEV/LOCAL-E2E ONLY - the build/ e2e scripts reference dist\agent. It is NOT packed
rem into any installer, and no per-OS installer variants are produced anymore.
rem The net462 lane stays compilable in the csproj triple-target but is not published.
rem Single-file/self-contained flags live here (publish-time), NOT in the csproj files,
rem so the framework-dependent lane is not forced into single-file layout.
rem
rem Usage: build\publish-all.cmd
rem NOTE: kept English-only on purpose - cmd.exe parses batch files using the OEM code
rem       page (936 on zh-CN), so non-ASCII text here would render as mojibake.
setlocal EnableExtensions
cd /d "%~dp0.."

set "SINGLEFILE=-p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true"

echo [1/7] Cleaning dist ...
if exist dist rmdir /s /q dist
mkdir dist

echo [2/7] Publishing net10 lane: dev/local-e2e EXEs (NOT packed into installer) ...
dotnet publish src\Ha.Agent -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\agent
if errorlevel 1 goto :fail
dotnet publish src\Ha.Gui -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\gui
if errorlevel 1 goto :fail
dotnet publish src\Ha.Cli -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\cli
if errorlevel 1 goto :fail

echo [3/7] Publishing net48 lane: the ONLY lane packed into the installer ...
dotnet publish src\Ha.Agent -c Release -f net48 -o dist\legacy48\agent
if errorlevel 1 goto :fail
dotnet publish src\Ha.Gui -c Release -f net48 -o dist\legacy48\gui
if errorlevel 1 goto :fail
dotnet publish src\Ha.Cli -c Release -f net48 -o dist\legacy48\cli
if errorlevel 1 goto :fail

echo [4/7] Copying installer scripts ...
copy /y build\installer.iss dist\ >nul
copy /y build\ChineseSimplified.isl dist\ >nul

echo [5/7] Reading version from Directory.Build.props ...
rem Single source of truth for the version is Directory.Build.props (<Version> element).
rem PowerShell parses the XML explicitly as UTF-8 so Chinese comments cannot break it.
set "APPVER="
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "([xml](Get-Content -Raw -Encoding UTF8 'Directory.Build.props')).Project.PropertyGroup.Version"`) do set "APPVER=%%V"
if not defined APPVER goto :failver
rem No space before the pipe: cmd "echo" includes it in the output, so the
rem $-anchored regex below would never match and every build would hit :failver.
echo %APPVER%| findstr /r "^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
if errorlevel 1 goto :failver

echo [6/7] Locating Inno Setup compiler ...
rem Any Inno 6.x works: single net48 setup floor is 6.1sp1 (Server 2008 R2 SP1).
set "ISCC="
where iscc >nul 2>nul && set "ISCC=iscc"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
rem Per-user install (winget default scope for Inno Setup): %LOCALAPPDATA%\Programs\Inno Setup 6
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC goto :noiscc

echo [7/7] Compiling single all-OS installer (net48 lane, HotHA-Setup-%APPVER%.exe) ...
"%ISCC%" /DMyAppVersion=%APPVER% build\installer.iss
if errorlevel 1 goto :fail

echo.
echo Release complete - ONE deliverable for all target OSes:
echo   dist\HotHA-Setup-%APPVER%.exe        (net48 lane, needs .NET Fx 4.8+ on target)
echo   dist\agent\Ha.Agent.exe etc.         (net10 single-file, dev/local-e2e only)
exit /b 0

:noiscc
echo.
echo [ERROR] ISCC.exe (Inno Setup 6) not found in PATH or standard install locations.
echo         Binaries were published to dist\, but the setup EXE was NOT built.
echo         Install Inno Setup 6 from https://jrsoftware.org/isdl.php and re-run.
exit /b 1

:failver
echo.
echo [ERROR] Could not read a valid x.y.z version from Directory.Build.props (got "%APPVER%").
exit /b 1

:fail
echo.
echo Release FAILED (non-zero exit code from a previous step).
exit /b 1

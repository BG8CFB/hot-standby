@echo off
rem HotHA one-shot release script: publishes dist\ (Agent service EXE + GUI EXE + CLI)
rem and compiles the Inno Setup installer with the version from Directory.Build.props.
rem Usage: build\publish-all.cmd
rem NOTE: kept English-only on purpose - cmd.exe parses batch files using the OEM code
rem       page (936 on zh-CN), so non-ASCII text here would render as mojibake.
setlocal EnableExtensions
cd /d "%~dp0.."

echo [1/6] Cleaning dist ...
if exist dist rmdir /s /q dist
mkdir dist

echo [2/6] Publishing Ha.Agent (service) ...
dotnet publish src\Ha.Agent -c Release -r win-x64 -o dist\agent
if errorlevel 1 goto :fail

echo [3/6] Publishing Ha.Gui (console) ...
dotnet publish src\Ha.Gui -c Release -r win-x64 -o dist\gui
if errorlevel 1 goto :fail

echo [4/6] Publishing Ha.Cli (command line) ...
dotnet publish src\Ha.Cli -c Release -r win-x64 -o dist\cli
if errorlevel 1 goto :fail

echo [5/6] Copying installer script ...
copy /y build\installer.iss dist\ >nul

echo [6/6] Compiling installer (version from Directory.Build.props) ...
rem Single source of truth for the version is Directory.Build.props (<Version> element).
rem PowerShell parses the XML explicitly as UTF-8 so Chinese comments cannot break it.
set "APPVER="
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "([xml](Get-Content -Raw -Encoding UTF8 'Directory.Build.props')).Project.PropertyGroup.Version"`) do set "APPVER=%%V"
if not defined APPVER goto :failver
echo %APPVER% | findstr /r "^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
if errorlevel 1 goto :failver

set "ISCC="
where iscc >nul 2>nul && set "ISCC=iscc"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC goto :noiscc

echo Running: %ISCC% /DMyAppVersion=%APPVER% build\installer.iss
"%ISCC%" /DMyAppVersion=%APPVER% build\installer.iss
if errorlevel 1 goto :fail

echo.
echo Release complete: dist\agent\Ha.Agent.exe  dist\gui\HotHA.Gui.exe  dist\cli\Ha.Cli.exe  dist\HotHA-Setup-%APPVER%.exe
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

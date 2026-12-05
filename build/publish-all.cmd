@echo off
rem HotHA one-shot release script: publishes build lanes and compiles the Inno Setup
rem installer with the version from Directory.Build.props.
rem
rem DELIVERABLE = ONE setup EXE for ALL target OSes (user decision 2026-10-14):
rem   dist\HotHA-Setup-x.y.z.exe  packs the net48 lane (framework-dependent, AnyCPU).
rem   One package covers Server 2008 R2 SP1 ~ Server 2025 (Win7 SP1 ~ Win11).
rem   If build\redist\NDP48-x86-x64-AllOS-ENU.exe is present (fetched once by
rem   build\get-redist.ps1), the .NET Framework 4.8 offline installer is bundled
rem   and auto-installed on machines missing the runtime. Without it the setup
rem   still builds and falls back to a "download NDP48 from Microsoft" message.
rem
rem The net10 lane is still published to dist\agent|gui|cli (single-file EXEs) but is
rem DEV/LOCAL-E2E ONLY - the build/ e2e scripts reference dist\agent. It is NOT packed
rem into any installer, and no per-OS installer variants are produced anymore.
rem The net462 lane stays compilable in the csproj triple-target but is not published
rem and not covered by Ha.Tests (compile-time Fx compat regression only).
rem Single-file/self-contained flags live here (publish-time), NOT in the csproj files,
rem so the framework-dependent lane is not forced into single-file layout.
rem
rem Usage: build\publish-all.cmd
rem NOTE: kept English-only on purpose - cmd.exe parses batch files using the OEM code
rem       page (936 on zh-CN), so non-ASCII text here would render as mojibake.
setlocal EnableExtensions
cd /d "%~dp0.."

set "SINGLEFILE=-p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true"
set "REDIST=build\redist\NDP48-x86-x64-AllOS-ENU.exe"

echo [1/8] Cleaning dist ...
if exist dist rmdir /s /q dist
if exist dist goto :fail
mkdir dist
if errorlevel 1 goto :fail

echo [2/8] Publishing net10 lane: dev/local-e2e EXEs (NOT packed into installer) ...
dotnet publish src\Ha.Agent -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\agent
if errorlevel 1 goto :fail
dotnet publish src\Ha.Gui -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\gui
if errorlevel 1 goto :fail
dotnet publish src\Ha.Cli -c Release -f net10.0-windows -r win-x64 %SINGLEFILE% -o dist\cli
if errorlevel 1 goto :fail

echo [3/8] Publishing net48 lane: the ONLY lane packed into the installer ...
dotnet publish src\Ha.Agent -c Release -f net48 -o dist\legacy48\agent
if errorlevel 1 goto :fail
dotnet publish src\Ha.Gui -c Release -f net48 -o dist\legacy48\gui
if errorlevel 1 goto :fail
dotnet publish src\Ha.Cli -c Release -f net48 -o dist\legacy48\cli
if errorlevel 1 goto :fail

echo [4/8] Reading version from Directory.Build.props ...
rem Single source of truth for the version is Directory.Build.props (<Version> element).
rem PowerShell parses the XML explicitly as UTF-8 so Chinese comments cannot break it.
set "APPVER="
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "([xml](Get-Content -Raw -Encoding UTF8 'Directory.Build.props')).Project.PropertyGroup.Version"`) do set "APPVER=%%V"
if not defined APPVER goto :failver
rem No space before the pipe: cmd "echo" includes it in the output, so the
rem $-anchored regex below would never match and every build would hit :failver.
echo %APPVER%| findstr /r "^[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*$" >nul
if errorlevel 1 goto :failver

echo [5/8] Checking .NET 4.8 offline installer for bundling ...
rem Optional at compile time (installer.iss detects it via ISPP FileExists), but a
rem PRESENT file must pass the full check in get-redist.ps1 - signature AND exact
rem size AND the pinned SHA-256. A bare signature check would also pass a different
rem but validly Microsoft-signed NDP48 build dropped into build\redist\ (audit
rem R3IN-06); the pinned values live only in get-redist.ps1 (single source).
rem No parenthesized blocks here on purpose: the PowerShell one-liners contain
rem parentheses, which cmd may mis-parse inside () blocks.
if not exist "%REDIST%" goto :noredist
powershell -NoProfile -ExecutionPolicy Bypass -File build\get-redist.ps1 -Check
if errorlevel 1 goto :failredist
goto :redistok
:noredist
echo         WARNING: %REDIST% not found - the setup EXE will NOT bundle the
echo         .NET 4.8 offline installer. Run: powershell -ExecutionPolicy Bypass -File build\get-redist.ps1
echo         then re-run publish-all.cmd to produce the bundling setup.
:redistok

echo [6/8] Locating Inno Setup compiler ...
rem Inno Setup 6.3.0+ required (installer.iss enforces via "#if VER"): UninstallLogging,
rem logoutput flag, ExecAndLogOutput; bundled ChineseSimplified.isl has no BOM (6.3+).
set "ISCC="
where iscc >nul 2>nul && set "ISCC=iscc"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
rem Per-user install (winget default scope for Inno Setup): %LOCALAPPDATA%\Programs\Inno Setup 6
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC goto :noiscc

echo [7/8] Compiling single all-OS installer (net48 lane, HotHA-Setup-%APPVER%.exe) ...
"%ISCC%" /DMyAppVersion=%APPVER% build\installer.iss
if errorlevel 1 goto :fail

echo [8/8] Verifying outputs ...
if not exist "dist\HotHA-Setup-%APPVER%.exe" goto :failsetup
if not exist "dist\legacy48\agent\Ha.Agent.exe" goto :fail
if not exist "dist\legacy48\cli\hotha.exe" goto :failcli
rem Built binaries must carry the version just read from Directory.Build.props - catches
rem stale dist leftovers and props/version drift (audit BLD-07).
powershell -NoProfile -Command "if ((Get-Item 'dist\legacy48\agent\Ha.Agent.exe').VersionInfo.FileVersion -notlike '%APPVER%*') { Write-Host '[ERROR] Ha.Agent.exe FileVersion mismatch: ' (Get-Item 'dist\legacy48\agent\Ha.Agent.exe').VersionInfo.FileVersion; exit 1 }"
if errorlevel 1 goto :failver
rem The third-party notices must list exactly the packages that ship in dist\legacy48 (MIT / PostgreSQL
rem attribution). A stale file would make the installer leave out required notices, so drift fails the build.
powershell -NoProfile -ExecutionPolicy Bypass -File build\third-party-notices.ps1 -Check
if errorlevel 1 goto :failnotices

echo.
echo Release complete - ONE deliverable for all target OSes:
echo   dist\HotHA-Setup-%APPVER%.exe        (net48 lane; bundles NDP48 if redist was present)
echo   dist\agent\Ha.Agent.exe etc.         (net10 single-file, dev/local-e2e only)
exit /b 0

:noiscc
echo.
echo [ERROR] ISCC.exe (Inno Setup 6) not found in PATH or standard install locations.
echo         Binaries were published to dist\, but the setup EXE was NOT built.
echo         Install Inno Setup 6.3+ from https://jrsoftware.org/isdl.php and re-run.
exit /b 1

:failredist
echo.
echo [ERROR] %REDIST% exists but its Authenticode signature is not Valid/Microsoft.
echo         Delete the file and re-fetch it: powershell -File build\get-redist.ps1
exit /b 1

:failver
echo.
echo [ERROR] Version check failed (Directory.Build.props got "%APPVER%", or binary
echo         FileVersion does not match it).
exit /b 1

:failnotices
echo.
echo [ERROR] THIRD-PARTY-NOTICES.txt does not match the packages in dist\legacy48.
echo         Run: powershell -ExecutionPolicy Bypass -File build\third-party-notices.ps1
echo         Commit the regenerated file, then re-run publish-all.cmd.
exit /b 1

:failsetup
echo.
echo [ERROR] ISCC reported success but dist\HotHA-Setup-%APPVER%.exe is missing.
exit /b 1

:failcli
echo.
echo [ERROR] dist\legacy48\cli\hotha.exe missing - CLI assembly rename regressed?
exit /b 1

:fail
echo.
echo Release FAILED (non-zero exit code from a previous step).
exit /b 1

@echo off
setlocal EnableExtensions
REM ==========================================================================
REM  XYL Server release packaging + A4 scan (06 section 4)
REM  Usage:
REM    package-server.cmd                     package version 0.2.0
REM    package-server.cmd 0.2.0               explicit version
REM    package-server.cmd --dry-run           staging + scans only, no zip
REM    package-server.cmd 0.2.0 --dry-run     both
REM  Output:
REM    build\package\XYL-Server-v<ver>\             staging (whitelist only)
REM    build\package\XYL-Server-v<ver>.zip           package
REM    build\package\XYL-Server-v<ver>.zip.sha256    sidecar: <sha256>  <zip name>
REM  The previous zip is deleted only after the new one has been verified.
REM  NOTE: keep ASCII-only + CRLF (see .gitattributes).
REM ==========================================================================

setlocal EnableExtensions
set "VER=0.2.0"
set "DRY="
:parse
if "%~1"=="" goto :run
if /i "%~1"=="--dry-run" (
  set "DRY=-DryRun"
) else if /i "%~1"=="-dry-run" (
  set "DRY=-DryRun"
) else if /i "%~1"=="dry-run" (
  set "DRY=-DryRun"
) else (
  set "VER=%~1"
)
shift
goto :parse

:run
set "PS=C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS%" set "PS=powershell.exe"
"%PS%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0package-server.ps1" -Version "%VER%" %DRY%
exit /b %ERRORLEVEL%

@echo off
setlocal
REM ==========================================================================
REM  XYL Server (C# / ASP.NET Core) launcher
REM
REM  D:\Backup\dotnet is an x86 .NET install; the apphost needs DOTNET_ROOT
REM  (and DOTNET_ROOT_X86 for the x86 host) to locate the shared runtime.
REM  Data files (users.json / server.json / cache\) are resolved next to the
REM  exe, not next to the current directory.
REM
REM  Usage:  run-server-cs.cmd            run in foreground (Ctrl+C to stop)
REM          run-server-cs.cmd <port>     same, port override via server.json
REM ==========================================================================

set "DOTNET_ROOT=D:\Backup\dotnet"
set "DOTNET_ROOT_X86=D:\Backup\dotnet"
set "DOTNET_CLI_HOME=%~dp0.scratch\dotnet-home"
set "DOTNET_NOLOGO=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"

set "EXE=%~dp0build-server-cs\out\xyl_server.exe"
if not exist "%EXE%" (
  echo [x] not found: %EXE%
  echo     run build-server-cs.cmd first.
  exit /b 1
)

cd /d "%~dp0build-server-cs\out"
"%EXE%"
exit /b %errorlevel%

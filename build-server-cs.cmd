@echo off
setlocal
REM ==========================================================================
REM  XYL Server (C# / ASP.NET Core) build script
REM  Usage:  build-server-cs.cmd            publish to build-server-cs\out
REM          build-server-cs.cmd clean      clean out dir, then publish
REM
REM  NOTE: this machine occasionally fails with
REM        "Fatal error. Internal CLR error. (0x80131506)" -- known env
REM        issue; script retries up to 3 times.
REM  NOTE: keep this file ASCII-only. cmd.exe parses .cmd in the OEM code
REM        page (936 here) and mangles UTF-8 multi-byte comments.
REM ==========================================================================

set "DOTNET_ROOT=D:\Backup\dotnet"
set "DOTNET_CLI_HOME=%~dp0.scratch\dotnet-home"
set "DOTNET_NOLOGO=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "PATH=%DOTNET_ROOT%;%PATH%"

cd /d "%~dp0"

if /i "%~1"=="clean" (
  if exist "build-server-cs" (
    echo [*] cleaning build-server-cs ...
    rmdir /s /q "build-server-cs"
  )
)

if not exist "%DOTNET_ROOT%\dotnet.exe" (
  echo [x] dotnet.exe not found: %DOTNET_ROOT%
  exit /b 1
)

set /a tries=0
:build
set /a tries+=1
echo [*] dotnet publish -c Release (attempt %tries%) ...
"%DOTNET_ROOT%\dotnet.exe" publish "src\server-cs\XylServer.csproj" -c Release -o "build-server-cs\out"
if errorlevel 1 (
  if %tries% LSS 3 (
    echo [!] publish failed, retrying in 2s ...
    ping -n 3 127.0.0.1 >nul
    goto build
  )
  echo [x] publish failed after %tries% attempts
  exit /b 1
)

echo.
echo [+] publish OK. output: %~dp0build-server-cs\out
echo     run:    build-server-cs\out\xyl_server.exe
echo     data:   users.json / server.json / cache\ in the same folder
exit /b 0

@echo off
setlocal enabledelayedexpansion

REM ==========================================================================
REM  XYL build script (MSVC 2019 BuildTools + Ninja)
REM  Usage:  build.cmd             build client: XYL.exe + XYLData\{bin,WebUI,Tools,Plugins}
REM          build.cmd clean       clean build dir, then rebuild
REM  Layout: build\out\XYL.exe is the only root artifact; DLLs + CEF runtime go to
REM          build\out\XYLData\bin, ui -> XYLData\WebUI, authlib -> XYLData\Tools.
REM  The deprecated legacy C++ server (src/server) is NOT built by default
REM  (XYL_BUILD_SERVER=OFF). The supported v2 server is built separately:
REM    XingYu-Launcher-Server\build-server.cmd -> XingYu-Launcher-Server\build\out\xyl_server.exe
REM
REM  NOTE: keep this file ASCII-only and CRLF. cmd.exe parses .cmd files in the
REM        OEM code page (936 here); UTF-8 Chinese comments/echoes and bare LF
REM        line endings break parsing (see XingYu-Launcher-Server/gaps/T01.md).
REM ==========================================================================

set "VSROOT=D:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools"
set "VCDIR=%VSROOT%\VC\Auxiliary\Build"
set "CMAKEDIR=%VSROOT%\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin"
set "NINJADIR=%VSROOT%\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja"

if not exist "%VCDIR%\vcvars64.bat" (
  echo [x] vcvars64.bat not found: !VCDIR!
  exit /b 1
)
if not exist "%CMAKEDIR%\cmake.exe" (
  echo [x] cmake.exe not found: !CMAKEDIR!
  exit /b 1
)

call "%VCDIR%\vcvars64.bat" >nul 2>&1
if errorlevel 1 (
  echo [x] vcvars64.bat failed
  exit /b 1
)
REM ---- Windows 10 SDK fallback ---------------------------------------------
REM This machine has the Windows 10 SDK under Windows Kits\10 but it is not
REM registered in HKLM, so vcvars64.bat leaves WindowsSdkDir empty and rc.exe /
REM mt.exe / SDK headers are missing. If rc.exe is still not on PATH, point at
REM the installed SDK explicitly. Machines with a registered SDK are untouched.
set "SDKROOT=C:\Program Files (x86)\Windows Kits\10"
set "SDKVER=10.0.19041.0"
where rc >nul 2>&1
if errorlevel 1 (
  if not exist "!SDKROOT!\bin\!SDKVER!\x64\rc.exe" (
    echo [x] rc.exe not found and Windows SDK fallback is missing: !SDKROOT! !SDKVER!
    exit /b 1
  )
  set "WindowsSdkDir=!SDKROOT!\"
  set "WindowsSDKVersion=!SDKVER!\"
  set "PATH=!SDKROOT!\bin\!SDKVER!\x64;!PATH!"
  set "INCLUDE=!SDKROOT!\Include\!SDKVER!\um;!SDKROOT!\Include\!SDKVER!\shared;!SDKROOT!\Include\!SDKVER!\ucrt;!INCLUDE!"
  set "LIB=!SDKROOT!\Lib\!SDKVER!\um\x64;!SDKROOT!\Lib\!SDKVER!\ucrt\x64;!LIB!"
  echo [*] Windows SDK not registered; using !SDKROOT! !SDKVER!
)

set "PATH=%NINJADIR%;%CMAKEDIR%;%PATH%"

cd /d "%~dp0"

if /i "%~1"=="clean" (
  if exist build ( echo [*] cleaning build dir... & rmdir /s /q build )
)

echo [*] configuring (Ninja, Release)...
cmake -G Ninja -DCMAKE_BUILD_TYPE=Release -DXYL_BUILD_SERVER=OFF -S . -B build
if errorlevel 1 (
  echo [x] cmake configure failed
  exit /b 1
)

echo [*] building...
cmake --build build
if errorlevel 1 (
  echo [x] build failed
  exit /b 1
)

echo.
echo [+] build OK. output root: %~dp0build\out
echo     layout: XYL.exe + XYLData\{bin,WebUI,Tools,Plugins} (old root artifacts cleaned)
dir /b "%~dp0build\out\*.exe" 2>nul
if exist "%~dp0build\out\XYLData\bin\XingYu.Main.dll" echo     XingYu.Main.dll: OK
exit /b 0

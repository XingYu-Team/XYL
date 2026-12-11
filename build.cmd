@echo off
setlocal enabledelayedexpansion

REM ==========================================================================
REM  XYL 构建脚本（MSVC 2019 BuildTools + Ninja）
REM  用法:  build.cmd            构建全部
REM         build.cmd clean      清理 build 目录后重建
REM ==========================================================================

set "VSROOT=D:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools"
set "VCDIR=%VSROOT%\VC\Auxiliary\Build"
set "CMAKEDIR=%VSROOT%\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin"
set "NINJADIR=%VSROOT%\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja"

if not exist "%VCDIR%\vcvars64.bat" (
  echo [x] 找不到 vcvars64.bat: %VCDIR%
  exit /b 1
)
if not exist "%CMAKEDIR%\cmake.exe" (
  echo [x] 找不到 cmake.exe: %CMAKEDIR%
  exit /b 1
)

call "%VCDIR%\vcvars64.bat" >nul 2>&1
if errorlevel 1 (
  echo [x] vcvars64.bat 执行失败
  exit /b 1
)

set "PATH=%NINJADIR%;%CMAKEDIR%;%PATH%"

cd /d "%~dp0"

if /i "%~1"=="clean" (
  if exist build ( echo [*] 清理 build 目录... & rmdir /s /q build )
)

echo [*] 配置 (Ninja, Release)...
cmake -G Ninja -DCMAKE_BUILD_TYPE=Release -S . -B build
if errorlevel 1 (
  echo [x] CMake 配置失败
  exit /b 1
)

echo [*] 编译...
cmake --build build
if errorlevel 1 (
  echo [x] 编译失败
  exit /b 1
)

echo.
echo [+] 构建完成，产物目录: %~dp0build\out
dir /b "%~dp0build\out\*.exe" 2>nul
exit /b 0

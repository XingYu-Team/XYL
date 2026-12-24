@echo off
setlocal EnableExtensions
REM ==========================================================================
REM  XYL Server v1 build script
REM  Usage:
REM    build-server.cmd        build host + 9 plugins into build\out
REM    build-server.cmd clean  remove build\ first, then build
REM
REM  What it does:
REM    1) dotnet publish XingYu.Server.App (Release, win-x64, self-contained)
REM       -> build\out\xyl_server.exe + XingYu.*.dll + runtime
REM    2) copy XingYu.Web.wwwroot -> build\out\wwwroot
REM    3) dotnet publish each plugin -> build\out\plugins\<id>\
REM       (Main.dll + manifest.json + pages/ + lib/), then fill
REM       manifest.json sha256 = SHA-256(Main.dll), lowercase hex
REM
REM  NOTE: keep this file ASCII-only. cmd.exe parses .cmd in the OEM code page
REM        and mangles UTF-8 multi-byte comments.
REM  NOTE: D7 - this build machine occasionally fails with
REM        "Fatal error. Internal CLR error. (0x80131506)"; retry up to 3.
REM  NOTE: node reuse / MSBuild server / shared compilation are disabled below
REM        to avoid publish hangs on this machine (task-44/47).
REM ==========================================================================

set "DOTNET_ROOT=D:\Backup\dotnet"
set "DOTNET_CLI_HOME=%~dp0.scratch\dotnet-home"
set "DOTNET_NOLOGO=1"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "PATH=%DOTNET_ROOT%;%PATH%"

REM Build-stability guards (task-44/47): MSBuild node reuse, the MSBuild server and
REM the shared Roslyn compiler can make "dotnet publish" hang on this machine
REM (no CPU, no log). Disable all three; the retry loop below still covers the
REM intermittent 0x80131506 CLR error.
REM NOTE: keep "set "NAME=value"" quoted; "set NAME=value && ..." would keep a
REM trailing space in the value (MSB4030 "false " is not a valid Boolean).
set "MSBUILDDISABLENODEREUSE=1"
set "DOTNET_CLI_USE_MSBUILD_SERVER=0"
set "UseSharedCompilation=false"

REM NuGet source for the self-contained runtime pack
REM (Microsoft.NETCore.App.Runtime.win-x64). This Win7 build machine cannot
REM complete TLS to api.nuget.org (NU1301 / unexpected EOF); the Huawei Cloud
REM mirror is verified working. Override with env XYL_NUGET_SOURCE=<url>, or
REM set XYL_NUGET_SOURCE=default to use the machine's configured sources.
if not defined XYL_NUGET_SOURCE set "XYL_NUGET_SOURCE=https://repo.huaweicloud.com/repository/nuget/v3/index.json"

cd /d "%~dp0"

if /i "%~1"=="clean" (
  if exist "build" (
    echo [*] cleaning build ...
    rmdir /s /q "build"
  )
)

if not exist "%DOTNET_ROOT%\dotnet.exe" (
  echo [x] dotnet.exe not found: %DOTNET_ROOT%
  exit /b 1
)

set "OUT=%~dp0build\out"
set "PLUGIN_TMP=%~dp0build\plugins-src"
set "APP_PROJ=XingYu.Server.App\XingYu.Server.App.csproj"
set "SRC_ARG="
if /i not "%XYL_NUGET_SOURCE%"=="default" set "SRC_ARG=--source "%XYL_NUGET_SOURCE%""

if exist "%OUT%\plugins" rmdir /s /q "%OUT%\plugins"
if exist "%PLUGIN_TMP%" rmdir /s /q "%PLUGIN_TMP%"
if not exist "%OUT%" mkdir "%OUT%"
if not exist "%PLUGIN_TMP%" mkdir "%PLUGIN_TMP%"

echo.
echo [*] publishing host (XingYu.Server.App -^> xyl_server.exe, win-x64, self-contained) ...
set "PUB_EXTRA=-r win-x64 --self-contained true"
call :publish "%APP_PROJ%" "%OUT%"
if errorlevel 1 exit /b 1
set "PUB_EXTRA="

echo.
echo [*] copying static assets (XingYu.Web.wwwroot -^> wwwroot) ...
if exist "XingYu.Web.wwwroot" (
  if not exist "%OUT%\wwwroot" mkdir "%OUT%\wwwroot"
  xcopy "XingYu.Web.wwwroot\*" "%OUT%\wwwroot\" /e /i /y /q >nul
  if errorlevel 2 (
    echo [x] failed to copy XingYu.Web.wwwroot
    exit /b 1
  )
) else (
  echo [!] XingYu.Web.wwwroot not found, skipped
)

echo.
echo [*] copying release docs/config (LICENSE, README, server.example.json) ...
if not exist "LICENSE" (
  echo [x] missing source file: LICENSE
  exit /b 1
)
if not exist "README.md" (
  echo [x] missing source file: README.md
  exit /b 1
)
if not exist "server.example.json" (
  echo [x] missing source file: server.example.json
  exit /b 1
)
copy /y "LICENSE" "%OUT%\LICENSE" >nul
if errorlevel 1 (
  echo [x] failed to copy LICENSE
  exit /b 1
)
copy /y "README.md" "%OUT%\README" >nul
if errorlevel 1 (
  echo [x] failed to copy README
  exit /b 1
)
copy /y "server.example.json" "%OUT%\server.example.json" >nul
if errorlevel 1 (
  echo [x] failed to copy server.example.json
  exit /b 1
)

echo.
echo [*] publishing 9 plugins ...
call :buildplugin "XingYu.Plugin.Platform" "platform"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.PanelCore" "panelcore"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Admin" "feat.admin"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Security" "feat.security"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Data" "feat.data"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Content" "feat.content"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Observe" "feat.observe"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Ops" "feat.ops"
if errorlevel 1 exit /b 1
call :buildplugin "XingYu.Plugin.Feat.Tools" "feat.tools"
if errorlevel 1 exit /b 1

echo.
echo [+] build OK. output: %OUT%
echo     run:    "%OUT%\xyl_server.exe"
echo     layout: xyl_server.exe + XingYu.*.dll + wwwroot\ + plugins\{id}\
exit /b 0

REM --------------------------------------------------------------------------
REM  :publish <csproj> <outdir>
REM  dotnet publish with up to 3 attempts (D7: 0x80131506 is intermittent).
REM  PUB_EXTRA is prepended to the publish arguments (caller sets it).
REM --------------------------------------------------------------------------
:publish
set "PUB_PROJ=%~1"
set "PUB_OUT=%~2"
set /a PUB_TRY=0
:pub_loop
set /a PUB_TRY+=1
echo [*] dotnet publish %PUB_PROJ% (attempt %PUB_TRY%) ...
"%DOTNET_ROOT%\dotnet.exe" publish "%PUB_PROJ%" -c Release %PUB_EXTRA% %SRC_ARG% -o "%PUB_OUT%" -nologo
if not errorlevel 1 goto :pub_ok
if %PUB_TRY% LSS 3 (
  echo [!] publish failed, retrying in 2s ...
  ping -n 3 127.0.0.1 >nul
  goto pub_loop
)
echo [x] publish failed after %PUB_TRY% attempts: %PUB_PROJ%
exit /b 1
:pub_ok
exit /b 0

REM --------------------------------------------------------------------------
REM  :buildplugin <project dir> <plugin id>
REM  publish one plugin to build\plugins-src\<id>, copy package files to
REM  build\out\plugins\<id>, then fill manifest sha256 from Main.dll.
REM --------------------------------------------------------------------------
:buildplugin
set "BP_NAME=%~1"
set "BP_ID=%~2"
set "BP_PROJ=%BP_NAME%\%BP_NAME%.csproj"
set "BP_TMP=%PLUGIN_TMP%\%BP_ID%"
set "PUB_EXTRA="
call :publish "%BP_PROJ%" "%BP_TMP%"
if errorlevel 1 exit /b 1

if not exist "%BP_TMP%\Main.dll" (
  echo [x] plugin %BP_ID%: Main.dll was not produced by publish
  exit /b 1
)
if not exist "%BP_TMP%\manifest.json" (
  echo [x] plugin %BP_ID%: manifest.json is missing from the plugin project
  exit /b 1
)

if not exist "%OUT%\plugins\%BP_ID%" mkdir "%OUT%\plugins\%BP_ID%"
copy /y "%BP_TMP%\Main.dll" "%OUT%\plugins\%BP_ID%\Main.dll" >nul
if errorlevel 1 (
  echo [x] plugin %BP_ID%: failed to copy Main.dll
  exit /b 1
)
copy /y "%BP_TMP%\manifest.json" "%OUT%\plugins\%BP_ID%\manifest.json" >nul
if errorlevel 1 (
  echo [x] plugin %BP_ID%: failed to copy manifest.json
  exit /b 1
)
if exist "%BP_TMP%\pages" (
  if not exist "%OUT%\plugins\%BP_ID%\pages" mkdir "%OUT%\plugins\%BP_ID%\pages"
  xcopy "%BP_TMP%\pages\*" "%OUT%\plugins\%BP_ID%\pages\" /e /i /y /q >nul
  if errorlevel 2 (
    echo [x] plugin %BP_ID%: failed to copy pages
    exit /b 1
  )
)

rem lib/ shipped by the plugin project (csproj None Update lib\**\*)
if exist "%BP_TMP%\lib" (
  if not exist "%OUT%\plugins\%BP_ID%\lib" mkdir "%OUT%\plugins\%BP_ID%\lib"
  xcopy "%BP_TMP%\lib\*" "%OUT%\plugins\%BP_ID%\lib\" /e /i /y /q >nul
  if errorlevel 2 (
    echo [x] plugin %BP_ID%: failed to copy lib
    exit /b 1
  )
)

rem third-party libs (every dll except Main.dll) go to plugins/<id>/lib/
if exist "%BP_TMP%\*.dll" (
  for %%F in ("%BP_TMP%\*.dll") do (
    if /i not "%%~nxF"=="Main.dll" (
      if not exist "%OUT%\plugins\%BP_ID%\lib" mkdir "%OUT%\plugins\%BP_ID%\lib"
      copy /y "%%~fF" "%OUT%\plugins\%BP_ID%\lib\%%~nxF" >nul
    )
  )
)

call :fillsha "%BP_ID%"
if errorlevel 1 (
  echo [x] plugin %BP_ID%: failed to fill manifest sha256
  exit /b 1
)
echo [+] plugin %BP_ID% -^> plugins\%BP_ID%\
exit /b 0

REM --------------------------------------------------------------------------
REM  :fillsha <plugin id>
REM  manifest.json "sha256" = lowercase SHA-256 of Main.dll in the plugin dir.
REM  Uses Windows PowerShell (2.0-compatible, no Get-FileHash); no double
REM  quotes inside the -Command argument.
REM --------------------------------------------------------------------------
:fillsha
set "FS_ID=%~1"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$d=Join-Path $env:OUT ('plugins\' + $env:FS_ID); $f=Join-Path $d 'Main.dll'; $m=Join-Path $d 'manifest.json'; $s=[System.IO.File]::OpenRead($f); $sha=[System.Security.Cryptography.SHA256]::Create(); $h=(($sha.ComputeHash($s) | ForEach-Object { $_.ToString('x2') }) -join ''); $s.Close(); $q=[char]34; $t=[System.IO.File]::ReadAllText($m,[System.Text.Encoding]::UTF8); $re=$q+'sha256'+$q+'\s*:\s*'+$q+'[^'+$q+']*'+$q; $rep=$q+'sha256'+$q+': '+$q+$h+$q; $t2=[regex]::Replace($t,$re,$rep); [System.IO.File]::WriteAllText($m,$t2,(New-Object System.Text.UTF8Encoding($false))); if (($h.Length -ne 64) -or ($t2 -eq $t)) { exit 2 }; Write-Output ('[+] ' + $env:FS_ID + ' manifest sha256=' + $h)"
if errorlevel 1 exit /b 1
exit /b 0

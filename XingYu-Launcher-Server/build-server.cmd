@echo off
setlocal EnableExtensions
REM ==========================================================================
REM  XYL Server v1 build script
REM  Usage:
REM    build-server.cmd            self-contained win-x64 build -> build\out (release)
REM    build-server.cmd clean      remove build\ first, then self-contained build -> build\out
REM    build-server.cmd fdd        framework-dependent (FDD) win-x64 build -> build\out-fdd
REM    build-server.cmd fdd clean  remove build\ first, then FDD build -> build\out-fdd
REM    other arguments             print usage and exit 2
REM
REM  What it does:
REM    1) dotnet publish XingYu.Server.App (Release, win-x64; self-contained for
REM       build\out, or --self-contained false for build\out-fdd). Output arch is
REM       chosen by -r win-x64 (x64 apphost/runtime pack), NOT by SDK host arch;
REM       all modes use the same known-good SDK D:\Backup\dotnet.
REM       -> <OUT>\xyl_server.exe + XingYu.*.dll (+ runtime files for self-contained)
REM    2) copy XingYu.Web.wwwroot -> <OUT>\wwwroot
REM    3) dotnet publish each plugin -> <OUT>\plugins\<id>\
REM       (Main.dll + manifest.json + pages/ + lib/), then fill
REM       manifest.json sha256 = SHA-256(Main.dll), lowercase hex
REM    4) FDD only: self-check runtimeconfig (framework, no includedFrameworks),
REM       no app-local runtime files, x64 PE machine, 9 plugins + docs present
REM
REM  NOTE: keep this file ASCII-only. cmd.exe parses .cmd in the OEM code page
REM        and mangles UTF-8 multi-byte comments.
REM  NOTE: D7 - this build machine occasionally fails with
REM        "Fatal error. Internal CLR error. (0x80131506)"; retry up to 3.
REM  NOTE: node reuse / MSBuild server / shared compilation are disabled below
REM        to avoid publish hangs on this machine (task-44/47).
REM ==========================================================================

REM ---- arguments -----------------------------------------------------------
REM Contract: [fdd] [clean]; default = self-contained. Unknown/extra args exit 2.
set "MODE=sc"
set "DO_CLEAN=0"
if "%~1"=="" goto :args_ok
if /i "%~1"=="clean" (
  if not "%~2"=="" goto :args_bad
  set "DO_CLEAN=1"
  goto :args_ok
)
if /i "%~1"=="fdd" (
  if "%~2"=="" (
    set "MODE=fdd"
    goto :args_ok
  )
  if /i "%~2"=="clean" (
    if not "%~3"=="" goto :args_bad
    set "MODE=fdd"
    set "DO_CLEAN=1"
    goto :args_ok
  )
  goto :args_bad
)
goto :args_bad

:args_bad
echo [x] invalid arguments: %*
call :usage
exit /b 2

:args_ok
REM All modes build with the same known-good SDK D:\Backup\dotnet. FDD output is x64
REM because publish passes -r win-x64 (x64 apphost + x64 runtime pack), independent
REM of the SDK host architecture; verifyfdd below still checks PE machine 0x8664.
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

if "%DO_CLEAN%"=="1" (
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
set "HOST_SELF_CONTAINED=true"
set "PUB_KIND=self-contained"
if /i "%MODE%"=="fdd" (
  set "OUT=%~dp0build\out-fdd"
  set "PLUGIN_TMP=%~dp0build\plugins-src-fdd"
  set "HOST_SELF_CONTAINED=false"
  set "PUB_KIND=framework-dependent"
)
set "APP_PROJ=XingYu.Server.App\XingYu.Server.App.csproj"
set "SRC_ARG="
if /i not "%XYL_NUGET_SOURCE%"=="default" set "SRC_ARG=--source "%XYL_NUGET_SOURCE%""

REM FDD non-clean builds must start from a clean out-fdd (no stale self-contained
REM files or old plugins). Self-contained non-clean keeps the old partial cleanup
REM (plugins only) so runtime data in build\out (server.json etc.) is preserved.
if /i "%MODE%"=="fdd" (
  if exist "%OUT%" rmdir /s /q "%OUT%"
) else (
  if exist "%OUT%\plugins" rmdir /s /q "%OUT%\plugins"
)
if exist "%PLUGIN_TMP%" rmdir /s /q "%PLUGIN_TMP%"
if not exist "%OUT%" mkdir "%OUT%"
if not exist "%PLUGIN_TMP%" mkdir "%PLUGIN_TMP%"

echo.
echo [*] publishing host (XingYu.Server.App -^> xyl_server.exe, win-x64, %PUB_KIND%) ...
set "PUB_EXTRA=-r win-x64 --self-contained %HOST_SELF_CONTAINED%"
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

REM FDD builds must pass the in-script verification before reporting OK.
if /i "%MODE%"=="fdd" (
  call :verifyfdd
  if errorlevel 1 exit /b 1
)

echo.
echo [+] build OK. output: %OUT%
if /i "%MODE%"=="fdd" (
  echo     run:    "%OUT%\xyl_server.exe"
  echo             or "D:\Backup\dotnet-x64\dotnet.exe" "%OUT%\xyl_server.dll"
  echo     note:   x64 .NET 10 runtime required; apphost must resolve the x64 runtime.
  echo             FDD is for development / multi-instance only; releases use self-contained build\out.
) else (
  echo     run:    "%OUT%\xyl_server.exe"
  echo     layout: xyl_server.exe + XingYu.*.dll + wwwroot\ + plugins\{id}\
)
exit /b 0

REM --------------------------------------------------------------------------
REM  :usage  print the command contract (callers exit 2)
REM --------------------------------------------------------------------------
:usage
echo Usage: build-server.cmd [fdd] [clean]
echo   build-server.cmd            self-contained win-x64 build  -^> build\out
echo   build-server.cmd clean      remove build\ first, then self-contained build  -^> build\out
echo   build-server.cmd fdd        framework-dependent win-x64 build  -^> build\out-fdd
echo   build-server.cmd fdd clean  remove build\ first, then FDD build  -^> build\out-fdd
echo   other arguments are rejected with exit code 2
exit /b 2

REM --------------------------------------------------------------------------
REM  :verifyfdd  in-script checks for FDD output (fail-closed: echo [x], exit 1)
REM --------------------------------------------------------------------------
:verifyfdd
if not exist "%OUT%\xyl_server.exe" (
  echo [x] FDD check: missing %OUT%\xyl_server.exe
  exit /b 1
)
if not exist "%OUT%\xyl_server.dll" (
  echo [x] FDD check: missing %OUT%\xyl_server.dll
  exit /b 1
)
if not exist "%OUT%\xyl_server.runtimeconfig.json" (
  echo [x] FDD check: missing %OUT%\xyl_server.runtimeconfig.json
  exit /b 1
)

REM 1) runtimeconfig must be framework-dependent: has "framework"/"frameworks", no includedFrameworks.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$rc=[System.IO.File]::ReadAllText((Join-Path $env:OUT 'xyl_server.runtimeconfig.json'),[System.Text.Encoding]::UTF8); $q=[char]34; $hasFw=[regex]::IsMatch($rc,$q+'frameworks?'+$q+'\s*:'); $hasInc=[regex]::IsMatch($rc,'includedFrameworks'); if ((-not $hasFw) -or $hasInc) { Write-Output ('[x] FDD check: runtimeconfig not framework-dependent (framework=' + $hasFw + ', includedFrameworks=' + $hasInc + ')'); exit 1 }; Write-Output '[+] FDD check: runtimeconfig framework-dependent OK'"
if errorlevel 1 exit /b 1

REM 2) no app-local runtime files in the output root (FDD relies on the shared runtime).
for %%F in (hostfxr.dll hostpolicy.dll coreclr.dll clrjit.dll System.Private.CoreLib.dll) do (
  if exist "%OUT%\%%F" (
    echo [x] FDD check: app-local runtime file must not exist: %OUT%\%%F
    exit /b 1
  )
)

REM 3) xyl_server.exe must be a PE32+ x64 image (machine 0x8664), not an x86 apphost.
powershell -NoProfile -ExecutionPolicy Bypass -Command "$p=Join-Path $env:OUT 'xyl_server.exe'; $b=[System.IO.File]::ReadAllBytes($p); if ($b.Length -lt 64 -or $b[0] -ne 77 -or $b[1] -ne 90) { Write-Output '[x] FDD check: xyl_server.exe is not a PE image'; exit 1 }; $pe=[BitConverter]::ToInt32($b,60); if ($pe -lt 0 -or ($pe + 6) -gt $b.Length) { Write-Output '[x] FDD check: xyl_server.exe has an invalid PE header offset'; exit 1 }; $m=[BitConverter]::ToUInt16($b,$pe+4); if ($m -ne 0x8664) { Write-Output ('[x] FDD check: xyl_server.exe PE machine=0x' + $m.ToString('X4') + ' (expected 0x8664 x64)'); exit 1 }; Write-Output '[+] FDD check: xyl_server.exe PE machine=0x8664 (x64) OK'"
if errorlevel 1 exit /b 1

REM 4) required static assets / docs.
if not exist "%OUT%\wwwroot" (
  echo [x] FDD check: missing %OUT%\wwwroot
  exit /b 1
)
if not exist "%OUT%\LICENSE" (
  echo [x] FDD check: missing %OUT%\LICENSE
  exit /b 1
)
if not exist "%OUT%\README" (
  echo [x] FDD check: missing %OUT%\README
  exit /b 1
)
if not exist "%OUT%\server.example.json" (
  echo [x] FDD check: missing %OUT%\server.example.json
  exit /b 1
)

REM 5) 9 plugin packages must each contain Main.dll + manifest.json.
for %%P in (platform panelcore feat.admin feat.security feat.data feat.content feat.observe feat.ops feat.tools) do (
  if not exist "%OUT%\plugins\%%P\Main.dll" (
    echo [x] FDD check: missing plugin Main.dll: %%P
    exit /b 1
  )
  if not exist "%OUT%\plugins\%%P\manifest.json" (
    echo [x] FDD check: missing plugin manifest.json: %%P
    exit /b 1
  )
)

echo [+] FDD check OK: framework runtimeconfig, no app-local runtime, x64 apphost, 9 plugins + assets.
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

@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "dllhash=cd99c0f06abd0090a4d216f24755aefa2d7cc594b623959dce961dc52333cd46"
if exist "libmpv-2.dll" goto check
set "archive=mpv-dev-x86_64-20261108-git-55d3feb45c.7z"
set "mirror=https://downloads.sourceforge.net/project/mpv-player-windows/libmpv/%archive%"
if exist "%archive%" goto extract
echo Fetching libmpv x64 from SourceForge. An interrupted download can be resumed.
curl.exe -fsSL --connect-timeout 15 --speed-time 45 --speed-limit 1024 -C - -o "%archive%.part" "%mirror%?use_mirror=sf-west-interserver-1"
if not errorlevel 1 goto downloaded
echo Retrying on the second SourceForge mirror...
curl.exe -fsSL --connect-timeout 15 --speed-time 45 --speed-limit 1024 -C - -o "%archive%.part" "%mirror%?use_mirror=sf-west-interserver-2"
if not errorlevel 1 goto downloaded
echo Retrying on GitHub...
curl.exe -fsSL --connect-timeout 15 --speed-time 45 --speed-limit 1024 -C - -o "%archive%.part" "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261108/%archive%"
if errorlevel 1 goto failed
:downloaded
move /y "%archive%.part" "%archive%" >nul
if errorlevel 1 goto failed
:extract
call :verify "%archive%" 7c147cb7ceaba717414e782ef4398de728f679db6e86daaa8aeb175670cb7994
if errorlevel 1 goto failed
tar.exe -xOf "%archive%" libmpv-2.dll > "libmpv-2.dll.part"
if errorlevel 1 goto failed
call :verify "libmpv-2.dll.part" %dllhash%
if errorlevel 1 goto failed
move /y "libmpv-2.dll.part" "libmpv-2.dll" >nul
if errorlevel 1 goto failed
goto done
:check
call :verify "libmpv-2.dll" %dllhash%
if errorlevel 1 goto failed
:done
popd
exit /b 0
:failed
echo Could not prepare libmpv. See the message above and README.md.
popd
exit /b 1

:verify
powershell.exe -NoProfile -Command ^
  "$ErrorActionPreference='Stop'; $sha=[Security.Cryptography.SHA256]::Create(); $file=[IO.File]::OpenRead('%~1');" ^
  "try { $hash=[BitConverter]::ToString($sha.ComputeHash($file)).Replace('-','') } finally { $file.Dispose(); $sha.Dispose() };" ^
  "if ($hash -ne '%~2') {throw 'SHA-256 mismatch: %~1. See README.md.'}"
exit /b %errorlevel%

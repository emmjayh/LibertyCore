@echo off
setlocal EnableExtensions EnableDelayedExpansion
chcp 65001 >nul

rem LibertyCore: one double-click to build and start the unified local stack.
rem Architecture:
rem   1) server\LibertyCore.Host       -> ControlApi (:5000/:5001) + Gateway (:7000) + World (:11100/:11103) + DevAdmin (:11099)
rem   2) tools\LibertyCore.PacketLogger -> Local proxy (10000->7000, 11000/22000->11100, 11003->11103)
rem Usage: start-all.cmd [watch] [nobuild] [gm] [launcher] [replay]
rem   watch    -> Runs LibertyCore.Host under 'dotnet watch' for live C# Hot Reload + JSON hot-reload
rem   replay   -> DEV-ONLY: replays captured retail open-world entry packets from captures\dev_entry_replay

set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "WATCH=0"
set "NOBUILD=0"
set "LAUNCH_GM=0"
set "LAUNCH_CLIENT=0"
set "REPLAY=0"

for %%A in (%*) do (
  if /I "%%~A"=="watch" set "WATCH=1"
  if /I "%%~A"=="nobuild" set "NOBUILD=1"
  if /I "%%~A"=="gm" set "LAUNCH_GM=1"
  if /I "%%~A"=="launcher" set "LAUNCH_CLIENT=1"
  if /I "%%~A"=="replay" set "REPLAY=1"
)

echo.
echo === LibertyCore: starting the local stack (Windows) ===
echo Repository root: "%ROOT%"
echo.

cd /d "%ROOT%" || (
  echo [ERROR] Could not change to the repository folder.
  exit /b 1
)

call "%ROOT%\stop-all.cmd" >nul 2>&1

if "%NOBUILD%"=="0" (
  echo Building LibertyCore.sln ^(Debug^)...
  dotnet build "%ROOT%\LibertyCore.sln" -c Debug --nologo -v q
  if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
  )
) else (
  echo Skipping build ^(nobuild^).
)

if not exist "%ROOT%\server\LibertyCore.Host\bin\Debug\net11.0\LibertyCore.Host.dll" (
  echo [ERROR] LibertyCore.Host.dll not found. Drop nobuild or run: dotnet build LibertyCore.sln
  exit /b 1
)

if not exist "%ROOT%\logs" mkdir "%ROOT%\logs"

echo.
echo Starting LibertyCore services in separate windows...

rem DEV-ONLY diagnostic: the Host window inherits this variable (see WorldPacketRouter.AppendDevEntryReplayFrames).
set "LIBERTYCORE_DEV_ENTRY_REPLAY_DIR="
if "%REPLAY%"=="1" (
  set "LIBERTYCORE_DEV_ENTRY_REPLAY_DIR=%ROOT%\captures\dev_entry_replay"
  echo [DEV-REPLAY] Retail entry packet replay ENABLED from "!LIBERTYCORE_DEV_ENTRY_REPLAY_DIR!"
)

rem 1) Unified server host: ControlApi + Gateway + World + DevAdmin
if "%WATCH%"=="1" (
  echo Starting LibertyCore Host in Hot Reload mode ^(dotnet watch + live tools\data\*.json reload^)...
  start "LibertyCore Host (Hot Reload)" /d "%ROOT%" cmd /k "chcp 65001>nul && set DOTNET_ENVIRONMENT=Development && set DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER=1 && set DOTNET_USE_POLLING_FILE_WATCHER=1 && echo [LibertyCore] Unified Host [HOT RELOAD] (ControlApi 5000/5001, Gateway 7000, World 11100/11103, DevAdmin 11099) && dotnet watch run --project server\LibertyCore.Host"
) else (
  start "LibertyCore Host" /d "%ROOT%" cmd /k "chcp 65001>nul && set DOTNET_ENVIRONMENT=Development && echo [LibertyCore] Unified Host (ControlApi 5000/5001, Gateway 7000, World 11100/11103, DevAdmin 11099) && dotnet run --project server\LibertyCore.Host --no-build"
)
timeout /t 2 /nobreak >nul

rem 2) PacketLogger local MITM proxy (10000->7000, 11000/22000->11100, 11003->11103)
start "LibertyCore PacketLogger" /d "%ROOT%" cmd /k "chcp 65001>nul && echo [LibertyCore] PacketLogger (local) && dotnet run --project tools\LibertyCore.PacketLogger --no-build -- --mode local"

if "%LAUNCH_GM%"=="1" (
  set "GM_EXE=%ROOT%\editor\bin\Debug\net11.0-windows\LibertyCore.GmTool.exe"
  if exist "!GM_EXE!" (
    echo Launching Solisium GM Console ^(LibertyCore.GmTool^)...
    start "" "!GM_EXE!"
  ) else (
    echo [WARNING] LibertyCore.GmTool.exe not found at "!GM_EXE!".
  )
)

if "%LAUNCH_CLIENT%"=="1" (
  echo Launching LibertyCore.Launcher ^(--mode local^)...
  start "LibertyCore Launcher" /d "%ROOT%" cmd /k "chcp 65001>nul && dotnet run --project launcher --no-build -- --mode local"
)

echo.
echo LibertyCore Host + PacketLogger started. Run stop-all.cmd to stop everything cleanly.
exit /b 0

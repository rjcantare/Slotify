@echo off
setlocal

if /i "%~1"=="/uninstall" (
    schtasks /Delete /TN "RentalClient" /F >nul 2>nul
    exit /b 0
)

set "CLIENT_EXE=%~1"
if "%CLIENT_EXE%"=="" set "CLIENT_EXE=%ProgramFiles%\RentalSystem\Client\RentalClient.Windows.exe"

if not exist "%CLIENT_EXE%" (
    echo RentalClient.Windows.exe not found: "%CLIENT_EXE%"
    exit /b 2
)

set "RENTAL_CLIENT_EXE=%CLIENT_EXE%"
rem Launch at logon with NO delay (v1.3.4; was 5 s, before that 20 s): an AtLogOn
rem trigger without a Delay starts immediately. Every second of delay is a second
rem of usable desktop for the customer. The client paints its lock before any
rem network work and retries discovery by itself, so starting during a
rem half-initialized diskless logon is safe.
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$exe=$env:RENTAL_CLIENT_EXE;" ^
  "$action=New-ScheduledTaskAction -Execute $exe -WorkingDirectory (Split-Path -Parent $exe);" ^
  "$trigger=New-ScheduledTaskTrigger -AtLogOn;" ^
  "$settings=New-ScheduledTaskSettingsSet -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries;" ^
  "Register-ScheduledTask -TaskName 'RentalClient' -Action $action -Trigger $trigger -Settings $settings -Description 'Starts the RentalSystem Windows kiosk client at logon with a small crash watchdog.' -Force | Out-Null"

exit /b %ERRORLEVEL%

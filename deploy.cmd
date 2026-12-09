@echo off
REM One-command build + test + deploy. The app runs elevated from the scheduled
REM task "WindowMaximizer", so it must be stopped through the task (a plain
REM Stop-Process gets access denied) and the exe stays locked until it exits.
setlocal
cd /d "%~dp0"

echo == stop
powershell -NoProfile -Command "Stop-ScheduledTask -TaskName WindowMaximizer -ErrorAction SilentlyContinue; Start-Sleep -Seconds 3"

echo == build
dotnet build WindowMaximizer\WindowMaximizer.csproj -c Release --nologo -v q
if errorlevel 1 goto fail

echo == test
dotnet run --project WindowMaximizer.Tests -c Release --nologo
if errorlevel 1 goto fail

echo == start
powershell -NoProfile -Command "Start-ScheduledTask -TaskName WindowMaximizer; Start-Sleep -Seconds 4"
if errorlevel 1 goto fail

echo == verify
REM The running process must be newer than the exe, or the deploy silently left
REM the old build in place.
powershell -NoProfile -Command "$p=Get-Process WindowMaximizer -ErrorAction SilentlyContinue; if(-not $p){Write-Host 'FAIL: not running'; exit 1}; $b=(Get-Item 'WindowMaximizer\bin\Release\net10.0-windows\WindowMaximizer.exe').LastWriteTime; if($p.StartTime -lt $b){Write-Host ('FAIL: running since {0}, exe built {1}' -f $p.StartTime,$b); exit 1}; Write-Host ('OK: pid {0} running since {1}, exe built {2}' -f $p.Id,$p.StartTime,$b)"
if errorlevel 1 goto fail
exit /b 0

:fail
echo.
echo DEPLOY FAILED - the running app is still the previous build.
exit /b 1

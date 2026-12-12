@echo off
rem U Pharm runs as administrator, so RxScanner must too (otherwise Windows blocks typing into it)
net session >nul 2>&1
if errorlevel 1 (
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)
cd /d "%~dp0"
echo ============================================================
echo   RxScanner (100%% Offline Local Prescription Scanner)
echo ============================================================
echo   Stopping any previous RxScanner instance...
taskkill /f /im RxScanner.exe >nul 2>&1
rem Also stop an older copy still holding port 8080 (e.g. started as dotnet RxScanner.dll)
for /f "tokens=5" %%p in ('netstat -ano ^| findstr ":8080 " ^| findstr LISTENING') do taskkill /f /pid %%p >nul 2>&1
echo   Starting local server...
echo   Dashboard: http://localhost:8080
echo   (Close this window or press Ctrl+C to stop)
echo ============================================================
rem Browser is opened by the program after the server is ready
set RXSCANNER_OPEN_BROWSER=1
dotnet run --project src/RxScanner
pause

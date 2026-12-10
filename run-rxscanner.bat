@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ============================================================
echo   RxScanner (100%% Offline Local Prescription Scanner)
echo ============================================================
echo   Stopping any previous RxScanner instance...
taskkill /f /im RxScanner.exe >nul 2>&1
echo   Starting local server...
echo   Dashboard: http://localhost:8080
echo   (Close this window or press Ctrl+C to stop)
echo ============================================================
start "" "http://localhost:8080"
dotnet run --project src/RxScanner
pause

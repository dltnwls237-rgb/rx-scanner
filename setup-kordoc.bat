@echo off
cd /d "%~dp0"
echo ============================================================
echo   RxScanner - kordoc (PP-OCRv5 Korean) offline OCR setup
echo ============================================================
echo.
echo [1/2] Installing kordoc (pinned version)...
cd /d "%~dp0tools\kordoc"
call npm ci
if errorlevel 1 (
    echo [ERROR] npm ci failed. Check that Node.js 20 or later is installed.
    pause
    exit /b 1
)
echo.
echo [2/2] Downloading PP-OCRv5 Korean model (~19MB) and checking hashes...
node download_models.mjs
if errorlevel 1 (
    echo [ERROR] Model download failed. Check the network connection.
    pause
    exit /b 1
)
echo.
echo ============================================================
echo   Done. RxScanner will now use offline Korean OCR
echo   (KORDOC_OFFLINE=1, PP-OCRv5 Korean).
echo ============================================================
pause

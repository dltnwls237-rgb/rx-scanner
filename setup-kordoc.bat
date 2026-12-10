@echo off
chcp 65001 > nul
echo ============================================================
echo   RxScanner - kordoc (PP-OCRv5 Korean) 오프라인 OCR 설치
echo ============================================================
echo.
echo [1/2] kordoc 로컬 패키지 설치 중...
cd /d "%~dp0tools\kordoc"
call npm install
if errorlevel 1 (
    echo [오류] Node.js 20 이상이 설치되어 있는지 확인해 주세요.
    pause
    exit /b 1
)
echo.
echo [2/2] PP-OCRv5 Korean 모델(~19MB) 다운로드 및 무결성 검증 중...
node download_models.mjs
if errorlevel 1 (
    echo [오류] 모델 다운로드에 실패했습니다. 네트워크 연결을 확인해 주세요.
    pause
    exit /b 1
)
echo.
echo ============================================================
echo   설치 완료! 이제 RxScanner는 100%% 오프라인(KORDOC_OFFLINE=1)으로
echo   PP-OCRv5 Korean 고정밀 한글 OCR을 자동 사용합니다.
echo ============================================================
pause

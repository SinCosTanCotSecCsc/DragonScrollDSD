@echo off
setlocal
title exllamav3 - Qwen3.5-9B-exl3 (OpenAI :8100)
set "PY=python"
if exist "%LOCALAPPDATA%\Programs\Python\Python311\python.exe" set "PY=%LOCALAPPDATA%\Programs\Python\Python311\python.exe"
if not defined EXLLAMAV3_MODEL_DIR set "EXLLAMAV3_MODEL_DIR=E:\Models\exllamav3\Qwen3.5-9B-exl3-3.50bpw"
curl.exe -s -o NUL --noproxy "*" --max-time 2 http://127.0.0.1:8100/health
if not errorlevel 1 (
  echo exllamav3 server is already running at http://127.0.0.1:8100/v1
  timeout /t 3 >nul
  exit /b 0
)
echo Starting exllamav3 server for %EXLLAMAV3_MODEL_DIR% ...
echo Endpoint: http://127.0.0.1:8100/v1   ^(keep this window open while translating^)
echo Press Ctrl+C or close this window to stop the server.
echo.
"%PY%" "%~dp0exllamav3_server.py" -m "%EXLLAMAV3_MODEL_DIR%" -cs 12288 -cq 8 --port 8100 --log-file "%LOCALAPPDATA%\DragonScrollDSD\exllamav3-server.log"
echo.
echo Server stopped. If it exited with an error, read the messages above.
pause

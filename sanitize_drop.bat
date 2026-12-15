@echo off
rem Drag one or more .dat replays onto this file.
rem Output: sanitized_<sha256-8>.dat next to each source (--job-look --keep-race). Sources are never modified.
setlocal
set "SCRIPT=%~dp0replay_sanitize.py"
set "PY=python"
where py >nul 2>nul && set "PY=py -3"
if "%~1"=="" (
    echo Usage: drag one or more .dat files onto %~nx0
    pause
    exit /b 1
)
set "FAILED=0"

:next
if "%~1"=="" goto done
echo.
echo === %~nx1
%PY% -I "%SCRIPT%" "%~f1" --job-look --keep-race
if errorlevel 1 set "FAILED=1"
shift
goto next

:done
echo.
if "%FAILED%"=="1" (echo Some files FAILED. Nothing was written for them.) else (echo All files done.)
pause
exit /b %FAILED%

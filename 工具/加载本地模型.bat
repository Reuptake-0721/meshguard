@echo off
setlocal
set "MESHGUARD_LMS=%USERPROFILE%\.lmstudio\bin\lms.exe"
if not exist "%MESHGUARD_LMS%" (
    echo Install LM Studio and Qwen3.5-4B before using local AI mode.
    pause
    exit /b 1
)
"%MESHGUARD_LMS%" server start --bind 127.0.0.1 --port 1234
if errorlevel 1 goto failed
"%MESHGUARD_LMS%" load qwen3.5-4b --identifier meshguard --context-length 4096 --ttl 900 --yes
if errorlevel 1 goto failed
"%MESHGUARD_LMS%" ps
pause
exit /b 0
:failed
echo Check the LM Studio error above, or use offline rules in Unity.
pause
exit /b 1

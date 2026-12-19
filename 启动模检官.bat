@echo off
setlocal
if defined UNITY_EDITOR if exist "%UNITY_EDITOR%" goto open
set "UNITY_EDITOR=%~d0\unity\1\2022.3.22f1\Editor\Unity.exe"
if exist "%UNITY_EDITOR%" goto open
set "UNITY_EDITOR=%ProgramFiles%\Unity\Hub\Editor\2022.3.22f1\Editor\Unity.exe"
if exist "%UNITY_EDITOR%" goto open
echo Unity 2022.3.22f1 was not found. Open this folder in Unity Hub,
echo or set UNITY_EDITOR to the full path to Unity.exe.
pause
exit /b 1
:open
start "" "%UNITY_EDITOR%" -projectPath "%~dp0." -executeMethod MoJianGuan.MeshGuardWindow.OpenAtLaunch

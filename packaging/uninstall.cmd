@echo off
setlocal
if not exist "%~dp0uninstall.ps1" goto missing_script
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
set "RELAY_EXIT=%ERRORLEVEL%"
echo.
if not defined OC2_RELAY_NO_PAUSE pause
exit /b %RELAY_EXIT%

:missing_script
echo.
echo [MISSING_SCRIPT] 找不到同目录的 uninstall.ps1，不能继续卸载。
echo 这通常是因为你在压缩包的“预览”窗口里直接双击了脚本。
echo.
echo 请任选一种方式：
echo   1. 先把整个压缩包完整解压到普通文件夹，再双击 uninstall.cmd；
echo   2. 或直接双击“2-删除MOD.exe”（单文件卸载工具）。
echo.
if not defined OC2_RELAY_NO_PAUSE pause
exit /b 1
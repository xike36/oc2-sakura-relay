@echo off
setlocal
if not exist "%~dp0install.ps1" goto missing_script
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
set "RELAY_EXIT=%ERRORLEVEL%"
echo.
if not defined OC2_RELAY_NO_PAUSE pause
exit /b %RELAY_EXIT%

:missing_script
echo.
echo [MISSING_SCRIPT] 找不到同目录的 install.ps1，不能继续安装。
echo 这通常是因为你在压缩包的“预览”窗口里直接双击了脚本。
echo.
echo 请任选一种方式：
echo   1. 先把整个压缩包完整解压到普通文件夹，再双击 install.cmd；
echo   2. 或改用发给朋友的一键包：直接双击“1-安装MOD.exe”。
echo.
if not defined OC2_RELAY_NO_PAUSE pause
exit /b 1
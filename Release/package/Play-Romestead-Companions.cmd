@echo off
setlocal
pushd "%~dp0" || exit /b 1
if not exist "Romestead.exe" goto missing
if not exist "RomesteadAI\RomesteadPanel.dll" goto missing
if not exist "RomesteadAI\RomesteadGuard.dll" goto missing
if not exist "RomesteadAI\RomesteadTaskWorker.dll" goto missing
set "DOTNET_STARTUP_HOOKS=%CD%\RomesteadAI\RomesteadPanel.dll"
start "" "%CD%\Romestead.exe"
popd
exit /b 0

:missing
echo Extract all files into the game folder next to Romestead.exe.
popd
pause
exit /b 1

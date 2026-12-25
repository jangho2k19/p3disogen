@echo off
setlocal
set "FIRST=%~1"
if "%FIRST%"=="" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-AlignIsoDims.ps1"
) else if "%FIRST:~0,1%"=="-" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-AlignIsoDims.ps1" %*
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Run-AlignIsoDims.ps1" -TargetPath "%~1"
)

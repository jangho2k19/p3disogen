@echo off
setlocal
if "%~1"=="" (
    echo Usage: %~nx0 ^<input.pcf or folder^> [output_dir]
    exit /b 1
)
set "OUT_DIR=%~2"
if "%OUT_DIR%"=="" set "OUT_DIR=D:\VS\ISO\AUTOPLANT\OUT"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Convert-P3dPcfToAutoPlant.ps1" -InputPcf "%~1" -OutputDir "%OUT_DIR%"
exit /b %ERRORLEVEL%

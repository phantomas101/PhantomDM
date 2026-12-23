@echo off
rem PhantomDM Native Messaging host registration (Chrome/Edge/Firefox, HKCU).
rem Usage: install-native-host.bat <extension-id> [path-to-PhantomDM.NativeHost.exe]
rem        install-native-host.bat uninstall
setlocal
set "SCRIPT_DIR=%~dp0"
if /I "%~1"=="uninstall" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%install-native-host.ps1" -Uninstall
    goto :eof
)
if "%~1"=="" (
    echo Usage: install-native-host.bat ^<extension-id^> [host-exe-path]
    echo        install-native-host.bat uninstall
    exit /b 1
)
if "%~2"=="" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%install-native-host.ps1" -ExtensionId "%~1"
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%install-native-host.ps1" -ExtensionId "%~1" -HostPath "%~2"
)
endlocal

@echo off
:: Run as Administrator

set SERVICE_NAME=SparkPrintService
set DISPLAY_NAME=Spark Print Service
set DESCRIPTION=Socket-based POS thermal print server (WebSocket on port 5152)
set EXE_PATH=%~dp0SparkPrintService.exe

echo Installing %DISPLAY_NAME% ...
echo Exe path: %EXE_PATH%
echo.

:: Check the exe exists in the same folder
if not exist "%EXE_PATH%" (
    echo ERROR: SparkPrintService.exe not found in %~dp0
    echo Make sure you run this bat file from the published output folder.
    pause
    exit /b 1
)

:: Stop and remove existing service if present
sc query %SERVICE_NAME% >nul 2>&1
if %ERRORLEVEL% == 0 (
    echo Stopping existing service...
    sc stop %SERVICE_NAME% >nul 2>&1
    timeout /t 3 /nobreak >nul
    echo Removing existing service...
    sc delete %SERVICE_NAME%
    timeout /t 3 /nobreak >nul
)

:: Register the service
sc create %SERVICE_NAME% binPath= "%EXE_PATH%" DisplayName= "%DISPLAY_NAME%" start= auto
if %ERRORLEVEL% neq 0 (
    echo.
    echo ERROR: Failed to create service. Make sure you run this as Administrator.
    pause
    exit /b 1
)

:: Set description
sc description %SERVICE_NAME% "%DESCRIPTION%"

:: Set failure action: restart on crash
sc failure %SERVICE_NAME% reset= 60 actions= restart/5000/restart/10000/restart/30000

:: Start the service
echo Starting service...
sc start %SERVICE_NAME%
timeout /t 3 /nobreak >nul

:: Verify it is running
sc query %SERVICE_NAME% | find "RUNNING" >nul
if %ERRORLEVEL% == 0 (
    echo.
    echo Done! Service is RUNNING.
) else (
    echo.
    echo WARNING: Service registered but may not be running.
    echo Check Windows Event Viewer ^> Windows Logs ^> Application for error details.
    sc query %SERVICE_NAME%
)

echo.
echo   Dashboard : http://localhost:5152/dashboard
echo   WebSocket : ws://localhost:5152/ws
echo.
pause

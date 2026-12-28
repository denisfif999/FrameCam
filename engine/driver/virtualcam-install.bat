@echo off
@cd /d "%~dp0"
goto checkAdmin

:checkAdmin
	net session >nul 2>&1
	if %errorLevel% == 0 (
		echo.
	) else (
		echo Administrative rights are required, please re-run this script as Administrator.
		goto end
	)

set "ROOT=C:\ProgramData\FrameCam"
set "TARGET=%ROOT%\driver"
if not exist "%ROOT%" mkdir "%ROOT%"
if not exist "%TARGET%" mkdir "%TARGET%"

echo Setting permissions for Windows Frame Server and browser sandboxes...
icacls "%ROOT%" /grant "*S-1-5-32-545:(OI)(CI)(M)" /grant "*S-1-5-19:(OI)(CI)(RX)" /grant "*S-1-15-2-1:(OI)(CI)(RX)" >nul 2>&1

if exist "%~dp0FrameCamMF.dll" (
	echo Restarting Windows Camera Frame Server to load latest FrameCamMF.dll...
	powershell.exe -NoProfile -Command "Stop-Service -Name FrameServer -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 700"
	del /f /q "%TARGET%\FrameCamMF*.old*" >nul 2>&1
	echo Installing Windows 11 Media Foundation camera ^(FrameCam^)...
	copy /y "%~dp0FrameCamMF.dll" "%TARGET%\FrameCamMF.dll" >nul
	icacls "%TARGET%\FrameCamMF.dll" /grant "*S-1-5-32-545:(RX)" /grant "*S-1-5-19:(RX)" /grant "*S-1-15-2-1:(RX)" >nul 2>&1
	regsvr32.exe /s "%TARGET%\FrameCamMF.dll"
	net start FrameServer >nul 2>&1
	reg query "HKLM\SOFTWARE\Classes\CLSID\{7B3E4A12-8F29-4C6D-9E15-2A7C8B4D1E90}" >nul 2>&1
	if %errorLevel% == 0 (
		echo FrameCam ^(Windows 11 Media Foundation^) successfully installed!
		echo.
	) else (
		echo FrameCam MF installation failed.
		echo.
	)
)

copy /y "%~dp0obs-virtualcam-module32.dll" "%TARGET%\obs-virtualcam-module32.dll" >nul
copy /y "%~dp0obs-virtualcam-module64.dll" "%TARGET%\obs-virtualcam-module64.dll" >nul
if exist "%~dp0placeholder.png" copy /y "%~dp0placeholder.png" "%TARGET%\placeholder.png" >nul
icacls "%TARGET%" /grant "*S-1-15-2-1:(OI)(CI)(RX)" /grant "*S-1-5-32-545:(OI)(CI)(M)" /grant "*S-1-5-19:(OI)(CI)(RX)" /T >nul 2>&1

:install32DLL
	echo Installing 32-bit DirectShow fallback ^(OBS Virtual Camera^)...
	regsvr32.exe /i /s "%TARGET%\obs-virtualcam-module32.dll"

:install64DLL
	echo Installing 64-bit DirectShow fallback ^(OBS Virtual Camera^)...
	regsvr32.exe /i /s "%TARGET%\obs-virtualcam-module64.dll"
	echo.
	echo Done! Restart Chrome / Discord to see "FrameCam" in camera list.
	echo.

:end
	if /i "%~1"=="/nopause" exit /b 0
	if /i "%~1"=="/silent" exit /b 0
	pause
	exit /b 0

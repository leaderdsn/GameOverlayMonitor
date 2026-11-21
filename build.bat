@echo off
cd /d "%~dp0"
echo Building GameOverlayMonitor...
dotnet publish -c Release -o publish
if errorlevel 1 (
  echo.
  echo BUILD FAILED. Install .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
  pause
  exit /b 1
)
echo.
echo Done: publish\GameOverlayMonitor.exe
pause

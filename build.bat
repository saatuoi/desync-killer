@echo off
setlocal
title Desync Killer - build
rem Builds DesyncKiller.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Put this file next to DesyncKiller.cs and DesyncKiller.ico, then double-click it.

cd /d "%~dp0"
if not exist "DesyncKiller.cs" (
  echo DesyncKiller.cs not found next to build.bat
  pause
  exit /b 1
)

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo Could not find the .NET Framework 4 C# compiler.
  echo Turn on ".NET Framework 4.8 Advanced Services" in "Turn Windows features on or off", then run this again.
  pause
  exit /b 1
)

set "ICON="
if exist "DesyncKiller.ico" (set "ICON=/win32icon:DesyncKiller.ico") else (echo DesyncKiller.ico not found - building without an icon.)

if not exist dist mkdir dist
if exist "dist\DesyncMinimizer.exe" del /q "dist\DesyncMinimizer.exe"
echo Compiling...
"%CSC%" /nologo /target:winexe /optimize+ %ICON% /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:dist\DesyncKiller.exe DesyncKiller.cs
if errorlevel 1 (
  echo.
  echo Build failed - see the errors above.
  pause
  exit /b 1
)

echo Built: %CD%\dist\DesyncKiller.exe
start "" "dist\DesyncKiller.exe"

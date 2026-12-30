@echo off
setlocal
rem Build Prysm Folder (desktop basket) and its shell drop handler using the C# compiler
rem that ships with Windows (.NET Framework 4.8). Nothing else to install.
cd /d "%~dp0"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
set "MD=%WINDIR%\System32\WinMetadata"

echo [1/2] Building PrysmDrop.dll (Explorer drop handler)...
"%FW%\csc.exe" /nologo /target:library /optimize+ /codepage:65001 /out:"PrysmDrop.dll" PrysmDrop.cs
if errorlevel 1 goto :fail

echo [2/2] Building Prysm Folder.exe...
"%FW%\csc.exe" /nologo /target:winexe /optimize+ /nowarn:1690,162,649 /codepage:65001  /out:"Prysm Folder.exe" /win32icon:"%~dp0assets\PrysmFolder.ico" ^
  /r:"%MD%\Windows.Foundation.winmd" /r:"%MD%\Windows.UI.winmd" ^
  /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll /r:System.Numerics.dll /r:System.Numerics.Vectors.dll ^
  /r:System.Runtime.InteropServices.WindowsRuntime.dll /r:System.Management.dll ^
  PrysmFolder.cs
if errorlevel 1 goto :fail

echo Build succeeded:
echo   %~dp0PrysmDrop.dll
echo   %~dp0Prysm Folder.exe
exit /b 0

:fail
echo Build failed.
exit /b 1

@echo off
setlocal
rem Build the single-file per-user installer (embeds freshly built Prysm Folder.exe + PrysmDrop.dll).
cd /d "%~dp0"

set "VER=%~1"
if "%VER%"=="" (
  for /f "tokens=*" %%a in ('powershell -NoProfile -Command "if (Select-String -Path 'PrysmFolder.cs' -Pattern 'new Version\((\d+),\s*(\d+),\s*(\d+)\)') { $Matches[1] + '.' + $Matches[2] + '.' + $Matches[3] }"') do set "VER=%%a"
)
if "%VER%"=="" set "VER=1.0.4"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
set "MD=%WINDIR%\System32\WinMetadata"

call "%~dp0build.bat"
if errorlevel 1 exit /b 1

"%FW%\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 /out:"Prysm-Folder-Setup-v%VER%.exe" /win32icon:"%~dp0assets\PrysmFolder.ico" /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:"%~dp0Prysm Folder.exe",Payload.PrysmFolderExe /resource:"%~dp0PrysmDrop.dll",Payload.PrysmDropDll "%~dp0installer\Installer.cs"
if errorlevel 1 exit /b 1

echo Built "%~dp0Prysm-Folder-Setup-v%VER%.exe"
exit /b 0

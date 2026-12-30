@echo off
setlocal
rem Build the single-file per-user installer (embeds freshly built Prysm Folder.exe + PrysmDrop.dll).
cd /d "%~dp0"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
set "MD=%WINDIR%\System32\WinMetadata"

call "%~dp0build.bat"
if errorlevel 1 exit /b 1

"%FW%\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 /out:"Prysm-Folder-Setup-v1.0.0.exe" /win32icon:"%~dp0assets\PrysmFolder.ico" /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:"%~dp0Prysm Folder.exe",Payload.PrysmFolderExe /resource:"%~dp0PrysmDrop.dll",Payload.PrysmDropDll "%~dp0installer\Installer.cs"
if errorlevel 1 exit /b 1

echo Built "%~dp0Prysm-Folder-Setup-v1.0.0.exe"
exit /b 0

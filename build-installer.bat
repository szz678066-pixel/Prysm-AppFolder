@echo off
setlocal
rem Build the single-file per-user installer (embeds freshly built Prysm Folder.exe + PrysmDrop.dll).
cd /d "%~dp0"

set "VER=%~1"
if "%VER%"=="" (
  for /f "tokens=*" %%a in ('powershell -NoProfile -Command "$m = Select-String -Path 'PrysmFolder.cs' -Pattern 'new Version\((\d+),\s*(\d+),\s*(\d+)\)' | Select-Object -First 1; if ($m) { ($m.Matches[0].Groups[1].Value) + '.' + ($m.Matches[0].Groups[2].Value) + '.' + ($m.Matches[0].Groups[3].Value) }"') do set "VER=%%a"
)
if "%VER%"=="" set "VER=1.0.10"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"

call "%~dp0build.bat"
if errorlevel 1 exit /b 1

"%FW%\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 /out:"Prysm-Folder-Setup-v%VER%.exe" /win32icon:"%~dp0assets\PrysmFolder.ico" /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:"%~dp0Prysm Folder.exe",Payload.PrysmFolderExe /resource:"%~dp0PrysmDrop.dll",Payload.PrysmDropDll "%~dp0installer\Installer.cs"
if errorlevel 1 exit /b 1

echo Built "%~dp0Prysm-Folder-Setup-v%VER%.exe"
exit /b 0

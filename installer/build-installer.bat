@echo off
rem Builds OSP-Noise-Suppressor-Setup.exe. Run ..\build.bat first: this embeds build\app\OSP-Noise-Suppressor.exe and the two NAudio DLLs.
rem If you also built the VST3 plugin (plugin\build-plugin.bat), it is embedded too and the installer puts it in the app folder.
rem The Microsoft models are not embedded; the installer downloads and verifies them.
setlocal
cd /d "%~dp0.."
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist build\app\OSP-Noise-Suppressor.exe (echo Run build.bat first. & exit /b 1)
set PLUGIN=plugin\build\OSP Noise Suppressor.vst3\Contents\x86_64-win\OSP Noise Suppressor.vst3
set PRES=
if exist "%PLUGIN%" (set PRES=/resource:"%PLUGIN%",OSP-plugin.vst3) else echo Plugin not built, so the installer will not include it.
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /out:build\OSP-Noise-Suppressor-Setup.exe /win32icon:assets\app.ico /win32manifest:src\app.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.IO.Compression.FileSystem.dll /r:System.IO.Compression.dll ^
  /resource:build\app\OSP-Noise-Suppressor.exe,OSP-Noise-Suppressor.exe /resource:build\app\NAudio.Core.dll,NAudio.Core.dll /resource:build\app\NAudio.Wasapi.dll,NAudio.Wasapi.dll %PRES% ^
  installer\Setup.cs || exit /b 1
echo.
echo Built: %CD%\build\OSP-Noise-Suppressor-Setup.exe

@echo off
rem Builds StillvoiceCamera.dll (the Windows 11 virtual camera media source) with Visual Studio's C++ compiler.
rem Needs: Visual Studio (or Build Tools) with "Desktop development with C++" and a Windows 10/11 SDK. Output: ..\build\app\StillvoiceCamera.dll
setlocal
cd /d "%~dp0"
set "VS="
pushd "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer" || (echo Visual Studio was not found & exit /b 1)
for /f "usebackq delims=" %%I in (`.\vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%I"
popd
if not defined VS (echo Visual Studio with the C++ tools was not found & exit /b 1)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if not exist ..\build\app mkdir ..\build\app
if not exist ..\build\obj mkdir ..\build\obj
cl /nologo /LD /O2 /MT /W3 /Fo..\build\obj\ /Fe..\build\app\StillvoiceCamera.dll vcam.cpp /link /DEF:vcam.def mfplat.lib mf.lib mfuuid.lib mfsensorgroup.lib strmiids.lib ole32.lib advapi32.lib user32.lib || exit /b 1
del /q ..\build\app\StillvoiceCamera.lib ..\build\app\StillvoiceCamera.exp 2>nul
echo Built: %~dp0..\build\app\StillvoiceCamera.dll

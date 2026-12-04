@echo off
rem Builds and runs test-camera.cpp against ..\build\app\StillvoiceCamera.dll (build.bat / build-camera.bat make the DLL). No administrator rights needed, nothing is registered.
setlocal
cd /d "%~dp0"
set "VS="
pushd "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer" || (echo Visual Studio was not found & exit /b 1)
for /f "usebackq delims=" %%I in (`.\vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%I"
popd
if not defined VS (echo Visual Studio with the C++ tools was not found & exit /b 1)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if not exist ..\build\obj mkdir ..\build\obj
cl /nologo /EHsc /O2 /Fo..\build\obj\ /Fe..\build\app\test-camera.exe test-camera.cpp /link mfplat.lib mf.lib mfuuid.lib mfreadwrite.lib strmiids.lib ole32.lib user32.lib >nul || (echo test-camera did not compile & exit /b 1)
..\build\app\test-camera.exe ..\build\app\StillvoiceCamera.dll

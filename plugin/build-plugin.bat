@echo off
rem Builds "OSP Noise Suppressor.vst3" (a 64-bit VST3 effect) without CMake: compiles the plugin plus the few VST3 SDK sources it needs.
rem Needs Visual Studio 2022 (C++ x64) and the Windows SDK (for C++/WinRT). The SDK repos live in deps\ (see README.md in this folder).
setlocal
set ROOT=%~dp0
set DEPS=%ROOT%deps
set OUT=%ROOT%build
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
rem the SDK expects base\, pluginterfaces\ and public.sdk\ side by side, so copy the three repos into that layout (junctions need a local NTFS drive)
if not exist "%DEPS%\inc\base\source" robocopy "%DEPS%\vst3_base" "%DEPS%\inc\base" /E /XD .git /NFL /NDL /NJH /NJS >nul
if not exist "%DEPS%\inc\pluginterfaces\base" robocopy "%DEPS%\vst3_pluginterfaces" "%DEPS%\inc\pluginterfaces" /E /XD .git /NFL /NDL /NJH /NJS >nul
if not exist "%DEPS%\inc\public.sdk\source" robocopy "%DEPS%\vst3_public_sdk" "%DEPS%\inc\public.sdk" /E /XD .git samples /NFL /NDL /NJH /NJS >nul
if not exist "%OUT%\obj" mkdir "%OUT%\obj"
set INC=%DEPS%\inc
set BUNDLE=%OUT%\OSP Noise Suppressor.vst3\Contents\x86_64-win

cl /nologo /c /O2 /MD /EHsc /std:c++17 /utf-8 /W3 /wd4996 /wd4244 /wd4267 /wd4100 /DWIN32 /D_WINDOWS /DNDEBUG /DUNICODE /D_UNICODE /DRELEASE=1 /D_CRT_SECURE_NO_WARNINGS ^
  /I"%INC%" /I"%ROOT%src" /Fo"%OUT%\obj\\" ^
  "%ROOT%src\plugin.cpp" ^
  "%INC%\pluginterfaces\base\coreiids.cpp" "%INC%\pluginterfaces\base\funknown.cpp" "%INC%\pluginterfaces\base\ustring.cpp" "%INC%\pluginterfaces\base\conststringtable.cpp" ^
  "%INC%\base\source\baseiids.cpp" "%INC%\base\source\fbuffer.cpp" "%INC%\base\source\fdebug.cpp" "%INC%\base\source\fobject.cpp" "%INC%\base\source\fstreamer.cpp" "%INC%\base\source\fstring.cpp" "%INC%\base\source\updatehandler.cpp" "%INC%\base\thread\source\flock.cpp" ^
  "%INC%\public.sdk\source\common\commoniids.cpp" "%INC%\public.sdk\source\common\pluginview.cpp" "%INC%\public.sdk\source\main\pluginfactory.cpp" "%INC%\public.sdk\source\main\dllmain.cpp" "%INC%\public.sdk\source\main\moduleinit.cpp" ^
  "%INC%\public.sdk\source\vst\vstaudioeffect.cpp" "%INC%\public.sdk\source\vst\vstcomponent.cpp" "%INC%\public.sdk\source\vst\vstcomponentbase.cpp" "%INC%\public.sdk\source\vst\vsteditcontroller.cpp" ^
  "%INC%\public.sdk\source\vst\vstbus.cpp" "%INC%\public.sdk\source\vst\vstparameters.cpp" "%INC%\public.sdk\source\vst\vstinitiids.cpp" || exit /b 1

if not exist "%BUNDLE%" mkdir "%BUNDLE%"
link /nologo /DLL /OUT:"%BUNDLE%\OSP Noise Suppressor.vst3" "%OUT%\obj\*.obj" windowsapp.lib bcrypt.lib user32.lib advapi32.lib || exit /b 1
echo.
echo Built: %BUNDLE%\OSP Noise Suppressor.vst3

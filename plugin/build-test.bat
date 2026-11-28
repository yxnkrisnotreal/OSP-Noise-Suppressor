@echo off
rem Builds test\host_test.exe, a small VST3 host that loads the plugin and checks it. Run build-plugin.bat first.
setlocal
set ROOT=%~dp0
set INC=%ROOT%deps\inc
set OUT=%ROOT%build
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if not exist "%OUT%\testobj" mkdir "%OUT%\testobj"
cl /nologo /O2 /MD /EHsc /std:c++17 /utf-8 /W3 /wd4996 /wd4244 /wd4267 /wd4100 /DWIN32 /DNDEBUG /DRELEASE=1 /D_CRT_SECURE_NO_WARNINGS ^
  /I"%INC%" /Fo"%OUT%\testobj\\" /Fe"%OUT%\host_test.exe" "%ROOT%test\host_test.cpp" ^
  "%INC%\pluginterfaces\base\coreiids.cpp" "%INC%\pluginterfaces\base\funknown.cpp" "%INC%\pluginterfaces\base\ustring.cpp" "%INC%\pluginterfaces\base\conststringtable.cpp" ^
  "%INC%\base\source\baseiids.cpp" "%INC%\base\source\fobject.cpp" "%INC%\base\source\fstring.cpp" "%INC%\base\source\fbuffer.cpp" "%INC%\base\source\fdebug.cpp" "%INC%\base\source\updatehandler.cpp" "%INC%\base\thread\source\flock.cpp" ^
  "%INC%\public.sdk\source\common\commoniids.cpp" "%INC%\public.sdk\source\common\memorystream.cpp" "%INC%\public.sdk\source\vst\vstinitiids.cpp" user32.lib ole32.lib || exit /b 1
echo Built: %OUT%\host_test.exe

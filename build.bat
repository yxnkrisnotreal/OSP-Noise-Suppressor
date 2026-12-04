@echo off
rem Builds Stillvoice.exe with the C# compiler that ships with Windows (no Visual Studio / .NET SDK needed).
rem First run downloads NAudio (NuGet) and Microsoft's NSNet2 models (GitHub), about 35 MB, into build\app.
setlocal
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set WM=%WINDIR%\System32\WinMetadata
set NA=https://www.nuget.org/api/v2/package
set MS=https://raw.githubusercontent.com/microsoft/DNS-Challenge
if not exist build\app mkdir build\app
if not exist build\dl mkdir build\dl

if not exist build\app\NAudio.Wasapi.dll (
  for %%P in (NAudio.Core NAudio.Wasapi) do (
    curl -fsSL -o build\dl\%%P.zip %NA%/%%P/2.2.1 || exit /b 1
    tar -xf build\dl\%%P.zip -C build\dl lib/netstandard2.0/%%P.dll || exit /b 1
    copy /y build\dl\lib\netstandard2.0\%%P.dll build\app >nul
  )
)
if not exist build\app\nsnet2-20ms-48k-baseline.onnx curl -fsSL -o build\app\nsnet2-20ms-48k-baseline.onnx %MS%/v4dnschallenge_ICASSP2022/NSNet2-baseline/nsnet2-20ms-48k-baseline.onnx || exit /b 1
if not exist build\app\nsnet2-20ms-baseline.onnx curl -fsSL -o build\app\nsnet2-20ms-baseline.onnx %MS%/icassp2021-final/NSNet2-baseline/nsnet2-20ms-baseline.onnx || exit /b 1

call :check build\app\nsnet2-20ms-48k-baseline.onnx E7386855E8CB99B8B502EEDB891A243E8746C019B6D29327633E2344CA520453 || exit /b 1
call :check build\app\nsnet2-20ms-baseline.onnx 88429B6253600BE840AB816F46F466811D20078142FB12BFF8CAFE2B27BD4CA9 || exit /b 1
rem Virtual camera: person-matting model (MODNet, Apache-2.0), and the camera DLL when Visual Studio is installed (needs the Windows 11 SDK; the app builds without it)
if not exist build\app\modnet.onnx curl -fsSL -o build\app\modnet.onnx https://huggingface.co/Xenova/modnet/resolve/main/onnx/model.onnx || exit /b 1
call :check build\app\modnet.onnx 07C308CF0FC7E6E8B2065A12ED7FC07E1DE8FEBB7DC7839D7B7F15DD66584DF9 || exit /b 1
call camera\build-camera.bat >nul || echo Note: StillvoiceCamera.dll was not built, so the virtual camera is unavailable in this build.

"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /out:build\app\Stillvoice.exe /win32icon:assets\app.ico /win32manifest:src\app.manifest ^
  /r:build\app\NAudio.Core.dll /r:build\app\NAudio.Wasapi.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ^
  /r:"%FW%\System.Runtime.dll" /r:"%FW%\netstandard.dll" /r:"%FW%\System.Runtime.InteropServices.WindowsRuntime.dll" /r:"%FW%\System.Runtime.WindowsRuntime.dll" ^
  /r:"%WM%\Windows.AI.winmd" /r:"%WM%\Windows.Foundation.winmd" /r:"%WM%\Windows.Media.winmd" /r:"%WM%\Windows.Graphics.winmd" /r:"%WM%\Windows.Storage.winmd" /r:"%WM%\Windows.Devices.winmd" src\*.cs || exit /b 1
echo.
echo Built: %~dp0build\app\Stillvoice.exe
exit /b 0

:check
rem usage: call :check file expected-sha256  (deletes the file on mismatch so a re-run downloads it again)
set "H="
for /f "skip=1 delims=" %%L in ('certutil -hashfile "%~1" SHA256') do if not defined H set "H=%%L"
set "H=%H: =%"
if /i "%H%"=="%~2" exit /b 0
echo Hash mismatch for %~1, deleting it. Run again to re-download.
del "%~1"
exit /b 1

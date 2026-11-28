@echo off
rem Builds NoiseSuppressor.exe with the C# compiler that ships with Windows (no Visual Studio / .NET SDK needed).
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

"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /out:build\app\NoiseSuppressor.exe /win32icon:assets\app.ico /win32manifest:src\app.manifest ^
  /r:build\app\NAudio.Core.dll /r:build\app\NAudio.Wasapi.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  /r:"%FW%\System.Runtime.dll" /r:"%FW%\netstandard.dll" /r:"%FW%\System.Runtime.InteropServices.WindowsRuntime.dll" /r:"%FW%\System.Runtime.WindowsRuntime.dll" ^
  /r:"%WM%\Windows.AI.winmd" /r:"%WM%\Windows.Foundation.winmd" src\*.cs || exit /b 1
echo.
echo Built: %~dp0build\app\NoiseSuppressor.exe

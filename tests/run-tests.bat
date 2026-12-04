@echo off
rem Builds the app, then runs the offline self-checks: version sync, update logic (mocked GitHub replies), theme parser.
setlocal enabledelayedexpansion
cd /d "%~dp0.."
call "%~dp0..\build.bat" >nul || (echo BUILD FAILED & exit /b 1)
set A=
set B=
for /f "tokens=2 delims==," %%V in ('findstr /c:"public const string Version" installer\Setup.cs') do if not defined A set A=%%V
for /f "tokens=2 delims==;" %%V in ('findstr /c:"public const string Current" src\Updater.cs') do if not defined B set B=%%V
set A=!A:"=!
set A=!A: =!
set B=!B:"=!
set B=!B: =!
if "!A!"=="" (echo FAIL could not read the version & exit /b 1)
if not "!A!"=="!B!" (echo FAIL version mismatch: Setup !A! vs Updater !B! & exit /b 1)
build\app\Stillvoice.exe --updatetest & if errorlevel 1 (type build\app\updatetest.txt & exit /b 1)
build\app\Stillvoice.exe --themetest & if errorlevel 1 (echo FAIL themetest & exit /b 1)
rem virtual camera: logic + GPU blend + model (needs a Direct3D GPU: the test fails if Windows ML would silently use the CPU), then the camera DLL itself
build\app\Stillvoice.exe --camtest & if errorlevel 1 (type build\app\camtest.txt & exit /b 1)
type build\app\camtest.txt
if exist build\app\StillvoiceCamera.dll (call "%~dp0..\camera\test-camera.bat" || (echo FAIL camera DLL test & exit /b 1)) else echo SKIPPED camera DLL test: StillvoiceCamera.dll was not built
echo ALL PASSED (version %A%)

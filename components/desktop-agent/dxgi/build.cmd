@echo off
setlocal
if "%~1"=="" exit /b 2
if not defined VSCMD_VER (
  for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "vs=%%i"
)
if not defined VSCMD_VER call "%vs%\Common7\Tools\VsDevCmd.bat" -arch=x64
if not "%VSCMD_ARG_TGT_ARCH%"=="x64" exit /b 2
if not exist "%~f1" mkdir "%~f1"
pushd "%~f1" || exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /E main /Vn colorCode /Fh ColorCount.generated.h "%~dp0ColorCount.hlsl"
if errorlevel 1 exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /E main /D TRACK=1 /Vn trackCode /Fh ColorTrack.generated.h "%~dp0ColorCount.hlsl"
if errorlevel 1 exit /b 1
fxc /nologo /WX /O3 /T cs_5_0 /E main /D MOMENTS=1 /Vn momentCode /Fh ColorMoments.generated.h "%~dp0ColorCount.hlsl"
if errorlevel 1 exit /b 1
cl /nologo /W4 /WX /O2 /MT /EHsc /I. /LD "%~dp0Capture.cpp" d3d11.lib dxgi.lib /link /OUT:ahk_dxgi.dll
if errorlevel 1 exit /b 1
popd
echo DXGI_BUILD_OK

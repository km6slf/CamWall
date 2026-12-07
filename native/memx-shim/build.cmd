@echo off
rem Builds memx_shim.dll with the Visual Studio C++ tools (no CMake needed). Output: build\Release\memx_shim.dll
rem   build.cmd ["C:\Program Files\MemryX"]
setlocal
set "MX=%~1"
if "%MX%"=="" set "MX=C:\Program Files\MemryX"
set "HERE=%~dp0"
if defined VCINSTALLDIR goto build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS goto novs
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1

:build
if not exist "%HERE%build\Release" mkdir "%HERE%build\Release"
cl /nologo /LD /O2 /EHsc /std:c++17 /MD /utf-8 /W3 /DNOMINMAX /D_CRT_SECURE_NO_WARNINGS /I"%MX%\include" "%HERE%memx_shim.cpp" /Fo"%HERE%build\Release\\" /Fe"%HERE%build\Release\memx_shim.dll" /link /LIBPATH:"%MX%\lib" memx-accl.lib udriver.lib || exit /b 1
echo Built %HERE%build\Release\memx_shim.dll
exit /b 0

:novs
echo Visual Studio C++ build tools not found.
exit /b 1

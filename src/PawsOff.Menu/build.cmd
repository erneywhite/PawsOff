@echo off
rem Собирает PawsOff.Menu.dll и PawsOff.msix в папку из первого параметра. Нужны C++ Build Tools 2022 и Windows SDK.
setlocal
set "OUT=%~f1"
if "%~1"=="" exit /b 2
if not exist "%OUT%" mkdir "%OUT%"
set "VSROOT=%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools"
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
cl /nologo /utf-8 /std:c++20 /permissive- /W4 /WX /O2 /MT /EHsc /guard:cf /LD menu.cpp /Fo"%OUT%\\" /Fe"%OUT%\PawsOff.Menu.dll" /link /DEF:menu.def /guard:cf /CETCOMPAT || exit /b 1
del "%OUT%\menu.obj" "%OUT%\PawsOff.Menu.lib" "%OUT%\PawsOff.Menu.exp" 2>nul
if exist "%OUT%\package" rmdir /s /q "%OUT%\package"
mkdir "%OUT%\package"
copy /y AppxManifest.xml "%OUT%\package\" >nul
rem Картинку Windows берёт из папки программы, а упаковщик требует её и внутри.
copy /y PawsOff.Logo.png "%OUT%\package\" >nul
copy /y PawsOff.Logo.png "%OUT%\" >nul
makeappx pack /o /nv /d "%OUT%\package" /p "%OUT%\PawsOff.msix" >nul || exit /b 1
rmdir /s /q "%OUT%\package"

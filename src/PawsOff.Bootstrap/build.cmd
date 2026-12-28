@echo off
rem build.cmd <папка с файлами программы> <готовый установщик> <версия 1.2.3>
setlocal
if "%~3"=="" exit /b 2
set "FILES=%~f1"
set "OUT=%~f2"
set "VER=%~3"
set "OBJ=%~dp2obj"
if not exist "%OBJ%" mkdir "%OBJ%"
call "%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
cd /d "%~dp0"
>"%OBJ%\version.h" echo #define VERSION_NUMBERS %VER:.=,%,0
>>"%OBJ%\version.h" echo #define VERSION_TEXT "%VER%"
rc /nologo /i "%OBJ%" /fo "%OBJ%\setup.res" setup.rc || exit /b 1
rc /nologo /d REMOVER /i "%OBJ%" /fo "%OBJ%\remover.res" setup.rc || exit /b 1
set "FLAGS=/nologo /utf-8 /std:c++20 /permissive- /W4 /WX /O2 /MT /EHsc /guard:cf /DUNICODE /D_UNICODE"
cl %FLAGS% pack.cpp /Fo"%OBJ%\\" /Fe"%OBJ%\pack.exe" /link cabinet.lib || exit /b 1
rem Свои DLL ищем только в System32: рядом с установщиком в «Загрузках» могла лежать чужая.
set "LINKING=/SUBSYSTEM:WINDOWS /MANIFEST:EMBED /MANIFESTUAC:NO /MANIFESTINPUT:setup.manifest /DEPENDENTLOADFLAG:0x800 /guard:cf /CETCOMPAT /DELAYLOAD:userenv.dll /DELAYLOAD:cabinet.dll /DELAYLOAD:shell32.dll /DELAYLOAD:ole32.dll cabinet.lib shell32.lib ole32.lib user32.lib advapi32.lib userenv.lib delayimp.lib"
cl %FLAGS% setup.cpp "%OBJ%\setup.res" /Fo"%OBJ%\\" /Fe"%OBJ%\setup.exe" /link %LINKING% || exit /b 1
rem Тот же пускач без файлов внутри удаляет программу.
link /nologo "%OBJ%\setup.obj" "%OBJ%\remover.res" /OUT:"%FILES%\Uninstall.exe" %LINKING% || exit /b 1
pwsh -NoProfile -File list.ps1 "%FILES%" || exit /b 1
"%OBJ%\pack.exe" "%OBJ%\setup.exe" "%FILES%" "%OUT%"

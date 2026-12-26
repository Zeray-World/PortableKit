@echo off
chcp 936 >nul 2>nul
setlocal enabledelayedexpansion
title PortableKit Build

rem ============================================================
rem  PortableKit build script
rem  Compiles src\ into dist\ (two exes)
rem  Needs: .NET Framework 4.x (built into Windows)
rem  No hardcoded drive letters or user names.
rem ============================================================

cd /d "%~dp0"
set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

echo.
echo ================================================
echo   PortableKit Build
echo ================================================
echo.

rem ---- 1. locate csc.exe
set "CSC="
set "FW="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" (
    set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
) else if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" (
    set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
    set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
)

if not defined CSC (
    echo [ERROR] .NET Framework 4.x compiler not found.
    echo         Please install .NET Framework 4.8 and retry.
    pause
    exit /b 1
)

echo Compiler : !CSC!
echo Framework: !FW!

rem ---- 2. prefer Roslyn (modern syntax), fall back to built-in csc
set "CSC_REAL=!CSC!"
set "LANGARG="
if exist "%ROOT%\_tmp\downloads\roslyn\tools\csc.exe" (
    set "CSC_REAL=%ROOT%\_tmp\downloads\roslyn\tools\csc.exe"
    set "LANGARG=/langversion:7.3"
    echo Using : Roslyn
) else (
    echo Using : built-in csc
)

rem ---- 3. prepare output
if not exist "%ROOT%\dist" mkdir "%ROOT%\dist"
if not exist "%ROOT%\dist\bin" mkdir "%ROOT%\dist\bin"

rem ---- 4. compile launcher
echo.
echo [1/2] Compiling PortableLauncher.exe ...

"!CSC_REAL!" /nologo /target:winexe /platform:anycpu /optimize+ /warn:0 !LANGARG! ^
 /out:"%ROOT%\dist\bin\PortableLauncher.exe" ^
 /r:"!FW!\mscorlib.dll" ^
 /r:"!FW!\System.dll" ^
 /r:"!FW!\System.Core.dll" ^
 "%ROOT%\src\Common\Native.cs" ^
 "%ROOT%\src\Common\Proc.cs" ^
 "%ROOT%\src\Launcher\RegJournal.cs" ^
 "%ROOT%\src\Launcher\LauncherConfig.cs" ^
 "%ROOT%\src\Launcher\Launcher.cs" ^
 "%ROOT%\src\Launcher\Program.cs"

if errorlevel 1 (
    echo.
    echo [FAILED] Launcher compilation failed.
    pause
    exit /b 1
)
echo        OK

rem ---- 5. compile main program
echo.
echo [2/2] Compiling PortableKit.exe ...

"!CSC_REAL!" /nologo /target:winexe /platform:anycpu /optimize+ /warn:0 !LANGARG! ^
 /out:"%ROOT%\dist\PortableKit.exe" ^
 /r:"!FW!\mscorlib.dll" ^
 /r:"!FW!\System.dll" ^
 /r:"!FW!\System.Core.dll" ^
 /r:"!FW!\System.Drawing.dll" ^
 /r:"!FW!\System.Windows.Forms.dll" ^
 "%ROOT%\src\Common\Native.cs" ^
 "%ROOT%\src\Common\Proc.cs" ^
 "%ROOT%\src\Analyzer\PeInfo.cs" ^
 "%ROOT%\src\Analyzer\Signal.cs" ^
 "%ROOT%\src\Analyzer\SignalRules.cs" ^
 "%ROOT%\src\Analyzer\Analyzer.cs" ^
 "%ROOT%\src\Analyzer\Report.cs" ^
 "%ROOT%\src\Launcher\LauncherConfig.cs" ^
 "%ROOT%\src\Packer\Unpacker.cs" ^
 "%ROOT%\src\Packer\RegGenerator.cs" ^
 "%ROOT%\src\Packer\PackerEngine.cs" ^
 "%ROOT%\src\UI\Theme.cs" ^
 "%ROOT%\src\UI\Widgets.cs" ^
 "%ROOT%\src\UI\MainForm.cs" ^
 "%ROOT%\src\UI\Program.cs"

if errorlevel 1 (
    echo.
    echo [FAILED] Main program compilation failed.
    pause
    exit /b 1
)
echo        OK

rem ---- 6. copy unpacker tools
echo.
echo Copying unpacker tools to dist\bin ...
if exist "%ROOT%\bin\7za.exe"         copy /y "%ROOT%\bin\7za.exe"         "%ROOT%\dist\bin\" >nul
if exist "%ROOT%\bin\innoextract.exe" copy /y "%ROOT%\bin\innoextract.exe" "%ROOT%\dist\bin\" >nul
rem new innoextract (1.10-dev) needs its runtime DLLs alongside
for %%F in ("%ROOT%\bin\*.dll") do copy /y "%%F" "%ROOT%\dist\bin\" >nul

echo.
echo ================================================
echo   Build complete
echo ================================================
echo   Main    : dist\PortableKit.exe
echo   Launcher: dist\bin\PortableLauncher.exe
echo   Tools   : dist\bin\7za.exe, innoextract.exe
echo.
echo   Double-click dist\PortableKit.exe to start.
echo.
pause

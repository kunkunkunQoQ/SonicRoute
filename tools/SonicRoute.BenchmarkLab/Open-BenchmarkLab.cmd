@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "LAB_ROOT=%~dp0"
set "LAB_EXE=%LAB_ROOT%bin\Release\net8.0-windows\SonicRoute.BenchmarkLab.exe"
set "LAB_ACTION=studio"
if /i "%~1"=="--self-check" set "LAB_ACTION=verify"

where dotnet.exe >nul 2>&1
if errorlevel 1 (
    echo .NET 8 x64 SDK is required to build BenchmarkLab. 1>&2
    set "LAB_EXIT=2"
    goto finish
)

rem Resolve the SDK outside any repository-level global.json.
pushd "%TEMP%"
if errorlevel 1 (
    set "LAB_EXIT=2"
    goto finish
)
dotnet build "%LAB_ROOT%SonicRoute.BenchmarkLab.csproj" -c Release --nologo
set "LAB_EXIT=%ERRORLEVEL%"
popd
if not "%LAB_EXIT%"=="0" goto finish

pushd "%LAB_ROOT%"
if errorlevel 1 (
    set "LAB_EXIT=2"
    goto finish
)
if "%LAB_ACTION%"=="verify" (
    "%LAB_EXE%" verify --feature reports,statistics,sampling --json
) else (
    "%LAB_EXE%" studio %*
)
set "LAB_EXIT=%ERRORLEVEL%"
popd

:finish
if not "%LAB_EXIT%"=="0" echo BenchmarkLab returned exit code %LAB_EXIT%. 1>&2
if /i not "%BENCHMARKLAB_NO_PAUSE%"=="1" (
    if "%LAB_ACTION%"=="verify" pause
    if "%LAB_ACTION%"=="studio" if not "%LAB_EXIT%"=="0" pause
)
exit /b %LAB_EXIT%

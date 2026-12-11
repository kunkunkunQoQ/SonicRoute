@echo off
setlocal EnableExtensions DisableDelayedExpansion
for %%I in ("%~dp0..\..") do set "LAB_WORKSPACE=%%~fI"
call "%~dp0Open-BenchmarkLab.cmd" --workspace "%LAB_WORKSPACE%" %*
exit /b %ERRORLEVEL%

@echo off
setlocal EnableExtensions DisableDelayedExpansion
call "%~dp0Open-BenchmarkLab.cmd" --self-check
exit /b %ERRORLEVEL%

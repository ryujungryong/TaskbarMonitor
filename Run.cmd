@echo off
rem Runs the built overlay from bin\current, or falls back to `dotnet run`.
rem Never rebuilds, so a running instance is untouched.
rem Labels, not an `if (...)` block: %errorlevel% inside a block expands before the
rem exe runs and would always report 0, hiding the duplicate-instance exit code 3.
setlocal
set "CURRENT=%~dp0bin\current\TaskbarMonitor.exe"
if exist "%CURRENT%" goto run_current
dotnet run --project "%~dp0TaskbarMonitor.csproj" -c Release -- %*
exit /b %errorlevel%

:run_current
"%CURRENT%" %*
exit /b %errorlevel%

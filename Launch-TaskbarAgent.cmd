@echo off
setlocal
set "EXE10=%~dp0src\TaskbarAgent\bin\Release\net10.0-windows\TaskbarAgent.exe"
set "EXE8=%~dp0src\TaskbarAgent\bin\Release\net8.0-windows\TaskbarAgent.exe"

if exist "%EXE10%" (
    start "" "%EXE10%"
    exit /b 0
)
if exist "%EXE8%" (
    start "" "%EXE8%"
    exit /b 0
)

echo TaskbarAgent.exe nao encontrado. Execute primeiro: dotnet build TaskbarAgent.sln -c Release
pause
exit /b 1

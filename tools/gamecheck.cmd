@echo off
rem Что в обновлённой игре изменилось из того, на что опирается мод: docs\GAME_UPDATE_CHECK.md
chcp 65001 >nul
setlocal
set "ROOT=%~dp0.."
set "MOD=%ROOT%\src\bin\Release\VoxelTycoonMP.dll"
if not exist "%MOD%" set "MOD=%ROOT%\src\dist\VoxelTycoonMP.dll"
if not exist "%MOD%" (
  echo Нет собранной DLL мода: src\bin\Release или src\dist. Соберите мод с -p:MpSkipDeploy=true.
  exit /b 2
)
set "GAME=%ROOT%\..\VoxelTycoon_Data\Managed"
dotnet build "%~dp0gamecheck\gamecheck.csproj" -c Release --nologo -v q >nul || (
  echo Не собралась сама проверка: dotnet build tools\gamecheck
  exit /b 2
)
dotnet "%~dp0gamecheck\bin\Release\net8.0\gamecheck.dll" "%MOD%" --baseline "%~dp0gamecheck\baseline_0.90.0.1.txt" "%GAME%" %*
exit /b %ERRORLEVEL%

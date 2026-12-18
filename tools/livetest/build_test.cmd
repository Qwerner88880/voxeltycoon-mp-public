@echo off
setlocal
rem Live-test build: includes src\VoxelTycoonMP\LiveTest, which production excludes.
rem Output stays outside dist\obfuscated / release_build, so production artifacts and the
rem release pipeline are not overwritten. The test DLL is copied into Content for the stand.
cd /d "%~dp0..\..\src"
dotnet build VoxelTycoonMP.csproj -c Release -p:MpLiveTest=true -p:MpSkipDeploy=true -p:IntermediateOutputPath=obj\livetest\ -p:OutDir=bin\LiveTest\ --nologo
if errorlevel 1 (
    echo LIVE TEST BUILD FAILED
    exit /b 1
)
python ..\tools\gen_locales.py
if errorlevel 1 (
    echo LIVE TEST LOCALIZATION FAILED
    exit /b 1
)
copy /Y "bin\LiveTest\VoxelTycoonMP.dll" "..\..\Content\multiplayer_poc\VoxelTycoonMP.dll" >nul
if errorlevel 1 (
    echo LIVE TEST COPY FAILED
    exit /b 1
)
if not exist "..\..\Content\multiplayer_poc\mod.json" copy /Y "mod.json" "..\..\Content\multiplayer_poc\mod.json" >nul
echo LIVE TEST BUILD OK: bin\LiveTest\VoxelTycoonMP.dll to Content\multiplayer_poc

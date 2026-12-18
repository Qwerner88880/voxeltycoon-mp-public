@echo off
setlocal EnableExtensions EnableDelayedExpansion
rem Fast iteration loop: build WITHOUT deploy/obfuscation, then patchtest suites
rem via direct dll exec (no dotnet-run startup per suite, no double release build).
rem Usage: tools\fast.cmd [--json|--contracts|...]   (no args = --all)
rem NOT a substitute for verify_all: locale gate (MpLocaleFiles) and deploy are
rem skipped here on purpose - only the full gate proves them. Run before commit.
cd /d "%~dp0..\src"
echo === fast: build (MpSkipDeploy=true) ===
dotnet build VoxelTycoonMP.csproj -c Release -p:MpSkipDeploy=true --nologo -v q
if not !errorlevel! == 0 (
    echo FAST FAILED: build
    exit /b 1
)
cd /d "%~dp0..\patchtest"
echo === fast: build patchtest ===
dotnet build PatchTest.csproj -c Release --nologo -v q
if not !errorlevel! == 0 (
    echo FAST FAILED: patchtest build
    exit /b 1
)
echo === fast: patchtest %*
if "%~1"=="" (
    dotnet bin\Release\net8.0\PatchTest.dll --all
) else (
    dotnet bin\Release\net8.0\PatchTest.dll %*
)
if not !errorlevel! == 0 (
    echo FAST FAILED: patchtest
    exit /b 1
)
echo FAST OK

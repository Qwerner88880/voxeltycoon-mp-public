@echo off
rem Live run without hands (tools\livetest\LiveTest.ps1) - same parameters as the script.
rem Canonical run (defaults: big world save + late5 scenario + Follow on): LiveTest.cmd -Gate
rem Older example with overrides: tools\livetest\LiveTest.cmd -Save mp_b521d452.sav -Speed 8 -Duration 120
rem Last verdict: python tools\livetest\verdict.py --last
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0LiveTest.ps1" %*
exit /b %ERRORLEVEL%

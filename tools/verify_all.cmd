@echo off
setlocal EnableExtensions EnableDelayedExpansion
rem Any non-zero exit code fails the gate, negative ones included: a crashed .NET process
rem exits with -532462766, and "if errorlevel 1" is false for it.
rem ============================================================
rem  Р•РґРёРЅР°СЏ РїСЂРѕРІРµСЂРєР° РїСЂРѕРµРєС‚Р° VoxelTycoonMP РїРµСЂРµРґ РєРѕРјРјРёС‚РѕРј/СЂРµР»РёР·РѕРј.
rem  Release-СЃР±РѕСЂРєР°: РєРѕРјРїРёР»СЏС†РёСЏ + РёРЅРІР°СЂРёР°РЅС‚С‹ Р»РѕРєР°Р»РёР·Р°С†РёРё
rem  (gen_locales: РїР°СЂРЅРѕСЃС‚СЊ RU/EN, РєР°СЂС‚Р° reason-id) + Р°РІС‚РѕРґРµРїР»РѕР№
rem  DLL/mod.json РІ Content\multiplayer_poc.
rem  РџСЂРёРјРµС‡Р°РЅРёРµ: tools\_done\verify_split.py вЂ” РњРР“Р РђР¦РРћРќРќР«Р™ РёРЅСЃС‚СЂСѓРјРµРЅС‚
rem  (РїСЂРѕРІРµСЂРєР° СЂР°Р·СЂРµР·РѕРІ РїСЂРѕС‚РёРІ git-СЌС‚Р°Р»РѕРЅР° РЅР° РјРѕРјРµРЅС‚ СЂР°Р·СЂРµР·Р°);
rem  РґР»СЏ С‚РµРєСѓС‰РµРіРѕ РґРµСЂРµРІР° СЂРµР»РµРІР°РЅС‚РµРЅ С‚РѕР»СЊРєРѕ build-РіРµР№С‚ РЅРёР¶Рµ.
rem ============================================================
cd /d "%~dp0..\src"
echo === dotnet build -c Release (РєРѕРјРїРёР»СЏС†РёСЏ + РёРЅРІР°СЂРёР°РЅС‚С‹ + РґРµРїР»РѕР№) ===
dotnet build VoxelTycoonMP.csproj -c Release --nologo
if not !errorlevel! == 0 (
    echo VERIFY FAILED: СЃР±РѕСЂРєР°/РёРЅРІР°СЂРёР°РЅС‚С‹ РЅРµ РїСЂРѕС€Р»Рё
    exit /b 1
)
echo.
rem Р°РІС‚РѕС‚РµСЃС‚С‹ patchtest: СЂР°РЅСЊС€Рµ РЅРµ Р·Р°РїСѓСЃРєР°Р»РёСЃСЊ Р·РґРµСЃСЊ вЂ” РґРІР° С‚РµСЃС‚Р° РјРѕР»С‡Р° РїР°РґР°Р»Рё СЃ v188
echo === patchtest (С†РµР»Рё РїР°С‚С‡РµР№ + Р»РѕРіРёС‡РµСЃРєРёРµ РЅР°Р±РѕСЂС‹) ===
cd /d "%~dp0..\patchtest"
dotnet build PatchTest.csproj -c Release --nologo -v q
if not !errorlevel! == 0 (
    echo VERIFY FAILED: patchtest РЅРµ СЃРѕР±СЂР°Р»СЃСЏ
    exit /b 1
)
rem One --all process instead of 17x dotnet run: the suite list lives solely in
rem patchtest Program.cs Suites(), so a new suite cannot be silently skipped here.
rem Direct dll exec also drops the ~1s dotnet-run startup per suite. --all runs
rem every suite even after a failure and prints a table; rc!=0 fails the gate.
dotnet bin\Release\net8.0\PatchTest.dll --all
if not !errorlevel! == 0 (
    echo VERIFY FAILED: patchtest --all
    exit /b 1
)
echo.

rem Р”РІСѓС…РїСЂРѕС†РµСЃСЃРЅС‹Р№ С‚РµСЃС‚ СЃРµС‚РµРІРѕРіРѕ СЃР»РѕСЏ РїРѕ TCP (С…РѕСЃС‚ Рё РєР»РёРµРЅС‚ вЂ” РѕС‚РґРµР»СЊРЅС‹Рµ РїСЂРѕС†РµСЃСЃС‹,
rem РєР°Рє РґРІРµ РєРѕРїРёРё РёРіСЂС‹): СЂСѓРєРѕРїРѕР¶Р°С‚РёРµ, РєР°РґСЂС‹ РґРѕ 300 РљР‘, 200 СѓРїРѕСЂСЏРґРѕС‡РµРЅРЅС‹С… СЃРѕР±С‹С‚РёР№,
rem СЃРёРЅС…СЂРѕРЅРёР·Р°С†РёСЏ РІСЂРµРјРµРЅРё, РѕР±РЅР°СЂСѓР¶РµРЅРёРµ РѕС‚РєР»СЋС‡РµРЅРёСЏ. РҐРѕСЃС‚ СЃС‚Р°СЂС‚СѓРµС‚ РІ С„РѕРЅРµ С‡РµСЂРµР·
rem tools\pt_bg.cmd (РїРёС€РµС‚ РєРѕРґ РІРѕР·РІСЂР°С‚Р° РІ С„Р°Р№Р») Рё СЃРЅР°С‡Р°Р»Р° РїРѕРґРЅРёРјР°РµС‚ СЃР»СѓС€Р°С‚РµР»СЊ,
rem РєР»РёРµРЅС‚ вЂ” РЅР° РїРµСЂРµРґРЅРµРј РїР»Р°РЅРµ: РєРѕРґ РІРѕР·РІСЂР°С‚Р° РїСЂРѕРІРµСЂСЏРµРј Сѓ РћР‘Р•РРҐ СЃС‚РѕСЂРѕРЅ.
echo === protocoltest (TCP, РґРІР° РїСЂРѕС†РµСЃСЃР°) ===
cd /d "%~dp0..\protocoltest"
dotnet build ProtocolTest.csproj -c Release --nologo -v q
if not !errorlevel! == 0 (
    echo VERIFY FAILED: protocoltest РЅРµ СЃРѕР±СЂР°Р»СЃСЏ
    exit /b 1
)
del _pt_host.rc 2>nul
start "" /b cmd /c "%~dp0pt_bg.cmd" bin\Release\net8.0\ProtocolTest.exe host 25599 _pt_host.log _pt_host.rc
%SystemRoot%\System32\ping.exe -n 3 127.0.0.1 >nul
bin\Release\net8.0\ProtocolTest.exe client 25599 >_pt_client.log 2>&1
if not !errorlevel! == 0 (
    type _pt_client.log
    echo VERIFY FAILED: protocoltest client
    exit /b 1
)
set /a PT_WAIT=0
:pt_waitrc
if exist _pt_host.rc goto pt_donerc
%SystemRoot%\System32\ping.exe -n 2 127.0.0.1 >nul
set /a PT_WAIT+=1
if !PT_WAIT! lss 15 goto pt_waitrc
:pt_donerc
if not exist _pt_host.rc (
    type _pt_host.log 2>nul
    echo VERIFY FAILED: protocoltest host вЂ” РєРѕРґ РІРѕР·РІСЂР°С‚Р° РЅРµ РїРѕР»СѓС‡РµРЅ
    exit /b 1
)
set /p PT_HOSTRC=<_pt_host.rc
if not "%PT_HOSTRC%"=="0" (
    type _pt_host.log
    echo VERIFY FAILED: protocoltest host %PT_HOSTRC%
    exit /b 1
)
echo protocoltest: OK (host=0 client=0)
echo.

rem Р“РµР№С‚ РґРѕР»РіР°: С‡РёСЃР»Р° СЂР°Р·РґРµР»РѕРІ modernize audit РјРѕРіСѓС‚ С‚РѕР»СЊРєРѕ СѓРјРµРЅСЊС€Р°С‚СЊСЃСЏ
rem (baseline РІРµСЂСЃРёРѕРЅРёСЂСѓРµС‚СЃСЏ; СѓРјРµРЅСЊС€РµРЅРёРµ вЂ” РѕРє, СЂРѕСЃС‚/РЅРѕРІС‹Р№ СЂР°Р·РґРµР» вЂ” FAIL)
echo === audit gate (С‡РёСЃР»Р° РЅРµ СЂР°СЃС‚СѓС‚) ===
cd /d "%~dp0.."
if not exist _ilcheck mkdir _ilcheck
dotnet run --project tools/modernize -c Release -- audit _ilcheck\audit_current.txt
if not !errorlevel! == 0 (
    echo VERIFY FAILED: modernize audit РЅРµ СЃРѕР±СЂР°Р»СЃСЏ/РЅРµ РїСЂРѕС€С‘Р»
    exit /b 1
)
python tools\audit_gate.py tools\audit_baseline.txt _ilcheck\audit_current.txt
if not !errorlevel! == 0 (
    echo VERIFY FAILED: С‡РёСЃР»Р° Р°СѓРґРёС‚Р° РІС‹СЂРѕСЃР»Рё
    exit /b 1
)
echo.
echo OK: СЃР±РѕСЂРєР° С‡РёСЃС‚Р°СЏ, РёРЅРІР°СЂРёР°РЅС‚С‹ Р»РѕРєР°Р»РёР·Р°С†РёРё РїСЂРѕР№РґРµРЅС‹, С‚РµСЃС‚С‹ Р·РµР»С‘РЅС‹Рµ, Content РѕР±РЅРѕРІР»С‘РЅ.
echo РџРµСЂРµРґ РїСѓР±Р»РёРєР°С†РёРµР№ РІ Workshop РїСЂРѕРіРЅР°С‚СЊ СЂСѓС‡РЅС‹Рµ СЃС†РµРЅР°СЂРёРё РїСЂРёС‘РјРєРё
rem (С‡РµРє-Р»РёСЃС‚С‹: plans\02_active\ACCEPTANCE_ROADMAP.md, РёСЃС‚РѕСЂРёСЏ С„РёРєСЃРѕРІ РІ git log).

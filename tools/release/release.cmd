@echo off
rem Шаг 6 плана docs/RELEASE_PROTECTION_PLAN.md: сборка -> тесты -> N копий -> упаковка.
rem Пример: tools\release\release.cmd -Recipients SalamandraYT,Owner
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0release.ps1" %*
exit /b %ERRORLEVEL%

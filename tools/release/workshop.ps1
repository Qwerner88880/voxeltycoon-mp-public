<#
  Шаг 6.1 плана docs/RELEASE_PROTECTION_PLAN.md: сборка, которую игра загружает локально и которую
  кнопка «Опубликовать» уносит в приватный айтем Мастерской, — одна DLL на всех подписчиков.
  От release.ps1 (шаг 6, персональные копии) отличается только отсутствием личной метки получателя.
  На входе — уже собранная DLL с символом VTMP_RELEASE (её собирает цель MpDeploy в src\VoxelTycoonMP.csproj
  тем же способом, что и release.ps1).
    1) обфускация (obfuscate.ps1 с -ReleaseMarker: сборка без метки релизной сборки не выдаётся —
       без символа VTMP_RELEASE пустой слот в DLL означает «рабочая сборка», и обнуление 32 байт
       за магией выключало бы защиту целиком);
    2) срок действия (stamp_expiry.ps1): в релизной сборке пустой слот срока — истёкшая копия,
       поэтому сборка Мастерской не бывает «без срока»: срок один на всех подписчиков;
    3) anti-tamper хэш (stamp_antitamper.ps1) — обязательно последний побайтовый патч;
    4) повторная проверка verify_obfuscation.ps1 и verify_antitamper.ps1 на уже пропатченной DLL.
  При провале любого шага код выхода 1, в OutDir ничего не выдаётся.

  Пример:
    powershell -File tools\release\workshop.ps1 -Dll src\dist\release_build\VoxelTycoonMP.dll -OutDir src\dist\obfuscated -ExpiresOn 2027-11-28
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$OutDir,
  [Parameter(Mandatory = $true)][string]$ExpiresOn,
  [string]$Managed
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Dll)) { throw "Не найдена DLL: $Dll" }
# как в obfuscate.ps1: значение по умолчанию вычисляется в теле, а не в param() (особенность биндера
# PowerShell 5.1 при -File); пустой аргумент нативной команде и вовсе не передаётся
if (-not $Managed) { $Managed = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..', '..', 'VoxelTycoon_Data', 'Managed')) }
function Step($title) { Write-Host ''; Write-Host "=== $title ===" -ForegroundColor Cyan }

Step 'Обфускация (obfuscate.ps1, метка релизной сборки обязательна)'
# obfuscate.ps1 перед работой удаляет свой _work целиком, поэтому рабочий каталог этого скрипта
# лежит под ним и заполняется только после первого шага
$work = Join-Path $PSScriptRoot '_work\workshop_run'
$obfDir = Join-Path $work 'obf'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'obfuscate.ps1') `
  -Dll $Dll -OutDir $obfDir -Managed $Managed -SkipAntiTamper -ReleaseMarker
if ($LASTEXITCODE -ne 0) { throw 'obfuscate.ps1 провалился — сборка не выдаётся' }
$obfDll = Join-Path $obfDir 'VoxelTycoonMP.dll'
$mapping = Join-Path $obfDir 'Mapping.txt'

Step "Срок действия (до $ExpiresOn UTC включительно)"
$expiring = Join-Path $work 'expiring.dll'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_expiry.ps1') `
  -Dll $obfDll -ExpiresOn $ExpiresOn -Out $expiring
if ($LASTEXITCODE -ne 0) { throw 'stamp_expiry.ps1 провалился — сборка не выдаётся' }

# anti-tamper — ОБЯЗАТЕЛЬНО последний побайтовый патч: любая правка после него инвалидирует хэш
Step 'Anti-tamper (последний патч)'
$finalDll = Join-Path $work 'VoxelTycoonMP.dll'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_antitamper.ps1') `
  -Dll $expiring -Out $finalDll
if ($LASTEXITCODE -ne 0) { throw 'stamp_antitamper.ps1 провалился — сборка не выдаётся' }

Step 'Проверка финальной DLL'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_obfuscation.ps1') `
  -Original $Dll -Obfuscated $finalDll -Mapping $mapping -Managed $Managed
if ($LASTEXITCODE -ne 0) { throw 'verify_obfuscation.ps1 провалился — сборка не выдаётся' }
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'read_expiry.ps1') -Dll $finalDll
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_antitamper.ps1') -Dll $finalDll
if ($LASTEXITCODE -ne 0) { throw 'verify_antitamper.ps1 провалился — сборка не выдаётся' }

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
Copy-Item $finalDll (Join-Path $OutDir 'VoxelTycoonMP.dll') -Force
# Mapping.txt — это ключ к имёнам: хранить у себя, друзьям НЕ отдавать
Copy-Item $mapping (Join-Path $OutDir 'Mapping.txt') -Force
Write-Host "Готово: $OutDir\VoxelTycoonMP.dll — релизная сборка (символ VTMP_RELEASE), срок до $ExpiresOn UTC включительно (Mapping.txt рядом — не раздавать)"

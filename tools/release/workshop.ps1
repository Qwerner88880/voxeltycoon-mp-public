<#
  Сборка, которую игра загружает локально и которую кнопка «Опубликовать» уносит в Мастерскую, —
  одна DLL на всех подписчиков. Код открыт под MIT: DLL не обфусцируется и срока действия не имеет.
  На входе — уже собранная DLL с символом VTMP_RELEASE (её собирает цель MpDeploy в
  src\VoxelTycoonMP.csproj).
    1) метка релизной сборки: без символа VTMP_RELEASE сверка хэша в моде выключена, такая сборка
       не выдаётся;
    2) хэш файла (stamp_antitamper.ps1) — обязательно последний побайтовый патч;
    3) проверка хэша на готовой DLL (verify_antitamper.ps1).
  При провале любого шага код выхода 1, в OutDir ничего не выдаётся.

  Пример:
    powershell -File tools\release\workshop.ps1 -Dll src\dist\release_build\VoxelTycoonMP.dll -OutDir src\dist\release
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$OutDir
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Dll)) { throw "Не найдена DLL: $Dll" }
. (Join-Path $PSScriptRoot 'release_marker.ps1')

Assert-ReleaseMarker $Dll

$work = Join-Path $PSScriptRoot '_work\workshop_run'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path $work -Force | Out-Null
$finalDll = Join-Path $work 'VoxelTycoonMP.dll'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_antitamper.ps1') `
  -Dll $Dll -Out $finalDll
if ($LASTEXITCODE -ne 0) { throw 'stamp_antitamper.ps1 провалился — сборка не выдаётся' }
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_antitamper.ps1') -Dll $finalDll
if ($LASTEXITCODE -ne 0) { throw 'verify_antitamper.ps1 провалился — сборка не выдаётся' }

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
Copy-Item $finalDll (Join-Path $OutDir 'VoxelTycoonMP.dll') -Force
Write-Host "Готово: $OutDir\VoxelTycoonMP.dll — релизная сборка (символ VTMP_RELEASE), хэш файла вписан"

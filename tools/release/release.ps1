<#
  Шаг 6 плана docs/RELEASE_PROTECTION_PLAN.md: один конвейер для релизной сборки.
    1) сборка + тесты (tools\verify_all.cmd — build, patchtest, protocoltest, audit gate);
    1b) отдельная релизная DLL с символом VTMP_RELEASE (dotnet build без деплоя в игру): только в ней
        пустой слот anti-tamper или срока действия означает изменённый файл; метка сборки проверяется;
    2) обфускация один раз (obfuscate.ps1 — конфиг исключений + Obfuscar + verify_obfuscation.ps1,
       без anti-tamper — он вписывается позже, после остальных патчей);
    3) на каждого получателя — своя копия: водяной знак (stamp_watermark.ps1) + срок действия
       (stamp_expiry.ps1) + anti-tamper хэш (stamp_antitamper.ps1, обязательно последним), затем
       ПОВТОРНАЯ проверка verify_obfuscation.ps1 и verify_antitamper.ps1 на уже пропатченной DLL;
    4) упаковка: папка Content\multiplayer_poc (mod.json, localization, preview.png) + своя DLL -> zip.

  При провале любого шага сборка НЕ выдаётся (exit code 1), ничего в OutDir не остаётся от провалившегося
  получателя.

  Пример:
    powershell -File tools\release\release.ps1 -Recipients SalamandraYT,Owner -ExpiresInDays 60
    powershell -File tools\release\release.ps1 -Recipients SalamandraYT -SkipTests   # быстрый повтор упаковки
#>
param(
  [Parameter(Mandatory = $true)][string[]]$Recipients,
  [int]$ExpiresInDays = 60,
  [string]$Managed,
  [string]$ContentDir,
  [string]$OutDir,
  [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'

# устойчиво к обоим написаниям: -Recipients A,B (массив) и -Recipients "A,B" (одна строка через запятую,
# если кавычки/оболочка между вызовами схлопнули массив в одну строку)
$Recipients = $Recipients | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' }
if ($Recipients.Count -eq 0) { throw 'Не указано ни одного получателя (-Recipients)' }

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
# пути к игре — от расположения репозитория (mp_poc_work лежит в папке игры), а не жёстко E:\...
$gameRoot = Split-Path -Parent $repoRoot
if (-not $Managed) { $Managed = Join-Path $gameRoot 'VoxelTycoon_Data\Managed' }
if (-not $ContentDir) { $ContentDir = Join-Path $gameRoot 'Content\multiplayer_poc' }
if (-not $OutDir) { $OutDir = Join-Path $repoRoot 'release' }
$work = Join-Path $PSScriptRoot '_work\release_run'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path $work -Force | Out-Null

function Step($title) { Write-Host ''; Write-Host "=== $title ===" -ForegroundColor Cyan }

# --- 1. Сборка + тесты ---------------------------------------------------------------------
if ($SkipTests) {
  Step 'Сборка + тесты: ПРОПУЩЕНО (-SkipTests) — используется то, что уже собрано в src\bin\Release'
} else {
  Step 'Сборка + тесты (tools\verify_all.cmd)'
  & cmd /c "`"$repoRoot\tools\verify_all.cmd`""
  if ($LASTEXITCODE -ne 0) { throw "verify_all.cmd провалился (код $LASTEXITCODE) — релиз не собирается" }
}

$devDll = Join-Path $repoRoot 'src\bin\Release\VoxelTycoonMP.dll'
if (-not (Test-Path $devDll)) { throw "Не найдена собранная DLL: $devDll (нужна сборка -c Release)" }

# --- 1b. Релизная DLL ------------------------------------------------------------------------
# Символ VTMP_RELEASE отличает выданную копию от рабочей сборки стенда: только в ней пустой слот
# anti-tamper или срока действия означает изменённый файл. Тесты выше шли по рабочей сборке, где
# пустые слоты — норма, поэтому релизная DLL собирается отдельно, со своей промежуточной папкой
# (объектные файлы двух сборок не пересекаются), и в игру не деплоится.
Step 'Релизная DLL (символ VTMP_RELEASE)'
# вне рабочего каталога конвейера: obfuscate.ps1 перед работой удаляет свой _work целиком
$relOut = Join-Path $repoRoot 'src\dist\release_build'
& dotnet build (Join-Path $repoRoot 'src\VoxelTycoonMP.csproj') -c Release '-p:DefineConstants=TRACE%3BVTMP_RELEASE' "-p:OutDir=$relOut\" '-p:IntermediateOutputPath=obj\release_symbol\' '-p:MpSkipDeploy=true' --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet build с символом VTMP_RELEASE провалился (код $LASTEXITCODE) — релиз не собирается" }
$relDll = Join-Path $relOut 'VoxelTycoonMP.dll'
if (-not (Test-Path $relDll)) { throw "Релизная DLL не собрана: $relDll" }
# Метка сборки ищется до обфускации (HideStrings прячет строки): сборка без символа не выдаётся как релиз.
# Поиск побайтовый (Latin-1: байт = символ): строка лежит в куче строк как UTF-16 и может начинаться
# на нечётном смещении — декодирование всего файла как UTF-16 её размазывает
$relRaw = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($relDll))
$needle = [Text.Encoding]::GetEncoding(28591).GetString([Text.Encoding]::Unicode.GetBytes('VTMP release build'))
if (-not $relRaw.Contains($needle)) { throw 'В релизной DLL нет метки релизной сборки: символ VTMP_RELEASE не попал в компиляцию — релиз не собирается' }

# --- 2. Обфускация один раз (общая для всех получателей база) ------------------------------
Step 'Обфускация (obfuscate.ps1)'
$obfOut = Join-Path $work 'obf_base'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'obfuscate.ps1') `
  -Dll $relDll -OutDir $obfOut -Managed $Managed -SkipAntiTamper
if ($LASTEXITCODE -ne 0) { throw 'obfuscate.ps1 провалился — релиз не собирается' }
$obfDll = Join-Path $obfOut 'VoxelTycoonMP.dll'
$mapping = Join-Path $obfOut 'Mapping.txt'

if (-not (Test-Path $ContentDir)) { throw "ContentDir не найден: $ContentDir (mod.json/localization/preview.png)" }

$expiresOn = (Get-Date).AddDays($ExpiresInDays).ToString('yyyy-MM-dd')
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$results = @()

foreach ($recipient in $Recipients) {
  Step "Получатель: $recipient (срок до $expiresOn UTC включительно)"
  $recDir = Join-Path $work ("rec_" + ($recipient -replace '[^A-Za-z0-9_.-]', '_'))
  New-Item -ItemType Directory -Path $recDir -Force | Out-Null

  $watermarked = Join-Path $recDir 'watermarked.dll'
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_watermark.ps1') `
    -Dll $obfDll -Recipient $recipient -Out $watermarked
  if ($LASTEXITCODE -ne 0) { throw "stamp_watermark.ps1 провалился для '$recipient' — релиз не собирается" }

  $expiring = Join-Path $recDir 'expiring.dll'
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_expiry.ps1') `
    -Dll $watermarked -ExpiresOn $expiresOn -Out $expiring
  if ($LASTEXITCODE -ne 0) { throw "stamp_expiry.ps1 провалился для '$recipient' — релиз не собирается" }

  # anti-tamper — ОБЯЗАТЕЛЬНО последний побайтовый патч: любая правка после него инвалидирует хэш
  $finalDll = Join-Path $recDir 'VoxelTycoonMP.dll'
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_antitamper.ps1') `
    -Dll $expiring -Out $finalDll
  if ($LASTEXITCODE -ne 0) { throw "stamp_antitamper.ps1 провалился для '$recipient' — релиз не собирается" }

  # повторная проверка: байтовый патч не должен портить сборку (патчи/поля/перечисления на месте)
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_obfuscation.ps1') `
    -Original $relDll -Obfuscated $finalDll -Mapping $mapping -Managed $Managed
  if ($LASTEXITCODE -ne 0) { throw "verify_obfuscation.ps1 провалился для '$recipient' — релиз не собирается" }

  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'read_watermark.ps1') -Dll $finalDll
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'read_expiry.ps1') -Dll $finalDll
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_antitamper.ps1') -Dll $finalDll
  if ($LASTEXITCODE -ne 0) { throw "verify_antitamper.ps1 провалился для '$recipient' — релиз не собирается" }

  # упаковка: вся папка мода (mod.json, localization, preview.png) + своя DLL получателя
  $pkgRoot = Join-Path $recDir 'pkg\multiplayer_poc'
  New-Item -ItemType Directory -Path $pkgRoot -Force | Out-Null
  Get-ChildItem $ContentDir -Force | Where-Object { $_.Name -ne 'VoxelTycoonMP.dll' } | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $pkgRoot $_.Name) -Recurse -Force
  }
  Copy-Item $finalDll (Join-Path $pkgRoot 'VoxelTycoonMP.dll') -Force

  $safeName = $recipient -replace '[^A-Za-z0-9_.-]', '_'
  $zipPath = Join-Path $OutDir "VoxelTycoonMP_mp_${safeName}_$(Get-Date -Format 'yyyyMMdd').zip"
  if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
  Compress-Archive -Path (Join-Path $recDir 'pkg\*') -DestinationPath $zipPath
  $results += [pscustomobject]@{ Recipient = $recipient; ExpiresOn = $expiresOn; Zip = $zipPath }
}

Copy-Item $mapping (Join-Path $OutDir 'Mapping.txt') -Force

Step 'Готово'
$results | Format-Table -AutoSize
Write-Host "Mapping.txt сохранён в $OutDir — друзьям НЕ отдавать (по нему восстанавливаются имена)." -ForegroundColor Yellow

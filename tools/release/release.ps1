<#
  Личные копии мода с меткой получателя (обычная раздача идёт через Мастерскую, см. workshop.ps1).
    1) сборка + тесты (tools\verify_all.cmd — build, patchtest, protocoltest, audit gate);
    1b) отдельная релизная DLL с символом VTMP_RELEASE (dotnet build без деплоя в игру): только в ней
        пустой слот хэша означает изменённый файл; метка сборки проверяется;
    2) на каждого получателя — своя копия: метка (stamp_watermark.ps1) + хэш файла
       (stamp_antitamper.ps1, обязательно последним), затем проверка verify_antitamper.ps1;
    3) упаковка: папка Content\multiplayer_poc (mod.json, localization, preview.png) + своя DLL -> zip.

  При провале любого шага сборка НЕ выдаётся (exit code 1), ничего в OutDir не остаётся от провалившегося
  получателя.

  Пример:
    powershell -File tools\release\release.ps1 -Recipients SalamandraYT,Owner
    powershell -File tools\release\release.ps1 -Recipients SalamandraYT -SkipTests   # быстрый повтор упаковки
#>
param(
  [Parameter(Mandatory = $true)][string[]]$Recipients,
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
# хэша означает изменённый файл. Тесты выше шли по рабочей сборке, где
# пустые слоты — норма, поэтому релизная DLL собирается отдельно, со своей промежуточной папкой
# (объектные файлы двух сборок не пересекаются), и в игру не деплоится.
Step 'Релизная DLL (символ VTMP_RELEASE)'
$relOut = Join-Path $repoRoot 'src\dist\release_build'
& dotnet build (Join-Path $repoRoot 'src\VoxelTycoonMP.csproj') -c Release '-p:DefineConstants=TRACE%3BVTMP_RELEASE' "-p:OutDir=$relOut\" '-p:IntermediateOutputPath=obj\release_symbol\' '-p:MpSkipDeploy=true' --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet build с символом VTMP_RELEASE провалился (код $LASTEXITCODE) — релиз не собирается" }
$relDll = Join-Path $relOut 'VoxelTycoonMP.dll'
if (-not (Test-Path $relDll)) { throw "Релизная DLL не собрана: $relDll" }
. (Join-Path $PSScriptRoot 'release_marker.ps1')
Assert-ReleaseMarker $relDll

if (-not (Test-Path $ContentDir)) { throw "ContentDir не найден: $ContentDir (mod.json/localization/preview.png)" }

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$results = @()

foreach ($recipient in $Recipients) {
  Step "Получатель: $recipient"
  $recDir = Join-Path $work ("rec_" + ($recipient -replace '[^A-Za-z0-9_.-]', '_'))
  New-Item -ItemType Directory -Path $recDir -Force | Out-Null

  $watermarked = Join-Path $recDir 'watermarked.dll'
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_watermark.ps1') `
    -Dll $relDll -Recipient $recipient -Out $watermarked
  if ($LASTEXITCODE -ne 0) { throw "stamp_watermark.ps1 провалился для '$recipient' — релиз не собирается" }

  # anti-tamper — ОБЯЗАТЕЛЬНО последний побайтовый патч: любая правка после него инвалидирует хэш
  $finalDll = Join-Path $recDir 'VoxelTycoonMP.dll'
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_antitamper.ps1') `
    -Dll $watermarked -Out $finalDll
  if ($LASTEXITCODE -ne 0) { throw "stamp_antitamper.ps1 провалился для '$recipient' — релиз не собирается" }

  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'read_watermark.ps1') -Dll $finalDll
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
  $results += [pscustomobject]@{ Recipient = $recipient; Zip = $zipPath }
}

Step 'Готово'
$results | Format-Table -AutoSize

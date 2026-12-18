<#
  Обфускация релизной сборки одной командой (шаг 3 плана подготовлен здесь же):
    1) генерирует конфиг исключений по собранной DLL (gen_obfuscar_config.ps1);
    2) запускает Obfuscar;
    3) проверяет результат (verify_obfuscation.ps1) — при провале код выхода 1, сборка не выдаётся;
    4) вписывает anti-tamper хэш (stamp_antitamper.ps1) — ПОСЛЕДНИЙ шаг, если не передан -SkipAntiTamper
       (release.ps1 и workshop.ps1 передают его: там после этой базы ещё патчатся водяной знак и срок,
       и anti-tamper должен быть ПОСЛЕДНИМ патчем байт, иначе их правки инвалидируют хэш).
    5) с -ReleaseMarker требует в DLL метку релизной сборки (символ VTMP_RELEASE) — путь сборки
       Мастерской (цель MpDeploy, шаг 6.1 плана): рабочая сборка без символа не выдаётся.

  Обфускатор ставится один раз:
    dotnet tool install --tool-path tools\release\.tool Obfuscar.GlobalTool --version 2.2.50

  Пример:
    powershell -File tools\release\obfuscate.ps1 -Dll Content\multiplayer_poc\VoxelTycoonMP.dll -OutDir release\obf
#>
param(
  [Parameter(Mandatory = $true)][string]$Dll,
  [Parameter(Mandatory = $true)][string]$OutDir,
  [string]$Obfuscar,
  [string]$Managed,
  [switch]$SkipAntiTamper,
  [switch]$ReleaseMarker
)
$ErrorActionPreference = 'Stop'
if (-not $Managed) { $Managed = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..', '..', '..', 'VoxelTycoon_Data', 'Managed')) }
# ВАЖНО: $PSScriptRoot не раскрывается в значении по умолчанию ПАРАМЕТРА, когда в блоке param()
# есть хоть один Mandatory-параметр (баг/особенность биндера Windows PowerShell 5.1, -File)
# — поэтому вычисляем здесь, в теле скрипта, а не в самом param().
if (-not $Obfuscar) { $Obfuscar = Join-Path $PSScriptRoot '.tool\obfuscar.console.exe' }
if (-not (Test-Path $Obfuscar)) {
  throw "Obfuscar не найден: $Obfuscar. Установить: dotnet tool install --tool-path `"$PSScriptRoot\.tool`" Obfuscar.GlobalTool --version 2.2.50"
}

# Сборка Мастерской (цель MpDeploy, шаг 6.1 плана) обязана нести метку релизной сборки: только
# в сборке с символом VTMP_RELEASE пустой слот anti-tamper и срока означает изменённый файл.
# Рабочая сборка без символа в Мастерскую не выдаётся: в ней обнуление 32 байт за магией
# выключало защиту. Метка ищется до обфускации (HideStrings прячет строки). Поиск побайтовый
# (Latin-1: байт = символ): строка лежит в куче строк как UTF-16 и может начинаться на нечётном
# смещении — декодирование всего файла как UTF-16 её размазывает
if ($ReleaseMarker) {
  $releaseRaw = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($Dll))
  $releaseNeedle = [Text.Encoding]::GetEncoding(28591).GetString([Text.Encoding]::Unicode.GetBytes('VTMP release build'))
  if (-not $releaseRaw.Contains($releaseNeedle)) {
    throw 'В DLL нет метки релизной сборки: символ VTMP_RELEASE не попал в компиляцию — сборка не выдаётся'
  }
}
$work = Join-Path $PSScriptRoot '_work'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $work 'in'), (Join-Path $work 'out') | Out-Null
Copy-Item $Dll (Join-Path $work 'in\VoxelTycoonMP.dll')

$config = Join-Path $work 'obfuscar.xml'
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'gen_obfuscar_config.ps1') `
  -Dll (Join-Path $work 'in\VoxelTycoonMP.dll') -Out $config -Managed $Managed -InDir 'in' -OutDir 'out'
if ($LASTEXITCODE -ne 0) { throw 'gen_obfuscar_config failed' }

# Кэшированный в .tool Obfuscar бывает собран под рантайм, которого на машине нет
# (было: net9.0 при установленных 8.0/10.0 → «You must install or update .NET»).
# Катим вперёд ТОЛЬКО этот вызов (Major: 9.0 выполнится на 10.x); результат
# никуда не уходит мимо verify_obfuscation.ps1 ниже — гейт защиты не ослаблен.
$prevRollForward = $env:DOTNET_ROLL_FORWARD
$env:DOTNET_ROLL_FORWARD = 'Major'
Push-Location $work
try { & $Obfuscar $config; if ($LASTEXITCODE -ne 0) { throw 'Obfuscar failed' } }
finally {
  Pop-Location
  if ($null -ne $prevRollForward) { $env:DOTNET_ROLL_FORWARD = $prevRollForward }
  else { Remove-Item Env:\DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue }
}

& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'verify_obfuscation.ps1') `
  -Original (Join-Path $work 'in\VoxelTycoonMP.dll') -Obfuscated (Join-Path $work 'out\VoxelTycoonMP.dll') `
  -Mapping (Join-Path $work 'out\Mapping.txt') -Managed $Managed
if ($LASTEXITCODE -ne 0) { throw 'Проверка обфускации не пройдена — сборка не выдана' }

if (-not $SkipAntiTamper) {
  & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'stamp_antitamper.ps1') `
    -Dll (Join-Path $work 'out\VoxelTycoonMP.dll')
  if ($LASTEXITCODE -ne 0) { throw 'stamp_antitamper.ps1 провалился — сборка не выдана' }
}

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
Copy-Item (Join-Path $work 'out\VoxelTycoonMP.dll') (Join-Path $OutDir 'VoxelTycoonMP.dll') -Force
# Mapping.txt — это ключ к имёнам: хранить у себя, друзьям НЕ отдавать
Copy-Item (Join-Path $work 'out\Mapping.txt') (Join-Path $OutDir 'Mapping.txt') -Force
Write-Host "Готово: $OutDir\VoxelTycoonMP.dll (Mapping.txt рядом — не раздавать)"

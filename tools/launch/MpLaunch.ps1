# Лаунчер тест-стенда мультиплеера: спрашивает, какую копию мода запускать,
# если найдены обе (локальная Content/multiplayer_poc и Steam Workshop).
#
#   Локальная  -> mod.json включён + запуск игры с --no-remote-mods
#                 (воркшоп-паки не опрашиваются вовсе — штатный флаг игры)
#   Steam      -> mod.json переименован в mod.json.off (локальный пак скрыт,
#                 иначе игра грузит ОБЕ копии и мод честно отказывается от
#                 дубля) + обычный запуск
#
# Выбор не «липнет»: при следующем запуске лаунчера вопрос появится снова.

$ErrorActionPreference = 'Stop'

# ── пути ────────────────────────────────────────────────────────────────────
# gameRoot: launch\ -> tools\ -> mp_poc_work\ -> корень игры
$gameRoot  = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$localDir  = Join-Path $gameRoot 'Content\multiplayer_poc'
# Workshop-папка рядом с библиотекой игры: <библиотека>\steamapps\common\VoxelTycoon -> <библиотека>\steamapps\workshop
$steamapps = Split-Path -Parent (Split-Path -Parent $gameRoot)
$steamDir  = Join-Path $steamapps 'workshop\content\732050\3800352928'   # живой воркшоп-айтем мода
$appId     = 732050                                                      # VoxelTycoon

# ── что есть на диске ───────────────────────────────────────────────────────
$localOn   = (Test-Path (Join-Path $localDir 'VoxelTycoonMP.dll')) -and
             ((Test-Path (Join-Path $localDir 'mod.json')) -or (Test-Path (Join-Path $localDir 'mod.json.off')))
$steamOn   = Test-Path (Join-Path $steamDir 'VoxelTycoonMP.dll')

Add-Type -AssemblyName System.Windows.Forms

function Enable-LocalPack  { $on = Join-Path $localDir 'mod.json';     $off = Join-Path $localDir 'mod.json.off'
                             if (Test-Path $off) { Move-Item $off $on -Force } }
function Disable-LocalPack { $on = Join-Path $localDir 'mod.json';     $off = Join-Path $localDir 'mod.json.off'
                             if (Test-Path $on)  { Move-Item $on $off -Force } }

if ($localOn -and $steamOn) {
    $r = [System.Windows.Forms.MessageBox]::Show(
        "Найдены ДВЕ копии мультиплеера:`n`n  Локальная (тестовая): $localDir`n  Steam (Workshop):  $steamDir`n`n" +
        "ДА     — локальная тестовая копия`n" +
        "НЕТ    — Steam-копия (Workshop)`n" +
        "ОТМЕНА — не запускать",
        "VoxelTycoon MP: выбор копии",
        [System.Windows.Forms.MessageBoxButtons]::YesNoCancel,
        [System.Windows.Forms.MessageBoxIcon]::Question)
    if ($r -eq [System.Windows.Forms.DialogResult]::Cancel) { exit 0 }
    $useLocal = ($r -eq [System.Windows.Forms.DialogResult]::Yes)
}
elseif ($localOn) { $useLocal = $true }
elseif ($steamOn) { $useLocal = $false }
else {
    [System.Windows.Forms.MessageBox]::Show(
        "Копий мультиплеера не найдено ни в Content, ни в Workshop.`nИгра будет запущена без мода.",
        "VoxelTycoon MP", 'OK', 'Information') | Out-Null
    Start-Process "steam://rungameid/$appId/"
    exit 0
}

if ($useLocal) {
    Enable-LocalPack
    Start-Process "steam://rungameid/$appId//--no-remote-mods/"
} else {
    Disable-LocalPack
    Start-Process "steam://rungameid/$appId/"
}

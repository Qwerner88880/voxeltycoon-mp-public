<#
  Живой прогон без рук: два процесса игры (хост и гость) на отдельном рабочем столе Windows —
  окна не видны, фокус не перехватывается; результат читается по логам и скриншотам
  (tools\livetest\verdict.py). Сетевой транспорт настоящий, задержка сети — искусственная
  (флаги lag/jitter, кадры приходят в мод позже).

  Канонический запуск (большой мир + сценарий late5 + гейт — всё по умолчанию):
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\livetest\LiveTest.ps1 -Gate

  -Save        сейв-источник (файл из папки сохранений игры), по умолчанию
               imkizygiv45.cloud.sav — большой мир с 16 машинами; на время прогона
               копируется в vtmp-livetest.sav — сохранения игрока не трогаются.
               Быстрый малый мир — fixture-livetest.sav (конечные деньги, loans=20,
               tracked ~605; чеканка — scenarios\fixture_mint.txt, свойства — CLAUDE.md)
  -Gate        сначала пройти гейт tools\verify_all.cmd (production-сборка без LiveTest,
               инварианты и patchtest), затем собрать тестовую копию с LiveTest в Content
  -HostOnly    прогнать одного хоста (дымовой тест стенда)
  -Visible     запустить на рабочем столе игрока (отладка стенда)
  -Build       сначала собрать тестовую копию мода с LiveTest (без verify_all)
  -WithMods    загрузить и моды из Мастерской (по умолчанию — только базовый пак и локальный мод)
  -KeepRuns/-NoPrune/-PruneOnly  retention _livetest: новейшие целиком, старше — пройденные сносятся, прочие урезаются до вердикта и логов; -PruneOnly — только чистка
  -Follow      по умолчанию ВКЛЮЧЁН: камера обеих сторон держится за первой едущей машиной;
               -NoFollow выключает (гость получает позиции только машин возле сохранённой в
               сейве точки обзора — такие прогоны несопоставимы с каноническими)
  -Guests      число гостей (по умолчанию 1), -GuestGap - пауза между их запусками (сек). При двух и
               больше хост получает steam=0: все процессы стенда под одним Steam-аккаунтом, а второй пир с тем
               же SteamId мод считает повторным входом и заменяет первого гостя (по правилам мода).
               Хост с steam=0 принимает пиры без билета - путь LAN; вход трёх разных Steam-аккаунтов
               на одной машине не воспроизводится. Гости нумеруются: guest, guest2, guest3...; в сценарии
               их шаги - role=guest2 и так далее (часы каждого гостя свои, с учётом его запуска)
  -Join        адрес входа гостя: 127.0.0.1 (TCP, по умолчанию) или sns:<SteamID64>

  -KillGuestAt через сколько секунд после запуска гостя убить его процесс (0 — не убивать);
               через -RejoinDelay секунд (по умолчанию 15) гость запускается заново с life=2 — тем же
               именем и личностью, вход снова с нуля (INGAME 11.2: «пауза ждём… → вернулся»). Шаги
               сценария с life=2 исполняет только вторая жизнь, шаги без life= — только первая.
               В папке прогона появляется rejoin.txt — по нему вердикт включает суд возврата (ж)
  -KillHostAt  через сколько секунд после запуска хоста убить его процесс (0 — не убивать); через
               -HostRelaunchDelay секунд (по умолчанию 10) хост поднимается снова с life=2 на своём
               контрольном сейве mp_*.sav (запись при входе гостя): журнал операций повторяет всё
               сделанное после сейва (INGAME 12.4), живой гость переподключается сам. В папке прогона
               появляется hostkill.txt — по нему вердикт включает суд возврата хоста (з)
  -Scenario    файл сценария действий «игрока» (строки «t=<сек> <kind> [target]»), по умолчанию
               tools\livetest\scenarios\late5.txt; пустая строка — играть без сценария

  Production-сборка (tools\verify_all.cmd и релизный конвейер) больше не содержит LiveTest:
  в неё входят только заглушки, а тестовый драйвер живёт в тестовой копии
  (tools\livetest\build_test.cmd, MpLiveTest=true). После живых прогонов в Content остаётся
  тестовая DLL; перед публикацией/релизом запусти tools\verify_all.cmd, чтобы вернуть production.

  Перед запуском игр стенд проверяет сам оракул (oracle_selftest.py): сломанный судья
  обходится дороже отсутствия вердикта. Steam, нужный обоим процессам для Steam API, стенд
  поднимает сам невидимо (-silent, без окна) и закрывает после прогона (-shutdown);
  живой клиент не трогает. Код выхода скрипта = код вердикта: 0 — утверждения чисты,
  1 — ПРОВАЛ или регрессия скачков (metrics.csv).
  Тестовый процесс не пишет настройки мода, не делает автосейвов, закрывается сам по таймеру.
  Стенд не отказывается стартовать из-за другой игры на машине: он идёт, а фактический
  fps оценивает verdict.py (ниже 20 кадров/с — прогон помечается как несопоставимый).
  -IgnoreBusyMachine оставлен для совместимости и больше ничего не меняет.
#>
param(
  # канонический мир проверки: 16 машин, поезда с маршрутами (см. tools\livetest в знании)
  [string]$Save = 'imkizygiv45.cloud.sav',
  [int]$Speed = 8,
  [int]$Duration = 240,
  [int]$Lag = 40,
  [int]$Jitter = 15,
  [int]$JoinDelay = 45,
  [int]$StartDelay = 25,
  [int]$Fps = 30,
  [int]$Shot = 15,
  [string]$Join = '127.0.0.1',
  # число гостей и пауза между их запусками: вход идёт по одному, пока хост передаёт мир первому,
  # второму прилетит отказ «хост сейчас принимает другого игрока», а вход гостя стенда - однократный
  [int]$Guests = 1,
  [int]$GuestGap = 45,
  # убийство гостя и подъём его заново (жизнь 2): секунды от запуска процесса гостя
  [int]$KillGuestAt = 0,
  [int]$RejoinDelay = 15,
  # убийство хоста и подъём заново на его контрольном сейве (жизнь 2): секунды от запуска процесса хоста
  [int]$KillHostAt = 0,
  [int]$HostRelaunchDelay = 10,
  # Файл сценария действий «игрока»: прокидывается обеим копиям игры как script=<файл>
  # и копируется в папку прогона как scenario.txt, чтобы verdict.py сверял доставку по нему
  [string]$Scenario = 'tools\livetest\scenarios\late5.txt',
  # второй мир прогона: копируется в vtmp-livetest-b.sav, на него ссылаются шаги save= сценария
  [string]$SecondSave = '',
  [switch]$Gate,
  [switch]$HostOnly,
  [switch]$NewGame,
  [switch]$Visible,
  [switch]$Build,
  [switch]$WithMods,
  # Follow по умолчанию включён: потерянный при перепечатывании ключа -Follow делал прогон
  # несопоставимым (камера стоит на месте точки обзора сейва, остальной мир экстраполируется)
  [switch]$NoFollow,
  # оставлен для совместимости: стенд больше не отказывается из-за другой игры на машине
  [switch]$IgnoreBusyMachine,
  # Retention папки _livetest: целиком держатся только новейшие KeepRuns прогонов;
  # старше — пройденные удаляются, остальные урезаются до verdict.txt и логов
  # (сейвы/скриншоты/дампы сносились как главный объём). -NoPrune отключает,
  # -PruneOnly — только чистка без запуска игр
  [int]$KeepRuns = 20,
  [switch]$NoPrune,
  [switch]$PruneOnly
)
$Follow = -not $NoFollow
if ($NewGame) { $HostOnly = $true }
# Сценарии с жёсткими предусловиями мира: на fixture-livetest.sav их целей нет
# (production1: у компании нет Device; storage1: нет Warehouse) — только imkizyg.
# Карта применяется лишь когда -Save не передан явно.
$savedByScenario = @{
  'production1.txt' = 'imkizygiv45.cloud.sav'
  'storage1.txt'    = 'imkizygiv45.cloud.sav'
  # малый мир с конечными деньгами; раздельный режим включает первый шаг сценария
  'separate1.txt'          = 'fixture-livetest.sav'
  'separate_contracts.txt' = 'fixture-livetest.sav'
  'separate_progress.txt'  = 'fixture-livetest.sav'
  'separate_license.txt'   = 'fixture-livetest.sav'
  'separate_trio.txt'      = 'fixture-livetest.sav'
  'guest_route.txt'        = 'fixture-livetest.sav'
  # многократные загрузки в одном процессе: малый мир, чтобы прогон был коротким
  'reenter3.txt'           = 'fixture-livetest.sav'
  'reloadworld.txt'        = 'fixture-livetest.sav'
  # сирота ModManager: один хост, два разных сейва
  'orphan_revive.txt'      = 'fixture-livetest.sav'
  'orphan_double.txt'      = 'fixture-livetest.sav'
  # партия с данными мода; второй мир (-SecondSave) — сейв без них
  'hostswitch.txt'         = 'fixture-livetest.sav'
}
if (-not $PSBoundParameters.ContainsKey('Save') -and $Scenario -and $savedByScenario.ContainsKey((Split-Path -Leaf $Scenario))) {
  $Save = $savedByScenario[(Split-Path -Leaf $Scenario)]
  Write-Host ("сейв по сценарию: {0} -> {1}" -f (Split-Path -Leaf $Scenario), $Save)
}
$ErrorActionPreference = 'Stop'
# консоль PowerShell без кодовой страницы печатает кириллицу в cp866 и превращает лог
# прогона в кракозябры (вывод python идёт в UTF-8 и проходит нормально) — фиксируем UTF-8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$gameRoot = Split-Path -Parent $repoRoot
$exe = Join-Path $gameRoot 'VoxelTycoon.exe'
$saves = Join-Path $env:USERPROFILE 'AppData\LocalLow\VoxelTycoon\VoxelTycoon\Saves'
$verdict = Join-Path $PSScriptRoot 'verdict.py'
$testSave = 'vtmp-livetest.sav'
# два убийства в одном прогоне не бывает: суд возврата один — гостя (ж) или хоста (з)
if ($KillHostAt -gt 0 -and ($KillGuestAt -gt 0 -or $HostOnly -or $Guests -gt 1)) {
  throw '-KillHostAt не сочетается с -KillGuestAt, -HostOnly и -Guests больше 1: один прогон — одно убийство, пара «хост + гость»'
}

# Прогон не оставляет следов в списке сохранений: тестовая копия сейва и всё, что мод
# записал за прогон (его контрольные точки получают случайные имена mp_*.sav), удаляются.
# Чужое не трогается: только файлы, которых не было до прогона, и только с тестовыми
# именами игроков в метаданных мода — облачный сейв Steam, пришедший за время прогона,
# под правило не попадает. Файлы с именем тестовой копии (vtmp-livetest*) — всегда стенда;
# чекпоинт миграции ModeMigration тоже пишет vtmp-* и удаляет сам только при успешном
# завершении, а стенд игры добивает по таймеру — его свежие чекпоинты чистим здесь,
# прежние (до прогона) не трогаем
function Remove-TestSaveArtifacts([string[]]$before) {
  $victims = @()
  foreach ($file in @(Get-ChildItem $saves -File)) {
    if ($file.Name -like 'vtmp-livetest*') { $victims += $file.FullName; continue }
    if ($before -contains $file.Name) { continue }
    # журнал мира без слота: пока гость не вошёл и мод не перевязал журнал на свой контрольный
    # сейв, операции пишутся в общий mp.opsjournal; прогон, оборванный до входа гостя (или
    # убитый), оставляет его. Только новый за прогон: прежний может быть от игры владельца
    if ($file.Name -eq 'mp.opsjournal') { $victims += $file.FullName; continue }
    if ($file.Name -like 'vtmp-migration-checkpoint*') { $victims += $file.FullName; continue }
    if ($file.Name -notlike 'mp_*') { continue }
    $base = $file.Name -replace '(\.sav.*|\.opsjournal)$', ''
    $sidecar = Join-Path $saves ($base + '.sav.mpmeta.json')
    if ((Test-Path $sidecar) -and (Select-String -Path $sidecar -Pattern 'LT-Guest|LT-Host' -Quiet)) {
      $victims += $file.FullName
    }
  }
  foreach ($victim in $victims) { Remove-Item $victim -Force -ErrorAction SilentlyContinue }
  if ($victims.Count -gt 0) { Write-Host ("убрано из папки сохранений файлов тестового прогона: {0}" -f $victims.Count) }
}

# ── retention папки прогонов ────────────────────────────────────────────────
# Без политики _livetest росла неограниченно (215 прогонов / 24 ГБ к декабрю):
# каждый прогон — копия мира в сейвах сторон плюс скриншоты и дампы. Держатся
# целиком только новейшие KeepRuns; older passed сносятся (их вердикты —
# «пройден», история есть в git FIX_LOG и рутовых *_out), остальные урезаются
# до verdict.txt, scenario/mode и логов — разобрать старый провал по логам
# можно, объём сейвов не платится. Не-датируемые папки (game — переиспользуемая
# копия игры гостя, fake-probe-*) никогда не трогаются.
function Prune-LivetestRuns {
  $root = Join-Path $repoRoot '_livetest'
  if (-not (Test-Path $root)) { return }
  $runs = @(Get-ChildItem $root -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}-' } | Sort-Object Name -Descending)
  $kept = @{}
  $runs | Select-Object -First $KeepRuns | ForEach-Object { $kept[$_.FullName] = $true }
  $deleted = 0; $trimmed = 0; $freedBytes = [long]0
  foreach ($runDir in $runs) {
    if ($kept.ContainsKey($runDir.FullName)) { continue }
    $beforeBytes = (Get-ChildItem $runDir.FullName -Recurse -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
    if ($null -eq $beforeBytes) { $beforeBytes = 0 }
    $verdictFile = Join-Path $runDir.FullName 'verdict.txt'
    $passed = $false
    if (Test-Path $verdictFile) {
      $passed = [bool](Select-String -Path $verdictFile -Pattern 'ВЕРДИКТ: ПРОЙДЕН' -Encoding UTF8 -Quiet)
    }
    if ($passed) {
      Remove-Item $runDir.FullName -Recurse -Force
      $deleted++
      $freedBytes += [long]$beforeBytes
    }
    else {
      $keepPaths = @{}
      foreach ($f in @(Get-ChildItem $runDir.FullName -Recurse -File -ErrorAction SilentlyContinue)) {
        if ($f.Name -eq 'verdict.txt' -or $f.Name -like 'mp-*.log' -or $f.Name -eq 'Player.log' -or $f.Name -like 'shared-*.log' -or $f.Name -in @('mode.txt', 'scenario.txt', 'rejoin.txt', 'hostkill.txt')) {
          $keepPaths[$f.FullName] = [long]$f.Length
        }
      }
      $keptBytes = [long]0
      foreach ($p in $keepPaths.Keys) { $keptBytes += $keepPaths[$p] }
      foreach ($f in @(Get-ChildItem $runDir.FullName -Recurse -File -ErrorAction SilentlyContinue)) {
        if (-not $keepPaths.ContainsKey($f.FullName)) { Remove-Item $f.FullName -Force -ErrorAction SilentlyContinue }
      }
      Get-ChildItem $runDir.FullName -Recurse -Directory -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
        if (-not (Get-ChildItem $_.FullName -Force -ErrorAction SilentlyContinue)) { Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue }
      }
      $trimmed++
      $freedBytes += [long]($beforeBytes - $keptBytes)
    }
  }
  Write-Host ("retention _livetest: новейших целиком {0}, удалено пройденных {1}, урезано прочих {2}, освобождено ~{3:N0} МБ" -f $KeepRuns, $deleted, $trimmed, ($freedBytes / 1MB))
}

if ($PruneOnly) {
  Prune-LivetestRuns
  exit 0
}

# ── предусловия ─────────────────────────────────────────────────────────────
if (-not (Test-Path $exe)) { throw "Нет игры: $exe" }
# прежде чем поднимать игры — самопроверка оракула: зелёный вердикт сломанного судьи
# хуже отсутствия вердикта (синтетические пары живут в temp и metrics.csv не касаются)
$env:PYTHONUTF8 = '1'
Write-Host '=== самопроверка оракула ==='
& python (Join-Path $PSScriptRoot 'oracle_selftest.py')
if ($LASTEXITCODE -ne 0) { throw "оракул не прошёл самопроверку (код $LASTEXITCODE) — прогон не запускается" }
if (Get-Process VoxelTycoon -ErrorAction SilentlyContinue) { throw 'Игра уже запущена — стенд не трогает чужую сессию' }
# Занятая машина: другой игре нужны те же процессор и видеокарта, и оба процесса стенда идут на
# 7–9 кадрах/с вместо 30 (03.12: GTA V и Roblox; прогоны 142612 и 144341 — утверждения доставки
# верны, метрики транспорта нет). Имена процессов — игры, которые уже встречались на машине
# владельца; список пополняется по факту
$busyGames = @('GTA5', 'RobloxPlayerBeta')
$busy = @($busyGames | Where-Object { Get-Process $_ -ErrorAction SilentlyContinue })
if ($busy.Count -gt 0) { Write-Host ("ПРИМЕЧАНИЕ: машина занята ({0}) — стенд продолжает; фактический fps оценит вердикт" -f ($busy -join ', ')) }
$sourcePath = Join-Path $saves $Save
if (-not (Test-Path $sourcePath)) { throw "Сейв не найден: $sourcePath" }
if ($Gate) {
  Write-Host '=== гейт: production Release, инварианты, автодеплой DLL в Content ==='
  & cmd.exe /c (Join-Path $repoRoot 'tools\verify_all.cmd')
  if ($LASTEXITCODE -ne 0) { throw "гейт verify_all не прошёл (код $LASTEXITCODE)" }
}
if ($Gate -or $Build) {
  Write-Host '=== тестовая сборка с LiveTest в Content ==='
  & cmd.exe /c (Join-Path $repoRoot 'tools\livetest\build_test.cmd')
  if ($LASTEXITCODE -ne 0) { throw "Тестовая сборка не удалась (код $LASTEXITCODE)" }
}

# Steam нужен обоим процессам для Steam API. Раньше закрытый клиент блокировал весь цикл
# и требовал хозяйского слова; теперь стенд поднимает его сам невидимо (-silent — без окна,
# только трей) и закрывает после прогона (-shutdown). Живой клиент не трогается.
function Find-SteamExe {
  # установка Steam опознаётся по расположению игры: игра лежит в steamapps\common\...,
  # Steam.exe — в корне steamapps; запасной вариант — стандартные папки
  $dir = $gameRoot
  foreach ($unused in 1..4) {
    $dir = Split-Path -Parent $dir
    if ((Split-Path -Leaf $dir) -eq 'steamapps') { $dir = Split-Path -Parent $dir }
    $candidate = Join-Path $dir 'Steam.exe'
    if (Test-Path $candidate) { return $candidate }
  }
  foreach ($candidate in 'C:\Program Files (x86)\Steam\Steam.exe', 'C:\Program Files\Steam\Steam.exe') {
    if (Test-Path $candidate) { return $candidate }
  }
  return $null
}
$steamExe = Find-SteamExe
$steamStartedByStand = $false
if (-not (Get-Process steam -ErrorAction SilentlyContinue)) {
  if (-not $steamExe) { throw 'Steam не запущен и не найден: обоим процессам нужен клиент для Steam API' }
  Write-Host "Steam не запущен — поднимаю невидимо: `"$steamExe`" -silent (после прогона закрою -shutdown)"
  Start-Process -FilePath $steamExe -ArgumentList '-silent' | Out-Null
  $steamStartedByStand = $true
  $steamUp = (Get-Date).AddSeconds(90)
  while ((Get-Date) -lt $steamUp -and -not (Get-Process steam -ErrorAction SilentlyContinue)) { Start-Sleep -Seconds 2 }
  if (-not (Get-Process steam -ErrorAction SilentlyContinue)) { throw 'Steam не поднялся за 90 с — прогон не запускается' }
  Start-Sleep -Seconds 20  # клиенту нужно войти в сеть и поднять Steam API
}

# ── папка прогона и тестовая копия сейва ────────────────────────────────────
if (-not $NoPrune) { Prune-LivetestRuns }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$run = Join-Path $repoRoot ("_livetest\{0}-x{1}-lag{2}-{3}" -f $stamp, $Speed, $Lag, $(if ($NewGame) { 'newgame' } elseif ($HostOnly) { 'hostonly' } elseif ($Guests -gt 1) { "party$Guests" } else { 'pair' }))
$roleNames = @('host') + @(1..$Guests | ForEach-Object { if ($_ -eq 1) { 'guest' } else { "guest$_" } })
foreach ($part in ($roleNames + @('shots', 'dumps'))) { New-Item -ItemType Directory -Path (Join-Path $run $part) -Force | Out-Null }
Set-Content -Path (Join-Path $run 'mode.txt') -Value $(if ($NewGame) { 'newgame' } elseif ($HostOnly) { 'hostonly' } elseif ($Guests -gt 1) { "party$Guests" } else { 'pair' }) -Encoding ASCII
$savesBefore = @(Get-ChildItem $saves -File | ForEach-Object { $_.Name })
Copy-Item $sourcePath (Join-Path $saves $testSave) -Force
if ($SecondSave) { Copy-Item (Join-Path $saves $SecondSave) (Join-Path $saves 'vtmp-livetest-b.sav') -Force }
Remove-Item (Join-Path $saves 'vtmp-livetest.opsjournal') -ErrorAction SilentlyContinue
Write-Host "Прогон: $run"

# ── сценарий действий «игрока» ───────────────────────────────────────────────
# Файл передаётся обеим копиям игры как script=<файл> (C#-драйвер читает его сам) и кладётся
# в папку прогона как scenario.txt: verdict.py сверяет доставку действий по тому же файлу.
$scenarioPath = ''
if ($Scenario) {
  # абсолютный путь или путь относительно корня репозитория — без .NET-вызовов, их блокирует песочница
  if ($Scenario -match '^[A-Za-z]:[\\/]' -or $Scenario -match '^\\\\') { $scenarioPath = $Scenario }
  else { $scenarioPath = Join-Path $repoRoot $Scenario }  if (-not (Test-Path $scenarioPath -PathType Leaf)) { throw "Файл сценария не найден: $scenarioPath" }
  Copy-Item $scenarioPath (Join-Path $run 'scenario.txt') -Force
  Write-Host ("сценарий действий: {0}" -f $scenarioPath)
}

# ── дампы крашей: снимок папки CrashDumps ДО прогона ─────────────────────────
# Unity пишет .dmp в %LOCALAPPDATA%\CrashDumps. Стенд запоминает, что там было до старта,
# и после прогона забирает только появившиеся файлы — чужие дампы не копируются.
$crashDumps = Join-Path $env:LOCALAPPDATA 'CrashDumps'
$dumpsBefore = @()
if (Test-Path $crashDumps) { $dumpsBefore = @(Get-ChildItem $crashDumps -File -Filter '*.dmp' | Where-Object { $_.Name -like 'VoxelTycoon*' } | ForEach-Object { $_.FullName }) }

# ── копия игры для гостя ────────────────────────────────────────────────────
# Игра запрещает вторую копию самой себя (boot.config, ключ single-instance): на
# невидимом столе второй процесс стоял бы на окне «Another instance is already
# running». Гость поэтому запускается из собственной копии папки игры без этого ключа;
# папка Content в копии — соединение с настоящей, так что мод в госте тот же, что
# собрала сборка. Копия делается один раз (≈1,3 ГБ), для пересоздания удалите её
$guestRoot = Join-Path (Split-Path -Parent $run) 'game'
# Если рабочая папка помечена Windows как зона «Интернет» (песочница/распакованный
# архив), игра из неё на скрытом рабочем столе умирает до создания лога Unity с
# STATUS_DLL_INIT_FAILED. Тогда копию гостя держим в чистой локальной папке.
try {
  $probeUrl = 'file:///' + ((Join-Path $run 'mode.txt') -replace '\\', '/')
  $probeZone = ([System.Security.Policy.Zone]::CreateFromUrl($probeUrl)).SecurityZone
  if ($probeZone -ne [System.Security.SecurityZone]::MyComputer) {
    $guestRoot = Join-Path $env:LOCALAPPDATA 'VoxelTycoon\livetest-game'
    Write-Host ("папка прогона в зоне {0} — копия игры для гостя: {1}" -f $probeZone, $guestRoot)
  }
}
catch {
  Write-Host ("зону папки прогона проверить не удалось ({0}) — копия игры для гостя: {1}" -f $_.Exception.Message, $guestRoot)
}
function Ensure-GuestCopy {
  # Копия переживает обновления игры. Раньше она создавалась один раз и после
  # апдейта Steam хост видел 0.90, а гость из старой копии — 0.89 (join отклонён
  # MODS: game version differs). Сверяем отпечаток exe + VoxelTycoon.dll и
  # обновляем копию, сохраняя junction Content и снимая single-instance заново.
  $sourceExe = Get-Item (Join-Path $gameRoot 'VoxelTycoon.exe')
  $sourceDll = Join-Path $gameRoot 'VoxelTycoon_Data\Managed\VoxelTycoon.dll'
  $sourceDllItem = Get-Item $sourceDll
  $sourceDllHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sourceDll).Hash
  $stamp = "{0}|{1}|{2}|{3}" -f $sourceExe.VersionInfo.FileVersion, $sourceDllItem.Length, $sourceDllItem.LastWriteTimeUtc.Ticks, $sourceDllHash
  $stampPath = Join-Path $guestRoot 'vtmp-source-stamp.txt'
  $guestExe = Join-Path $guestRoot 'VoxelTycoon.exe'
  if ((Test-Path $guestExe) -and (Test-Path $stampPath) -and ((Get-Content -LiteralPath $stampPath -Raw).Trim() -eq $stamp)) {
    return
  }
  $refreshing = Test-Path $guestExe
  Write-Host ("{0} копию игры для гостя: {1}" -f ($(if ($refreshing) { 'обновляю' } else { 'готовлю' })), $guestRoot)
  New-Item -ItemType Directory -Path $guestRoot -Force | Out-Null
  foreach ($item in 'VoxelTycoon.exe', 'UnityPlayer.dll', 'UnityCrashHandler64.exe') {
    Copy-Item (Join-Path $gameRoot $item) (Join-Path $guestRoot $item) -Force
  }
  foreach ($item in 'MonoBleedingEdge', 'VoxelTycoon_Data', 'D3D12') {
    & robocopy (Join-Path $gameRoot $item) (Join-Path $guestRoot $item) /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "копирование $item не удалось (robocopy: $LASTEXITCODE)" }
  }
  $guestContent = Join-Path $guestRoot 'Content'
  if (-not (Test-Path $guestContent)) {
    New-Item -ItemType Junction -Path $guestContent -Target (Join-Path $gameRoot 'Content') | Out-Null
  }
  $bootConfig = Join-Path $guestRoot 'VoxelTycoon_Data\boot.config'
  $kept = Get-Content $bootConfig | Where-Object { $_ -notmatch '^single-instance=' }
  Set-Content -Path $bootConfig -Value $kept -Encoding ASCII
  Set-Content -LiteralPath $stampPath -Value $stamp -Encoding ASCII
  Write-Host 'копия игры готова'
}
Ensure-GuestCopy

# ── аргументы процессов ─────────────────────────────────────────────────────
# Личность роли устойчива между запусками её процесса: перезапущенный гость (жизнь 2) обязан
# вернуться тем же игроком — с новым guid мод не узнал бы его, и мир не «ждал» бы именно его
$roleIdentity = @{}
function Get-RoleIdentity([string]$role) {
  if (-not $script:roleIdentity.ContainsKey($role)) { $script:roleIdentity[$role] = [Guid]::NewGuid().ToString('N') }
  return $script:roleIdentity[$role]
}

# Контрольный сейв первой жизни хоста: мод пишет его при входе гостя и перевязывает на него журнал
# операций. Имя берётся из журнала хоста — по последней строке слота в его журналах
function Find-HostCheckpoint {
  $found = $null
  foreach ($log in @(Get-ChildItem (Join-Path $run 'host') -Filter 'mp-*.log' -File | Sort-Object LastWriteTime)) {
    foreach ($hit in (Select-String -Path $log.FullName -Pattern 'WORLDSAVE (minted new slot:|slot from load origin:) ((?:mp_\w+|vtmp-livetest)\.sav)' -Encoding UTF8)) {
      $found = $hit.Matches[0].Groups[2].Value
    }
  }
  return $found
}

function Build-Arguments([string]$role, [int]$roleDuration, [int]$life = 1, [string]$saveName = $testSave) {
  $window = '-screen-fullscreen 0 -screen-width 960 -screen-height 540'
  $log = Join-Path $run "$role\Player.log"
  # без -WithMods игра не трогает Мастерскую: только базовый пак и локальный мод. С ключом
  # загружаются и подписанные моды (миры с модовыми машинами иначе не загружаются)
  # типизированная переменная: результат if с одним элементом PowerShell разворачивает в строку,
  # и 'строка + массив' склеивал флаг с размером окна в один «ключ» (--no-remote-mods-screen-fullscreen
  # 0): с 3539c8f по 03.12 флаг не действовал и размер окна не передавался
  [string[]]$remote = if ($WithMods) { @() } else { @('--no-remote-mods') }
  $lines = @(
    $remote + @($window, "-logFile `"$log`"",
    '--mp-livetest', "role=$role", "run=`"$run`"", "start=$StartDelay", "duration=$roleDuration",
    "lag=$Lag", "jitter=$Jitter", "fps=$Fps", "shot=$Shot"
    ))
  if ($Follow) { $lines += 'follow=moving' }
  # путь к файлу сценария одинаков для обеих копий игры (папка игры и её копия — на одном диске),
  # поэтому обе читают один и тот же файл; его копия лежит в папке прогона как scenario.txt
  if ($scenarioPath) { $lines += ("script=`"{0}`"" -f $scenarioPath) }
  $lines += "life=$life"
  if ($role -eq 'host') {
    if ($NewGame) { $lines += 'newgame=1' }
    # несколько гостей на одной машине - только без Steam (второй пир того же аккаунта заменяет
    # первого): хост прогона с steam=0 принимает пиры без билета, как хост LAN
    if ($Guests -gt 1) { $lines += 'steam=0' }
    $lines += @("save=$saveName", "speed=$Speed", 'name=LT-Host', ("identity={0}" -f (Get-RoleIdentity $role)))
  } else {
    $guestName = if ($role -eq 'guest') { 'LT-Guest' } else { 'LT-Guest' + $role.Substring(5) }
    $lines += @("join=$Join", "name=$guestName", ("identity={0}" -f (Get-RoleIdentity $role)))
  }
  return ($lines -join ' ')
}

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

// Отдельный рабочий стол Win32: процессы игры живут на нём и не видны игроку.
public static class HiddenDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr devMode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory,
        ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInfo);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static IntPtr Create(string name)
    {
        // GENERIC_ALL: окно игры создаётся и показывается как обычно — только не на рабочем столе игрока
        IntPtr desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateDesktop failed: " + Marshal.GetLastWin32Error());
        }
        return desktop;
    }

    public static int Launch(IntPtr desktop, string name, string exe, string arguments, string workingDirectory)
    {
        STARTUPINFO startup = new STARTUPINFO();
        startup.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        startup.lpDesktop = name;
        startup.dwFlags = 1; // STARTF_USESHOWWINDOW
        startup.wShowWindow = 1; // SW_SHOWNORMAL
        StringBuilder command = new StringBuilder("\"" + exe + "\" " + arguments);
        PROCESS_INFORMATION process;
        if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, workingDirectory, ref startup, out process))
        {
            throw new InvalidOperationException("CreateProcess failed: " + Marshal.GetLastWin32Error());
        }
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        return process.dwProcessId;
    }

    public static void Close(IntPtr desktop)
    {
        CloseDesktop(desktop);
    }
}
"@

# Steam задаёт эти переменные процессу, который запустил сам; прямому запуску они нужны,
# чтобы игра прошла проверку «запущено через Steam» и открыла Steam API
$env:SteamAppId = '732050'
$env:SteamGameId = '732050'

function Start-Role([string]$role, [int]$roleDuration, $desktopHandle, [int]$life = 1, [string]$saveName = $testSave) {
  $arguments = Build-Arguments $role $roleDuration $life $saveName
  $roleRoot = if ($role -ne 'host') { $guestRoot } else { $gameRoot }
  $roleExe = Join-Path $roleRoot 'VoxelTycoon.exe'
  # у второй жизни своя строка запуска (life=2, свой сейв хоста) — она не затирает первую
  $commandFile = if ($life -gt 1) { "command-life$life.txt" } else { 'command.txt' }
  Set-Content -Path (Join-Path $run "$role\$commandFile") -Value ("`"$roleExe`" $arguments") -Encoding UTF8
  if ($Visible) {
    return (Start-Process -FilePath $roleExe -ArgumentList $arguments -WorkingDirectory $roleRoot -PassThru).Id
  }
  return [HiddenDesktop]::Launch($desktopHandle, 'VTLiveTest', $roleExe, $arguments, $roleRoot)
}

$desktopName = 'VTLiveTest'
$desktopHandle = [IntPtr]::Zero
$pids = @{}
$guestStartedAt = $null
try {
  if (-not $Visible) { $desktopHandle = [HiddenDesktop]::Create($desktopName) }
  # с убийством гостя хост живёт до конца второй жизни гостя: запуск гостя + ожидание убийства +
  # пауза + вход второй жизни (~50 с) + её длительность
  # с убийством хоста его первая жизнь живёт до убийства (плюс запас: если убийство сорвётся,
  # процесс закроется сам), вторая — от своего запуска мира на длительность прогона
  $hostLife1Duration = 0
  $guestDuration = $Duration
  if ($HostOnly) { $hostDuration = $Duration }
  elseif ($KillHostAt -gt 0) {
    $hostLife1Duration = $KillHostAt + 120
    # гость в окне переподключения по таймеру не закрывается (LiveTestWorld.TickLiveTest), поэтому его
    # длительность обычная; вторая жизнь хоста, как и первая, переживает гостя
    $hostDuration = $KillHostAt + $HostRelaunchDelay + $Duration + 90 + 140
  }
  elseif ($KillGuestAt -gt 0) { $hostDuration = $Duration + $JoinDelay + $KillGuestAt + $RejoinDelay + 140 }
  else {
    # каждая смена мира гостем (меню или загрузка сейва и новый вход) — ещё до минуты: хост обязан
    # пережить последнюю жизнь гостя, иначе вместо выхода по таймеру гость увидит обрыв связи
    $worldSwitches = 0
    if ($scenarioPath) {
      $worldSwitches = @(Select-String -LiteralPath $scenarioPath -Pattern '^\s*t=.*kind=(to_menu|load_save)\s.*role=guest').Count
    }
    $hostDuration = $Duration + $JoinDelay + 90 + 60 * $worldSwitches
  }
  $pids['host'] = Start-Role 'host' $(if ($hostLife1Duration -gt 0) { $hostLife1Duration } else { $hostDuration }) $desktopHandle
  $hostStartedAt = Get-Date
  Write-Host ("хост запущен, pid {0}" -f $pids['host'])
  if (-not $HostOnly) {
    Start-Sleep -Seconds $JoinDelay
    # хост, не сумевший загрузить мир, закрывается сам: гость в пустую партию не запускается
    if (-not (Get-Process -Id $pids['host'] -ErrorAction SilentlyContinue)) {
      Write-Warning 'хост закрылся до входа гостя (сейв не загрузился) — гость не запускается'
    } else {
      foreach ($guestNumber in 1..$Guests) {
        $guestRole = if ($guestNumber -eq 1) { 'guest' } else { "guest$guestNumber" }
        if ($guestNumber -gt 1) { Start-Sleep -Seconds $GuestGap }
        if (-not (Get-Process -Id $pids['host'] -ErrorAction SilentlyContinue)) { break }
        $pids[$guestRole] = Start-Role $guestRole $guestDuration $desktopHandle
        if ($guestNumber -eq 1) { $guestStartedAt = Get-Date }
        Write-Host ("{0}: pid {1}" -f $guestRole, $pids[$guestRole])
      }
    }
  }

  # ── ожидание: оба выходят сами; страховка по времени ──────────────────────
  # Свой процесс, закрывшийся раньше срока, — почти всегда провал обхода проверки Steam:
  # игра закрывается, и Steam перезапускает её без флагов. Такой посторонний процесс
  # закрываем сразу, не дожидаясь общего таймаута
  $deadline = (Get-Date).AddSeconds($hostDuration + 240)
  $earliestExit = (Get-Date).AddSeconds(45)
  $lastNote = Get-Date
  # убийство гостя и подъём заново (жизнь 2): процесс гостя умирает без «вышел намеренно»,
  # хост обязан придержать мир и отпустить после повторного входа
  $killAt = $null
  $rejoinAt = $null
  # убийство хоста и подъём заново (жизнь 2) на его контрольном сейве: гость переподключается сам
  $hostKillAt = $null
  $hostRelaunchAt = $null
  $checkpoint = $null
  if ($KillHostAt -gt 0) { $hostKillAt = $hostStartedAt.AddSeconds($KillHostAt) }
  if ($KillGuestAt -gt 0 -and -not $HostOnly -and $guestStartedAt) {
    $killAt = (Get-Date).AddSeconds($KillGuestAt - ((Get-Date) - $guestStartedAt).TotalSeconds)
  }
  while ((Get-Date) -lt $deadline) {
    if ($killAt -and (Get-Date) -ge $killAt) {
      $killAt = $null
      $victimProcess = Get-Process -Id $pids['guest'] -ErrorAction SilentlyContinue
      if ($victimProcess) {
        $victim = $victimProcess.Id
        Stop-Process -Id $victim -Force -ErrorAction SilentlyContinue
        # процесс обязан уйти из списка процессов ДО того, как его pid исчезнет из $pids:
        # иначе цикл примет умирающий процесс за «посторонний» (Steam перезапустил игру без флагов)
        $victimProcess.WaitForExit(15000) | Out-Null
        $pids.Remove('guest')
        $rejoinAt = (Get-Date).AddSeconds($RejoinDelay)
        Set-Content -Path (Join-Path $run 'rejoin.txt') -Value ("kill guest pid {0} at {1:H:mm:ss}" -f $victim, (Get-Date)) -Encoding ASCII
        Write-Host ("{0:H:mm:ss}  гость убит (pid {1}) — через {2} с подниму заново" -f (Get-Date), $victim, $RejoinDelay)
      }
    }
    if ($rejoinAt -and (Get-Date) -ge $rejoinAt) {
      $rejoinAt = $null
      $pids['guest'] = Start-Role 'guest' $Duration $desktopHandle 2
      Write-Host ("{0:H:mm:ss}  гость поднят заново (жизнь 2): pid {1}" -f (Get-Date), $pids['guest'])
    }
    if ($hostKillAt -and (Get-Date) -ge $hostKillAt) {
      $hostKillAt = $null
      $checkpoint = Find-HostCheckpoint
      $victimProcess = Get-Process -Id $pids['host'] -ErrorAction SilentlyContinue
      if ($victimProcess -and $checkpoint) {
        $victim = $victimProcess.Id
        $checkpointTime = 'missing'
        if (Test-Path (Join-Path $saves $checkpoint)) { $checkpointTime = (Get-Item (Join-Path $saves $checkpoint)).LastWriteTimeUtc.ToString('HH:mm:ss') }
        Stop-Process -Id $victim -Force -ErrorAction SilentlyContinue
        # процесс обязан уйти из списка процессов ДО того, как его pid исчезнет из $pids
        $victimProcess.WaitForExit(15000) | Out-Null
        $pids.Remove('host')
        $hostRelaunchAt = (Get-Date).AddSeconds($HostRelaunchDelay)
        Set-Content -Path (Join-Path $run 'hostkill.txt') -Value ("kill host pid {0} at {1:H:mm:ss}; checkpoint {2} (utc {3})" -f $victim, (Get-Date), $checkpoint, $checkpointTime) -Encoding ASCII
        Write-Host ("{0:H:mm:ss}  хост убит (pid {1}), контрольный сейв {2} — через {3} с подниму на нём" -f (Get-Date), $victim, $checkpoint, $HostRelaunchDelay)
      } else {
        # без контрольного сейва второй жизни нечего грузить: прогон без убийства честно провалится по суду (з)
        Set-Content -Path (Join-Path $run 'hostkill.txt') -Value ("host not killed at {0:H:mm:ss}: no checkpoint" -f (Get-Date)) -Encoding ASCII
        Write-Warning 'хост не убит: контрольного сейва ещё нет (гость не входил) — прогон провалится по суду (з)'
      }
    }
    if ($hostRelaunchAt -and (Get-Date) -ge $hostRelaunchAt) {
      $hostRelaunchAt = $null
      $pids['host'] = Start-Role 'host' ($Duration + 90) $desktopHandle 2 $checkpoint
      Write-Host ("{0:H:mm:ss}  хост поднят заново (жизнь 2) на сейве {1}: pid {2}" -f (Get-Date), $checkpoint, $pids['host'])
    }
    $foreign = @(Get-Process VoxelTycoon -ErrorAction SilentlyContinue | Where-Object { $pids.Values -notcontains $_.Id })
    if ($foreign.Count -gt 0 -and (Get-Date) -gt $earliestExit) {
      foreach ($process in $foreign) {
        Write-Warning ("посторонний процесс игры {0} — Steam перезапустил её без флагов: обход проверки не сработал. Закрываю" -f $process.Id)
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
      }
      break
    }
    $alive = @($pids.Values | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
    if ($alive.Count -eq 0) { break }
    if (((Get-Date) - $lastNote).TotalSeconds -ge 30) {
      $lastNote = Get-Date
      Write-Host (("{0:H:mm:ss}  ждём: живы {1} из {2}" -f (Get-Date), $alive.Count, $pids.Count))
    }
    Start-Sleep -Seconds 5
  }
  foreach ($processId in $pids.Values) {
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    if ($process) {
      Write-Host ("процесс {0} не закрылся сам — останавливаю" -f $processId)
      Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
    }
  }
  # повторно: перезапуск Steam мог появиться уже после остановки своих процессов
  Get-Process VoxelTycoon -ErrorAction SilentlyContinue | Where-Object { $pids.Values -notcontains $_.Id } | ForEach-Object {
    Write-Warning ("закрываю посторонний процесс игры {0}" -f $_.Id)
    Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
  }
}
finally {
  Remove-Item Env:\SteamAppId -ErrorAction SilentlyContinue
  Remove-Item Env:\SteamGameId -ErrorAction SilentlyContinue
  # свои процессы, пережившие сбой, не остаются на скрытом столе до их таймера
  foreach ($processId in $pids.Values) {
    if (Get-Process -Id $processId -ErrorAction SilentlyContinue) {
      Stop-Process -Id $processId -Force -ErrorAction SilentlyContinue
    }
  }
  if ($desktopHandle -ne [IntPtr]::Zero) { [HiddenDesktop]::Close($desktopHandle) }
  Remove-TestSaveArtifacts $savesBefore
}

# ── дампы крашей, появившиеся за прогон ─────────────────────────────────────
# Всё, что Unity записала в %LOCALAPPDATA%\CrashDumps во время прогона, едет в dumps\ папки
# прогона: verdict.py считает свежий .dmp безусловным ПРОВАЛОМ (утверждение «краш»).
if (Test-Path $crashDumps) {
  # CrashDumps общая для всех игр: дамп чужого процесса (GTA/RAGE MP) не наш краш
  $fresh = @(Get-ChildItem $crashDumps -File -Filter '*.dmp' | Where-Object { $_.Name -like 'VoxelTycoon*' -and $dumpsBefore -notcontains $_.FullName })
  foreach ($dump in $fresh) {
    Copy-Item $dump.FullName (Join-Path $run ('dumps\' + $dump.Name)) -Force -ErrorAction SilentlyContinue
  }
  if ($fresh.Count -gt 0) { Write-Host ("собрано свежих дампов краша: {0} (в dumps\ папки прогона)" -f $fresh.Count) }
}

# ── вердикт ─────────────────────────────────────────────────────────────────
Start-Sleep -Seconds 2
$env:PYTHONUTF8 = '1'
& python $verdict $run
$verdictCode = $LASTEXITCODE
Write-Host ("Итог: {0}  (код вердикта {1}: 0 — утверждения чисты, 1 — ПРОВАЛ/регрессия)" -f (Join-Path $run 'verdict.txt'), $verdictCode)
if ($steamStartedByStand) {
  Write-Host 'Steam поднимал стенд — закрываю его обратно (-shutdown)'
  Start-Process -FilePath $steamExe -ArgumentList '-shutdown' | Out-Null
  Start-Sleep -Seconds 8
}
exit $verdictCode

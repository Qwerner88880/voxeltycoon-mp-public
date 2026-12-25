# Поддержка двух версий игры: 0.89 и 0.90

Основной пакет — **один универсальный архив с одной DLL**:

`release/VoxelTycoonMP-universal-v208-v207-workshop.zip`

`VoxelTycoonMP.dll` — загрузчик и контейнер: обе реализации вшиты в него
embedded resources. При запуске оболочка смотрит `Application.version`: на 0.90
загружает v208 (протокол 38), на 0.89 — v207 (протокол 37). Подробности —
в [UNIVERSAL_LOADER.md](UNIVERSAL_LOADER.md). Руками выбирать архив для этих
двух версий больше не нужно; для Workshop загружается один обычный DLL.

| Игра | Реализация | Протокол | Отдельный архив (альтернатива) |
|---|---|---|---|
| **0.90.0.0** (обновление 25.12.2026) | **v208** | 38 | `release/VoxelTycoonMP-v208-game-0.90-workshop.zip` |
| **0.89.0.26** (до 25.12.2026) | **v207** | 37 | `release/VoxelTycoonMP-v207-game-0.89-workshop.zip` |

Отдельные архивы остаются для тех, кому не нужна оболочка. Их сборки не
взаимозаменяемы: 0.90-клиент с v207 или 0.89-клиент с v208 в одну игру не войдут.
Обе стороны мультиплеера должны быть на одной версии игры и одной версии мода.

SHA-256 архивов на 25.12.2026:

- `VoxelTycoonMP-universal-v208-v207-workshop.zip` —
  `26E99C77F24981B4817AAD5EE8BC701C8291C99C8A24D17668EFAB4601E64287`
- `VoxelTycoonMP-v208-game-0.90-workshop.zip` —
  `E5C0424F86C1DF4B7BA7566C4E6791B3138FBC9FA4EAB9A88451E31C78A71873`
- `VoxelTycoonMP-v207-game-0.89-workshop.zip` —
  `BC11FEE6CCFCC68BCA8D70E95BA537E8341DBD328A1525AB064CB2F072D9B271`

Архивы лежат в `release/` (каталог не версионируется). Универсальный архив
содержит **только** `VoxelTycoonMP.dll` (загрузчик с вшитыми реализациями),
`localization/`, `mod.json` и `preview.png`. Отдельные архивы содержат обычный
`VoxelTycoonMP.dll`, `localization/`, `mod.json` и `preview.png`.
Распаковываются в Content-папку мода.

## Чем версии отличаются

- **0.90 → v208:** новая карта и миникарта, ввод через `InputRouter`, вода/лава от хоста,
  затопление производства, синхронизация времени суток, `ColumnHeights`, новые переезды,
  расписание с `TraverseOrderInversed`, новые месторождения и `CanUnlock`.
- **0.89 → v207:** старая стабильная линия без всего нового API; она не знает про новые
  карту, воду, свет и переезды, потому что в 0.89 их нет. Это не урезанная v208, а
  полноценная предыдущая сборка со своим протоколом 37.
- Оболочка не смешивает реализации: в процессе загружается только выбранная.
  v207 лежит в ветке `support/game-0.89` (коммит `8dd8b83`; тег `v207` — исходная
  сборка линии). У v207 добавлен только путь выбранного файла для anti-tamper.

## Проверка

- v208 (`main`): `tools\verify_all.cmd` — 46 наборов + ядро, protocoltest, audit gate;
  парный smoke `basic` на fixture — **ПРОЙДЕН** (5/5 действий, 0 скачков, без ошибок);
  new-game smoke `LiveTest.ps1 -NewGame` — **ПРОЙДЕН** (мир с нуля, 40 953 постройки,
  90 с, 30 fps, без ошибок).
- **Универсальная одна DLL на 0.90.0.0:** защищённый v208-payload внутри выбран
  по `Application.version` (строка `loaded embedded VoxelTycoonMP.game-0.90.bin`),
  host-only `basic` отыграл 5/5 действий хоста без ошибок; **парный `basic`
  ПРОЙДЕН** (5/5 действий, 0 скачков, `WORLD-SYNC STUCK` нет, ошибок нет);
  anti-tamper прошёл, хост дошёл до `Hosting`.
- v207 (`support/game-0.89`): исходники собраны против настоящей `VoxelTycoon.dll`
  0.89.0.26 (3 027 456 байт) — **0 ошибок**; ядро patchtest (177 целей патчей) против
  этой DLL — **ALL PATCH TARGET CHECKS PASSED**. Полный живой прогон 0.89-линии в
  среде проверки не запускался: установленная игра уже обновлена до 0.90.
- Отпечаток 0.90: `VoxelTycoon.dll` 3 934 720 байт, SHA-256
  `603B14253F8927E7DD068B4372825CEC3AEE27A349E6745DD19A19B7D0C9BB62`.

## Разработка

Отдельные реализации по-прежнему собираются под свою версию игры:

```powershell
# 0.90
git switch main
tools\verify_all.cmd

# 0.89
git switch support/game-0.89
dotnet build src\VoxelTycoonMP.csproj -c Release -p:GameDir="<путь к установленной игре 0.89>" -p:MpSkipDeploy=true
```

Универсальный пакет пересобирается из production-результата `verify_all` для 0.90
и release-сборки ветки `support/game-0.89` для 0.89; в обе реализации должен входить
path-override anti-tamper (`VTMP.Universal.ImplPath`), затем их вшивают при сборке
загрузчика (`-p:MpImpl090Path=... -p:MpImpl089Path=...`). Подробная схема и
ограничения — в [UNIVERSAL_LOADER.md](UNIVERSAL_LOADER.md).

# Обновление Voxel Tycoon 25.12.2026 — совместимость v209 (0.90) / v207.1 (0.89)

Срез: установленная `VoxelTycoon_Data/Managed/VoxelTycoon.dll`, SHA-256
`603B14253F8927E7DD068B4372825CEC3AEE27A349E6745DD19A19B7D0C9BB62`,
Steam buildid `27630449`. Декомпиляция новой DLL сравнивалась с прошлым полным
снимком `_decomp/full`; новые игровые файлы и изменившиеся сигнатуры сверялись с
кодом `VoxelTycoonMP-public`.

Протокол мода поднят `37 → 38` (в `TimeSync` добавлены `LightingHour` и
`LightingHold`). Линия 0.90: `v208 → v209` (протокол 38), линия 0.89:
`v207 → v207.1` (протокол 37) — номера подняты после влития исправлений
`test/livetest-separate`, BuildId у изменённых сборок новый.

## Что сломалось бы без адаптации

| Область | Изменение игры | Что сделано в моде |
|---|---|---|
| Input | `IInputHandler.BlocksInput`, `InputRouter`, удалён стек `Push/PopInputHandler` | `MapInputInterceptor` реализует новый метод; регистрация в `InputLayer.ModeExit`; `BlocksInput` активен только для открытой карты |
| Машины | две перегрузки `VehicleExtensions.SetIsEnabled`; новая `HornMode`-семантика заменена `playUiHorn` | Harmony-цель — трёхаргументная перегрузка; сетевое применение ставит `Vehicle.IsEnabled` напрямую (без гудка) |
| Месторождения | официальный `DepositWindow`; `DepositIndicator.OnClick` стал override и зовёт `GameUIHelper.ShowDepositWindow` | старый патч `LabelIndicator.OnClick` удалён; helper перехвачен, открывает MP-окно для всех новых точек входа |
| Карта | `WorldMapFrame : Frame`; `WorldMinimap` в walk/ride; `WorldMap` на `M` | в 0.90 собственная карта и миникарта мода вырезаны (`MapOverlayController.Tick` не исполняется, тумблеры карты удалены); остаются официальные карта и миникарта игры. Подавление `SessionHud` осталось совместимым с официальными окнами |
| Регионы | `RegionManager.CanUnlock` — только соседний Visible | проверка на клиенте до интента и на хосте до списания; отказ `no_region` |
| Расписание | `TaskIndex` и `TraverseOrderInversed` — часть позиции; `MoveTask/RemoveTask` их меняют | `RouteDto` несёт оба поля; хост применяет позицию автора правки; перепривязки сохраняют её |
| Вода/лава | фоновые `WaterFillSimulation` и `LavaCoolingSimulation`; новый `WorldManager.DrainWater` | клиент не симулирует; хост пишет `FillWater`/`TunnelFlood`/`LavaSolidify` в новые `TerrainSync.Op`; DrainWater захватывается как рельеф |
| Затопление | `Building.IsFlooded` замораживает производство/склады, не меняя `State` | клиентские патчи прогресса/анимации учитывают `IsFlooded` |
| Свет | `LightingManager.Hour/HoldTime` — новое сохраняемое состояние, идёт по реальному времени | `TimeSync` несёт LightingHour/LightingHold; клиент не меняет время сам |
| Карта-схема | `WorldManager._heights` — `Dictionary<Xz, ColumnHeights>`, Surface короткий | generic-таблица читает `Surface`; fallback только при настоящей несовместимости |
| Переезды | цена/возврат надбавки, crossing-wide `CanBeRemovedSafe`, новые предупреждения | проверка `CanBeRemovedSafe` до мутации; хост берёт с гостя надбавку за новый переезд и возвращает её при сносе, гость сам предупреждает переезды перед поездом (`LevelCrossings`) |
| Крушения | `Train.Wreck/Car.Wreck` создают wreck-суставы | клиент вызывает `CreateWreckCouplings(false)` после флага хоста |
| Прогулка | `F9`, `FreeCameraWalkController.Terraform` → `WorldManager.FlattenHeight(emitDust:true)`; отдельного `ITool`/`CanUse` нет | клиентский `WorldManager_FlattenHeight_Patch` ловит операцию и шлёт `TerrainEditIntent`; оригинал на клиенте не выполняется, поэтому локального `ToolHelper.Execute` нет. Хост сам считает `ToolHelper.GetFlattenPrice`, проверяет право `Terrain`, регионы/чужие постройки, списывает один `AddMoney` и рассылает `TerrainSync` обеим сторонам |
| Динамит | `Toolbar` больше не скрывает `TNTTool` за `Cheats`; `TNT.Explode` переписан: `FlattenHeight(emitDust:false)` + сажа, новый случайный выброс обломков `EmitEjecta` → `TNT.OnUpdate` → `DepositEjecta` (`RaiseHeight(emitDust:false)` + `SetVoxel(random color)`) | `TNTIntent` с хост-проверкой владения/`Demolish`, оба кратера детерминированы от координат. Только в активной сетевой сессии `SeedTntRandom` выравнивает генерацию обломков перед взрывом и после взрыва возвращает прежний `UnityEngine.Random.state`; в solo состояние Random не трогается. В активной мультиплеерной сессии `DepositEjecta` отключён патчем (полёт зависит от кадров/`deltaTime`, поэтому случайный рельеф расходился); в solo поведение игры не меняется. TNT остаётся бесплатным и требует только `Demolish` — политика не менялась |

## Проверено

- `tools\verify_all.cmd`: Release-сборка с локализацией и обфускацией,
  деплой в `Content`, `patchtest --all` — **46 наборов + ядро**, включая
  `--update-compat`; protocoltest host=0/client=0; audit gate OK.
- Новый `--update-compat` проверяет: `ColumnHeights.Surface` читается через
  настоящую таблицу; перегрузка `SetIsEnabled`; helper-точка входа
  `GameUIHelper.ShowDepositWindow`; новые op `TerrainSync` и запрет auto-op от
  клиента; `CanUnlock` до денег; поля расписания; поля `TimeSync`; flood-aware
  производство; `AddCrossingRefund` и `CanBeRemovedSafe`; скрытие UI новой карты.
- Host-only smoke 25.12 (`fixture-livetest.sav`, `basic.txt`, 60 с): игра
  загрузила мир, все новые Harmony-патчи применились, 30 fps, `mp-*.log` без
  `ERROR`/исключений, два первых сценарных действия прошли. Формальный вердикт
  hostonly ожидаемо красный по гостевым утверждениям.
- **Парный smoke ПРОЙДЕН** 25.12 (`20261225-172153-x8-lag40-pair`):
  `fixture-livetest.sav`, `basic.txt`, 140 с, ×8, lag40. Хост и гость загрузили
  мир, гость вошёл (после исправления обновления копии `livetest-game` — см.
  ниже), 5/5 действий доставлены, 0 скачков машин, `WORLD-SYNC STUCK` нет,
  исключений Unity/`mp-*.log` нет, 26–30 fps. Это не канонический большой мир.
- **Стенд после обновления:** `LiveTest.ps1` больше не считает старую копию
  гостя вечной. `Ensure-GuestCopy` сверяет версию exe, размер/mtime и SHA-256
  `VoxelTycoon.dll`, при отличии зеркалит игру и заново снимает
  `single-instance`; иначе гость из копии 0.89 получал отказ хоста 0.90
  `MODS: game version differs`.
- **Краш создания новой игры:** `CityRoadSpawner → TrackRebuilder` падал в
  `LevelCrossing.CanRemove<T>` из-за Harmony на shared-generic методе Mono.
  Три патча `TrackRebuilder<...>.TryRebuildImmediately` удалены, замены после
  сноса ловит событие `BuildingBuilt`. New-game smoke `-NewGame` создал мир с
  нуля за 90 с, 30 fps, без исключений и дампов.
- **Один архив на две версии:** `VoxelTycoonMP-universal-v208-v207-workshop.zip`
  содержит **одну** `VoxelTycoonMP.dll` с двумя вшитыми embedded payload. Оболочка
  выбирает v208 для 0.90 и v207 для 0.89 по `Application.version`, передаёт
  путь временной копии выбранного payload для сверки хэша и пересылает
  lifecycle-вызовы `MainMenuMod`/`Mod`. См.
  [UNIVERSAL_LOADER.md](UNIVERSAL_LOADER.md).
- **Переезды и вода вдвоём** 26.12 (`crossing_water`, большой мир, ×8, lag40,
  установленная 0.90, `20261226-122259-x8-lag40-pair`): переезд появляется и исчезает
  у обеих сторон; за постройку гостя хост списал 4740 (дорога 1580 + надбавка 3160), за
  снос вернул 1422 (474 + 948) — ровно столько, сколько игра показала гостю; перед
  каждым поездом шлагбаум закрыт у хоста за 3,5 с, у гостя за 3,7 с и раньше, в том числе
  если гость вошёл посреди разворота поезда; вода затекла в выкопанную у берега клетку
  одинаково у обеих сторон (копали и хост, и гость).
- **Другие прогоны вдвоём** 26.12 на той же 0.90 — ПРОЙДЕН, 0 скачков машин:
  `walk_tnt` (`…-105142`), `guestdemolish1` (`…-105814`), `guest_route` (`…-111104`),
  `transport` (`…-111726`), `separate1` (`…-113329`), `production1` (`…-120430`, 12 из 12).
  Первые пять шли до сведения повторных поисков полей игры к одному, `production1` —
  после него.
- **`storage1`** (`…-121310`): шаг 2 пройден, шаг 1 судья не засчитал — склад снова
  наполнился раньше, чем хост отправил ноль. Сверка журналов: все 10 показаний гостя
  совпали с последним, что отправил хост, то есть содержимое доходит верно. Это
  особенность сценария (склад с живым подвозом), судья не менялся.

## Что осталось

- **Живые игроки** на 0.90 с модом вдвоём ещё не играли: всё выше — стенд.
- **Прогоны** `late5` и `hostkill` на 0.90 не проводились; дамба и осушение
  (`DrainWater`) на стенде не проверялись.
- Электрификация: рельсы, уложенные гостем сразу с электрификацией, хост оценивает как
  обычные (`RailBuilderTool.GetPrice` добавляет `ElectrificationPrice`, `TrackSync` — нет),
  и при сносе гостем её не возвращает (`TrackRemoverHandler` возвращает).
- Шлагбаум у гостя за развилкой: маршрута поезда гость не знает, поэтому
  предупреждает переезды только до первой стрелки. Если стрелка стоит ближе четырёх
  секунд хода к переезду, шлагбаум закроется позже, чем у хоста (на движение не влияет).
- `TerrainTrim` (опциональное урезание сейва) не поддерживает новый формат
  `ColumnHeights` и хвост `WaterFillSimulation/LavaCoolingSimulation`; сейчас
  `TransferCopies` уже принудительно его не применяет, так что это латентный
  мёртвый путь, а не порча передачи.
- `DepositWindow` мода сохраняет claims/остатки/покупку мест, но не портирует
  новую кнопку «Build mine» и список шахт официального окна.
- Полный локальный цикл времени суток (`LightingManager` cycle) зависит от
  биома камеры; между сторонами синхронизированы час и пауза, а не выбор
  погодно-светового цикла.
- Прогулка: при отозванном праве `Terrain` интент молча отбрасывается (нет
  видимого уведомления); цена `TerrainSync` считается по состоянию до всего
  батча, поэтому два одинаковых quad в одном 0.6-секундном батче (быстрый
  повторный клик) спишутся дважды, даже если второй — no-op. Это общие
  ограничения `TerrainSync`, не менявшиеся в этой правке.
- Динамит: `TNT.Explode` бесплатен (ни цены, ни `ToolHelper.Execute` в игре) и
  требует только `Demolish`, не `Terrain`; `DepositEjecta` в мультиплеере
  отключён (см. выше), в solo остаётся. Новый `ApplyTnt` не пересчитывает
  цену/права, кроме общего гейта `Demolish` и проверки чужого имущества.

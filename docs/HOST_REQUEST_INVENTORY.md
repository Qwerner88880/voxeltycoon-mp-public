# Инвентаризация клиентских запросов: T-6 / T-18

Срез `main` `cfcda43` (после #48/#50/#51). Цель — короткая карта того, что
клиент может прислать хосту, сколько это может весить, какие ворота уже
стоят и где ещё нет защиты от частых/тяжёлых запросов. Это инвентаризация,
а не исправление; приоритеты — в конце.

## 1. Что уже стоит до обработчика

- Входящий JSON одного сообщения: `InboundJsonMaxBytes = 8 МиБ`, глубина
  `64`, предел распаковки 1024× + 256 КиБ (`NetSession.InboundBudget.cs`).
- Общий token bucket на личность (SteamId/IP до входа): burst 256
  сообщений/8 МиБ, скорость 128 сообщений/с и 2 МиБ/с; Inbox — 4096
  сообщений/8 МиБ на пира и 65536/64 МиБ на процесс.
- Команды (36 типов с `MsgClassFlags.Command`) проходят
  `HostCommandAdmitted`: `peerKey != 0`, `MpTaint`, общий
  `CheckHostCommandGate` (см. ниже), `CanSubmitCommands` +
  `HostPeerPhase.Ready`, затем `OperationStreams` (дедуп по
  `peerKey + JoinNonce + OpSeq/hash`) и проверку прав в `Handle`.
  `HostRequestThrottle` к командам не применяется.
- Не-команды `ToHost`/`Both` через `HostCommandAdmitted` не идут: у них
  остаются только общие входящие бюджеты и проверки внутри обработчиков.
  `PumpFlow` (`Hello`, `SaveRequest`, `TransferAbort`) обрабатывает
  SaveSync-pump (на хосте — диспетчер для `Hello`).
- `HostRequestThrottle.Allow(peerKey, kind, interval)` — минимальный
  интервал на пару `peer + kind` (не token bucket и не общий лимит).
  Отброшенный запрос обычно молча не отвечает. `peerKey == 0` пропускается.
- `CheckHostCommandGate` покрывает только:
  - `BuildIntent`: `Obstacles <= 256`, `FlattenTargets <= 1024*3 int`,
    `Extra.EmbeddedTracks <= 64`, `Extra.RemovedEmbeddedTracks <= 128`;
  - `ReferencePayloadOverCap`: `ConveyorFlipIntent.FlipStates <= 1024`,
    `RouteEditIntent.Route.Tasks <= 512`, `DemolishConfirmed.Obstacles <= 4096`,
    `WireSyncMsg.WireA/WireB <= 256` каждый.
- Дополнительно локально: `VehiclePurchaseIntent`/`VehicleEditIntent`
  `Consist <= 64`; `VehicleResyncRequest.VehicleIds > 1024` и
  `BuildingResyncRequest.BuildingRefs > 4096` обрезаются, а не отклоняются.
- В таблицах ниже **«—» в колонке payload** означает: отдельного капа нет,
  действует только общий JSON ≤ 8 МиБ (и общие входящие бюджеты).
  **«—» в колонке throttle** — `HostRequestThrottle` для типа не вызывается.

## 2. Главные выводы

1. **`RemovalAnalysisRequest`/`RemovalConfirm` throttled (закрыто этим PR).**
   В `RemovalFlow.OnAnalysisRequest`/`OnConfirm` первым делом стоит
   `HostRequestThrottle.Allow`: 10 с на анализ и 5 с на confirm на пира.
   При отказе `MpOpContext.Reject("removal_rate_limited")` и `return` до
   `DeserializePayload`/`ValidateRemoval`; `CompleteHostOperation` отправляет
   терминальный `Rejected` ack по новому wire-id. Повтор того же
   `(OpSeq, hash)` ловит `OperationStreams` до handler и окно не расходует;
   новый OpSeq внутри окна получает reject без тяжёлой валидации. Первый
   запрос в окне всё ещё может занять главный поток на секунды (3000 целей,
   ~5 мс/цель в коде): throttle ограничивает частоту, но не стоимость одного
   запроса. Покрыто `patchtest --removal-throttle`.
2. **`TerrainEditIntent`, `RailElectrificationIntent`, `TrackBuildConfirmed`
   не покрыты общим array-капом.** `CheckHostCommandGate` их не проверяет;
   `FlattenTargets`, `RailRefs`, `TrackSegments`/`RemovedSegments`/`Bridges`/
   `ParentLinks` ограничены только JSON ≤ 8 МиБ. `TerrainSync` валидирует
   высоты/координаты каждого элемента и считает цену по всем целям;
   `TrackFloodGuard` стоит только у `TrackBuildConfirmed`.
3. **`StatsRequest` throttled только для `FullSnapshot` (10 с).** Адресные
   `City`/`Lab`/`Warehouse`/`Mine`/`Device` не throttle (`HandleCase_StatsRequest`),
   хотя их обработка делает выборку/сериализацию и занимает главный поток.
4. **Не-команды без throttle:** `OutcomeQuery` (ответ — сводка до 128
   операций из `OperationStreams`, каждый запрос заново), `Ping` (хост
   эхирует сообщение целиком без throttle; можно гонять до 8 МиБ туда и
   обратно), `ClientReady` (защищён только state-гардом, но запускает полный
   resync), `PlayerLeaving`, `TerrainTrimFailed`, `BuildGhostSync` (есть
   локальные лимиты 400/400 и relay ≤ 256 КиБ, но нет rate limit).
5. **`SaveRequestFromClient` не полностью «без throttle»:** серверный
   `TryBeginSaveRequest` даёт 30 с на каждый вид (`save`/`copy` отдельно),
   но это не `HostRequestThrottle`; повторные запросы с разными nonce/после
   окна и очередь диалога стоит проверить на общий per-peer бюджет.
6. **`Hello`:** повторный rejoin с новым nonce ограничен 10 с только в
   диспетчерском `HandleCase_Hello` (`IsRepeatedHello(applyRateLimit:true)`);
   первый `Hello` и `HandleHello` в SaveSync-pump (`applyRateLimit:false`)
   идут без этой проверки — только inbound bucket/SteamAuth. Нужен ли
   HostRequestThrottle на первое подключение/повтор в pump — вопрос
   политики; как минимум это явно не покрыто.
7. **`TrackFloodGuard` — только `TrackBuildConfirmed` и с мягким ведром:**
   на личность 40 ops/запас и 12 ops/с, 1500 сегментов/запас и 150/с; один
   пакет оплачивает `min(segments, 1500)`, поэтому при полном ведре проходит
   даже пакет с >1500 сегментами (вплоть до 8 МиБ JSON). Он не стоит на
   `BuildIntent`, `DemolishConfirmed`, `TerrainEditIntent` и других command.

## 3. Команды (`MsgClassFlags.Command`, 36)

Общее для всех: до `Handle` идут `HostCommandAdmitted`/`OperationStreams`,
проверка права по `MessageClassification`; ниже — только особенное.

| Тип | Обработчик | Максимальный payload / кап | Throttle / кап | Что делает хост | Чего не хватает |
|---|---|---|---|---|---|
| `BuildIntent` | `HandleCase_BuildIntent` → `TryApplyRemoteBuild` | `Obstacles<=256`, `FlattenTargets<=3072 int`, `Extra.EmbeddedTracks<=64`, `Extra.RemovedEmbeddedTracks<=128`; иначе 8 МиБ JSON | `HostCommandAdmitted` caps; throttle — | Проверяет компанию, `ValidateBuildSite`, препятствия, цену; строит и списывает | Нет rate limit на дорогую валидацию/много уникальных build; остальные поля только 8 МиБ |
| `TrackBuildConfirmed` | `HandleCase_TrackBuildConfirmed` → `TrackSync.Apply` | своего count cap нет; `TrackSegments/RemovedSegments/Bridges/ParentLinks` до 8 МиБ; flood считает `min(segments,1500)` | `TrackFloodGuard` 40/12 ops и 1500/150 сегментов (на личность); throttle — | Проверяет владельцев/цену, строит/сносит пути, пишет журнал | Нет жёсткого cap на один пакет; >1500 сегментов проходит при полном ведре; flood только здесь |
| `DemolishConfirmed` | `HandleCase_DemolishConfirmed` → `DemolitionSync.Apply` | `Obstacles<=4096`; остальное 8 МиБ | `ReferencePayloadOverCap`; throttle — | Проверяет владение и `HostRemovalAllowed`, применяет снос | Нет rate limit на дорогой снос/валидацию многих целей |
| `VehiclePurchaseIntent` | `HandleCase_VehiclePurchaseIntent` → `TryPurchaseVehicleForClient` | `Vehicle.Consist<=64`; иначе 8 МиБ | локальный cap; throttle — | Проверяет депо, цену и покупает состав; ledger | Нет rate limit; >64 отклоняется, но остальные поля только 8 МиБ |
| `VehicleEditIntent` | `HandleCase_VehicleEditIntent` → `TryEditVehicleForClient` | `Vehicle.Consist<=64`; иначе 8 МиБ | локальный cap; throttle — | Проверяет владельца и разницу цены, меняет состав | Нет rate limit; пересчёт/изменение состава до 64 единиц на каждый unique OpSeq |
| `RouteEditIntent` | `HandleCase_RouteEditIntent` → `RouteEditSync.ApplyIntentOnHost` | `Route.Tasks<=512`; иначе 8 МиБ | `ReferencePayloadOverCap`; throttle — | Проверяет владельца машины и здания задач, меняет маршрут | Нет rate limit; 512 задач на одну команду |
| `RouteUnlinkIntent` | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` → `ApplyUnlink` | — | throttle — | Проверяет владельца машины, снимает привязку | Нет отдельного cap/rate |
| `LabResearchIntent` | `HandleCase_EconomyIntent` → `ApplyLabResearch` | — | throttle — | Проверяет лабораторию/право/исследование, меняет исследование | Нет отдельного cap/rate |
| `RegionUnlockIntent` | `HandleCase_EconomyIntent` → `ApplyRegionUnlock` | — | throttle — | Проверяет плательщика/лицензию/цену, списывает и открывает регион | Нет отдельного cap/rate; ledger-цена на каждый unique OpSeq |
| `TerrainEditIntent` | `HandleCase_TerrainEditIntent` → `TerrainSync.ApplyIntentOnHost` | **своего cap на `FlattenTargets` нет**; учёт четвёрок, 8 МиБ JSON | throttle — | Проверяет высоты/координаты/лицензию/чужие клетки/цену, выравнивает рельеф | Нет array cap (в отличие от `BuildIntent`); нет rate; до сотен тысяч целей по JSON в цикле валидации/цены |
| `RailElectrificationIntent` | `HandleCase_RailElectrificationIntent` → `MiscIntents.ApplyRailElectrification` | **своего cap на `RailRefs` нет**; 8 МиБ JSON | throttle — | Проверяет владельцев/цену, электрифицирует пакет rails | Нет array cap/rate; `RailRefs` не входит в `ReferencePayloadOverCap` |
| `ConveyorFlipIntent` | `HandleCase_ConveyorFlipIntent` → `MiscIntents.ApplyConveyorFlip` | `FlipStates<=1024` | `ReferencePayloadOverCap`; throttle — | Проверяет владельца каждого конвейера, разворачивает | Нет rate limit; 1024 элемента на unique OpSeq |
| `TNTIntent` | `HandleCase_TNTIntent` → `MiscIntents.ApplyTnt` | — | throttle — | Проверяет чужие объекты в радиусе, взрывает | Нет rate/cap; повтор unique OpSeq |
| `VehicleSetEnabledIntent` | `HandleCase_VehicleSetEnabledIntent` | — | throttle — | Проверяет владельца, включает/выключает машину | Нет rate/cap |
| `DeviceRecipeIntent` | `HandleCase_DeviceRecipeIntent` → `HandleDeviceIntent(recipe:true)` | — | throttle — | Проверяет владельца, рецепт и research-lock, меняет рецепт | Нет rate/cap |
| `DeviceEnabledIntent` | `HandleCase_DeviceEnabledIntent` → `HandleDeviceIntent(recipe:false)` | — | throttle — | Проверяет владельца, переключает устройство | Нет rate/cap |
| `DeviceSwapIntent` | `HandleCase_DeviceSwapIntent` → `HandleDeviceSwapIntent` | — | throttle — | Проверяет владельца и соединения, меняет устройство | Нет rate/cap |
| `FilterIntent` | `HandleCase_FilterIntent` → `HandleFilterIntent` | — | throttle — | Проверяет владельца и item/filter | Нет rate/cap |
| `MineEnabledIntent` | `HandleCase_MineEnabledIntent` → `HandleMineEnabledIntent` | — | throttle — | Проверяет владельца, переключает Mine/Lab | Нет rate/cap |
| `StorageItemIntent` | `HandleCase_StorageItemIntent` → `HandleStorageItemIntent` | — | throttle — | Проверяет владельца/storage/item | Нет rate/cap |
| `RemovalAnalysisRequest` | `HandleCase_RemovalAnalysisRequest` → `RemovalFlow.OnAnalysisRequest` | inner `PayloadJson`: `Obstacles+RemovedSegments<=3000`, `TrackSegments<=20000`; сам JSON ≤8 МиБ | `HostRequestThrottle.RemovalAnalysis` 10 с на пира до `DeserializePayload`; при отказе `MpOpContext.Reject("removal_rate_limited")` + `return` → `Rejected` ack | Десериализует payload, собирает цели, `ValidateRemoval` (~5 мс/цель), auto-apply или создаёт план | Throttle закрыт (`--removal-throttle`); первый запрос в окне всё ещё может стоить секунды — это rate limit, не уменьшение стоимости; target cap остаётся 3000/20000 |
| `RemovalConfirm` | `HandleCase_RemovalConfirm` → `RemovalFlow.OnConfirm` | тело малое (`PlanId`); план до 3000 целей/20000 путей | `HostRequestThrottle.RemovalConfirm` 5 с на пира до `RemovalPlanStore.Get`/`DeserializePayload`; отказ — `MpOpContext.Reject("removal_rate_limited")` + `return` → `Rejected` ack | Достаёт свой план, повторно `ValidateRemoval`, применяет или пересоздаёт план | Throttle закрыт (`--removal-throttle`); повторная валидация до 3000 целей на первый confirm в окне остаётся дорогой |
| `RemovalCancel` | `HandleCase_RemovalCancel` → `RemovalFlow.OnCancel` | — | throttle — | Проверяет свой план и закрывает его как rejected | Дешёвый, но без rate limit; unique OpSeq множит записи/rejects |
| `RemovalStatusRequest` | `HandleCase_RemovalStatusRequest` → `RemovalFlow.OnStatusRequest` | — | throttle — | Ищет план/исход по nonce+requestId и владельцу, пересылает отчёт | Нет throttle; ответ может повторять большой отчёт/план (усиление трафика) |
| `VehicleTowIntent` | `HandleCase_VehicleTowIntent` → `HandleVehicleTowIntent` | — | throttle — | Проверяет владельца депо/машины и деньги, эвакуирует, ledger | Нет rate/cap |
| `VehicleUnitStorageIntent` | `HandleCase_VehicleUnitStorageIntent` → `HandleVehicleUnitStorageIntent` | — | throttle — | Проверяет владельца машины и storage/item, перемещает unit | Нет rate/cap |
| `LoanIntent` | `HandleCase_LoanIntent` → `HandleLoanIntent` | — | throttle — | Проверяет компанию и `CanBorrow/CanRepay`, меняет залог/ledger | Нет rate/cap |
| `CityFundIntent` | `HandleCase_CityFundIntent` → `HandleCityFundIntent` | — | throttle — | Проверяет плательщика/баланс, списывает и финансирует город | Нет rate/cap |
| `StorageLinkIntent` | `HandleCase_StorageLinkIntent` → `HandleStorageLinkIntent` | — | throttle — | Проверяет владельцев обоих узлов, связывает storage | Нет rate/cap |
| `HqUpgradeIntent` | `HandleCase_HqUpgradeIntent` → `HandleHqUpgradeIntent` | — | throttle — | Проверяет компанию и порог улучшения, улучшает HQ | Нет rate/cap; отдельного `HasEnoughMoney` в обработчике нет |
| `ReplacementSettingsIntent` | `HandleCase_ReplacementSettingsIntent` → `HandleReplacementSettingsIntent` | — | throttle — | Проверяет право/компанию/пороги, меняет настройки замены | Нет rate/cap |
| `SignalSyncMsg` | `HandleCase_SignalSyncMsg` → `SignalSync.Apply` | — (поля скалярные) | throttle — | Проверяет владельца/цену, ставит/меняет сигнал | Нет rate limit на серию unique операций |
| `WireSyncMsg` | `HandleCase_WireSyncMsg` → `WireSync.Apply` | `WireA<=256`, `WireB<=256` | `ReferencePayloadOverCap`; throttle — | Проверяет владельцев полюсов, соединяет/меняет провода | Нет rate; два массива до 256 каждый |
| `RenameIntent` | `HandleCase_RenameIntent` → `RenameSync.ApplyIntent` | — (строки до 8 МиБ JSON) | throttle — | Проверяет владельца, переименовывает | Нет rate/отдельного cap на длину строки |
| `DepositSlotIntent` | `HandleCase_EconomyIntent` → `ApplyDepositSlot` | — | throttle — | Проверяет плательщика/claims/цену, списывает и покупает слот | Нет rate/cap |
| `ContractIntent` | `HandleCase_EconomyIntent` → `ContractSync.ApplyIntent` | — | throttle — | Проверяет компанию/guid, подписывает/продлевает/расторгает | Нет rate/cap |

## 4. Клиентские запросы и уведомления (не команды)

Это 22 активных `ToHost`/`Both` без `Command`. `HostRequestThrottle` здесь
указан явно; иначе — только общие входящие бюджеты и проверки обработчика.

| Тип | Обработчик | Максимальный payload / кап | Throttle / защита | Что делает хост | Чего не хватает |
|---|---|---|---|---|---|
| `Hello` | `HandleCase_Hello` → `SaveSync.HandleHello` | строки/поля до 8 МиБ JSON; своего cap нет | `HostRequestThrottle.Rejoin` 10 с только в диспетчере для повторного nonce; pump — `applyRateLimit:false`; одинаковый nonce игнор | SteamAuth, регистрация потока/пира, dedup, `SendOperationSummary`, запуск входа | Первый Hello и pump-путь без HostRequestThrottle; только inbound bucket + SteamAuth |
| `SaveRequest` | `HandleCase_SaveTransfer` → SaveSync pump → `SendFile` | `SaveFilename` строка до 8 МиБ JSON | whitelist + `IsServable` + export grant для Ready; **HostRequestThrottle нет** | Проверяет допуск/оффер и шлёт файл в фоне (или instant rejoin) | Нет rate limit на повторные запросы/параллельные передачи; строка файла не ограничена отдельно |
| `TransferAbort` | `HandleCase_SaveTransfer` → SaveSync pump | — | throttle — | `NoteClientTransferAbort` / остановка передачи | Нет rate limit; повторные аборты |
| `CameraPosition` | `HandleCase_CameraPosition` | — | `HostRequestThrottle` 0.5 с | Нормализует игрока, валидирует attempt, релеит камеру другим | Только общий 8 МиБ; rate есть |
| `BuildGhostSync` | `HandleCase_BuildGhostSync` | `TrackSegments<=400`, `Bridges<=400` (обрезка), relay JSON ≤256 КиБ; остальное 8 МиБ | throttle —; `GhostJsonBatch` хостом обнуляется | Проверяет регистрацию, обрезает/сериализует, обновляет ghost и релеит | Нет rate limit; 256 КиБ relay можно гнать каждый кадр; cap только по длине JSON |
| `Ping` | `HandleCase_Ping` → `PingSync.HandlePingOnHost` | любое `NetMessage` до 8 МиБ (эхируется целиком) | throttle — | Для обычного Ping отправляет тот же payload обратно | Нет throttle и cap; эхо-усиление 1:1, можно повторять |
| `ClientReady` | `HandleCase_ClientReady` | — | state guard: только прошедший Hello и не Playing; throttle — | Ставит Playing, запускает `OnClientReady`, полный Stats/World resync | Нет HostRequestThrottle; защита только state-дедупом, при реджойне повтор проходит |
| `VehicleResyncRequest` | `HandleCase_VehicleResyncRequest` | `VehicleIds<=1024` (лишние обрезаются) | `HostRequestThrottle.VehicleFleet` 15 с для полного флота; `VehicleFleetPoint` 1 с для point; иначе — | Выгружает состояние флота/выбранных машин | Точки до 1024 id раз в 1 с; полный fleet раз в 15 с; payload cap только truncate |
| `BuildingResyncRequest` | `HandleCase_BuildingResyncRequest` | `BuildingRefs<=4096` (truncate); полная выдача потоком | полный поток: `BuildingStream` 30 с (chunk 0) / 3 с (chunk>0); адресный батч — **без throttle** | Адресный resync до 4096 ссылок или поток полного списка | Адресные батчи без rate/бюджета — только 4096/запрос; full stream throttle есть |
| `ConveyorResyncRequest` | `HandleCase_ConveyorResyncRequest` | — | `HostRequestThrottle.Conveyor` 10 с | Пересылает resync по конвейерам (legacy/v2) | Только rate, payload cap только общий |
| `SaveRequestFromClient` | `HandleCase_SaveRequestFromClient` → `HandleClientSaveRequest` → `TryBeginSaveRequest` | тело малое (bool + name) | 30 с на каждый вид (save/copy отдельно) в `TryBeginSaveRequest`; queue только save+copy, дубли отклоняются | Проверяет `AcceptSaveRequests`, открывает диалог или отклоняет/ставит в очередь | Не `HostRequestThrottle`; очередь/диалог и повтор после окна стоит ограничить общим per-peer бюджетом |
| `Chat` | `HandleCase_Chat` → `ChatLog.HandleOnHost` | после sanitize текст ≤300 символов; сырой JSON ≤8 МиБ | собственный rate 3 сообщения/5 с на playerId; throttle — | Проверяет регистрацию/rate, чистит текст, рассылает и применяет | Нет общего cap на сырой текст до sanitize; rate работает после JSON-аллокации |
| `LogShare` | `HandleCase_LogShare` | `LogText<=80000` для записи в файл; сырой JSON ≤8 МиБ | `HostRequestThrottle.LogShare` 1 с | `FeedLiveTestLogShare`; пишет shared-файл при `ShareLogs` | Нет cap на сырой `LogText` до проверки; 1 с × до 8 МиБ обработки/логирования |
| `LookHere` | `HandleCase_LookHere` → `PresenceMarkers.HandleOnHost` | координаты ограничены ±100000; иначе 8 МиБ JSON | собственный rate 2 с на playerId; throttle — | Проверяет регистрацию/координаты, релеит метку всем | Только payload 8 МиБ; rate есть |
| `PlayerLeaving` | `HandleCase_PlayerLeaving` | — | throttle — | Помечает уход, убирает курсор, релеит, решает recovery/pause | Нет rate limit; повторные уходы от Ready-пира не дедуплицированы явно |
| `StateHealRequest` | `HandleCase_StateHealRequest` | `StateHealGroups` строка до 8 МиБ JSON; своего cap нет | `HostRequestThrottle.StateHeal` 10 с; throttle до разбора groups | По группам `lic/dep/ctr/aut` шлёт research/contracts/authorship sync | Нет cap на длину `StateHealGroups` до Split; первый запрос может быть до 8 МиБ |
| `BuildingZonesRequest` | `HandleCase_BuildingZonesRequest` | `ZoneKeys`: обрабатываются первые 16, но массив не обрезается до разбора; JSON ≤8 МиБ | `ZoneVector` 2 с / `ZoneKeys` 1 с | Vector: шлёт все зоны; keys: фон.поток шлёт зоны пачками по 500 ключей | Нет cap на входной массив `ZoneKeys` (лишние читаются из JSON), фон.поток на каждый запрос; rate есть |
| `TerrainTrimFailed` | `HandleCase_TerrainTrimFailed` | `ZoneCounts` пара int; JSON ≤8 МиБ | throttle —; требует `HostPeerPhase.Ready` | Проверяет пару mismatch/cells, отключает terrain trim на сессию, шлёт уведомление | Нет rate limit; повторные crafted-пары могут слать уведомления/логи; эффект idempotent |
| `ProductionResyncRequest` | `HandleCase_ProductionResyncRequest` | `VehicleId` скаляр; 8 МиБ JSON | `HostRequestThrottle.Production` 10 с (полный) / 1 с (VehicleId) | Полный/точечный производственный snapshot/force full | Rate есть; payload cap общий |
| `OutcomeQuery` | `HandleCase_OutcomeQuery` → `SendOperationSummary` | `JoinNonce` строка; ответ — до 128 terminal ops | **throttle отсутствует** (клиентский `_nextOutcomeQueryAt` 5 с не защищает хост) | `GetSummary` по потоку nonce, шлёт `OperationSummary` до 128 элементов | Нет HostRequestThrottle; спам заново строит/сериализует сводку |
| `StatsRequest` | `HandleCase_StatsRequest` → `StatsSync.SendTargeted` | `StatsScope`+`StatsTargetId`; ответ — DTO города/здания/производства | `StatsFull` 10 с **только** для `FullSnapshot`; остальные scope — без throttle | Город: counters/demands; Lab/Warehouse/Mine/Device: production counters; Full — полный снимок | Нет throttle на адресные scope; полный снимок ~95 КБ, но не покрытие всех запросов |
| `DependencyQuery` | `HandleCase_DependencyQuery` → `HandleDependencyQuery` | `DependencyKeys<=32` (иначе ignore); 8 МиБ JSON | `HostRequestThrottle.DependencyQuery` 4 с; проверка world | Строит liveKeys и отвечает статусом по ключам | Rate/cap есть; только 32 ключа |

Вне таблицы (не имеют обработчика): `CursorPosition` (`LegacyDead`, JSON-путь
удалён), `HostSaveRequest`, `ModeMigrationIntent` (`LegacyDead`); живой путь
сохранения — `SaveRequestFromClient`.

## 5. `TrackFloodGuard` и общие лимиты массивов — отдельно

`TrackFloodGuard` (`Core/Pipeline/TrackFloodGuard.cs`) — единственный
rate-limiter команд, но только `HandleCase_TrackBuildConfirmed` и при
`HostApplySide && !ReplayingJournal && senderPeerKey != 0`:

- на личность: `OpsCapacity=40`, `OpsPerSecond=12`; `SegmentsCapacity=1500`,
  `SegmentsPerSecond=150`, `IdleBucketSeconds=600`, sweep раз в 60 с,
  настройка `HostTrackFloodGuard`.
- цена пакета: `segments = TrackSegments + RemovedSegments + Bridges +
  FlattenTargets.Length/3`; нужно `Ops>=1` и `Segments>=min(segments,1500)`.
  При полном ведре проходит один пакет с любым `segments>=1500` (расходует
  весь запас сегментов); больше 1500 не отклоняется немедленно.
- `BuildIntent` (и другие команды) не платят этот guard; их единственные
  ограничения — `CheckHostCommandGate` для перечисленных в §1 типов и общий
  JSON ≤ 8 МиБ.
- `ReferencePayloadOverCap` покрывает только `ConveyorFlipIntent`,
  `RouteEditIntent`, `DemolishConfirmed`, `WireSyncMsg`; `TerrainEditIntent`,
  `RailElectrificationIntent`, `TrackBuildConfirmed` и остальные массивы в
  него не входят. Локальные исключения: `Consist<=64`,
  `VehicleResyncRequest.VehicleIds<=1024`, `BuildingResyncRequest.BuildingRefs<=4096`.

## 6. Приоритет следующего шага

1. **T-6, далее:** throttle для `RemovalAnalysisRequest`/`RemovalConfirm`
   добавлен (10 с / 5 с, `--removal-throttle`); остаются адресные
   `StatsRequest` и `OutcomeQuery`; проверить `Ping`/`BuildGhostSync`/
   `TerrainTrimFailed`/`PlayerLeaving` на необходимость rate limit;
   `RemovalStatusRequest`/`RemovalCancel` тоже без throttle. Отдельно
   решить, нужен ли меньший cap/ленивая валидация для первого большого
   `RemovalAnalysisRequest`.
2. **T-18, затем:** закрыть массивы, не попавшие в `ReferencePayloadOverCap`:
   в первую очередь `TerrainEditIntent.FlattenTargets`,
   `RailElectrificationIntent.RailRefs`, `TrackBuildConfirmed.*`
   (`TrackSegments`, `RemovedSegments`, `Bridges`, `ParentLinks`), затем
   `StateHealGroups`/сырой `LogText`/`ZoneKeys` как строковые/array входы.
3. **Политика:** решить, нужен ли `HostRequestThrottle` на первый `Hello`/
   pump-путь и на `SaveRequestFromClient` сверх существующего 30-секундного
   cooldown; устранить двойной бюджет `BuildingResyncRequest` (адресные
   батчи vs полный поток) или явно зафиксировать его.
4. **Фаззинг:** после лимитов добавить property/fuzz-тесты для граничных
   значений массивов, `NaN`/`Infinity`, отрицательных/огромных координат,
   дубликатов ID и потолков `TrackFloodGuard`; проверить повторные unique
   `OpSeq` на дорогих командах.

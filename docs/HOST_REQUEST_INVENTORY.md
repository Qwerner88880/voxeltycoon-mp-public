# Инвентаризация клиентских запросов: T-6 / T-18

Срез `main` `5e2066e` (после #51/#52); этот PR закрывает T-6/T-18 по
инвентаризации. Цель — карта того, что клиент может прислать хосту, сколько
это может весить, какие ворота стоят и какие остатки осознанно оставлены.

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
  `HostRequestThrottle` к большинству команд не применяется; исключения —
  `RemovalAnalysisRequest` (10 с) и `RemovalConfirm` (5 с) внутри handler
  после успешной дедупликации.
- Не-команды `ToHost`/`Both` через `HostCommandAdmitted` не идут: у них
  остаются только общие входящие бюджеты и проверки внутри обработчиков.
  `PumpFlow` (`Hello`, `SaveRequest`, `TransferAbort`) обрабатывает
  SaveSync-pump (на хосте — диспетчер для `Hello`).
- `HostRequestThrottle.Allow(peerKey, kind, interval)` — минимальный
  интервал на пару `peer + kind` (не token bucket и не общий лимит).
  Отброшенный запрос обычно молча не отвечает. `peerKey == 0` пропускается.
- `CheckHostCommandGate` (общий и для первого входа, и для deferred-повтора):
  - `BuildIntent`: `Obstacles <= 256`, `FlattenTargets <= 1024*3 int`,
    `Extra.EmbeddedTracks <= 64`, `Extra.RemovedEmbeddedTracks <= 128`;
  - `ReferencePayloadOverCap`: `ConveyorFlipIntent.FlipStates <= 1024`,
    `RouteEditIntent.Route.Tasks <= 512`, `DemolishConfirmed.Obstacles <= 4096`,
    `WireSyncMsg.WireA/WireB <= 256` каждый.
  - `CommandPayloadOverCap` (новое): `TerrainEditIntent.FlattenTargets`
    `<= 3072 int` и кратно 4; `RailElectrificationIntent.RailRefs <= 4096`;
    `TrackBuildConfirmed` — сумма `TrackSegments + RemovedSegments + Bridges +
    ParentLinks <= 8192`, отдельно `FlattenTargets <= 8192 int` (тройки).
    Отказ — `PayloadOverCap` → `Rejected` ack до `Handle`, без нового reason-id.
- Дополнительно локально: `VehiclePurchaseIntent`/`VehicleEditIntent`
  `Consist <= 64`; `VehicleResyncRequest.VehicleIds > 1024` и
  `BuildingResyncRequest.BuildingRefs > 4096` обрезаются, а не отклоняются.
- T-6: `HostRequestThrottle` дополнен `StatsTargeted` (token bucket: 8 burst,
  один токен за 0.5с), `OutcomeQuery` 1с, `Ping` 0.5с (`PingProbeEcho`
  0.5с — отдельный kind для эхо хост-зондов), `BuildGhost` 0.05с,
  `TerrainTrimReport` 2с,
  `PlayerLeaving` 1с; строковые/array входы ограничены до тяжёлой обработки
  (см. таблицы). Для команд новые reason-id — только `rename_too_long`
  (конец wire-таблицы, pinned-эталон, `_reasonIdToKey`, RU/EN); T-18 caps
  используют существующий `PayloadOverCap` ack.
- В таблицах ниже **«—» в колонке payload** означает: отдельного капа нет,
  действует только общий JSON ≤ 8 МиБ (и общие входящие бюджеты).
  **«—» в колонке throttle** — `HostRequestThrottle` для типа не вызывается.

## 2. Что закрыто и что осталось

1. **Закрыто T-6:** `RemovalAnalysisRequest` 10 с / `RemovalConfirm` 5 с с
   `removal_rate_limited` (Rejected ack, до Deserialize/Validate); адресный
   `StatsRequest` token bucket burst8 / 0.5с за токен (два разных target в
   пределах 0.1с оба проходят; жёсткий интервал больше не режет окна);
   `OutcomeQuery` 1 с; `Ping` 0.5 с для клиентского ping и отдельный
   `PingProbeEcho` 0.5 с для эха хост-зонда + echo ≤16 КиБ; два потока не
   делят окно;
   `BuildGhostSync` 0.05 с + сырой JSON ≤256 КиБ до санитайза/relay;
   `TerrainTrimFailed` 2 с; `PlayerLeaving` 1 с; `StateHealGroups` ≤512
   символов и ≤16 групп до Split; `ZoneKeys` >16 отклоняется до цикла;
   `LogText` ≤80000 до `FeedLiveTestLogShare`; `RenameIntent` сырое имя ≤512
   (`rename_too_long`), `Chat` сырой текст ≤1024 до sanitize (лимит 300
   после sanitize сохранён).
2. **Закрыто T-18:** `TerrainEditIntent.FlattenTargets` ≤3072 int и кратно 4
   (клиент режет большие мазки на чанки по 3072 int); `RailRefs` ≤4096
   (клиент режет по 4096); **осознанно: это разные command с разными OpSeq —
   большое действие больше не атомарно**, средний чанк может быть rejected
   после принятых предыдущих (деньги/права/цена), cross-chunk rollback или
   предварительной проверки суммы нет; клиент обязан корректно обработать
   частичный успех, это остаток (см. ниже); `TrackBuildConfirmed` сумма четырёх массивов
   ≤8192 и `FlattenTargets` ≤8192 int; существующий кейс 3000 сегментов
   проходит, ровно 8192/8193 проверяются границей, deferred-повтор получает
   тот же `PayloadOverCap`. `TrackFloodGuard` остаётся дополнительным
   per-identity ведром только для `TrackBuildConfirmed`.
3. **Остаётся:** первый большой `RemovalAnalysisRequest` в окне всё ещё может
   занять главный поток на секунды (3000 целей, ~5 мс/цель в коде) — throttle
   ограничивает частоту, не стоимость; `RemovalStatusRequest` и
   `RemovalCancel` по-прежнему без throttle (дешёвые, но unique OpSeq множит
   записи/ответы). `SaveRequest` (передача файла), `ClientReady` (полный
   resync), `Hello` и `SaveRequestFromClient` отдельно оценены ниже.
4. **`SaveRequestFromClient`/`Hello` — осознанно без нового throttle:**
   `SaveRequestFromClient` уже имеет 30-секундный cooldown на `save`/`copy`
   в `TryBeginSaveRequest` и маленькую per-peer очередь; `Hello` ограничен
   pending-TCP (16 всего / 4 на IP), per-identity inbound bucket, SteamAuth и
   join-gate; повторный `Hello` с новым nonce — `Rejoin` 10 с в диспетчере.
   Дополнительный `HostRequestThrottle` мог бы отклонять легитимный
   reconnect/вход; решение — не добавлять, покрыть регрессией/документом.
5. **`TrackFloodGuard`:** на личность 40 ops/запас и 12 ops/с, 1500
   сегментов/запас и 150/с; один пакет оплачивает `min(segments,1500)`,
   поэтому при полном ведре проходит один пакет >1500 сегментов (теперь он
   дополнительно ограничен T-18 cap ≤8192 и Flatten ≤8192). Flood не стоит
   на других командах; их array/строковые caps — в общем gate.

## 3. Команды (`MsgClassFlags.Command`, 36)

Общее для всех: до `Handle` идут `HostCommandAdmitted`/`OperationStreams`,
проверка права по `MessageClassification`; ниже — только особенное.

| Тип | Обработчик | Максимальный payload / кап | Throttle / кап | Что делает хост | Чего не хватает |
|---|---|---|---|---|---|
| `BuildIntent` | `HandleCase_BuildIntent` → `TryApplyRemoteBuild` | `Obstacles<=256`, `FlattenTargets<=3072 int`, `Extra.EmbeddedTracks<=64`, `Extra.RemovedEmbeddedTracks<=128`; иначе 8 МиБ JSON | `HostCommandAdmitted` caps; throttle — | Проверяет компанию, `ValidateBuildSite`, препятствия, цену; строит и списывает | Нет rate limit на дорогую валидацию/много уникальных build; остальные поля только 8 МиБ |
| `TrackBuildConfirmed` | `HandleCase_TrackBuildConfirmed` → `TrackSync.Apply` | `TrackSegments+RemovedSegments+Bridges+ParentLinks <= 8192` в сумме; `FlattenTargets <= 8192 int`; общий gate `CommandPayloadOverCap` | `TrackFloodGuard` 40/12 ops и 1500/150 сегментов на личность (дополнительно); throttle — | Проверяет владельцев/цену, строит/сносит пути, пишет журнал | T-18 cap закрыт, 3000 сегментов проходит (`--input-fuzz`); >8192 — отказ, клиентской нарезки track нет; один пакет до 8192 всё ещё может быть дорогим |
| `DemolishConfirmed` | `HandleCase_DemolishConfirmed` → `DemolitionSync.Apply` | `Obstacles<=4096`; остальное 8 МиБ | `ReferencePayloadOverCap`; throttle — | Проверяет владение и `HostRemovalAllowed`, применяет снос | Нет rate limit на дорогой снос/валидацию многих целей |
| `VehiclePurchaseIntent` | `HandleCase_VehiclePurchaseIntent` → `TryPurchaseVehicleForClient` | `Vehicle.Consist<=64`; иначе 8 МиБ | локальный cap; throttle — | Проверяет депо, цену и покупает состав; ledger | Нет rate limit; >64 отклоняется, но остальные поля только 8 МиБ |
| `VehicleEditIntent` | `HandleCase_VehicleEditIntent` → `TryEditVehicleForClient` | `Vehicle.Consist<=64`; иначе 8 МиБ | локальный cap; throttle — | Проверяет владельца и разницу цены, меняет состав | Нет rate limit; пересчёт/изменение состава до 64 единиц на каждый unique OpSeq |
| `RouteEditIntent` | `HandleCase_RouteEditIntent` → `RouteEditSync.ApplyIntentOnHost` | `Route.Tasks<=512`; иначе 8 МиБ | `ReferencePayloadOverCap`; throttle — | Проверяет владельца машины и здания задач, меняет маршрут | Нет rate limit; 512 задач на одну команду |
| `RouteUnlinkIntent` | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` → `ApplyUnlink` | — | throttle — | Проверяет владельца машины, снимает привязку | Нет отдельного cap/rate |
| `LabResearchIntent` | `HandleCase_EconomyIntent` → `ApplyLabResearch` | — | throttle — | Проверяет лабораторию/право/исследование, меняет исследование | Нет отдельного cap/rate |
| `RegionUnlockIntent` | `HandleCase_EconomyIntent` → `ApplyRegionUnlock` | — | throttle — | Проверяет плательщика/лицензию/цену, списывает и открывает регион | Нет отдельного cap/rate; ledger-цена на каждый unique OpSeq |
| `TerrainEditIntent` | `HandleCase_TerrainEditIntent` → `TerrainSync.ApplyIntentOnHost` | `FlattenTargets <= 3072 int` и кратно 4; общий gate `CommandPayloadOverCap`; клиент режет `_ops` на чанки по 3072 int | throttle — (array cap закрывает стоимость) | Проверяет высоты/координаты/лицензию/чужие клетки/цену по ≤768 целям, выравнивает рельеф | T-18 cap закрыт (`--input-fuzz`); **чанки — разные command/OpSeq, не атомарно: средний отказ не откатывает предыдущие; нужен partial-success handling** |
| `RailElectrificationIntent` | `HandleCase_RailElectrificationIntent` → `MiscIntents.ApplyRailElectrification` | `RailRefs <= 4096`; общий gate `CommandPayloadOverCap`; клиент режет `RailRefs` на чанки по 4096 | throttle — (array cap закрывает стоимость) | Проверяет владельцев/цену по ≤4096 rails, электрифицирует пакет | T-18 cap закрыт (`--input-fuzz`); нет отдельного rate; **чанки разные command/OpSeq — частичный успех возможен, не атомарно** |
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
| `RenameIntent` | `HandleCase_RenameIntent` → `RenameSync.ApplyIntent` | `RenameName` сырое ≤512 символов; `CleanName` после sanitize/trim ≤64 | throttle —; >512 → `MpOpContext.Reject("rename_too_long")` (новый reason-id в конце) | Проверяет владельца, переименовывает | Строковый cap закрыт (`--input-fuzz` + reason-pin); rate не добавлен (команда owner-checked, строки короткие) |
| `DepositSlotIntent` | `HandleCase_EconomyIntent` → `ApplyDepositSlot` | — | throttle — | Проверяет плательщика/claims/цену, списывает и покупает слот | Нет rate/cap |
| `ContractIntent` | `HandleCase_EconomyIntent` → `ContractSync.ApplyIntent` | — | throttle — | Проверяет компанию/guid, подписывает/продлевает/расторгает | Нет rate/cap |

## 4. Клиентские запросы и уведомления (не команды)

Это 22 активных `ToHost`/`Both` без `Command`. `HostRequestThrottle` здесь
указан явно; иначе — только общие входящие бюджеты и проверки обработчика.

| Тип | Обработчик | Максимальный payload / кап | Throttle / защита | Что делает хост | Чего не хватает |
|---|---|---|---|---|---|
| `Hello` | `HandleCase_Hello` → `SaveSync.HandleHello` | строки/поля до 8 МиБ JSON; своего cap нет | `Rejoin` 10 с для повторного nonce в диспетчере; pump — `applyRateLimit:false`; одинаковый nonce игнор; pending-TCP 16/4 на IP + inbound bucket + SteamAuth + join-gate | SteamAuth, регистрация потока/пира, dedup, `SendOperationSummary`, запуск входа | Осознанно без нового throttle: первый вход/reconnect защищены pending-TCP/инбаунд-бакетом/SteamAuth/join-gate; pump-путь — только дубль nonce, добавление Rejoin могло бы ломать reconnect |
| `SaveRequest` | `HandleCase_SaveTransfer` → SaveSync pump → `SendFile` | `SaveFilename` строка до 8 МиБ JSON | whitelist + `IsServable` + export grant для Ready; **HostRequestThrottle нет** | Проверяет допуск/оффер и шлёт файл в фоне (или instant rejoin) | Нет rate limit на повторные запросы/параллельные передачи; строка файла не ограничена отдельно |
| `TransferAbort` | `HandleCase_SaveTransfer` → SaveSync pump | — | throttle — | `NoteClientTransferAbort` / остановка передачи | Нет rate limit; повторные аборты |
| `CameraPosition` | `HandleCase_CameraPosition` | — | `HostRequestThrottle` 0.5 с | Нормализует игрока, валидирует attempt, релеит камеру другим | Только общий 8 МиБ; rate есть |
| `BuildGhostSync` | `HandleCase_BuildGhostSync` | сырой сериализованный `NetMessage` ≤256 КиБ до санитайза/обрезки; `TrackSegments<=400`, `Bridges<=400`; relay JSON ≤256 КиБ | `HostRequestThrottle.BuildGhost` 0.05 с (20 Гц; relay 10 Гц); `GhostJsonBatch` хостом обнуляется | Проверяет регистрацию, обрезает/сериализует, обновляет ghost и релеит | Закрыто: rate + raw cap до обработки (`--input-fuzz`); общий inbound JSON ≤8 МиБ остаётся внешним пределом |
| `Ping` | `HandleCase_Ping` → `PingSync.HandlePingOnHost` | эхо обычного Ping ≤16 КиБ JSON; больше — не эхируется; `CursorSeq<0` только обновляет RTT | `HostRequestThrottle.Ping` 0.5 с — клиентский ping; `PingProbeEcho` 0.5 с — отдельный kind для эха хост-зонда | Для обычного Ping отправляет тот же payload обратно; шт. частота 2 с | Закрыто: независимые окна двух потоков + echo cap16 КиБ (`--input-fuzz`, source-level branch); 0.5 с допускает до 2 пингов/с каждого потока |
| `ClientReady` | `HandleCase_ClientReady` | — | state guard: только прошедший Hello и не Playing; throttle — | Ставит Playing, запускает `OnClientReady`, полный Stats/World resync | Нет HostRequestThrottle; защита только state-дедупом, при реджойне повтор проходит |
| `VehicleResyncRequest` | `HandleCase_VehicleResyncRequest` | `VehicleIds<=1024` (лишние обрезаются) | `HostRequestThrottle.VehicleFleet` 15 с для полного флота; `VehicleFleetPoint` 1 с для point; иначе — | Выгружает состояние флота/выбранных машин | Точки до 1024 id раз в 1 с; полный fleet раз в 15 с; payload cap только truncate |
| `BuildingResyncRequest` | `HandleCase_BuildingResyncRequest` | `BuildingRefs<=4096` (truncate); полная выдача потоком | полный поток: `BuildingStream` 30 с (chunk 0) / 3 с (chunk>0); адресный батч — **без throttle** | Адресный resync до 4096 ссылок или поток полного списка | Адресные батчи без rate/бюджета — только 4096/запрос; full stream throttle есть |
| `ConveyorResyncRequest` | `HandleCase_ConveyorResyncRequest` | — | `HostRequestThrottle.Conveyor` 10 с | Пересылает resync по конвейерам (legacy/v2) | Только rate, payload cap только общий |
| `SaveRequestFromClient` | `HandleCase_SaveRequestFromClient` → `HandleClientSaveRequest` → `TryBeginSaveRequest` | тело малое (bool + name) | 30 с на каждый вид (save/copy отдельно) в `TryBeginSaveRequest`; queue только save+copy, дубли отклоняются | Проверяет `AcceptSaveRequests`, открывает диалог или отклоняет/ставит в очередь | Осознанно без нового HostRequestThrottle: 30 с per-kind + per-peer очередь уже ограничивают частоту; повтор после окна — осознанный бюджет |
| `Chat` | `HandleCase_Chat` → `ChatLog.HandleOnHost` | сырой `ChatText` ≤1024 символов до sanitize; после sanitize ≤300 | собственный rate 3 сообщения/5 с на playerId; throttle — | Проверяет регистрацию/rate, чистит текст, рассылает и применяет | Закрыто: raw cap до sanitize + прежний лимит 300 после sanitize (`--input-fuzz`); raw >1024 молча игнорируется (не команда) |
| `LogShare` | `HandleCase_LogShare` | `LogText <= 80000` проверяется до `FeedLiveTestLogShare` и записи; сырой JSON ≤8 МиБ | `HostRequestThrottle.LogShare` 1 с | `FeedLiveTestLogShare`; пишет shared-файл при `ShareLogs` | Закрыто: cap до Feed/записи; 80k проверяется до тяжёлой обработки (`--input-fuzz`) |
| `LookHere` | `HandleCase_LookHere` → `PresenceMarkers.HandleOnHost` | координаты ограничены ±100000; иначе 8 МиБ JSON | собственный rate 2 с на playerId; throttle — | Проверяет регистрацию/координаты, релеит метку всем | Только payload 8 МиБ; rate есть |
| `PlayerLeaving` | `HandleCase_PlayerLeaving` | — (скалярные поля) | `HostRequestThrottle.PlayerLeaving` 1 с на пира | Помечает уход, убирает курсор, релеит, решает recovery/pause | Закрыто: throttle1с; дубль в окне игнорируется, первый уход обрабатывается как раньше (`--input-fuzz`) |
| `StateHealRequest` | `HandleCase_StateHealRequest` | `StateHealGroups <= 512` символов и `<= 16` групп; проверка до Split | `HostRequestThrottle.StateHeal` 10 с; throttle также до Split | По группам `lic/dep/ctr/aut` шлёт research/contracts/authorship sync | Закрыто: length/group caps до Split + throttle10с (`--input-fuzz`) |
| `BuildingZonesRequest` | `HandleCase_BuildingZonesRequest` | `ZoneKeys <= 16`; больше — reject до цикла (JSON уже разобран общим парсером); иначе JSON ≤8 МиБ | `ZoneVector` 2 с / `ZoneKeys` 1 с; с видом `StateHealGroups` (светофоры, провода, владельцы, маршруты) — `LinkVector` / `LinkItems`, 1 с, запас 4 | Vector: шлёт все зоны; keys: фон.поток шлёт зоны пачками по 500 ключей | Закрыто: >16 отклоняется до обработки вместо молчаливой обрезки (`--input-fuzz`); общий JSON parse остаётся внешним |
| `TerrainTrimFailed` | `HandleCase_TerrainTrimFailed` | `ZoneCounts` пара int; JSON ≤8 МиБ | `HostRequestThrottle.TerrainTrimReport` 2 с; требует `HostPeerPhase.Ready` | Проверяет пару mismatch/cells, отключает terrain trim на сессию, шлёт уведомление | Закрыто: throttle2с после проверки фазы; эффект idempotent, повторные уведомления ограничены |
| `ProductionResyncRequest` | `HandleCase_ProductionResyncRequest` | `VehicleId` скаляр; 8 МиБ JSON | `HostRequestThrottle.Production` 10 с (полный) / 1 с (VehicleId) | Полный/точечный производственный snapshot/force full | Rate есть; payload cap общий |
| `OutcomeQuery` | `HandleCase_OutcomeQuery` → `SendOperationSummary` | `JoinNonce` строка; ответ — до 128 terminal ops | `HostRequestThrottle.OutcomeQuery` 1 с на пира | `GetSummary` по потоку nonce, шлёт `OperationSummary` до 128 элементов | Закрыто: throttle1с (`--input-fuzz`); response остаётся до 128 элементов |
| `StatsRequest` | `HandleCase_StatsRequest` → `StatsSync.SendTargeted` | `StatsScope`+`StatsTargetId`; ответ — DTO города/здания/производства | `StatsFull` 10 с для `FullSnapshot`; `StatsTargeted` token bucket: 8 burst, 0.5с за токен, для City/Lab/Warehouse/Mine/Device | Город: counters/demands; Lab/Warehouse/Mine/Device: production counters; Full — полный снимок | Закрыто: два разных target в пределах0.1с оба проходят, burst ограничен (`--input-fuzz`); payload/response cap прежний |
| `DependencyQuery` | `HandleCase_DependencyQuery` → `HandleDependencyQuery` | `DependencyKeys<=32` (иначе ignore); 8 МиБ JSON | `HostRequestThrottle.DependencyQuery` 4 с; проверка world | Строит liveKeys и отвечает статусом по ключам | Rate/cap есть; только 32 ключа |

Вне таблицы (не имеют обработчика): `CursorPosition` (`LegacyDead`, JSON-путь
удалён), `HostSaveRequest`, `ModeMigrationIntent` (`LegacyDead`); живой путь
сохранения — `SaveRequestFromClient`.

## 5. Аудит array-полей 36 command-типов и `TrackFloodGuard`

Проверены все `NetMessage`-массивы, которые заполняют command-типы:

| Команда / поле | Cap и место проверки |
|---|---|
| `BuildIntent.Obstacles` / `FlattenTargets` / `Extra.EmbeddedTracks` / `Extra.RemovedEmbeddedTracks` | 256 / 3072 int / 64 / 128 — `BuildIntentPayloadOverCap` (проверялся и раньше) |
| `BuildIntent.Extra` вложенные массивы | `ConveyorSpawnConnections≤256`; `StationPlatforms≤64`; `Platform.Tracks≤256` на платформу и ≤4096 суммарно; `NeighborTracks≤1024`; `TrackSegment.Flipped≤64` на сегмент и ≤32768 суммарно — `CommandPayloadOverCap` |
| `TrackBuildConfirmed.TrackSegments + RemovedSegments + Bridges + ParentLinks` | сумма ≤8192 — `CommandPayloadOverCap`; 3000-сегментный кейс проходит |
| `TrackBuildConfirmed.TrackSegments/RemovedSegments[].Flipped` | ≤64 на сегмент, суммарно ≤32768 — `CommandPayloadOverCap` (вложенный DTO-массив) |
| `TrackBuildConfirmed.FlattenTargets` | ≤8192 int (тройки) — `CommandPayloadOverCap`; формат не менялся |
| `DemolishConfirmed.Obstacles` | ≤4096 — `ReferencePayloadOverCap` |
| `VehiclePurchaseIntent.Vehicle.Consist`, `VehicleEditIntent.Vehicle.Consist` | ≤64 — существующий локальный `MaxConsistItems`; `VehicleConsistItemDto.SectionCounts≤256` на item и ≤4096 суммарно — `CommandPayloadOverCap` |
| `RouteEditIntent.Route.Tasks` | ≤512 — `ReferencePayloadOverCap`; `Route.VehicleIds≤1024`, сумма `PlatformIndexes + SubTasks + UnitIndexes` по всем tasks ≤65536 — `CommandPayloadOverCap` |
| `TerrainEditIntent.FlattenTargets` | ≤3072 int и длина %4==0 — `CommandPayloadOverCap`; клиент режет по 3072 int; чанки независимы (не атомарно) |
| `RailElectrificationIntent.RailRefs` | ≤4096 — `CommandPayloadOverCap`; клиент режет по 4096; чанки независимы (не атомарно) |
| `ConveyorFlipIntent.FlipStates` | ≤1024 — `ReferencePayloadOverCap`; `FlipStateDto.PathFlips≤1024` на состояние и ≤32768 суммарно — `CommandPayloadOverCap` |
| `WireSyncMsg.WireA`, `WireSyncMsg.WireB` | по ≤256 — `ReferencePayloadOverCap` |
| `RemovalAnalysisRequest.PayloadJson` (строка с inner-массивами) | throttle 10с; inner `Obstacles+RemovedSegments≤3000`, `TrackSegments≤20000` после десериализации; outer JSON ≤8 МиБ |
| `RenameIntent.RenameName` (строка) | сырое ≤512 (`rename_too_long`), после trim ≤64; см. T-6 |

Остальные 24 command-типа не имеют array-полей: их payload — скаляры/DTO без
массивов, поэтому единственный размерный предел — общий входящий JSON ≤8 МиБ;
отдельный array-cap не требуется. Исключение по строке — `RenameIntent`
(выше). Все проверки `CommandPayloadOverCap` вызываются из
`CheckHostCommandGate`, то есть и на первом входе, и на deferred-повторе;
отказ — `PayloadOverCap` → `Rejected` ack до `Handle`.

`TrackFloodGuard` (`Core/Pipeline/TrackFloodGuard.cs`) — дополнительный
per-identity rate-limiter только для `HandleCase_TrackBuildConfirmed` при
`HostApplySide && !ReplayingJournal && senderPeerKey != 0`:

- `OpsCapacity=40`, `OpsPerSecond=12`; `SegmentsCapacity=1500`,
  `SegmentsPerSecond=150`, `IdleBucketSeconds=600`, sweep раз в 60 с,
  настройка `HostTrackFloodGuard`.
- цена пакета: `segments = TrackSegments + RemovedSegments + Bridges +
  FlattenTargets.Length/3`; нужно `Ops>=1` и `Segments>=min(segments,1500)`.
  При полном ведре проходит один пакет с `segments>=1500`; теперь его размер
  дополнительно ограничен T-18 (сумма четырёх массивов ≤8192, Flatten ≤8192
  int). Throttle для `RemovalAnalysis`/`RemovalConfirm` живёт в их handler,
  не в этом guard.
- `ReferencePayloadOverCap` покрывает `ConveyorFlipIntent`, `RouteEditIntent`,
  `DemolishConfirmed`, `WireSyncMsg`; новые три типа покрывает
  `CommandPayloadOverCap`. `VehicleResyncRequest.VehicleIds<=1024` и
  `BuildingResyncRequest.BuildingRefs<=4096` — существующие truncate-капы.

### Сознательные исключения и остатки

- **`Hello` (первый/pump) и `SaveRequestFromClient`** — без нового
  `HostRequestThrottle`: у `Hello` есть pending-TCP 16/4 на IP, per-identity
  inbound bucket, SteamAuth, join-gate и `Rejoin` 10с для нового nonce;
  pump-путь (`applyRateLimit:false`) допускает только дубликат nonce и
  нужен для reconnect. У `SaveRequestFromClient` — 30-секундный cooldown на
  `save`/`copy` в `TryBeginSaveRequest` и per-peer очередь. Дополнительный
  throttle мог бы ломать легитимный вход/повтор; решение зафиксировано в
  `THREAT_MODEL.md` T-6.
- **Остаточные T-6:** первый большой `RemovalAnalysisRequest` в окне всё ещё
  может занять секунды (до 3000 целей); `RemovalStatusRequest`/
  `RemovalCancel` без throttle; `SaveRequest` (передача файла), `ClientReady`
  (полный resync), `CameraPosition`, `BuildGhostSync` — rate/cap есть, но
  live-нагрузка не измерялась. `BuildingResyncRequest` сохраняет
  существующий двойной бюджет: полный поток throttled, адресные батчи — нет.
- **T-18 остаток:** track >8192 не режется клиентом (явный отказ; 3000
  сегментов сохранён); при появлении легитимного большего трека нужен
  отдельный дизайн нарезки. Строковые/array входы вне списка (например,
  огромные скалярные GUID/имена в прочих командах) по-прежнему ограничены
  общим JSON ≤8 МиБ и `OperationStreams`/ownership; это не array-поля.
- **Атомарность чанков terrain/rail:** после T-18 большое действие рельефа
  или электрификации уходит несколькими `TerrainEditIntent`/
  `RailElectrificationIntent` с разными `OpSeq`; хост валидирует и применяет
  каждый независимо. Если первый чанк прошёл, а средний/последующий получил
  `Rejected` (деньги, права, цена), принятые чанки остаются. Cross-chunk
  rollback/preflight не реализованы; это осознанный остаток, клиент обязан
  корректно обработать частичный успех (сообщить/пересинхронизировать
  состояние). Тест `--input-fuzz` проверяет только независимую судьбу
  чанков (accepted/rejected/accepted на gate), не live-применение мира.
- **Проверка:** `patchtest --input-fuzz` (детерминированный мусор/обрезка/
  глубина/огромные строки/числа, compression, бинарные декодеры, границы
  новых caps, throttle-окна, source-level wiring) идёт в `--all` и укладывается
  в <10с. `--deferred-gate` покрывает отказ новых caps на deferred-повторе;
  `--removal-throttle` — прежний removal throttle; `verify_all` гоняет всё.
  Живого игрового нагрузочного прогона в этом окружении не было — только
  локальные/хостед-проверки.


## T-8 / T-9 / T-11 / T-12 / T-19: итоговые статусы с остатками

- **T-11 — частично.** `SaveSync.ResolveSavePathUnder` канонизирует путь внутри SavesDirectory и отклоняет существующие reparse-компоненты (symlink/junction), `patchtest --save-path` покрывает traversal и junction. Остаются TOCTOU, права Windows, пути с пробелами/иными формами и полный аудит Send/Receive.
- **T-9 — частично.** `--input-fuzz` расширен реальными SaveSync binary/JSON путями и GZip decompression-bomb; TargetInvocationException классифицируется по InnerException. Полный fuzz заголовков/чанков/содержимого сейва ещё не исчерпан.
- **T-8 — принятый риск A-2.** Тесты OpJournal покрывают монотонность seq, дубли, битый payload (downstream JsonException) и resume после savedSeq. MAC/HMAC для `.opsjournal`/`.mpmeta.json` отсутствует; `.mpmeta.json` отдельным tamper-тестом не покрыт; HMAC — отдельная задача.
- **T-12/T-19 — реализовано с остатками.** `ShareLogs` opt-in, `CurrentSchema = 5` сбрасывает прежний `ShareLogs=true`; UI-подтверждение `MpConfirmWindow.ShareLogsWarning` (отмена оставляет false), RU/EN строки; redaction вызывается при постановке в share-очередь, перед отправкой и повторно в `AppendShared`; `LogFrom` — стабильные `host`/`guest`; `AppendShared` при `ShareEnabled=false` не пишет; LiveTest bypass (`ShareLogs || LiveTest.Active`) только рантайм и проверен source-level; FeedLiveTestLogShare получает исходный `msg.LogText` до redaction. Остатки: пути с пробелами маскируются частично; имена из ростера/`DisplayName` не маскируются; TOCTOU/HMAC вне scope; лимиты до формирования пакета проверены source-level, не отдельным динамическим тестом.

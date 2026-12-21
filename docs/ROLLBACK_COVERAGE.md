# T-7: Rollback / taint coverage

Срез: `main` после T-13/T-14 (v202 + изоляция сессий и handoff-счётчики). Инвентаризация статическая: статусы `код-прочитано` / `покрыто тестом`; живые fault-injection PoC в этом PR не заявляются.

## Как работает общий путь

`BeginHostOperation` открывает `MutationJournal.Open()` на время handler-а. При `ApplyResult.Failed` `CompleteHostOperation` зовёт `MutationJournal.Rollback()`; успех → `Rejected` + `NotifyStatic("mp_action_failed_rolled_back")`, неуспех или `Usable=false` → `MpTaint.Begin(...)` и `MpTaint.CommandsBlocked=true`. `MpTaint.Begin` ставит `ForcedPause`, `SuppressAutosave`, рассылает `Tainted`/`MP_TAINT_KICK` и пытается загрузить `LastVerifiedSave`; без проверенного сейва — `Locked`. `MpTaint.Reset()` вызывается при новом мире/смене сессии.

**Ключевой контракт:** `MutationJournal.Rollback()` возвращает `true` только если журнал открыт, не помечен `NoteUncovered/NoteResearchOrRegion` и все инверсии применились; иначе это сигнал к `MpTaint.Begin`, а не к «продолжить в любом случае».

## Команды: 36 command-типов

| # | MsgType | Право | Handler | MutationJournal в handler-файле | Статус / пробел |
|---|---|---|---|---|---|
| 1 | `BuildIntent` | Buildings | `HandleCase_BuildIntent` (ModEntry.Handlers.Build.cs) | — | preflight описан; инверсии есть; live fault-injection не доказан |
| 2 | `TrackBuildConfirmed` | Tracks | `HandleCase_TrackBuildConfirmed` (ModEntry.Handlers.Build.cs) | — | preflight описан; инверсии есть; live fault-injection не доказан |
| 3 | `DemolishConfirmed` | Demolish | `HandleCase_DemolishConfirmed` (ModEntry.Handlers.Build.cs) | — | preflight описан; NoteRemovedBuilding = Accepted (частичная инверсия) |
| 4 | `VehiclePurchaseIntent` | Vehicles | `HandleCase_VehiclePurchaseIntent` (ModEntry.Handlers.Vehicles.cs) | — | доказано тестом: live Test A (20261221-105841) + семантический Rollback |
| 5 | `VehicleEditIntent` | Vehicles | `HandleCase_VehicleEditIntent` (ModEntry.Handlers.Vehicles.cs) | — | preflight описан; NoteUncovered → fail-closed taint; живой инъекции нет |
| 6 | `RouteEditIntent` | Vehicles | `HandleCase_RouteEditIntent` (ModEntry.Handlers.Vehicles.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 7 | `RouteUnlinkIntent` | Vehicles | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` (`ModEntry.Handlers.Economy.cs`) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 8 | `LabResearchIntent` | Research | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` (`ModEntry.Handlers.Economy.cs`) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 9 | `RegionUnlockIntent` | RegionLicense | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` (`ModEntry.Handlers.Economy.cs`) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 10 | `TerrainEditIntent` | Terrain | `HandleCase_TerrainEditIntent` (ModEntry.Handlers.Build.cs) | — | preflight описан; инверсии terrain/money есть; live не доказан |
| 11 | `RailElectrificationIntent` | Electrification | `HandleCase_RailElectrificationIntent` (ModEntry.Handlers.Build.cs) | — | preflight описан; инверсия money есть; live не доказан |
| 12 | `ConveyorFlipIntent` | Tracks | `HandleCase_ConveyorFlipIntent` (ModEntry.Handlers.Build.cs) | — | NoteUncovered → fail-closed taint; preflight описан; живой инъекции нет |
| 13 | `TNTIntent` | Demolish | `HandleCase_TNTIntent` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 14 | `VehicleSetEnabledIntent` | Vehicles | `HandleCase_VehicleSetEnabledIntent` (ModEntry.Handlers.Vehicles.cs) | — | NoteUncovered → fail-closed taint; preflight описан; живой инъекции нет |
| 15 | `DeviceRecipeIntent` | Buildings | `HandleCase_DeviceRecipeIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 16 | `DeviceEnabledIntent` | Buildings | `HandleCase_DeviceEnabledIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 17 | `DeviceSwapIntent` | Buildings | `HandleCase_DeviceSwapIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 18 | `FilterIntent` | Buildings | `HandleCase_FilterIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 19 | `MineEnabledIntent` | Buildings | `HandleCase_MineEnabledIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 20 | `StorageItemIntent` | Buildings | `HandleCase_StorageItemIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 21 | `RemovalAnalysisRequest` | Demolish | `HandleCase_RemovalAnalysisRequest` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 22 | `RemovalConfirm` | Demolish | `HandleCase_RemovalConfirm` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 23 | `RemovalCancel` | (нет) | `HandleCase_RemovalCancel` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 24 | `RemovalStatusRequest` | Demolish | `HandleCase_RemovalStatusRequest` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 25 | `VehicleTowIntent` | Vehicles | `HandleCase_VehicleTowIntent` (ModEntry.Handlers.Vehicles.cs) | — | NoteUncovered → fail-closed taint; preflight описан; живой инъекции нет |
| 26 | `VehicleUnitStorageIntent` | Vehicles | `HandleCase_VehicleUnitStorageIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 27 | `LoanIntent` | Finance | `HandleCase_LoanIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 28 | `CityFundIntent` | Finance | `HandleCase_CityFundIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 29 | `StorageLinkIntent` | Buildings | `HandleCase_StorageLinkIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 30 | `HqUpgradeIntent` | Finance | `HandleCase_HqUpgradeIntent` (ModEntry.Handlers.Economy.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 31 | `ReplacementSettingsIntent` | Vehicles | `HandleCase_ReplacementSettingsIntent` (ModEntry.Handlers.Vehicles.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 32 | `SignalSyncMsg` | Tracks | `HandleCase_SignalSyncMsg` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 33 | `WireSyncMsg` | Electrification | `HandleCase_WireSyncMsg` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 34 | `RenameIntent` | Buildings | `HandleCase_RenameIntent` (ModEntry.Handlers.Build.cs) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 35 | `DepositSlotIntent` | RegionLicense | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` (`ModEntry.Handlers.Economy.cs`) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |
| 36 | `ContractIntent` | Finance | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` (`ModEntry.Handlers.Economy.cs`) | — | не доказано: углублённый preflight/мутации handler-а не проверены;  code-read: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск  |

## Фактические `MutationJournal.Note*` / `MarkIncomplete` call sites (26)

| Файл:строка | Метод | Вызов | Аргумент (полный) | Что делает инверсия / статус |
|---|---|---|---|---|
| `VoxelTycoonMP/Core/Session/MiscIntents.cs:320` | `ApplyRailElectrification` | `NoteMoney` | `rail.ElectrificationPrice, company.Id, 1` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Core/Session/MiscIntents.cs:515` | `ApplyConveyorFlip` | `NoteUncovered` | `"conveyor flip not invertible"` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/Economy/CityFundIntentSteps.cs:14` | `ChargeAndFund` | `NoteMoney` | `fundingCost, payingCompany.Id, (byte)BudgetItem.Other` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:361` | `ApplyExtraLicense` | `NoteMoney` | `region.Price, company.Id, 0` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:427` | `ChargeRegionPrice` | `NoteMoney` | `region.Price, payer.Id, 0` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:524` | `ApplyDepositSlotFor` | `NoteMoney` | `price, company.Id, 0` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.BuildApply.cs:570` | `TryApplyRemoteBuild` | `NoteBuiltBuilding` | `new BuildingRefDto { AssetId = msg.AssetId, X = msg.X, Y = msg.Y, Z = msg.Z, Rotation = msg.Rotation }, msg.Extra?.EmbeddedTracks` | KindRemoveBuilding (каскад/встройки); код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.BuildApply.cs:1336` | `ChargeHostForRemoteBuild` | `NoteMoney` | `chargeAmount, company.Id` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Intents.cs:151` | `HandleVehicleTowIntent` | `NoteMoney` | `towPrice, chargedCompany.Id, (byte)BudgetItem.Vehicles` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Intents.cs:159` | `HandleVehicleTowIntent` | `NoteUncovered` | `"vehicle tow; state not invertible"` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:160` | `TryPurchaseVehicleForClient` | `NoteMoney` | `price, buyerCompany.Id, (byte)BudgetItem.Vehicles` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:247` | `TrySetVehicleEnabledForClient` | `NoteUncovered` | `"vehicle set-enabled; not invertible"` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:389` | `TryEditVehicleForClient` | `NoteUncovered` | `"consist replaced; not invertible"` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:517` | `ReshapeViaDraft` | `NoteUncovered` | `"consist edit after replace:true"` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:554` | `ChargeConsistPriceDifference` | `NoteMoney` | `priceDifference, company.Id, (byte)BudgetItem.Vehicles` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/BuildCapture.cs:276` | `ApplyObstacles` | `NoteRemovedBuilding` | `RefOf(building), building` | KindRestoreBuilding (оболочка + extra, содержимое не восстанавливается); **частичная инверсия** |
| `VoxelTycoonMP/World/BuildCapture.cs:338` | `ApplyFlattenOnly` | `NoteTerrain` | `x, z, WorldManagerHeightHelper.HeightAt(x, z)` | KindRestoreHeight; код-прочитано |
| `VoxelTycoonMP/World/BuildingExtraSync/BuildingExtraSync.Embedded.cs:308` | `NoteRemovedPiece` | `NoteRemovedTrack` | `segment, segment.TrackKindForRebuild, (byte)(track.Company != null ? track.Company.Id : 0)` | KindRebuildSegment (+ сигналы kind6); код-прочитано |
| `VoxelTycoonMP/World/DemolitionRefund.cs:77` | `Pay` | `NoteMoney` | `0.0 - sum, owner.Id` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TerrainSync.cs:394` | `ApplyIntentOnHost` | `NoteMoney` | `totalPrice, payer.Id` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TerrainSync.cs:529` | `ApplyTerrainOps` | `NoteTerrain` | `x, z, WorldManagerHeightHelper.HeightAt(x, z)` | KindRestoreHeight; код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Bridges.cs:77` | `BuildBridges` | `NoteBuiltBuilding` | `new BuildingRefDto { AssetId = bridge.AssetId, X = bridge.X, Y = bridge.Y, Z = bridge.Z, Rotation = bridge.Rotation }` | KindRemoveBuilding (каскад/встройки); код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.cs:1368` | `ChargeHost` | `NoteMoney` | `price, company.Id` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs:78` | `RemoveSegments` | `NoteRemovedTrack` | `removedSegment, KindOfTrack(building), (byte)(building.Company != null ? building.Company.Id : 0)` | KindRebuildSegment (+ сигналы kind6); код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs:557` | `BuildSegmentsInner` | `NoteBuiltTrack` | `BuildCapture.RefOf(built)` | KindRemoveTrack; код-прочитано |
| `VoxelTycoonMP.Patches/Build/TrackRebuilder_TryRebuildImmediately_Patch.cs:289` | `RemoveTracksWithRebuild` | `NoteRemovedBuilding` | `BuildCapture.RefOf(track), track` | KindRestoreBuilding (оболочка + extra, содержимое не восстанавливается); **частичная инверсия** |

## Что не покрыто инверсиями

- `NoteUncovered` (конвейерный flip, vehicle tow, vehicle set-enabled, consist replaced/after replace:true) — намеренно переводит операцию в непокрытую; при падении после такой мутации Rollback вернёт false → taint. Осознанный fail-closed, но не откат: перечисленные операции остаются дырой покрытия.
- `NoteResearchOrRegion` — исследования/регионы не имеют инверсии; при падении после мутации taint.
- `NoteRemovedBuilding` восстанавливает оболочку и extra, но не производственные буферы/содержимое складов — частичная инверсия; принятый остаточный gap.
- Команды без прямых `Note*` в handler-файле (см. таблицу) — кандидаты на непрямые мутации через другие сервисы/синхронизацию; до отдельного code-review считать их **непроверенными**, а не «покрытыми».
- **Rejected после мутации:** `CompleteHostOperation` откатывает только `ApplyResult.Failed`; `RejectedThisOp` (не Failed) не проходит Rollback. В purchase/edit две известные ветки закрыты (CreatedVehicle→инверсия, пустой draft проверяется до замены); полный проход по остальным 36 handler-ам остаётся audit-пунктом.
- **Исключение после частичной записи:** общий catch в `CompleteHostOperation` вызывает ту же лестницу Rollback→taint; при исключении после `Note*` успешный Rollback даёт Rejected без taint, неполный — MpTaint.Begin.
- **Живой taint гостем:** чтобы намеренно получить taint, гостю нужно право на команду с непокрытой мутацией и падение после неё. `NoteUncovered` уже помечает такие команды, но конкретные пути «валидный вход → частичная мутация → исключение → неполный откат» должен проверить fault-injection/fuzz; без этого утверждать невозможность нельзя.



## Углублённый аудит T-7 (первый проход)

### 8 неоткатываемых путей

Живых call sites `NoteResearchOrRegion` в срезе нет: метод объявлен в `MutationJournal`, а в `TrackSync.cs` остался только комментарий. Фактических `NoteUncovered` путей — семь (ниже; `TryEditVehicleForClient` даёт два разных места).

| Путь | Достижимость валидным сообщением с правом | Что проверено до мутации | Что остаётся |
|---|---|---|---|
| `ApplyConveyorFlip` (`MiscIntents.cs`, `ConveyorFlipIntent`, Tracks) | `ResolveFlips` резолвит все ссылки заранее; владение каждым конвейером проверяется до первого `IsFlipped=…`; при пропавшей ссылке/чужом праве — `Defer/Reject` до записи. **Штатный валидный вход не должен падать до первой мутации.** | полный preflight ссылок и ownership | после первой записи флип необратим; исключение в `IsFlipped`/`OnPathFlipped`/`Broadcast` после неё → catch `Fail` → `NoteUncovered` → taint. Статически гость не может гарантировать такое исключение, но фазз/live не проводился — **дыра остаётся** |
| `HandleVehicleTowIntent` (`ModEntry.Intents.cs`, `VehicleTowIntent`, Vehicles) | `TowPreflightRefusal`, ownership, деньги и ledger-дедуп проверяются до `PrepareForDepot`/`AddVehicle`; `NoteUncovered` стоит непосредственно перед мутациями; catch переводит в `Fail`. | проверка id/депо/владельца/денег/ledger | необратимый `PrepareForDepot`/`AddVehicle`; исключение в их событиях/логике после начала → `Fail` → `NoteUncovered` → taint. Нет fault-injection доказательства |
| `TryPurchaseVehicleForClient` (`ModEntry.Vehicles.cs`, `VehiclePurchaseIntent`, Vehicles) | до `CreateVehicle` проверяются состав (размер/рецепты/депо), ownership и `PurchaseAllowed`; создание машины журналируется инверсией `NoteBuiltVehicle`/`KindRemoveCreatedVehicle`. | размер состава, depot, ownership, requested price/деньги | **исправлено:** после `CreateVehicle` нет `Remove()→Rejected`: сбой `ApplyConsist`/фактической цены → `Failed` → `Rollback` удаляет созданную машину (и возвращает деньги, если они уже списаны). Ручная очистка убрана. Остаётся только общий catch `Failed` при исключении до/после журнальной записи — Rollback теперь имеет инверсию; реальный live fault-injection не заявлялся |
| `TrySetVehicleEnabledForClient` (`ModEntry.Vehicles.cs`, `VehicleSetEnabledIntent`, Vehicles) | объект и право проверяются до `SetIsEnabled`; при `IsEnabled == msg` мутации нет; `NoteUncovered` стоит до сеттера; catch → `Fail`. | поиск машины, ownership, текущее состояние | сеттер пишет поле до события `OnIsEnabledChanged`; исключение в событии/подписчике после записи → taint. Гость с правом может штатно менять состояние; намеренно вызвать исключение подписчика не доказано |
| `TryEditVehicleForClient` — `Units.Count == 0` | все рецепты/депо/ownership/цена проверяются до `ReshapeViaDraft`; `ReshapeViaDraft` проверяет `draftVehicle.Units.Count > 0` до `CopyConsistFrom` на оригинал. | входной состав и права | **исправлено:** ветка `originalVehicle.Units.Count==0` после `ReshapeViaDraft` и ручной `Remove()→Rejected` удалена как недостижимая после проверки черновика. Остаётся `NoteUncovered("consist replaced…")` после успешной замены — см. следующую строку |
| `TryEditVehicleForClient` — `NoteUncovered("consist replaced…")` (`ModEntry.Vehicles.cs`) | те же preflight-проверки; нормальная замена состава помечается после `ReshapeViaDraft`, затем имя/`RaiseEditedEvent`/`ChargeConsistPriceDifference`. | рецепты/депо/ownership/цена | исключение в событии Edited/деньгах после замены → `Failed` → `NoteUncovered` → taint. Гость с правом штатно проходит эту ветку; намеренное исключение не доказано |
| `ReshapeViaDraft` (`ModEntry.Vehicles.cs`, внутри `VehicleEditIntent`) | вызывается только после preflight из `TryEditVehicleForClient`; при `replace:true` очищает units и ставит `NoteUncovered`. | не имеет собственного публичного входа | исключение после очистки units или в `replace:true`-ветке → `Failed`/`Rejected`; без live fault-injection нельзя доказать отсутствие намеренного taint. **Дыра** |

**Вывод по «taint by guest»:** статически все семь мест имеют preflight до первой мутации, но `NoteUncovered` делает любую ошибку *после* мутации непокрытой: это осознанный fail-closed, а не откат. Наличие валидного входа с правом, проходящего preflight, само по себе не доказывает возможность намеренно вызвать исключение в игровом сеттере/событии/Remove. **Доказательства эксплуатации нет; и отсутствие доказательства — не доказательство безопасности.** До реального fault-injection/fuzz в этих ветках T-7 не закрыт.

### Mutate → Rejected: что найдено статически

- `TryPurchaseVehicleForClient`: два `return ApplyResult.Rejected` после `CreateVehicle()` — при `ApplyConsist` false и при `CanAfford` false; код вручную удаляет машину (`Remove`). Это **не Rollback**, поэтому если ручная очистка неполна/бросит, мир остаётся изменённым; кандидат на перевод в явную инверсию/проверку до создания.
- `TryEditVehicleForClient`: после `ReshapeViaDraft` и `NoteUncovered` ветка `Units.Count == 0` возвращает `Rejected` после ручного `Depot.RemoveVehicle`/`Remove`; аналогичный кандидат.
- Остальные `Reject` в этих handler-ах расположены до первой мутации (см. preflight-колонки выше). Полный проход по всем 36 handler-ам и непрямым вызовам ещё не завершён: в таблице команд статусы `код-прочитано` означают отсутствие прямых `Note*`, а не доказанное отсутствие мутаций.



## NoteRemovedBuilding: что именно теряется (T-7)

`NoteRemovedBuilding` снимает `RemovedExtra = BuildingExtraSync.Capture(liveBuilding)`.
`RestoreRemovedBuilding` создаёт **свежую оболочку** по recipe, ставит rotation/company/position и вызывает `Build`; затем `BuildingExtraSync.ResolveRecipe`/extra применяет только сохранённые поля:

- станция: платформы, `LocationName`, размеры рельсовой станции, встроенные пути;
- депо: `DepotSpawn`/`DepotDespawn`, `LocationName`, встроенные пути;
- конвейерный оператор: spawn-connections; штаб: `CityId` (через `CityIdMap`).

**Не входят в `BuildingExtraDto` и не восстанавливаются:** производственные буферы/рецепты/прогресс процесса, содержимое складов и станций (грузы/пассажиры), очереди и таймеры, зарплаты/сотрудники, внутренние счётчики/состояние подписчиков, а также прочие runtime-поля конкретного здания. Восстановленный объект получает новый `Id`/свежие компоненты; ссылки и authorship-записи не являются частью extra.

Решение: принимаем как **частичную инверсию / остаточный риск** для `NoteRemovedBuilding` до появления полноценного production snapshot: при падении после сноса `Rollback()` может вернуть `true`, но содержимое буферов/прогресса будет потеряно. Это должно быть явно отражено в вердикте/принятом риске; полный payload-снимок зданий — отдельный большой проект. Простые оболочки/пути/платформы/связи депо данным инверсом восстанавливаются.



## Итог T-7 (закрыт с остатками)

- **Test A — доказано живым прогоном**: `_livetest/20261221-105841-x8-lag40-pair`, `ИТОГ/ВЕРДИКТ: ПРОЙДЕН`; `TryPurchaseVehicleForClient failed` → `MUTATION-JOURNAL rollback OK: 1 inverse(s) applied` → `OPSTREAM op seq=17 rolled back` → `OP op=18 VehiclePurchaseIntent APPLIED`; `TAINTED` активным не стал. См. `docs/livetest/20261221-v202-t7-fault-injection.md`.
- **Test B — только семантически**: `patchtest --rollback-taint` проверяет `MutationJournal.Rollback()==false` → `MpTaint.Active`/`CommandsBlocked`, `ShouldRunDeferredRetry([tainted])==false`, после `MpTaint.Reset()` снова `true`. **Живой `MpTaint.Begin` и фактическая блокировка следующей команды/deferred в игре НЕ запускались** — остаточная непроверенная ветка, не «закрыто тестом».
- **Оставшиеся NoteUncovered-пути**: `ApplyConveyorFlip`, `HandleVehicleTowIntent`, `TrySetVehicleEnabledForClient`, `TryEditVehicleForClient` (consist replaced) и `ReshapeViaDraft` — preflight до мутации описан; после первой необратимой записи любое исключение ведёт в fail-closed `MpTaint`; **живой инъекции нет — это остаточный риск, а не закрыто тестом**.
- **NoteRemovedBuilding** — принятый остаточный риск частичной инверсии (оболочка/extra/пути/платформы/связи восстанавливаются; производственные буферы, содержимое складов/станций и runtime-состояние — нет).
- **Итоговая таблица 36 handler-ов**: статусы выше используют только `доказано тестом`, `preflight описан`, `NoteUncovered → taint` или `не доказано`; «код-прочитано» не является закрывающим статусом. Все строки с `не доказано` перечислены здесь как остаток аудита до v203/следующих T-пунктов.

## Решение по изоляции MpTaint (THREAT_MODEL.md)

`MpTaint.CommandsBlocked` остаётся **глобальным** до восстановления: taint — признак того, что опубликованный мир мог быть частично изменён; продолжать принимать команды других пиров в этом мире нельзя. Per-peer изоляция недопустима (taint не привязан к автору, ошибка может быть в хостовом/мирном состоянии), per-command — оставила бы другие команды менять уже повреждённый мир. Безопасный выход — `Tainted` broadcast, запрет autosave/save, загрузка `LastVerifiedSave` или `Locked`; после `MpTaint.Reset()`/нового мира команды снова работают.

## VT205 группа 6: rollback-заметки, WireSync preflight и route resync

- `RouteEditSync` помечает журнал `NoteUncovered` до первой мутации (имя маршрута, создание/привязка/расписание), а `Schedule.Clean` в `ReplaceSchedule`/`SyncCanonicalScheduleHolder` заменён на `RouteSync.CleanScheduleTolerant`. Ветка «пустой маршрут после Create» больше не возвращает `Rejected` после мутации — это `NotePartialApply`.
- `Device/Storage/Filter/Mine/Replacement/Link/Swap`, `TNT`, `Signal`, `RailElectrification`, `Rename` и `RouteUnlinkIntent` помечают необратимую мутацию `NoteUncovered` до записи; catch после мутации переведён с `RejectApply`/`Reject` на `MpOpContext.Fail`/`NotePartialApply` (Failed → Rollback/taint).
- `WireSync.Apply` делает предполётную проверку всех пар (тип/ownership): чужой полюс → `Rejected` без единого провода, неразрешённый → `DeferApply` всего батча. `ApplyOne` помечает `wire; not invertible` до `ConnectTo`.
- Отклонённый `RouteEditIntent`/`RouteUnlinkIntent` (ack и сводка) снимает dirty-переотправку (`RouteEditSync.ForgetDirty`) и шлёт `VehicleResyncRequest` по затронутым машинам; хост отвечает каноническим `RouteSyncMsg`.
- Детерминированные регрессии: `patchtest --rollback-notes` (исходники + чистые помощники `DecideWireBatch`, `ResyncVehicleIds`, семантика `MutationJournal`), без игрового мира.

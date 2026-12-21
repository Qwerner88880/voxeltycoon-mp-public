# T-7: Rollback / taint coverage

Срез: `main` после T-13/T-14 (v202 + изоляция сессий и handoff-счётчики). Инвентаризация статическая: статусы `код-прочитано` / `покрыто тестом`; живые fault-injection PoC в этом PR не заявляются.

## Как работает общий путь

`BeginHostOperation` открывает `MutationJournal.Open()` на время handler-а. При `ApplyResult.Failed` `CompleteHostOperation` зовёт `MutationJournal.Rollback()`; успех → `Rejected` + `NotifyStatic("mp_action_failed_rolled_back")`, неуспех или `Usable=false` → `MpTaint.Begin(...)` и `MpTaint.CommandsBlocked=true`. `MpTaint.Begin` ставит `ForcedPause`, `SuppressAutosave`, рассылает `Tainted`/`MP_TAINT_KICK` и пытается загрузить `LastVerifiedSave`; без проверенного сейва — `Locked`. `MpTaint.Reset()` вызывается при новом мире/смене сессии.

**Ключевой контракт:** `MutationJournal.Rollback()` возвращает `true` только если журнал открыт, не помечен `NoteUncovered/NoteResearchOrRegion` и все инверсии применились; иначе это сигнал к `MpTaint.Begin`, а не к «продолжить в любом случае».

## Команды: 36 command-типов

| # | MsgType | Право | Handler | MutationJournal в handler-файле | Статус / пробел |
|---|---|---|---|---|---|
| 1 | `BuildIntent` | Buildings | `HandleCase_BuildIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 2 | `TrackBuildConfirmed` | Tracks | `HandleCase_TrackBuildConfirmed` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 3 | `DemolishConfirmed` | Demolish | `HandleCase_DemolishConfirmed` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 4 | `VehiclePurchaseIntent` | Vehicles | `HandleCase_VehiclePurchaseIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 5 | `VehicleEditIntent` | Vehicles | `HandleCase_VehicleEditIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 6 | `RouteEditIntent` | Vehicles | `HandleCase_RouteEditIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 7 | `RouteUnlinkIntent` | Vehicles | `HandleCase_EconomyIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 8 | `LabResearchIntent` | Research | — (см. обработчик в ModEntry.Intents/…) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 9 | `RegionUnlockIntent` | RegionLicense | — (см. обработчик в ModEntry.Intents/…) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 10 | `TerrainEditIntent` | Terrain | `HandleCase_TerrainEditIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 11 | `RailElectrificationIntent` | Electrification | `HandleCase_RailElectrificationIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 12 | `ConveyorFlipIntent` | Tracks | `HandleCase_ConveyorFlipIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 13 | `TNTIntent` | Demolish | `HandleCase_TNTIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 14 | `VehicleSetEnabledIntent` | Vehicles | `HandleCase_VehicleSetEnabledIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 15 | `DeviceRecipeIntent` | Buildings | `HandleCase_DeviceRecipeIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 16 | `DeviceEnabledIntent` | Buildings | `HandleCase_DeviceEnabledIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 17 | `DeviceSwapIntent` | Buildings | `HandleCase_DeviceSwapIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 18 | `FilterIntent` | Buildings | `HandleCase_FilterIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 19 | `MineEnabledIntent` | Buildings | `HandleCase_MineEnabledIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 20 | `StorageItemIntent` | Buildings | `HandleCase_StorageItemIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 21 | `RemovalAnalysisRequest` | Demolish | `HandleCase_RemovalAnalysisRequest` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 22 | `RemovalConfirm` | Demolish | `HandleCase_RemovalConfirm` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 23 | `RemovalCancel` | (нет) | `HandleCase_RemovalCancel` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 24 | `RemovalStatusRequest` | Demolish | `HandleCase_RemovalStatusRequest` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 25 | `VehicleTowIntent` | Vehicles | `HandleCase_VehicleTowIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 26 | `VehicleUnitStorageIntent` | Vehicles | `HandleCase_VehicleUnitStorageIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 27 | `LoanIntent` | Finance | `HandleCase_LoanIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 28 | `CityFundIntent` | Finance | `HandleCase_CityFundIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 29 | `StorageLinkIntent` | Buildings | `HandleCase_StorageLinkIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 30 | `HqUpgradeIntent` | Finance | `HandleCase_HqUpgradeIntent` (ModEntry.Handlers.Economy.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 31 | `ReplacementSettingsIntent` | Vehicles | `HandleCase_ReplacementSettingsIntent` (ModEntry.Handlers.Vehicles.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 32 | `SignalSyncMsg` | Tracks | `HandleCase_SignalSyncMsg` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 33 | `WireSyncMsg` | Electrification | `HandleCase_WireSyncMsg` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 34 | `RenameIntent` | Buildings | `HandleCase_RenameIntent` (ModEntry.Handlers.Build.cs) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 35 | `DepositSlotIntent` | RegionLicense | — (см. обработчик в ModEntry.Intents/…) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |
| 36 | `ContractIntent` | Finance | — (см. обработчик в ModEntry.Intents/…) | — | код-прочитано: прямых Note* в handler-файле нет — проверить непрямые мутации/принятый риск |

## Фактические `MutationJournal.Note*` / `MarkIncomplete` call sites (28)

| Файл:строка | Метод | Вызов | Аргумент | Что делает инверсия / статус |
|---|---|---|---|---|
| `VoxelTycoonMP/Core/Session/MiscIntents.cs:320` | `ApplyRailElectrification` | `NoteMoney` | `lectrificationPrice, company.Id, 1);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Core/Session/MiscIntents.cs:515` | `ApplyConveyorFlip` | `NoteUncovered` | `eyor flip not invertible");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/Economy/CityFundIntentSteps.cs:14` | `ChargeAndFund` | `NoteMoney` | `ndingCost, payingCompany.Id, (byte)BudgetItem.Other);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:361` | `ApplyExtraLicense` | `NoteMoney` | `gion.Price, company.Id, 0);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:427` | `ChargeRegionPrice` | `NoteMoney` | `gion.Price, payer.Id, 0);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/Economy/EconomyIntents.cs:524` | `ApplyDepositSlotFor` | `NoteMoney` | `ce, company.Id, 0);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.BuildApply.cs:570` | `TryApplyRemoteBuild` | `NoteBuiltBuilding` | `` | KindRemoveBuilding (каскад/встройки); код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.BuildApply.cs:1336` | `ChargeHostForRemoteBuild` | `NoteMoney` | `geAmount, company.Id);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Intents.cs:151` | `HandleVehicleTowIntent` | `NoteMoney` | `rice, chargedCompany.Id, (byte)BudgetItem.Vehicles);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Intents.cs:159` | `HandleVehicleTowIntent` | `NoteUncovered` | `hicle tow; state not invertible");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:109` | `TryPurchaseVehicleForClient` | `NoteUncovered` | `hicle created; consist not invertible");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:160` | `TryPurchaseVehicleForClient` | `NoteMoney` | `e, buyerCompany.Id, (byte)BudgetItem.Vehicles);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:247` | `TrySetVehicleEnabledForClient` | `NoteUncovered` | `cle set-enabled; not invertible");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:369` | `TryEditVehicleForClient` | `NoteUncovered` | `icle removed after failed consist assembly");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:389` | `TryEditVehicleForClient` | `NoteUncovered` | `nsist replaced; not invertible");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:517` | `ReshapeViaDraft` | `NoteUncovered` | `nsist edit after replace:true");` | MarkIncomplete → Rollback=false → MpTaint.Begin; **неоткатываемая мутация / дыра** |
| `VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs:554` | `ChargeConsistPriceDifference` | `NoteMoney` | `ceDifference, company.Id, (byte)BudgetItem.Vehicles);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/BuildCapture.cs:276` | `ApplyObstacles` | `NoteRemovedBuilding` | `building), building);` | KindRestoreBuilding (оболочка + extra, содержимое не восстанавливается); **частичная инверсия** |
| `VoxelTycoonMP/World/BuildCapture.cs:338` | `ApplyFlattenOnly` | `NoteTerrain` | `, WorldManagerHeightHelper.HeightAt(x, z));` | KindRestoreHeight; код-прочитано |
| `VoxelTycoonMP/World/BuildingExtraSync/BuildingExtraSync.Embedded.cs:308` | `NoteRemovedPiece` | `NoteRemovedTrack` | `` | KindRebuildSegment (+ сигналы kind6); код-прочитано |
| `VoxelTycoonMP/World/DemolitionRefund.cs:77` | `Pay` | `NoteMoney` | ` - sum, owner.Id);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TerrainSync.cs:394` | `ApplyIntentOnHost` | `NoteMoney` | `lPrice, payer.Id);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TerrainSync.cs:529` | `ApplyTerrainOps` | `NoteTerrain` | `, WorldManagerHeightHelper.HeightAt(x, z));` | KindRestoreHeight; код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Bridges.cs:77` | `BuildBridges` | `NoteBuiltBuilding` | `` | KindRemoveBuilding (каскад/встройки); код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.cs:1368` | `ChargeHost` | `NoteMoney` | `ce, company.Id);` | KindRefundMoney в ту же статью бюджета; код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs:78` | `RemoveSegments` | `NoteRemovedTrack` | `dSegment, KindOfTrack(building),` | KindRebuildSegment (+ сигналы kind6); код-прочитано |
| `VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs:557` | `BuildSegmentsInner` | `NoteBuiltTrack` | `dCapture.RefOf(built));` | KindRemoveTrack; код-прочитано |
| `VoxelTycoonMP.Patches/Build/TrackRebuilder_TryRebuildImmediately_Patch.cs:289` | `RemoveTracksWithRebuild` | `NoteRemovedBuilding` | `ldCapture.RefOf(track), track);` | KindRestoreBuilding (оболочка + extra, содержимое не восстанавливается); **частичная инверсия** |

## Что не покрыто инверсиями

- `NoteUncovered` (конвейерный flip, vehicle tow, vehicle create/remove/set-enabled/consist) — намеренно переводит операцию в непокрытую; при падении после такой мутации Rollback вернёт false → taint. Осознанный fail-closed, но не откат: перечисленные операции остаются дырой покрытия.
- `NoteResearchOrRegion` — исследования/регионы не имеют инверсии; при падении после мутации taint.
- `NoteRemovedBuilding` восстанавливает оболочку и extra, но не производственные буферы/содержимое складов — частичная инверсия; принятый остаточный gap.
- Команды без прямых `Note*` в handler-файле (см. таблицу) — кандидаты на непрямые мутации через другие сервисы/синхронизацию; до отдельного code-review считать их **непроверенными**, а не «покрытыми».
- **Rejected после мутации:** `CompleteHostOperation` откатывает только `ApplyResult.Failed`; `RejectedThisOp` (не Failed) не проходит Rollback. Handlers обязаны не мутировать до отказа либо переводить отказ в Failed; это audit-пункт.
- **Исключение после частичной записи:** общий catch в `CompleteHostOperation` вызывает ту же лестницу Rollback→taint; при исключении после `Note*` успешный Rollback даёт Rejected без taint, неполный — MpTaint.Begin.
- **Живой taint гостем:** чтобы намеренно получить taint, гостю нужно право на команду с непокрытой мутацией и падение после неё. `NoteUncovered` уже помечает такие команды, но конкретные пути «валидный вход → частичная мутация → исключение → неполный откат» должен проверить fault-injection/fuzz; без этого утверждать невозможность нельзя.

## Решение по изоляции MpTaint (THREAT_MODEL.md)

`MpTaint.CommandsBlocked` остаётся **глобальным** до восстановления: taint — признак того, что опубликованный мир мог быть частично изменён; продолжать принимать команды других пиров в этом мире нельзя. Per-peer изоляция недопустима (taint не привязан к автору, ошибка может быть в хостовом/мирном состоянии), per-command — оставила бы другие команды менять уже повреждённый мир. Безопасный выход — `Tainted` broadcast, запрет autosave/save, загрузка `LastVerifiedSave` или `Locked`; после `MpTaint.Reset()`/нового мира команды снова работают.

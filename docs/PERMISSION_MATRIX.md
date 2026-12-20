# Матрица прав и deferred-пути

Срез на ветке `feature/permissions-deferred-tests`. Источник типов и прав —
`MessageClassification.Entries`; каждое значение `MsgRequiredPermission` кроме
`None` представлено хотя бы одной командой. Всего команд 36, с правом 35,
без права (`None`) ровно одна — `RemovalCancel`.

Обозначения в колонке «Автотест»:

- **P** — `patchtest --permissions`: для типа с правом временно выключается
  соответствующее поле `Permissions.*`, и `PermissionDeniedReasonOf` обязан
  вернуть непустую причину; для `RemovalCancel` (`None`) причина обязана быть
  пустой. Тест также проверяет счётчики прав, полноту enum и source-level
  assert: в `ModEntry.Dispatch.cs` вызов `PermissionDeniedReasonOf(msg.Type)`
  находится внутри `if (HostApplySide && !ReplayingJournal)` в `Handle`.
- **—** — отдельного автотеста владения/баланса для этой команды нет. Запись в
  колонке «Владение / баланс» — результат чтения кода, а не доказанный тестом
  инвариант.

Табличный тест подтверждает соответствие permission → reason-id для всех
36 строк; source-level assert подтверждает наличие вызова в `Handle`, но
runtime-диспетчер тестом не исполнялся. Владение и баланс — отдельный, пока
в основном не автоматизированный слой.

| Тип | Право | Обработчик | Владение / баланс (код) | Автотест |
|---|---|---|---|---|
| `BuildIntent` | Buildings | `HandleCase_BuildIntent` → `TryApplyRemoteBuild` | компания актора; `ValidateBuildSite`; `CanAfford`/`ChargeHostForRemoteBuild`; `BuildObstaclesAllowed` → `OperationImpact.ValidateRemoval`; `ForeignNeighborTrackOwner` | P |
| `DeviceRecipeIntent` | Buildings | `HandleCase_DeviceRecipeIntent` → `HandleDeviceIntent(recipeMode:true)` | `DeviceIntentOwnershipOk` → `OwnershipPolicy.CanModify`; совместимость рецепта и research-lock; баланс не проверяется | P |
| `DeviceEnabledIntent` | Buildings | `HandleCase_DeviceEnabledIntent` → `HandleDeviceIntent(recipeMode:false)` | `DeviceIntentOwnershipOk` → `OwnershipPolicy.CanModify`; баланс не проверяется | P |
| `DeviceSwapIntent` | Buildings | `HandleCase_DeviceSwapIntent` → `HandleDeviceSwapIntent` | `DeviceIntentOwnershipOk`; доступность соединений этого device; баланс не проверяется | P |
| `FilterIntent` | Buildings | `HandleCase_FilterIntent` → `HandleFilterIntent` | `DeviceIntentOwnershipOk`; проверка item/filter; баланс не проверяется | P |
| `MineEnabledIntent` | Buildings | `HandleCase_MineEnabledIntent` → `HandleMineEnabledIntent` | `DeviceIntentOwnershipOk` для Mine/Lab; баланс не проверяется | P |
| `StorageItemIntent` | Buildings | `HandleCase_StorageItemIntent` → `HandleStorageItemIntent` | `DeviceIntentOwnershipOk`; доступность storage и item; баланс не проверяется | P |
| `StorageLinkIntent` | Buildings | `HandleCase_StorageLinkIntent` → `HandleStorageLinkIntent` | `CompanyOfActorOrFallback`/`LinkOwnedByCompany` в separate; `DeviceIntentOwnershipOk` для обоих узлов; баланс не проверяется | P |
| `RenameIntent` | Buildings | `HandleCase_RenameIntent` → `RenameSync.ApplyIntent` | `OwnershipPolicy.CanModify` для здания; баланс не проверяется | P |
| `TrackBuildConfirmed` | Tracks | `HandleCase_TrackBuildConfirmed` → `TrackSync.Apply` | компания актора; `CanModify` на родительские/снимаемые пути и `ValidateRemoval`; `HasEnoughMoney` до и после сборки; `ChargeHost` | P |
| `ConveyorFlipIntent` | Tracks | `HandleCase_ConveyorFlipIntent` → `MiscIntents.ApplyConveyorFlip` | `OwnershipPolicy.EnsureCanModifyBuilding` для каждого конвейера; баланс не проверяется | P |
| `SignalSyncMsg` | Tracks | `HandleCase_SignalSyncMsg` → `SignalSync.Apply` | `EnsureCanModifyBuilding(railConnection.Track)`; `HasEnoughMoney(price)`; списание через `ApplySignalMoney` | P |
| `DemolishConfirmed` | Demolish | `HandleCase_DemolishConfirmed` → `DemolitionSync.Apply` | `HostOwnershipAllows`; `HostRemovalAllowed` → `OperationImpact.ValidateRemoval`; баланс не проверяется | P |
| `TNTIntent` | Demolish | `HandleCase_TNTIntent` → `MiscIntents.ApplyTnt` | `ForeignObjectNearTnt` → `OwnershipPolicy.CanModify` для зданий и составов в радиусе; баланс не проверяется | P |
| `RemovalAnalysisRequest` | Demolish | `HandleCase_RemovalAnalysisRequest` → `RemovalFlow.OnAnalysisRequest` | `OperationImpact.ValidateRemoval(targets, actor)`; баланс не проверяется | P |
| `RemovalConfirm` | Demolish | `HandleCase_RemovalConfirm` → `RemovalFlow.OnConfirm` | `RemovalPlanStore.Get(planId, peerKey)` (чужой план недоступен); повторный `ValidateRemoval`; баланс не проверяется | P |
| `RemovalStatusRequest` | Demolish | `HandleCase_RemovalStatusRequest` → `RemovalFlow.OnStatusRequest` | план ищется по `(planId, peerKey)`/сверяется владелец плана; баланс не проверяется | P |
| `VehiclePurchaseIntent` | Vehicles | `HandleCase_VehiclePurchaseIntent` → `TryPurchaseVehicleForClient` | `EnsureCanModifyBuilding` для депо; `CanAfford(buyerCompany, price)`; списание `AddMoney`; компания покупателя из актора | P |
| `VehicleEditIntent` | Vehicles | `HandleCase_VehicleEditIntent` → `TryEditVehicleForClient` | `OwnershipPolicy.EnsureCanModifyUnit`; `CanAfford(company, priceDifference)`; списание разницы | P |
| `RouteEditIntent` | Vehicles | `HandleCase_RouteEditIntent` → `RouteEditSync.ApplyIntentOnHost` | `OwnershipPolicy.CanModify(actor, firstVehicle)`; `TaskBuildingsAllowed` для станций/депо; баланс не проверяется | P |
| `RouteUnlinkIntent` | Vehicles | `HandleCase_EconomyIntent` → `EconomyIntents.Handle` → `ApplyUnlink` | `OwnershipPolicy.CanModify(actor, vehicle)`; баланс не проверяется | P |
| `VehicleSetEnabledIntent` | Vehicles | `HandleCase_VehicleSetEnabledIntent` | `OwnershipPolicy.EnsureCanModifyUnit(ActorCompany, vehicle)`; баланс не проверяется | P |
| `VehicleTowIntent` | Vehicles | `HandleCase_VehicleTowIntent` → `HandleVehicleTowIntent` | `OwnershipPolicy.CanModify` для депо и машины; `HasEnoughMoney`/`not_enough_money`, списание и запись ledger | P |
| `VehicleUnitStorageIntent` | Vehicles | `HandleCase_VehicleUnitStorageIntent` → `HandleVehicleUnitStorageIntent` | `OwnershipPolicy.EnsureCanModifyUnit`; доступность storage/item; баланс не проверяется | P |
| `ReplacementSettingsIntent` | Vehicles | `HandleCase_ReplacementSettingsIntent` → `HandleReplacementSettingsIntent` | повторная проверка `Permissions.Vehicles`; в separate `actor.Guid == companyGuid`; sanity порогов; баланс не проверяется | P |
| `LoanIntent` | Finance | `HandleCase_LoanIntent` → `HandleLoanIntent` | компания актора (`CompanyOfActorOrFallback`); `CanBorrow`/`CanRepay`; ledger; отдельного `HasEnoughMoney` нет | P |
| `CityFundIntent` | Finance | `HandleCase_CityFundIntent` → `HandleCityFundIntent` | `payingCompany` из актора; `BalanceChecked`/`HasEnoughMoney`; `CityFundIntentSteps.ChargeAndFund` и ledger | P |
| `HqUpgradeIntent` | Finance | `HandleCase_HqUpgradeIntent` → `HandleHqUpgradeIntent` | компания актора; `headquarters.CanUpgrade()` (порог ценности); отдельного `HasEnoughMoney` в обработчике нет | P |
| `ContractIntent` | Finance | `HandleCase_EconomyIntent` → `ContractSync.ApplyIntent` | actor company → `ContractRegistry.TrySign`/`TryTerminate`/`TryRenew`; операция проверяет guid компании; баланс не проверяется | P |
| `RegionUnlockIntent` | RegionLicense | `HandleCase_EconomyIntent` → `ApplyRegionUnlock`/`ChargeRegionPrice` | `PayerCompanyOf`; проверка уже выданной лицензии; `BalanceChecked`/`HasEnoughMoney`; списание и `MutationJournal.NoteMoney` | P |
| `DepositSlotIntent` | RegionLicense | `HandleCase_EconomyIntent` → `ApplyDepositSlot` | `PayerCompanyOf`; `DepositClaims.CanPurchase`/`NextPrice`; `BalanceChecked`/`HasEnoughMoney`; списание и запись purchase | P |
| `RailElectrificationIntent` | Electrification | `HandleCase_RailElectrificationIntent` → `MiscIntents.ApplyRailElectrification` | `EnsureCanModifyBuilding` для затронутых rails; проверка суммы `HasEnoughMoney` по компаниям до мутаций; списание и ledger | P |
| `WireSyncMsg` | Electrification | `HandleCase_WireSyncMsg` → `WireSync.Apply` | `OwnershipPolicy.CanModify` для обоих полюсов; баланс не проверяется | P |
| `LabResearchIntent` | Research | `HandleCase_EconomyIntent` → `ApplyLabResearch` | `OwnershipPolicy.CanModify(actor, lab)` и владелец-компания lab (fail-closed); валидация research; отдельного `HasEnoughMoney` нет | P |
| `TerrainEditIntent` | Terrain | `HandleCase_TerrainEditIntent` → `TerrainSync.ApplyIntentOnHost` | `OwnershipPolicy.ForeignBuildingCovers` для клеток; `HasEnoughMoney(totalPrice)` и списание с ledger | P |
| `RemovalCancel` | None | `HandleCase_RemovalCancel` → `RemovalFlow.OnCancel` | права нет по классификации; `RemovalPlanStore.Get(msg.PlanId, peerKey)` не даёт отменить чужой план; баланс не проверяется | P |

## Deferred-путь

`RetryDeferredCommands` теперь начинается с `ShouldRunDeferredRetry(...)`:
если `MpTaint.CommandsBlocked`, очередь пуста или интервал повтора ещё не
истёк, `Handle`/повтор не выполняются. `patchtest --permissions` проверяет
чистое решение для всех четырёх комбинаций; вызов helper из
`RetryDeferredCommands` подтверждён только чтением кода.

Отзыв права проверяется без игрового мира: тест создаёт запись
`DeferredCommand` для `BuildIntent`, помечает её `OperationStreams.Defer`,
выключает `Permissions.Buildings`, вызывает
`RevalidateDeferredAgainstPermissions` и проверяет, что запись удалена,
операция больше не deferred и `OperationStreams.Begin` возвращает
`DuplicateRejected`. Обработчик `Handle` при этом не вызывается, поэтому мир
не меняется.

`patchtest --permissions` также проверяет, что `PermissionDeniedReasonOf`
отказывает для каждого типа с выключенным правом и разрешает при включённом,
что все enum-значения прав используются, что `None` ровно один и это
`RemovalCancel`, и фиксирует распределение:
Buildings 9, Vehicles 8, Demolish 5, Finance 4, Tracks 3, RegionLicense 2,
Electrification 2, Research 1, Terrain 1.

## Что остаётся

- Владение и баланс для большинства строк — только чтение кода; отдельных
  негативных интеграционных тестов на каждую команду ещё нет.
- `T-16`: per-peer квота deferred (16 на `PeerKey`) и тест A/B/освобождения
  слота добавлены (`--deferred-quota`); общие payload/world-ворота и
  контекстная политика (`CanSubmitCommands` + фаза пира) работают до `Handle`
  на повторе и покрыты `--deferred-gate` (без вызова Handle, один Rejected
  ack). Остаются проверка прав обработчиком во время повторного `Handle` и
  нагрузочный тест 64 deferred; вызов `ShouldRunDeferredRetry` из
  `RetryDeferredCommands` и ветка `CompleteHostOperation` для отказа квоты —
  код-прочитаны.
- Для `T-2`/`D-9` доказаны соответствие permission → reason-id и наличие
  вызова в `Handle` (source-level assert), но не runtime-диспетчер и не
  полнота каждого handler-side ownership/balance check. Отдельно:
  `RemovalCancel` (`None`) тестируется только на пустую причину; владение
  планом через `RemovalPlanStore.Get(planId, peerKey)` — чтение кода.

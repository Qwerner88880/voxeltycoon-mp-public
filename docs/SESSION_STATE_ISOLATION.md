# Изоляция сессий: инвентаризация статического состояния (T-13)

Сгенерировано из `tools/static_state_baseline.txt` (актуально **722 имён**, **139 типов**; в исходной постановке указано 825. В v205 добавлены VT205-01/02 поля `CompanyClient.<MyIdentityGuid>`, `TransferPrivacy.<Active>`, `SteamAuth.BeginOverride`, а также replay-поля `MpOpContext._replayHostLocal` и `_trustedActorCompanyGuid`; E-03 добавляет метаданные экономической операции `MpOpContext._journalOpTimeDays` и `_journalOpPrice`, сбрасываемые в `EndOp`).

Колонки: **Тип / поля baseline** → **область жизни** → **где сбрасывается** → **что остаётся намеренно**.
Полный список полей каждого типа приведён в приложении; ни одно имя baseline не потеряно. Для process/UI/patch-инфраструктуры сброс не требуется: это не состояние мира/сессии (кэши, пулы спрайтов, ссылки на патчи, счётчики логов и диагностика), либо сброс уже входит в перечисленный lifecycle-метод.

## Явные сбросы в `ResetStaticSessionState`

`ModEntry.ResetStaticSessionState` первым шагом зовёт `WorldData.EndSession()` — он забывает все `SessionData` и `WorldSessionData`. Дальше идут шаги `ResetOne(...)` только для того, что так хранить нельзя или что ещё не переведено; каждый изолирован `RunResetStep` (один упавший сброс не обрывает остальные): `MpLog.DisableShareAndClear`, `MpOpContext.EndOp`, `NetSession.ResetOrderState/ResetInboundBudgets`, `MultiplayerState.ResetIdentity`, `TrackBuildSync.ResetSessionState`, `Permissions.Reset`, `RemovalConfirmDialog.Reset`, `TerrainSync.ResetInstance`, `RemovalFlow.OnSessionLost`, `ProductionSync.ClearDeferredStorageEntries`.

Почему эти остались шагами:

- `MpOpContext.EndOp` — это не сброс, а закрытие операции: исход прошлой операции по контракту живёт до следующего `Begin*`, и отдельный держатель повторял бы `EndOp`;
- `MpLog.DisableShareAndClear`, `NetSession.ResetOrderState` (граница сейва), парковка и `ResetInboundBudgets` — данные в слотах `SharedState`;
- `RemovalConfirmDialog.Reset` — закрывает окно и зовётся ещё на старте мира;
- `TrackBuildSync.ResetSessionState` — не только поля: отбрасывает отложенные записи журнала с записью в лог и чистит слот отмены выравнивания в `SharedState`;
- `RemovalFlow.OnSessionLost` — сначала закрывает открытый диалог сноса, потом чистит очереди;
- `ProductionSync.ClearDeferredStorageEntries` — отметка мира отложенной очереди лежит в `SharedState` и сама не забудется (остальные поля `ProductionSync` — в `SessionData`);
- `CitySync`, `VehicleSync`, `TerrainSync` — поля принадлежат экземпляру, который живёт вместе с `ModEntry`: общий статический держатель пережил бы замену экземпляра. `VehicleSync.Reset` к тому же сбрасывает поток позиций.

## Данные сетевой игры: `SessionData<T>` и `WorldSessionData<T>`

`SessionData<T>` забывается, когда сетевая игра закончилась, и переживает старт мира (гость получает часть данных до загрузки мира). Переведены: `CityIdMap`, `BuildingExtraSync` (неизвестные города), `TrackFloodGuard`, `ModStateSync`, `ModFieldSync`, `WorldSyncStats`, `TimeSyncState`, `TrackSync`, `DemolitionSync`, `RailElectrification`, `SignalSync`, `TerrainTrim`, `RouteEditSync`, `WorldRecovery`, `RouteSync`, `TaskStateSync` (кэши по машинам), `ProductionSync`, `StatsSync` (ключи дедупа), `CityGrowthSync`, `HostRequestThrottle`, `TransferPrivacy`, `PingSync`, `MutationJournal`, `Chronicle` (новая пустая лента меняет ревизию), `CompanyClient`, `NetSession` (счётчики порядка), `ModEntry.LastTouchedByWorldSeq` и таймер отправки общего лога.

Где тип забывает данные не только с концом сетевой игры (`ClearRegistries`, выход из мира, загрузка сейва), там остался явный вызов его `Reset`.

`WorldSessionData<T>` забывается и на старте нового мира, и с концом сетевой игры: `WorldSyncHost`, `WorldSyncClient`, `LinkCheckHost`, `LinkCheckGuest`, `StateHeal`, `BuildingResyncRequests`, `PendingCommands`. Выгрузка мира и мода по-прежнему зовёт `ModEntry.ResetWorldSync`.

В приложении ниже у переведённых типов названы прежние методы сброса и поля: сами поля теперь лежат во вложенных `State`.

T-13 добавляет в тот же шаг явные сбросы `PlayerRegistry.Clear`, `HostPeerRegistry.Clear`, `OperationStreams.OnWorldStarted` (проверяется тестом `--session-reset`).

Отложенная работа вынесена из `ModEntry` в `src/VoxelTycoonMP/Core/Deferred/`: очереди и пометки — в `SessionData`
(`HostDeferredCommands`, `GuestConfirmations`, `JoinGateBuffer`, `ResyncDependencies`, `HostDependencyAnswers`), реестр и
планировщик — в экземпляре `DependencyWaits` (их содержимое по-прежнему сбрасывается шагами `ResetOne`). Счётчики и
паузы этой работы остались статикой `ModEntry` (`ModEntry.Deferred.cs`): они переживают сессию.

## Данные мира: `WorldData<T>`

Поля, принадлежащие одному миру, тип держит во вложенном классе и хранит через `WorldData<T>`
(`src/VoxelTycoonMP.Net/Session/WorldData.cs`). `ModEntry.ResetStateForNewWorld` первым делом зовёт
`WorldData.StartNewWorld()`, и все такие объекты заменяются новыми — перечислять их нигде не нужно, поэтому
в baseline и в приложении этих полей нет. Новое поле мира добавлять так же, а не отдельной статикой.
Проверка — `--session-reset`: каждый `WorldData` мода после старта мира обязан быть новым объектом.

Переведены: `MpWorldSave`, `AuthorshipRegistry`, `OwnershipPolicy`, `ReplacementPolicy`,
`RemovalPlanStore`, `SteamIdentityRegistry`, `WorldExtension.Pending`.

### Данные партии: `PartyData<T>`

Компании, наука, лицензии, маршруты, места месторождений, контракты и журнал списаний гость получает от хоста
ещё в меню, до загрузки мира, поэтому на старте мира их чистить нельзя. Они забываются, когда мир закрыт:
`ModEntry.ClearRegistries` зовёт `WorldData.CloseParty()`. Если игра не разобрала прошлую копию мода, то же
делает `RetirePreviousCopies` (кроме гостя: у него там уже данные нового хоста).

Переведены: `CompanyRegistry`, `CompanyResearch`, `CompanyRegions`, `RouteOwnership`, `EconomyRouter`,
`DepositClaims`, `ContractRegistry`, `ContractSync`.

## World-lifecycle сбросы (новая жизнь/новый мир, не обязательно `ResetStaticSessionState`)

| Тип (все поля — в приложении) | Где сбрасывается | Что остаётся намеренно |
|---|---|---|
| `VoxelTycoonMP.BuildingRegistry` | `Initialize/Rebuild (ResetStateForNewWorld)` | новых ссылок прошлого мира нет; см. приложение |
| `VoxelTycoonMP.MpTaint` | `MpTaint.OnWorldStarted` | новых ссылок прошлого мира нет; см. приложение |
| `VoxelTycoonMP.ObjectVersions` | `ClientApply(null,null) (ResetStateForNewWorld)` | новых ссылок прошлого мира нет; см. приложение |
| `VoxelTycoonMP.OperationStreams` | `ResetStaticSessionState → OperationStreams.OnWorldStarted` | новых ссылок прошлого мира нет; см. приложение |

## Очистка реестров вне `ResetStaticSessionState` (`ClearRegistries`/`LeaveSession`/`EndHosting`)

| Тип (все поля — в приложении) | Где сбрасывается | Что остаётся намеренно |
|---|---|---|
| `VoxelTycoonMP.AuthorshipSync` | `ClearRegistries/LeaveSession` | не мирская статика; см. приложение |
| `VoxelTycoonMP.Net.HostPeerRegistry` | `ResetStaticSessionState → HostPeerRegistry.Clear; также ClearRegistries` | не мирская статика; см. приложение |
| `VoxelTycoonMP.Net.PlayerRegistry` | `ResetStaticSessionState → PlayerRegistry.Clear; также ClearRegistries/LeaveSession` | не мирская статика; см. приложение |
| `VoxelTycoonMP.Ui.ContractBadges` | `ClearRegistries` | не мирская статика; см. приложение |

## Намеренно процессные / настройки / мета / константы

| Тип (все поля — в приложении) | Область жизни | Что остаётся намеренно |
|---|---|---|
| `VoxelTycoonMP.AntiTamper` | `AntiTamper (процессная защита)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.MainMenuEntry` | `menu/Steam process hooks (намеренно процесс)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Net.MpLog` | `логирование процесса (намеренно)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Net.MpMeta` | `MpMeta (намеренно: мета сейва/хоста)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Net.ReleaseWatermark` | `ReleaseWatermark (константа сборки)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Patches.VehicleNames` | `локализация процесса` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Ui.MpSettings` | `MpSettings (намеренно: настройки игрока)` | да; переживает сессию/мир по дизайну |
| `VoxelTycoonMP.Ui.MpStrings` | `локализация процесса` | да; переживает сессию/мир по дизайну |

## Приложение: все 769 полей baseline по типам

| Тип | Поля baseline (полный список) | Область жизни | Где сбрасывается | Намеренно остаётся |
|---|---|---|---|---|
| `VoxelTycoonMP.AntiTamper` | `_blob` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.AuthorshipSync` | `_nextFlushAt` | сессия/реестры партии | ClearRegistries/LeaveSession | нет (реестры очищаются lifecycle) |
| `VoxelTycoonMP.BuildCapture` | `Active`, `FlattenTargets`, `Obstacles`, `PendingBuilt`, `PendingGhost`, `PendingMsg`, `PendingTool` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.BuildingExtraSync` | `_expectedEmbeddedKeys`, `_hasPlacementAnchor`, `_missingCityIds`, `_placementAnchor` | сессия/мир | ResetStaticSessionState → ResetMissingCities | нет (сброшено) |
| `VoxelTycoonMP.BuildingRegistry` | `_all`, `_allSet`, `_hookedManager`, `_production`, `_rails` | жизнь мира/сессии | Initialize/Rebuild (ResetStateForNewWorld) | нет (lifecycle сбрасывает) |
| `VoxelTycoonMP.BuildingSpatialIndex` | `_cells`, `_hookedManager` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Chronicle` | `_events`, `_maxKnownEventId`, `_nextSeq`, `_revision` | сессия/мир | `SessionData` (плюс явный `Reset` при выходе и потере хоста) | нет (сброшено) |
| `VoxelTycoonMP.CityGrowthSync` | `SuppressRestore`, `_pendingCityBindings`, `_pendingRoads` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.CityIdMap` | `_absent`, `_hostToLocal`, `_localToHost` | сессия/мир | ResetStaticSessionState → CityIdMap.Reset | нет (сброшено) |
| `VoxelTycoonMP.CitySync` | `PropertyCache` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.CompanyClient` | `<MyCompanyGuid>k__BackingField`, `<MyIdentityGuid>k__BackingField`, `<Snapshot>k__BackingField`, `_pending` | сессия/мир | `SessionData` (плюс `Reset` в `ClearRegistries` при конце сессии) | нет (сброшено) |
| `VoxelTycoonMP.CompanyResearchSync` | `_dirty` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.ContractRegistry` | `NowProvider`, `StockProvider` | процесс | не сбрасывается: кэш, счётчик или подмена для тестов; данные партии — в `PartyData` | да |
| `VoxelTycoonMP.ContractSync` | `_nextFlushAt` | процесс | не сбрасывается: кэш, счётчик или подмена для тестов; данные партии — в `PartyData` | да |
| `VoxelTycoonMP.ConveyorSync` | `ParkedClock`, `SuppressRestore` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.CounterSyncHelper` | `_currentDayFieldDouble`, `_currentDayFieldFloat`, `_currentDayFieldInt`, `_currentIndexFieldDouble`, `_currentIndexFieldFloat`, `_currentIndexFieldInt`, `_doubleDataField`, `_doubleLifetimeProp`, `_floatDataField`, `_floatLifetimeProp`, `_intDataField`, `_intLifetimeProp`, `_missingLogged`, `_periodCurrentField`, `_periodIndexField`, `_periodLifetimeProp`, `_periodPreviousField`, `_readDoubleFailedLogged`, `_readFloatFailedLogged`, `_readIntFailedLogged`, `_readPeriodFailedLogged` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.DemolitionSync` | `SuppressSend`, `_appliedDemolishOps`, `_appliedDemolishOpsOrder`, `_demolishOpCounter` | сессия/мир | ResetStaticSessionState → ResetSessionState | нет (сброшено) |
| `VoxelTycoonMP.EconomyIntents` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.FreeEndHeal` | `_answerCounter`, `_lastRequestAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.HostRequestThrottle` | `Clock`, `_buckets`, `_lastAt`, `_lastLogAt` | сессия/мир | `SessionData` | нет (сброшено) |
| `VoxelTycoonMP.MainMenuEntry` | `AbortedByDuplicate`, `Discovery`, `Net`, `ResolvePending`, `SaveSyncInstance` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.ModeMigration` | `_current`, `_mutationsBlocked` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.ModEntry` | `AppliedPatches`, `AfterVehicleCreated`, `LastTouchedByWorldSeq`, `Net`, `PatchClasses`, `ReplayingJournal`, `_cargoBatchMessage`, `_deferredCommands`, `_deferredConfirmDepConnections`, `_deferredConfirmDepKinds`, `_deferredConfirmFirstAt`, `_deferredConfirmRefs`, `_deferredConfirmWorldIds`, `_deferredConfirmations`, `_deferredLastPassMs`, `_deferredMaxOpMs`, `_deferredMaxPassMs`, `_deferredPoked`, `_deferredRecovery`, `_deferredRefKeysScratch`, `_deferredStatExpired`, `_deferredStatLegacyHandled`, `_deferredStatReadyApplied`, `_deferredStatSkipped`, `_dependencyWakeupsLast`, `_ghostRelayFlushBatch`, `_ghostRelayLatest`, `_ghostRelayPeerGhosts`, `_hcG0`, `_hcG1`, `_hcG2`, `_hcPosQueuedLast`, `_hostHealthFrames`, `_hostPumpMaxBatch`, `_hostPumpMaxMs`, `_instance`, `_joinGateBuffer`, `_joinRequestShownAt`, `_lastDeferredCommandRetry`, `_lastDeferredHealthLogAt`, `_lastDeferredRetry`, `_lastGhostRelayFlush`, `_lastHostHealthLogAt`, `_lastPosHealthLogAt`, `_lastReplayFlushAt`, `_lostResyncObjects`, `_misdirectedLoggedAt`, `_nextActionDeniedToastAt`, `_nextIntentBlockedNotifyAt`, `_nextLivenessCheckAt`, `_nextLogShareAt`, `_nextOutcomeQueryAt`, `_removalJournal`, `_resumeInFlight`, `_resyncPendingRefs`, `_resyncRequestSeq`, `_saveDialogOpenFor`, `_saveRequestAt`, `_saveSync`, `_sessionClosedByHost`, `_unhandledLoggedAt`, `_unrestorableAssets`, `_versionSyncCounter` | смешанное: instance-инфраструктура + сессионные буферы | ResetStaticSessionState точечно (буферы/флот/ghost/global-слоты); PatchClasses/AppliedPatches/instance-ссылки — process | instance/PatchClasses/AppliedPatches/лог-счётчики — намеренно процесс |
| `VoxelTycoonMP.ModFieldCodec` | `_markerOrderErrorOnce` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.ModFieldCodec+ReferenceComparer` | `Instance` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.ModFieldSync` | `Refs`, `_diag`, `_failed`, `_lastTickAt`, `_oversizedKeys`, `_sent`, `_snapshotFailures`, `_staticTypes` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.ModStateSync` | `_failedKeys`, `_lastTickAt`, `_oversizedKeys`, `_sentHash`, `_writeFailures` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.MoneySync` | `_companyHooks`, `_dirtyCompanies`, `_hostedCompany`, `_hostedHandler`, `_lastCompanyHook`, `_lastMoneySync`, `_setMoneyMethod` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.MpOpContext` | `ActorNonce`, `ActorPeerKey`, `ActorPlayerId`, `ApplyDeferred`, `AssignedWorldSeq`, `CurrentOpSeq`, `DeferDepConnections`, `DeferDepKinds`, `DeferMissingRefs`, `DeferReason`, `PartialApply`, `PartialReason`, `RejectReason`, `RejectedThisOp`, `_actualTouched`, `_journalOpPrice`, `_journalOpTimeDays`, `_plannedTouched`, `_plannedTouchedArmed`, `_replayHostLocal`, `_trustedActorCompanyGuid` | сессия/мир | ResetStaticSessionState → EndOp | нет (сброшено) |
| `VoxelTycoonMP.MpTaint` | `Active`, `Locked`, `_loadAttempted` | жизнь мира/сессии | MpTaint.OnWorldStarted | нет (lifecycle сбрасывает) |
| `VoxelTycoonMP.MutationJournal` | `_entries`, `_incomplete`, `_incompleteReason`, `_open` | сессия/мир | `SessionData` | нет (сброшено) |
| `VoxelTycoonMP.Net.CompanyRegistry` | `_setMoneyMethod` | процесс | не сбрасывается: кэш, счётчик или подмена для тестов; данные партии — в `PartyData` | да |
| `VoxelTycoonMP.Net.CompanyResearch` | `_readingGlobal` | процесс | не сбрасывается: кэш, счётчик или подмена для тестов; данные партии — в `PartyData` | да |
| `VoxelTycoonMP.Net.EconomyRouter` | `_nextAllocatedId` | процесс | не сбрасывается: кэш, счётчик или подмена для тестов; данные партии — в `PartyData` | да |
| `VoxelTycoonMP.Net.FrameCompression` | `_compressStream`, `_decompressBuffer`, `_decompressScratch`, `_rawBytes`, `_rawTotal`, `_wireBytes`, `_wireTotal` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.HostPeerRegistry` | `IntentionalPeerKeys`, `Peers` | сессия/реестры партии | ClearRegistries/ForgetClosedSessionPeers (+ ResetStaticSessionState после T-13) | нет (реестры очищаются lifecycle) |
| `VoxelTycoonMP.Net.MessageClassification` | `Table` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.MpJson` | `Settings` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.MpJson+CompactResolver` | `_fresh` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.MpLog` | `LogDirectoryOverride`, `MaxFileBytesOverride`, `_dataPath`, `_fileBroken`, `_fileBytes`, `_filePath`, `_fileRetryAt`, `_fileWriter`, `_swallowedCounts`, `_verbose` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Net.MpMeta` | `<Current>k__BackingField`, `<CurrentAuthorship>k__BackingField`, `<CurrentChronicleEvents>k__BackingField`, `<CurrentIdentities>k__BackingField`, `<CurrentReplacementPoliciesJson>k__BackingField`, `<CurrentWhitelist>k__BackingField`, `<SavedAtUtc>k__BackingField`, `_cache`, `_cacheFile` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Net.NetCopyMarker` | `SavesDirectory` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.NetSession` | `CommandEnricher`, `CommandSent`, `Liveness`, `SaveChunkHandler`, `_lastOutboxAgeWarnTicks`, `_lastWorldSeqSeen`, `_opBuffer`, `_opBufferActive`, `_orderGapCount`, `_worldFramesSeen`, `_worldLaneSeq`, `_worldSeqSkippedByBoundary` | сессия/мир | счётчики порядка — `SessionData`; слоты — `ResetOrderState`/`ResetInboundBudgets` | нет (сброшено) |
| `VoxelTycoonMP.Net.PlayerRegistry` | `_byPeer`, `_self`, `_snapshot`, `_wireKeys` | сессия/реестры партии | ClearRegistries/LeaveSession (+ ResetStaticSessionState после T-13) | нет (реестры очищаются lifecycle) |
| `VoxelTycoonMP.Net.PositionBinary` | `_dropLogs`, `_droppedEntries` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.RejectReasonCodes` | `_byId`, `_ids` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.ReleaseWatermark` | `_blob` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Net.SaveSync` | `LoadingNetSave`, `_instance`, `_lastCheckpoint`, `_nextSendTransferId`, `_pumpGenerationSlot` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.TransferCopies` | `_byFilename`, `_counter`, `_created`, `_transferRefs` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.TransferPrivacy` | `<Active>k__BackingField` | сессия/мир | `SessionData` (плюс try/finally вокруг сейва) | нет (сброшено) |
| `VoxelTycoonMP.ObjectVersions` | `_clientCache`, `_versions` | жизнь мира/сессии | ClientApply(null,null) (ResetStateForNewWorld) | нет (lifecycle сбрасывает) |
| `VoxelTycoonMP.OperationImpact` | `_unitPathField` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Net.WorldData` | `OfParty`, `OfWorld` | процесс | не сбрасывается: список самих хранилищ, данные мира — внутри них | да — список хранилищ |
| `VoxelTycoonMP.OperationStreams` | `_byNonce`, `_nextPlayerId`, `_peerStream`, `_worldSeq` | жизнь мира/сессии | OperationStreams.OnWorldStarted (+ ResetStaticSessionState после T-13) | нет (lifecycle сбрасывает) |
| `VoxelTycoonMP.OpJournal` | `_committed`, `_flushSignal`, `_flushedThroughSeq`, `_journalPath`, `_pendingTruncateSeq`, `_retainedChars`, `_running`, `_writer`, `_writerGeneration` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.BuilderTool_BuildGhost_Patch` | `_neighborSnapshotBefore` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.BuyVehicleWindow_DoPrimaryAction_Patch` | `_depotProps` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.CityWindowOverviewTabGrowthCard_Fund_Patch` | `_lastCheatNoticeAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.CompanyWindow_UpgradeHeadquarters_Patch` | `_lastIntentSentAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.Device_Update_Patch` | `_elapsedRef`, `_elapsedResolved` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.Lab_InvalidateState_Patch` | `LastCompletingLabOwner` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.LabWindowOverviewTabHeader_Invalidate_Patch` | `_labField`, `_labFieldResolved` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.MainMenuFrame_AddMenuItems_Patch` | `_reconnectItem` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.MainMenuFrame_Update_Patch` | `_hostReachable`, `_lastSecond`, `_nextProbeAt`, `_probeInFlight` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.Mine_Update_Patch` | `_elapsedRef`, `_elapsedResolved`, `_initializeMethod`, `_initializeResolved` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.MineWindowOverviewTab_Guard` | `_mineField`, `_mineFieldResolved` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.ObjectRemoverTool_OnUpdate_Patch` | `_verdictAllowed`, `_verdictDemolish`, `_verdictValid` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.Rail_SetElectrificationMode_Patch` | `Applying`, `_pendingMode`, `_pendingRefs` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.RailSignal_Build_Patch` | `_pendingSend` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.ResearchEventHelper` | `_cache` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.ResearchManager_Complete_Patch` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.ResearchManagerExtensions` | `IsCompletedCache` | сессия/мир | ResetStaticSessionState → InvalidateCache | нет (сброшено) |
| `VoxelTycoonMP.Patches.SaveManager_Save_Patch` | `AllowClientCacheSave` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.SettingsWindow_OnUpdate_Patch` | `_lastSignature` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.StorageHelper_Set_Patch` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.StorageNetworkManager_SetIsEnabled_Patch` | `_hostStateChanged` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.TimeControls_SetTimeScale_Patch` | `_lastNoticeAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.TimeSyncState` | `ApplyingFromNetwork`, `Drift`, `HostForcedPause`, `HostTimeScale`, `_timeScaleRef` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.Patches.TNT_Explode_Patch` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.TrackBuildSync` | `BuildingTracks`, `_deferredRebuildJournals`, `_fieldCache`, `_trackOperationCounter` | сессия/мир | ResetStaticSessionState → ResetSessionState | нет (сброшено) |
| `VoxelTycoonMP.Patches.TrackCapture` | `Current` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.TrackRebuildSync` | `_eventPending` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.TrackToolDepositCheck` | `_cells` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.UIManager_SetTool_Patch` | `_openBuildKey` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.VehicleDepot_SellVehicle_Patch` | `_lastNoticeAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.VehicleEditorPrimaryAction` | `Blocked` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.VehicleExtensions_SetIsEnabled_Patch` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Patches.VehicleNames` | `LocalizedNames` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Patches.VehicleReplacementManager_SetMoneyThreshold_Patch` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.PendingCommands` | `UnknownOutcomesPresent`, `_appliedBuildKeysWorldSeq`, `_lastHealthLogAt`, `_pending`, `_rttEwma` | сессия/мир | `WorldSessionData` (плюс явный `Reset` при выходе) | нет (сброшено) |
| `VoxelTycoonMP.Permissions` | `Buildings`, `Demolish`, `Electrification`, `Finance`, `OwnCompanyOnly`, `PersonalAuthorshipOnly`, `RegionLicense`, `Research`, `Revision`, `Terrain`, `Tracks`, `Vehicles`, `_denialNotified` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.PlayerNameHelper` | `_cached`, `_fallback`, `_nextSteamRetryAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.ProductionSync` | `ApplyingDeviceState`, `AssetIdProps`, `BufferElemProps`, `DeferredRetryCounts`, `DeferredStorageEntries`, `MineLabFields`, `_cargoesField`, `_deferredFirstSeenAt`, `_failedRestoreTargets`, `_lastDeferredAttempt`, `_lastDeviceStates`, `_lastPendingVehiclePrune`, `_lastResyncRequest`, `_lastVehicleResyncAt`, `_pendingByVehicle`, `_pendingVehicleSeenAt` | сессия/мир | ResetStaticSessionState → ResetSessionState | нет (сброшено) |
| `VoxelTycoonMP.RailElectrification` | `_refunded` | сессия/мир | ResetStaticSessionState → DemolitionSync.ResetSessionState → RailElectrification.ResetSessionState | нет (сброшено) |
| `VoxelTycoonMP.ReflectionSmoke` | `Targets` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.RemovalFlow` | `ApplyDemolishPayload`, `ApplyTrackRebuildPayload`, `PendingOps`, `PendingRemovals`, `PendingTrackRebuilds`, `_demolishPlanOpCounter`, `_dialogOpen`, `_nextRequestId` | сессия/мир | ResetStaticSessionState → OnSessionLost | нет (сброшено) |
| `VoxelTycoonMP.RemovalPlanStore` | `_nextId` | процесс | не сбрасывается: повтор номера спутал бы план с планом прошлого мира | да — счётчик |
| `VoxelTycoonMP.RouteEditSync` | `_dirty` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.RouteSync` | `ClientCreatedIds`, `SuppressRouteEvents`, `SuppressSendDuringApply`, `_debouncedRoutes`, `_lastRouteDebounceFlush`, `_pendingRoutes` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.ScopedCompany` | `_active`, `_depth` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.SessionWhitelist` | `_admittedPeers` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.SignalSync` | `Applying`, `_lastFullSend`, `_lastSentState`, `_lastSentStateOrder`, `_pendingClientSignals`, `_signalDirectionRendererField`, `_signalGetDirectionMaterial`, `_signalGetMesh`, `_signalKeyCache`, `_signalKeyCacheOrder`, `_signalMeshColliderField`, `_signalMeshFilterField`, `_signalStateField` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.StaleGuard` | `_evictedOrder`, `_evictedWorldMaxSeq`, `_lastAcceptedByWorld`, `_outgoing`, `_worldRecency` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.StatsSync` | `LastBroadcastEnvelopeBytes`, `LastBroadcastJsonBytes`, `LastEncodeMs`, `_bypassDedup`, `_fullStatsRequestedAt`, `_fullStatsTotalRequests`, `_lastBudgetKey`, `_lastCityCountersKey`, `_lastColdBaselineAt`, `_lastDemandKey`, `_lastFullBaselineAt`, `_lastProdCounterKey`, `_lastSendTime`, `_lastStatsRequestAt` | сессия/мир | ResetStaticSessionState → ResetCache | нет (сброшено) |
| `VoxelTycoonMP.SteamAuth` | `BeginOverride`, `PeerToSteam`, `PendingBySteam`, `_callback`, `_onAuthenticated` | процесс/UI/патч-инфраструктура или диагностический кэш | Shutdown/ResetStaticSessionState → null (тестовый seam) | да — process-wide, намеренно |
| `VoxelTycoonMP.SteamIdentity` | `_ticketCallback`, `_ticketData`, `_ticketFailed`, `_ticketHandle`, `_ticketLength`, `_ticketReady`, `_ticketRequestedAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.TaskStateSync` | `_appliedFlags`, `_dirtyVehicles`, `_lastDirtySend`, `_lastForceSend`, `_lastStateKey`, `_lastStateSend`, `_lastStatsKey`, `_lastStatsSend`, `_latest`, `_overrideKey` | сессия/мир | ResetStaticSessionState → ResetCache | нет (сброшено) |
| `VoxelTycoonMP.TerrainSync` | `InFlattenTool`, `SuppressCapture`, `_instance` | сессия/мир | ResetStaticSessionState → ResetInstance | нет (сброшено) |
| `VoxelTycoonMP.TerrainTrim` | `<Active>k__BackingField`, `<DisabledForSession>k__BackingField`, `<LastTrimSummary>k__BackingField`, `<LastVerifySummary>k__BackingField`, `_budgetExceeded`, `_chunksRef`, `_dirtyField`, `_generatorRef`, `_heightsKept`, `_heightsRef`, `_heightsTotal`, `_lastProbe`, `_patchColor`, `_patchGrow`, `_patchMax`, `_patchY`, `_patchesField`, `_patchesKept`, `_patchesTotal`, `_reflectionFailed`, `_reflectionReady`, `_staticField`, `_voxelsKept`, `_voxelsRef`, `_voxelsTotal`, `_watch` | сессия/мир | ResetStaticSessionState → ResetSessionState | нет (сброшено) |
| `VoxelTycoonMP.TrackFloodGuard` | `Clock`, `_buckets`, `_nextSweepAt` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.TrackSync` | `_appliedTrackOps`, `_appliedTrackOpsOrder`, `_auditAnomalyStreak`, `_auditTotalPieces`, `_repairFailLogged` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.ActionIndicators` | `SpinnerFrames`, `_current`, `_items`, `_slowLabel`, `_slowLabelFrame`, `_style`, `_subscribed` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.BuildPreviewSync` | `_canBuildMethod`, `_displayNameProp`, `_lastDiag` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.ChatLog` | `<Revision>k__BackingField`, `LineAddedForOthers`, `_hostRateByPlayer`, `_lines`, `_localCounter` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.ContractBadges` | `_byBuilding`, `_nextTickAt`, `_stale`, `_wanted` | сессия/реестры партии | ClearRegistries | нет (реестры очищаются lifecycle) |
| `VoxelTycoonMP.Ui.CursorSync` | `_lastByPlayerId`, `_lastCameraAtByPlayerId`, `_lastCameraByPlayerId`, `_lastCameraDistanceByPlayerId` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.JoinFlowWindow` | `<Current>k__BackingField` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MapOverlayController` | `_arrowSprite`, `_arrowTex`, `_badgeLayer`, `_bounds`, `_boundsValid`, `_buildingIds`, `_canvas`, `_circleSprite`, `_circleTex`, `_cityBadges`, `_cornersBuf`, `_depositBadgeAnchor`, `_depositBadgeCount`, `_depositBadgeDeposit`, `_depositBadgeGo`, `_depositBadgeIcon`, `_depositBadgeLabel`, `_desired`, `_disabledRaycasters`, `_displayView`, `_faultReported`, `_fullRoot`, `_fullViewport`, `_gameUiDumped`, `_gameUiWhitelist`, `_hadFullView`, `_hiddenGameUi`, `_hookedUiManager`, `_indicatorCanvases`, `_indicatorsHiddenByUs`, `_inputScopeHeld`, `_interceptor`, `_markerSprites`, `_miniCityById`, `_miniCityLayer`, `_miniDisplayView`, `_miniDotsById`, `_miniGround`, `_miniHiddenByGameWindow`, `_miniMarkersLayer`, `_miniRoot`, `_miniRoster`, `_miniRosterIds`, `_miniRotation`, `_miniSmoothed`, `_nextBoundsCheckAt`, `_nextDepositDiagAt`, `_nextDepositSetCheckAt`, `_nextDepositTextRefreshAt`, `_nextFullRenderAt`, `_nextMiniCityCheckAt`, `_nextMiniCityErrorAt`, `_nextMiniPlayerErrorAt`, `_nextMiniRenderAt`, `_nextMiniRosterAt`, `_nextMiniWindowCheckAt`, `_nextPlayerMarkerRefreshAt`, `_nextPopupSweepAt`, `_nextRouteSnapshotAt`, `_nextSlowTickLogAt`, `_nextSortCheckAt`, `_nextStationRefreshAt`, `_nextVehicleListAt`, `_playerMarkers`, `_rendered`, `_renderedMini`, `_restoreAllowInput`, `_ringSprite`, `_ringTex`, `_routeColors`, `_routeLayer`, `_routeLines`, `_routePoints`, `_schematicShown`, `_selfTestDone`, `_showBuildings`, `_showCities`, `_showOwnership`, `_showPlayers`, `_showRoutes`, `_showStations`, `_showTunnels`, `_showVehicles`, `_state`, `_stationLayer`, `_stationMarkers`, `_toolbarHiddenByUs`, `_tooltipAttachLogged`, `_vehicleCapLogged`, `_vehicleList`, `_vehicleMarkers`, `_worldRegionManager` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MapRenderer` | `<FullRt>k__BackingField`, `<MiniRt>k__BackingField`, `_camera`, `_currentPropCache`, `_hookCache`, `_statCntFull`, `_statCntMini`, `_statMaxFull`, `_statMaxMini`, `_statMsFull`, `_statMsMini`, `_statSinceAt`, `_sw` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MapSchematic` | `<Height>k__BackingField`, `<OriginX>k__BackingField`, `<OriginZ>k__BackingField`, `<Ready>k__BackingField`, `<Texture>k__BackingField`, `<Width>k__BackingField`, `_base`, `_buildRow`, `_building`, `_composeRow`, `_dirty`, `_dirtyBatch`, `_gen`, `_heights`, `_hooksLive`, `_kind`, `_lastNoteAt`, `_mipsStale`, `_nextApplyAt`, `_nextClampWarnAt`, `_nextFieldsWarnAt`, `_nextRegionCheckAt`, `_patches`, `_pendingReady`, `_pixels`, `_pixelsDirty`, `_region`, `_regionSignature`, `_scanTopY`, `_sw`, `_wBuildings`, `_wHeights`, `_wVoxels` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MpDiagnostics` | `_errors` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MpPalette` | `_players` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MpSettings` | `_data`, `_directory` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Ui.MpSettingsTab` | `TabIndex`, `_owner` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MpSettingsWindow` | `CursorOpacities`, `CursorSizes` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.MpStrings` | `_en`, `_langCached`, `_langFrame`, `_reasonIdToKey`, `_ru` | процесс/пользовательские данные/константа | не сбрасывается (см. выше) | да |
| `VoxelTycoonMP.Ui.MpUi` | `<ChatFocused>k__BackingField`, `_lastToastAt`, `_selectedComponents` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.NetworkHomeWindow` | `_openGenerator` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.PingSync` | `<RttMs>k__BackingField`, `_hostProbeCounter`, `_hostProbeSentAt`, `_lastSend`, `_pendingPings` | сессия | `SessionData` | `_hostProbeCounter` — номера зондов не повторяются |
| `VoxelTycoonMP.Ui.PresenceMarkers` | `_current`, `_lastLookHereAt`, `_markers`, `_style` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.ReconnectOverlay` | `_current` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.RemoteCursorOverlay` | `_arrowMask`, `_circleTex`, `_cursorTex`, `_cursorTexTried`, `_nameStyle` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.Ui.RemovalConfirmDialog` | `_queue`, `_resetting`, `_window` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.Ui.SessionHud` | `_current`, `_nextRetryAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.VehicleSync` | `<AllVehiclesBroken>k__BackingField`, `SuppressRestore`, `_complained`, `_missingPropsLogged` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.WireSync` | `Applying` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.WorldRecovery` | `_awaitConfirmSince`, `_brokenAt`, `_clientApplyBroken`, `_nextResendAt`, `_resyncGotBuildings`, `_resyncGotVehicles`, `_resyncRequested` | сессия/мир | ResetStaticSessionState → Reset | нет (сброшено) |
| `VoxelTycoonMP.WorldStateSync` | `ApplyingLinks`, `TestLinkApply`, `TestNodeLookup`, `_appliedDisabledLinks`, `_closingField`, `_desiredDisabledLinks`, `_idToNodeField`, `_isEnabledField`, `_lastCityFund`, `_lastClosing`, `_lastCompanyValue`, `_lastDeposit`, `_lastFundField`, `_lastHqLevel`, `_lastLinksHash`, `_lastSendTime`, `_lastUnit`, `_missingFieldsLogged`, `_valueField` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |
| `VoxelTycoonMP.WorldSyncStats` | `BeatsReceived`, `BeatsSent`, `DifferingZones`, `Diverged`, `FullFallbacks`, `Mismatches`, `MissingRequested`, `Recoveries`, `Removed`, `Stuck`, `VectorRequests`, `ZoneKeyRequests`, `ZonesReconciled`, `_lastSummaryAt` | процесс/UI/патч-инфраструктура или диагностический кэш | не требуется: не состояние мира/сессии (кэш/лог/патч/ресурс Unity) | да — process-wide, намеренно |

## Явные остатки и границы

- Эти имена не «сессионные слоты мира», а process-wide патч/UI/лог/диагностика; сброс каждого при выходе в меню не требуется и ломал бы кэши/патчи. Список — приложение выше.
- `MpTaint` сбрасывается в `OnWorldStarted` (новая жизнь мира), а не в `ResetStaticSessionState`; T-7 проверит taint-путь отдельно.
- `MpMeta`/`MpSettings` и константы релиза намеренно переживают сессию.
- `PlayerRegistry`, `HostPeerRegistry`, `OperationStreams` теперь сбрасываются и в `ResetStaticSessionState`, поэтому тест «два мира подряд» не зависит от того, какой lifecycle-путь привёл к reset.
- Живой сценарий host→leave→load another world — следующий шаг после детерминированного теста; в этом PR он не заявляется как пройденный.

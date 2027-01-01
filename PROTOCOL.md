# Протокол VoxelTycoonMP

Сгенерировано `patchtest --protocol` (его запускает `tools/verify_all.cmd`) из таблицы
`MessageClassification` и инициализаторов `new NetMessage { … }` в `src/`. Руками не править.

- **Направление** — кто вправе прислать. Сообщение, пришедшее не той стороне, диспетчер отбрасывает до обработчика.
- **Полоса** — как хост доставляет клиенту: Control и World — приоритетная очередь (World — строго по порядку), Snapshot и Ephemeral — низкая.
- **Право** — право гостя, которое хост проверяет перед командой (в краш-реплее не проверяется).
- **Флаги**: `cmd` — команда (OpSeq, дедуп, журнал, ack); `bulk` — низкая очередь; `collapse` — в бэклоге входа остаётся последнее (`/actor` — на игрока); `bypass` — мимо парковки входа; `pump` — во время входа разбирает pump-поток SaveSync; `legacy` — обработчика нет.
- **Поля** — поля `NetMessage`, которые встречаются в инициализаторах этого типа (часть полей дозаполняется позже и сюда не попадает).

## Клиент → хост (40)

| Тип | № | Полоса | Флаги | Право | Поля |
|---|---|---|---|---|---|
| BuildIntent | 1 | — | cmd | Buildings | AssetId, CompanyId, Rotation, X, Y, Z |
| BuildingResyncRequest | 49 | — |  |  | BuildingRefs, ChunkIndex, JoinNonce, OperationId, Reason |
| BuildingZonesRequest | 116 | — |  |  | StateHealGroups, ZoneKeys, ZoneMode |
| CityFundIntent | 91 | — | cmd | Finance | CityId, CompanyId, DemandItemId |
| ClientReady | 26 | — |  |  |  |
| ContractIntent | 113 | — | cmd | Finance | ContractAction, ContractActorGuid, ContractCustomerGuid, ContractId, ContractItemId |
| ConveyorResyncRequest | 78 | — |  |  | CargoLegacyResync |
| DependencyQuery | 99 | — |  |  | DependencyKeys, RequestId, WorldInstanceId |
| DepositSlotIntent | 111 | — | cmd | RegionLicense | CompanyId, DepositSlotDepositId |
| DeviceEnabledIntent | 71 | — | cmd | Buildings | AssetId, Rotation, VehicleEnabled, X, Y, Z |
| DeviceRecipeIntent | 70 | — | cmd | Buildings | AssetId, ResearchId, Rotation, X, Y, Z |
| DeviceSwapIntent | 72 | — | cmd | Buildings | AssetId, CargoConnection, Rotation, SignalConnection, X, Y, Z |
| FilterIntent | 73 | — | cmd | Buildings | AssetId, CargoItemId, Rotation, SaveFreshCopy, X, Y, Z |
| Hello | 0 | — | bypass pump |  | AssemblyHash, BuildId, ClientSaveHash, GameVersion, HasWorldPieces, JoinAttemptId, JoinNonce, PlayerIdentityGuid, PlayerName, ProtocolVersion, ReleaseWatermark, SteamAuthTicket, SteamId |
| HostSaveRequest | 45 | — | legacy |  |  |
| HqUpgradeIntent | 94 | — | cmd | Finance | CompanyId, HqCompanyId |
| LoanIntent | 68 | — | cmd | Finance | BuildPrice, CompanyId, ResearchId |
| MineEnabledIntent | 74 | — | cmd | Buildings | AssetId, Rotation, VehicleEnabled, X, Y, Z |
| ModeMigrationIntent | 89 | — | legacy |  |  |
| OutcomeQuery | 79 | — |  |  | JoinNonce |
| ProductionResyncRequest | 75 | — |  |  | VehicleId |
| RemovalAnalysisRequest | 82 | — | cmd | Demolish | JoinNonce, PayloadJson, RemovalKind, RequestId |
| RemovalCancel | 85 | — | cmd |  | JoinNonce, PlanId, RequestId |
| RemovalConfirm | 84 | — | cmd | Demolish | JoinNonce, PlanId, RequestId |
| RemovalStatusRequest | 86 | — | cmd | Demolish | JoinNonce, RequestId |
| RenameIntent | 123 | — | cmd | Buildings | RenameBuilding, RenameName |
| ReplacementSettingsIntent | 95 | — | cmd | Vehicles | CompanyGuid, ReplacementMoneyThreshold, ReplacementVehicleType, ReplacementWearThreshold, ReplacementWearToggled |
| RouteEditIntent | 30 | — | cmd | Vehicles | Route |
| RouteUnlinkIntent | 35 | — | cmd | Vehicles | VehicleId |
| SaveRequest | 5 | — | bypass pump |  | HeldBlocks, SaveFilename |
| SaveRequestFromClient | 62 | — |  |  | PlayerName, SaveFreshCopy |
| StateHealRequest | 114 | — |  |  | StateHealGroups |
| StatsRequest | 93 | — |  |  | StatsScope, StatsTargetId |
| StorageLinkIntent | 92 | — | cmd | Buildings | CompanyId, LinkEnabled, SourceNodeId, TargetNodeId |
| TerrainTrimFailed | 118 | — |  |  | ZoneCounts |
| VehicleEditIntent | 25 | — | cmd | Vehicles | Vehicle |
| VehiclePurchaseIntent | 24 | — | cmd | Vehicles | DepotRef, OpSeq, Vehicle, VehicleId |
| VehicleResyncRequest | 43 | — |  |  | JoinNonce, VehicleIds |
| VehicleTowIntent | 88 | — | cmd | Vehicles | DepotRef, VehicleId |
| VehicleUnitStorageIntent | 109 | — | cmd | Vehicles | CargoItemId, Refitable, UnitIndex, VehicleId |

## Хост → клиент (65)

| Тип | № | Полоса | Флаги | Право | Поля |
|---|---|---|---|---|---|
| ActionDenied | 108 | World |  |  |  |
| AdmissionDenied | 106 | Control |  |  | Reason |
| AuthorshipSync | 110 | Snapshot |  |  | AuthorshipFull, AuthorshipJson |
| BuildConfirmed | 2 | World |  |  | ActorPlayerId, AssetId, BuildPrice, CompanyId, Extra, FlattenTargets, JoinNonce, Obstacles, OpSeq, OperationId, Rotation, X, Y, Z |
| BuildingFleet | 48 | Snapshot | bulk |  | BuildingRefs, CaptureSeq, ChunkCount, ChunkIndex, SaveCompressed, StateFingerprint, WorldInstanceId, WorldSeq, ZoneRoot |
| BuildingZones | 115 | Snapshot | bulk |  | BuildingRefs, ChunkCount, ChunkIndex, StateHealGroups, WorldSeq, ZoneCounts, ZoneKeys, ZoneMode, ZoneRoot, ZoneSums |
| ChatRejected | 64 | Ephemeral |  |  | ChatLocalId |
| ChronicleEvent | 104 | Snapshot |  |  | Reason |
| ChronicleSnapshot | 105 | Snapshot |  |  | Reason |
| CityBuildingBuilt | 19 | World |  |  | AssetId, CityId, Rotation, X, Y, Z |
| CityDemandSync | 50 | Control | bulk legacy |  |  |
| CitySync | 10 | Snapshot | bulk |  | CaptureSeq, CityDemandSatisfactions, CityIds, CityPassengerSatisfactions, CityPopulations, CityXs, CityZs, WorldInstanceId |
| CityTrackBuilt | 20 | World |  |  | CityId, CityTrack |
| CompanyAssignment | 34 | World | bypass |  | AssignedCompanyGuid, CompaniesJson, PlayerIdentityGuid |
| CompanyResearchSync | 69 | Snapshot |  |  | DepositSlotsJson, PlayerName, RegionsJson, ResearchProgressJson |
| CompanySnapshot | 122 | Snapshot |  |  | CompaniesJson |
| ContractSync | 112 | Snapshot |  |  | ContractsJson |
| ConveyorCargoBatch | 98 | Snapshot | bulk |  | CargoBatchConnections, CargoBatchDespawnIds, CargoBatchDespawnKeys, CargoBatchDespawnRevs, CargoBatchItemIds, CargoBatchKeys, CargoBatchPositions, CargoBatchRevs, CargoBatchSeqIds |
| ConveyorCargoCensus | 77 | Snapshot | bulk |  | CargoCount |
| ConveyorCargoDespawned | 22 | Snapshot | bulk |  | CargoRev, CargoSegmentKey, CargoSeqId |
| ConveyorCargoSpawned | 21 | Snapshot | bulk |  | CargoConnection, CargoItemId, CargoPosition, CargoRev, CargoSegmentKey, CargoSeqId |
| ConveyorReset | 27 | World | bulk |  | CargoRev |
| ConveyorSegmentSnapshot | 102 | Snapshot | bulk |  | CargoBatchConnections, CargoBatchItemIds, CargoBatchPositions, CargoBatchSeqIds, CargoRev, CargoSegmentKey, IsFinal, PartIndex, SnapshotId, WorldInstanceId |
| ConveyorSegments | 101 | Snapshot | bulk |  | SegmentKeys, SegmentRevs, WorldInstanceId |
| DependencyStatus | 100 | Control |  |  | DependencyKeys, DependencyStatuses, DependencyWorldSeqs, RequestId, WorldInstanceId |
| DeviceStatesSync | 18 | Snapshot | bulk |  | CaptureSeq, DeviceStates, WorldInstanceId |
| HostSaveFileOffer | 47 | Control | bypass pump |  | SaveCompressed, SaveDisplayName, SaveFilename, SaveHash, SaveIsExport, SaveSize |
| HostSaveResult | 46 | Control | bypass pump |  | Reason, SaveConfirmedFilename, SaveFreshCopy, SaveOk |
| JoinStatus | 125 | Control | bypass pump |  | BuildId, GameVersion, Reason |
| ModFieldSync | 120 | Snapshot | bulk |  | ModFieldPack, ModFieldPaths, ModFieldValues |
| ModStateSync | 119 | Snapshot | bulk |  | ModStateData, ModStateKeys |
| MoneySync | 3 | Snapshot |  |  | CompanyId, LoanCount, Money |
| NoSaveAvailable | 7 | Control | bypass pump |  |  |
| OperationResult | 54 | World |  |  | ActorPlayerId, JoinNonce, OpSeq, RejectReason, ResultCode, WorldSeq |
| OperationSummary | 58 | Snapshot |  |  | JoinNonce, SummaryOpSeqs, SummaryOutcomes, SummaryWorldSeqs |
| PartyRules | 61 | World |  |  | AcceptSaveRequests, AutosaveMinutes, Mode, PermBuildings, PermDemolish, PermElectrification, PermFinance, PermOwnCompanyOnly, PermPersonalAuthorship, PermRegionLicense, PermResearch, PermTerrain, PermTracks, PermVehicles, SavedAtUtc |
| PermissionSync | 29 | World |  |  | PermBuildings, PermDemolish, PermElectrification, PermFinance, PermOwnCompanyOnly, PermPersonalAuthorship, PermRegionLicense, PermResearch, PermTerrain, PermTracks, PermVehicles, RulesRevision |
| PlayersSync | 60 | Snapshot | bulk |  | PlayerColors, PlayerIdentityGuids, PlayerIds, PlayerNames, PlayerPings, PlayerStates |
| RemovalPlan | 83 | World |  |  | AutoApplied, PlanId, RemovalKind, ReportJson, RequestId |
| Renamed | 124 | Snapshot |  |  | RenameBuilding, RenameName |
| ReplacementSettingsSync | 96 | World |  |  | CompanyGuid, ReplacementMoneyThreshold, ReplacementVehicleType, ReplacementWearThreshold, ReplacementWearToggled |
| ResearchDone | 23 | World |  |  | CompanyGuid, ResearchId |
| RouteSyncMsg | 28 | World | bulk |  | Route |
| SaveChunk | 6 | Control | bulk bypass pump |  |  |
| SaveMatched | 51 | Control | bypass pump |  | SaveFilename |
| SaveOffer | 4 | Control | bypass pump |  | BuildId, CompressedSize, GameVersion, ModManifest, SaveCompressed, SaveDisplayName, SaveFilename, SaveHash, SaveSize, WorldCheck, WorldIndex, WorldSeq |
| SessionClosing | 66 | Control |  |  | Reason |
| SignalStatesSync | 32 | Snapshot |  |  | SignalStateRefs, SignalStates |
| StatsSync | 87 | Snapshot | bulk |  | CaptureSeq, StatsJson, WorldInstanceId |
| StorageSnapshot | 17 | Snapshot | bulk |  | CaptureSeq, StorageSnapshot, WorldInstanceId |
| Tainted | 56 | Control |  |  | Reason |
| TerrainProbe | 117 | Snapshot | bulk |  | TerrainProbe |
| TimeSync | 8 | Snapshot | collapse |  | ExpensesInflation, ForceClock, ForcedPause, LightingHold, LightingHour, PlayerName, TimeScale, WorldInstanceId, WorldSeq, WorldTime |
| TransferStart | 80 | Control | bypass pump |  | ChunkCount, MissingOnly, SaveFilename, SaveHash, SaveSize, TransferId, WorldSeq |
| VehicleAttach | 14 | World |  |  | Vehicle, VehicleAttach |
| VehicleDepotMembership | 16 | World |  |  | DepotMembershipAdded, DepotRef, VehicleId |
| VehicleFleet | 42 | Snapshot | bulk |  | VehicleEnabledFlags, VehicleIds, VehicleInversedFlags, VehicleTaskIndexes, VehicleWaitingFlags, VehicleWreckedFlags |
| VehicleLifecycle | 13 | World |  |  | Vehicle, VehicleRemoved |
| VehiclePositions | 15 | Snapshot | bulk collapse legacy |  |  |
| VehiclePositionsV2 | 97 | Control | bulk legacy |  |  |
| VehicleStatsSync | 53 | Snapshot | bulk |  | CaptureSeq, StationStats, VehicleStats, WorldInstanceId |
| VehicleTaskState | 52 | Snapshot | bulk |  | CaptureSeq, VehicleTaskStates, WorldInstanceId |
| VersionMismatch | 81 | Control |  |  | BuildId, GameVersion, ProtocolVersion |
| VersionSync | 57 | Snapshot | bulk |  | SnapshotKeys, SnapshotRoutes, VersionKeys, VersionValues |
| WorldStateSync | 90 | Snapshot | bulk |  | CaptureSeq, StatsJson, WorldInstanceId |

## В обе стороны (21)

| Тип | № | Полоса | Флаги | Право | Поля |
|---|---|---|---|---|---|
| BuildGhostSync | 55 | Ephemeral | collapse/actor |  | ActorPlayerId, AssetId, AssetName, Bridges, BuildPrice, Extra, FootprintD, FootprintW, GhostCenterX, GhostCenterY, GhostCenterZ, GhostJsonBatch, GhostSizeX, GhostSizeZ, GhostValid, PlacementIllegal, PlayerName, PreviewId, PreviewSeq, PreviewStage, Rotation, TrackKind, TrackSegments |
| CameraPosition | 107 | Ephemeral | collapse/actor |  | ActionX, ActionY, ActionZ, ActorPlayerId, CameraDistance, JoinAttemptId, PlayerName |
| Chat | 63 | Ephemeral |  |  | ActorPlayerId, ChatLocalId, ChatText, PlayerName |
| ConveyorFlipIntent | 40 | World | cmd | Tracks | FlipStates |
| CursorPosition | 9 | Ephemeral | collapse/actor legacy |  |  |
| DemolishConfirmed | 12 | World | cmd | Demolish | Obstacles, OperationId |
| LabResearchIntent | 36 | World | cmd | Research | LabRef, ResearchId |
| LogShare | 121 | Ephemeral |  |  | LogFrom, LogText |
| LookHere | 65 | Ephemeral |  |  | ActionX, ActionY, ActionZ, ActorPlayerId, PlayerName |
| Ping | 59 | Control | collapse |  | CursorSeq, RttMs, WorldTime |
| PlayerLeaving | 67 | World |  |  | ActorPlayerId, JoinAttemptId, PlayerName |
| RailElectrificationIntent | 39 | World | cmd | Electrification | ElectrificationMode, RailRefs |
| RegionUnlockIntent | 37 | World | cmd | RegionLicense | CompanyGuid, CompanyId, RegionId |
| SignalSyncMsg | 31 | World | cmd | Tracks | SignalAssetId, SignalConnection, SignalRemoved |
| StorageItemIntent | 76 | World | cmd | Buildings | AssetId, CargoItemId, Refitable, Rotation, X, Y, Z |
| TNTIntent | 41 | World | cmd | Demolish | BuildPrice, Money, Obstacles, ResearchId, X, Y, Z |
| TerrainEditIntent | 38 | World | cmd | Terrain | BuildPrice, CompanyId, FlattenTargets, WorldSeq |
| TrackBuildConfirmed | 11 | World | cmd | Tracks | Bridges, BuildPrice, CompanyId, FlattenTargets, OperationId, ParentLinks, RemovedSegments, TrackKind, TrackSegments |
| TransferAbort | 103 | Control | bypass pump |  | TransferId |
| VehicleSetEnabledIntent | 44 | World | cmd | Vehicles | DepotRef, VehicleEnabled, VehicleId, VehicleOrder, VehicleOrderValue |
| WireSyncMsg | 33 | World | cmd | Electrification | WireA, WireB |

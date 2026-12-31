namespace VoxelTycoonMP.Net;

// Одно плоское сообщение на все типы: какие поля заполнены, определяет Type. Поля сгруппированы по
// подсистемам; пометка «задают» — типы, в инициализаторах которых поле встречается (поле может
// дозаполняться и позже; поля конверта проставляет конвейер команд). Некоторые поля исторически
// переиспользуются не по имени — это видно по пометке (VehicleEnabled у устройств, BuildPrice как
// радиус TNT, ChunkIndex/ChunkCount как хеш и счётчик зданий в BuildingFleet и т.п.).
// Порядок полей = порядок в JSON. Type обязан оставаться ПЕРВЫМ: тип достают из текста поиском
// первого "Type": (NetSession.Send, HostPeerRegistry) — вложенный объект с таким же полем,
// окажись он раньше, подменил бы тип.
// Значения по умолчанию в JSON не пишутся (MpJson.CompactResolver) — инициализатор поля менять
// только вместе с README_DEV, инвариант 6.
public class NetMessage
{
	// ── Конверт: тип, версия, мир, адресация операции ──

	public MsgType Type;

	public int ProtocolVersion;

	public string BuildId;

	// задают: Hello, VersionMismatch, JoinStatus, SaveOffer
	public string GameVersion;

	public string WorldInstanceId;

	public string JoinNonce;

	public string JoinAttemptId;

	public int ActorPlayerId;

	public int PlayerId;

	public long OperationId;

	public long OpSeq;

	public long WorldSeq;

	/// <summary>порядок в полосе World (глобальный счётчик хоста).
	/// 0 = кадр не из полосы World. Клиент проверяет строгую монотонность —
	/// нарушение = ORDER-GAP (детектор регрессий транспорта).</summary>
	public long? WLSeq;

	public long CaptureSeq;

	public byte CompanyId;

	public string CompanyGuid;

	// Reason (string, свободный текст — TAINT-кики и служебные сообщения) НЕ путать с
	// RejectReason (int-код из RejectReasonCodes для OperationResult-аков)
	public string Reason;

	public int RequestId;

	// ── Исход команды, версии объектов, зависимости (OperationResult / OperationSummary / VersionSync / Dependency*) ──

	// задают: OperationResult
	public int ResultCode;

	// 0 = «отказа нет» (ак Applied) — коды начинаются с 1
	// задают: OperationResult
	public int RejectReason;

	public string[] ExpectedKeys;

	public long[] ExpectedVersions;

	// задают: VersionSync
	public string[] VersionKeys;

	// задают: VersionSync
	public ulong[] VersionValues;

	// задают: VersionSync
	public string[] SnapshotKeys;

	// задают: VersionSync
	public RouteDto[] SnapshotRoutes;

	// задают: VersionSync
	public VehicleDto[] SnapshotVehicles;

	// задают: OperationSummary
	public long[] SummaryOpSeqs;

	// задают: OperationSummary
	public byte[] SummaryOutcomes;

	// задают: OperationSummary
	public long[] SummaryWorldSeqs;

	// задают: DependencyQuery, DependencyStatus
	public string[] DependencyKeys;

	// задают: DependencyStatus
	public byte[] DependencyStatuses;

	// задают: DependencyStatus
	public long[] DependencyWorldSeqs;

	// ── Вход в игру и передача сейва ──

	// общее поле: задают 8 типов сообщений
	public string PlayerName;

	// задают: CompanyAssignment, Hello
	public string PlayerIdentityGuid;

	// задают: Hello
	public ulong SteamId;

	// задают: Hello
	public string SteamAuthTicket;

	// задают: Hello
	public string ClientSaveHash;

	// задают: Hello; водяной знак релизной копии (шаг 4 защиты), см. VoxelTycoonMP.Net.ReleaseWatermark
	public string ReleaseWatermark;

	// задают: Hello; SHA-256 собственного файла клиента (anti-tamper), хост сверяет со своим зашитым хэшем
	public string AssemblyHash;

	// задают: HostSaveFileOffer, SaveMatched, SaveOffer, SaveRequest, TransferStart
	public string SaveFilename;

	// задают: HostSaveFileOffer, SaveOffer
	public string SaveDisplayName;

	// задают: HostSaveFileOffer, SaveOffer, TransferStart
	public long SaveSize;

	// задают: HostSaveFileOffer, SaveOffer, TransferStart
	public string SaveHash;

	// задают: Hello; у гостя есть часть мира от прошлого скачивания
	public bool HasWorldPieces;

	// задают: SaveOffer; список кусков мира (WorldBlocks), только если гость сказал HasWorldPieces
	public string WorldIndex;

	// задают: SaveOffer; образцы земли и число построек хоста (WorldCheck) для сверки после загрузки
	public string WorldCheck;

	// задают: SaveRequest; какие куски из списка уже есть
	public string HeldBlocks;

	// задают: TransferStart; передаются только недостающие куски
	public bool MissingOnly;

	// задают: BuildingFleet, HostSaveFileOffer, SaveOffer
	public bool SaveCompressed;

	// задают: SaveOffer
	public long CompressedSize;

	// задают: BuildingFleet, BuildingResyncRequest
	public int ChunkIndex;

	// задают: BuildingFleet, TransferStart
	public int ChunkCount;

	public string ChunkDataBase64;

	// задают: TransferAbort, TransferStart
	public int TransferId;

	// задают: HostSaveResult
	public bool SaveOk;

	// задают: HostSaveResult — подтверждённое имя файла ПОСЛЕ сохранения хостом (итог операции,
	// а не вторая копия; отдельное от SaveFilename — оффер/запрос до сохранения)
	public string SaveConfirmedFilename;

	// задают: FilterIntent, SaveRequestFromClient, HostSaveResult (эхо: сохранение
	// запрошено ради копии; клиент по нему запускает ожидание оффера)
	public bool SaveFreshCopy;

	// задают: HostSaveFileOffer
	public bool SaveIsExport;

	// задают: CompanyAssignment, CompanySnapshot
	public string CompaniesJson;

	// задают: CompanyAssignment
	public string AssignedCompanyGuid;

	// ── Игроки, права и правила партии ──

	// задают: PlayersSync
	public int[] PlayerIds;

	// задают: PlayersSync
	public string[] PlayerNames;

	// задают: PlayersSync
	public string[] PlayerColors;

	public string[] PlayerAttempts;

	// задают: PlayersSync
	public int[] PlayerPings;

	// задают: PlayersSync
	public byte[] PlayerStates;

	// задают: PlayersSync
	public string[] PlayerIdentityGuids;

	// задают: LogShare
	public string LogText;

	// задают: LogShare
	public string LogFrom;

	// задают: Ping
	public int RttMs;

	// задают: PartyRules, PermissionSync
	public bool PermBuildings = true;

	// задают: PartyRules, PermissionSync
	public bool PermTracks = true;

	// задают: PartyRules, PermissionSync
	public bool PermDemolish = true;

	// задают: PartyRules, PermissionSync
	public bool PermVehicles = true;

	// отдельные от Buildings/Tracks права (терраформинг / электрификация+провода)
	// задают: PartyRules, PermissionSync
	public bool PermTerrain = true;

	// задают: PartyRules, PermissionSync
	public bool PermElectrification;

	// задают: PartyRules, PermissionSync
	public bool PermResearch;

	// задают: PartyRules, PermissionSync
	public bool PermRegionLicense;

	// задают: PartyRules, PermissionSync
	public bool PermFinance;

	// режимы владения (off по умолчанию — старые клиенты не пострадают)
	// задают: PartyRules, PermissionSync
	public bool PermOwnCompanyOnly;

	// задают: PartyRules, PermissionSync
	public bool PermPersonalAuthorship;

	// задают: PermissionSync
	public int RulesRevision;

	// задают: PartyRules
	public int AutosaveMinutes;

	// задают: PartyRules
	public bool AcceptSaveRequests;

	// задают: PartyRules
	public string Mode;

	// задают: PartyRules
	public string SavedAtUtc;

	public string MigrationTargetMode;

	// ── Время, деньги, статистика, летопись ──

	// задают: TimeSync
	public float TimeScale;

	// задают: TimeSync
	public bool ForcedPause;

	// задают: Ping, TimeSync
	public double WorldTime;

	// задают: TimeSync
	public bool ForceClock;

	// задают: TimeSync
	public double ExpensesInflation;

	// задают: TimeSync (обновление 25.12: динамическое время суток LightingManager)
	public float LightingHour = -1f;

	public bool LightingHold;

	// задают: MoneySync
	public double Money;

	// задают: MoneySync
	public int LoanCount = -1;

	// задают: StatsSync, WorldStateSync
	public string StatsJson;

	// задают: StatsRequest
	public StatsRequestScope StatsScope;

	// задают: StatsRequest
	public int StatsTargetId;

	// задают: HqUpgradeIntent
	public byte HqCompanyId;

	// Летопись: ChronicleEvent.Reason = json одного события;
	// ChronicleSnapshot.Reason = json-массив снимка новичку
	// задают: ChronicleEvent, ChronicleSnapshot

	// ── Постройка: здания, пути, сигналы, провода ──

	// общее поле: задают 10 типов сообщений
	public int AssetId;

	// общее поле: задают 10 типов сообщений
	public int X;

	// общее поле: задают 10 типов сообщений
	public int Y;

	// общее поле: задают 10 типов сообщений
	public int Z;

	// общее поле: задают 10 типов сообщений
	public int Rotation;

	// задают: BuildGhostSync, LoanIntent, TNTIntent, TerrainEditIntent, TrackBuildConfirmed
	public double BuildPrice;

	// задают: BuildConfirmed, TerrainEditIntent, TrackBuildConfirmed
	public int[] FlattenTargets;

	// задают: BuildConfirmed, DemolishConfirmed
	public BuildingRefDto[] Obstacles;

	// задают: BuildConfirmed, BuildGhostSync
	public BuildingExtraDto Extra;

	// задают: BuildingFleet, BuildingResyncRequest
	public string[] BuildingRefs;

	// задают: BuildGhostSync, TrackBuildConfirmed
	public TrackKind TrackKind;

	// задают: BuildGhostSync, TrackBuildConfirmed
	public TrackSegmentDto[] TrackSegments;

	// задают: TrackBuildConfirmed
	public TrackSegmentDto[] RemovedSegments;

	// задают: BuildGhostSync, TrackBuildConfirmed
	public BridgeSegmentDto[] Bridges;

	// задают: TrackBuildConfirmed
	public ParentLinkDto[] ParentLinks;

	// задают: DeviceSwapIntent, SignalSyncMsg
	public TrackRefDto SignalConnection;

	// задают: SignalSyncMsg
	public int SignalAssetId;

	// задают: SignalSyncMsg
	public bool SignalRemoved;

	// задают: SignalStatesSync
	public TrackRefDto[] SignalStateRefs;

	// задают: SignalStatesSync
	public byte[] SignalStates;

	// задают: WireSyncMsg
	public BuildingRefDto[] WireA;

	// задают: WireSyncMsg
	public BuildingRefDto[] WireB;

	// задают: RailElectrificationIntent
	public BuildingRefDto RailRef;

	// пакет электрификации: всё выделение одним сообщением (RailRef — записи журнала
	// до пакетирования)
	// задают: RailElectrificationIntent
	public BuildingRefDto[] RailRefs;

	// задают: RailElectrificationIntent
	public int ElectrificationMode;

	// задают: ConveyorFlipIntent
	public FlipStateDto[] FlipStates;

	// ── Снос с анализом последствий (Removal*) ──

	// задают: RemovalCancel, RemovalConfirm, RemovalPlan
	public int PlanId;

	// задают: RemovalAnalysisRequest, RemovalPlan
	public byte RemovalKind;

	// задают: RemovalAnalysisRequest, RemovalPlan
	public string PayloadJson;

	// задают: RemovalPlan
	public string ReportJson;

	// задают: RemovalPlan
	public bool AutoApplied;

	// ── Присутствие: превью построек, курсор, камера, чат ──

	// задают: BuildGhostSync
	public float GhostCenterX;

	// задают: BuildGhostSync
	public float GhostCenterY;

	// задают: BuildGhostSync
	public float GhostCenterZ;

	// задают: BuildGhostSync
	public float GhostSizeX;

	// задают: BuildGhostSync
	public float GhostSizeZ;

	// задают: BuildGhostSync
	public bool GhostValid;

	// задают: BuildGhostSync
	public int PreviewId;

	// задают: BuildGhostSync
	public int PreviewSeq;

	// задают: BuildGhostSync
	public byte PreviewStage;

	// задают: BuildGhostSync
	public int FootprintW;

	// задают: BuildGhostSync
	public int FootprintD;

	// задают: BuildGhostSync
	public string AssetName;

	// задают: BuildGhostSync
	public bool PlacementIllegal;

	// задают: BuildGhostSync
	public string[] GhostJsonBatch;

	// задают: Ping
	public int CursorSeq;

	// задают: CameraPosition, LookHere
	public float ActionX;

	// задают: CameraPosition, LookHere
	public float ActionY;

	// задают: CameraPosition, LookHere
	public float ActionZ;

	// CameraPosition: дистанция камеры (зум, игровые границы 5..400, дефолт 150) —
	// хост масштабирует радиус интерес-зоны потока позиций (прото 30)
	public float CameraDistance;

	// задают: Chat
	public string ChatText;

	// задают: Chat, ChatRejected
	public int ChatLocalId;

	// ── Транспорт и маршруты ──

	// задают: VehicleAttach, VehicleEditIntent, VehicleLifecycle, VehiclePurchaseIntent
	public VehicleDto Vehicle;

	// задают: VehicleLifecycle
	public bool VehicleRemoved;

	public VehiclePositionDto VehiclePosition;

	// задают: VehicleAttach
	public bool VehicleAttach;

	public VehiclePositionDto[] VehiclePositions;

	// задают: ProductionResyncRequest, RouteUnlinkIntent, VehicleDepotMembership, VehiclePurchaseIntent, VehicleSetEnabledIntent,
	// VehicleTowIntent, VehicleUnitStorageIntent
	public int VehicleId;

	// задают: VehicleFleet, VehicleResyncRequest
	public int[] VehicleIds;

	// задают: VehicleUnitStorageIntent — номер вагона в vehicle.Units
	public int UnitIndex;

	// задают: DeviceEnabledIntent, MineEnabledIntent, VehicleSetEnabledIntent
	public bool VehicleEnabled;

	// задают: VehicleFleet
	public bool[] VehicleEnabledFlags;

	// задают: VehicleFleet
	public int[] VehicleTaskIndexes;

	// задают: VehicleFleet
	public bool[] VehicleWreckedFlags;

	// задают: VehicleFleet
	public bool[] VehicleWaitingFlags;

	// задают: VehicleFleet
	public bool[] VehicleInversedFlags;

	// задают: VehicleDepotMembership, VehiclePurchaseIntent, VehicleSetEnabledIntent, VehicleTowIntent
	public BuildingRefDto DepotRef;

	// задают: VehicleDepotMembership
	public bool DepotMembershipAdded;

	// задают: VehicleSetEnabledIntent — приказ машине вместо пуска и остановки
	public VehicleOrder VehicleOrder;

	// задают: VehicleSetEnabledIntent
	public byte VehicleOrderValue;

	// задают: RouteEditIntent, RouteSyncMsg
	public RouteDto Route;

	// задают: VehicleTaskState
	public VehicleTaskStateDto[] VehicleTaskStates;

	// задают: VehicleStatsSync
	public VehicleStatsDto[] VehicleStats;

	// задают: VehicleStatsSync
	public StationStatsDto[] StationStats;

	// задают: ReplacementSettingsIntent, ReplacementSettingsSync
	public float ReplacementMoneyThreshold;

	// задают: ReplacementSettingsIntent, ReplacementSettingsSync
	public byte ReplacementVehicleType;

	// задают: ReplacementSettingsIntent, ReplacementSettingsSync
	public float ReplacementWearThreshold;

	// задают: ReplacementSettingsIntent, ReplacementSettingsSync
	public bool ReplacementWearToggled;

	// ── Производство, склады, конвейеры ──

	// задают: StorageSnapshot
	public StorageEntryDto[] StorageSnapshot;

	// задают: DeviceStatesSync
	public DeviceStateDto[] DeviceStates;

	// задают: StorageItemIntent
	public bool Refitable;

	// задают: StorageLinkIntent
	public int SourceNodeId;

	// задают: StorageLinkIntent
	public int TargetNodeId;

	// задают: StorageLinkIntent
	public bool LinkEnabled;

	// задают: ConveyorCargoDespawned, ConveyorCargoSpawned
	public int CargoSeqId;

	// задают: ConveyorCargoSpawned, FilterIntent, StorageItemIntent
	public int CargoItemId;

	// задают: ConveyorCargoSpawned, DeviceSwapIntent
	public TrackRefDto CargoConnection;

	// задают: ConveyorCargoSpawned
	public float CargoPosition;

	// задают: ConveyorCargoCensus
	public int CargoCount;

	// задают: ConveyorCargoDespawned, ConveyorCargoSpawned, ConveyorSegmentSnapshot
	public long CargoRev;

	// задают: ConveyorCargoDespawned, ConveyorSegmentSnapshot
	public string CargoSegmentKey;

	// задают: ConveyorCargoBatch, ConveyorSegmentSnapshot
	public int[] CargoBatchSeqIds;

	// задают: ConveyorCargoBatch, ConveyorSegmentSnapshot
	public int[] CargoBatchItemIds;

	// задают: ConveyorCargoBatch, ConveyorSegmentSnapshot
	public TrackRefDto[] CargoBatchConnections;

	// задают: ConveyorCargoBatch, ConveyorSegmentSnapshot
	public float[] CargoBatchPositions;

	// задают: ConveyorCargoBatch
	public long[] CargoBatchRevs;

	// задают: ConveyorCargoBatch
	public string[] CargoBatchKeys;

	// задают: ConveyorCargoBatch
	public int[] CargoBatchDespawnIds;

	// задают: ConveyorCargoBatch
	public string[] CargoBatchDespawnKeys;

	// задают: ConveyorCargoBatch
	public long[] CargoBatchDespawnRevs;

	// задают: ConveyorSegmentSnapshot
	public int SnapshotId;

	// задают: ConveyorSegmentSnapshot
	public int PartIndex;

	// задают: ConveyorSegmentSnapshot
	public bool IsFinal;

	// задают: ConveyorSegments
	public string[] SegmentKeys;

	// задают: ConveyorSegments
	public long[] SegmentRevs;

	// задают: ConveyorResyncRequest
	public bool CargoLegacyResync;

	// ── Города, наука, регионы ──

	// задают: CityBuildingBuilt, CityFundIntent, CityTrackBuilt
	public int CityId;

	public int CityPopulation;

	public float CityDemandSatisfaction;

	public float CityPassengerSatisfaction;

	// задают: CitySync
	public int[] CityIds;

	// задают: CitySync
	public int[] CityPopulations;

	// задают: CitySync
	public float[] CityDemandSatisfactions;

	// задают: CitySync
	public float[] CityPassengerSatisfactions;

	// задают: CitySync; координаты городов хоста — клиент сопоставляет ими свои города (номера у сторон расходятся)
	public int[] CityXs;

	// задают: CitySync
	public int[] CityZs;

	// задают: CityTrackBuilt
	public TrackSegmentDto CityTrack;

	// задают: CityFundIntent
	public int DemandItemId;

	// задают: DeviceRecipeIntent, LabResearchIntent, LoanIntent, ResearchDone
	public int ResearchId;

	// задают: CompanyResearchSync
	public string ResearchProgressJson;

	// задают: CompanyResearchSync (лицензии регионов по компаниям: в сейве они едут только в расширении,
	// и клиент, не прочитавший его, оставался с пустыми)
	public string RegionsJson;

	// задают: AuthorshipSync (записи реестра авторства; AuthorshipFull — заменить набор целиком)
	public string AuthorshipJson;

	public bool AuthorshipFull;

	// задают: DepositSlotIntent
	public int DepositSlotDepositId;

	// задают: CompanyResearchSync (покупки мест на месторождениях: DepositClaims)
	public string DepositSlotsJson;

	// задают: ContractSync (снимок реестра контрактов)
	public string ContractsJson;

	// задают: BuildingFleet (отпечатки состояния мода для сверки: lic/dep/ctr/aut/ends)
	public string StateFingerprint;

	// задают: StateHealRequest (группы данных, которые клиент просит прислать заново: lic,dep,ctr,aut)
	// и BuildingZones/BuildingZonesRequest (вид LinkKind: sig,wire,own,rte; null — сверка построек)
	public string StateHealGroups;

	// задают: BuildingFleet (сердцебиение: корень зон), BuildingZones/BuildingZonesRequest (сверка по зонам)
	public long ZoneRoot;

	public int ZoneMode;

	public int[] ZoneKeys;

	public long[] ZoneSums;

	public int[] ZoneCounts;

	// задают: TerrainProbe (контрольные клетки рельефа: x, z, высота, цвет верхнего вокселя; по 4 числа)
	// и TerrainTrimFailed (ZoneCounts[0] = число расхождений, ZoneCounts[1] = проверено клеток)
	public int[] TerrainProbe;

	// задаёт: SaveOffer (манифест модов мира хоста: «game=<версия>» и «ключ|название|отпечаток»)
	public string[] ModManifest;

	// задаёт: ModStateSync (состояние модов с кодом: ключи паков и данные Mod.Write в base64)
	public string[] ModStateKeys;

	public string[] ModStateData;

	// задаёт: ModFieldSync (поля модов с кодом: пак, пути «M0.поле…» и значения)
	public string ModFieldPack;

	public string[] ModFieldPaths;

	public string[] ModFieldValues;

	// задают: ContractIntent (1 подписать, 2 расторгнуть, 3 продлить)
	public int ContractAction;

	public int ContractId;

	public int ContractItemId;

	public string ContractCustomerGuid;

	// задают: RenameIntent, Renamed — постройка (станция, депо или лаборатория) и её новое имя
	public BuildingRefDto RenameBuilding;

	public string RenameName;

	// компания автора действия (GUID): по ней краш-реплей узнаёт актора — реестр пиров
	// во время реплея пуст. Живому хосту поле не нужно: актор взят из потока операций
	public string ContractActorGuid;

	// задают: LabResearchIntent
	public BuildingRefDto LabRef;

	// задают: RegionUnlockIntent
	public int RegionId;
}

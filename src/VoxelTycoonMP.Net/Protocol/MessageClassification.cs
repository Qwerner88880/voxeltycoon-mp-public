using System;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

/// <summary>Сводная классификация сообщений — ЕДИНЫЙ источник вместо пяти ручных
/// реестров (IsCommandType / IsBulkType / схлопывание replay / bypass-список /
/// pump-флоу). Прежняя рассинхронизация реестров ловилась только аудитами:
/// CameraPosition не попала в схлопывание и годами не замечалась;
/// магические числа {9,8,15,55,59} ломались бы перестановкой енума.
/// Полнота таблицы проверяется static-ctor'ом (громкий Error при пропуске)
/// и enforcement-тестом patchtest (красный на новой сборке).</summary>
public enum MsgClassFlags
{
	None = 0,

	/// <summary>Командный тип: оборачивается конвейером (OpSeq, дедуп OperationStreams,
	/// леджер, OpJournal). Нет флага — сообщение применяется напрямую.</summary>
	Command = 1,

	/// <summary>Bulk: периодический стрим, кладётся в low-очередь (не глушит контрольные кадры).</summary>
	Bulk = 2,

	/// <summary>Схлопывание в join-replay: в бэклоге оставляется только последнее вхождение.</summary>
	ReplayCollapsible = 4,

	/// <summary>Ключ коллапса = тип + ActorPlayerId (сообщения разных игроков не смешиваются).
	/// Имеет смысл только вместе с ReplayCollapsible.</summary>
	CollapsePerActor = 8,

	/// <summary>Всегда в обход join-replay парковки (критично для джойна: аборт передачи,
	/// назначение компании и т.п. обязаны дойти до не-Ready пира немедленно).</summary>
	ReplayBypass = 16,

	/// <summary>Разбирает SaveSync-pump (не диспетчер Handle()); в RouteDuringJoinWindow
	/// идёт напрямую, без парковки к loading-пирам.</summary>
	PumpFlow = 32,

	/// <summary>Легаси-тип без обработчика (диспетчер молча пропускает). Хранится для
	/// истории/wire-совместимости; новые типы с этим флагом не заводить.</summary>
	LegacyDead = 64,

	/// <summary>полоса World — подтверждения мира и ack. Строгий порядок
	/// (WLSeq), никогда не дропаются и не схлопываются. В outbox — приоритетная
	/// очередь (вместе с Control); Snapshot/Ephemeral — низкая с квотой.</summary>
	WorldOrdered = 128,

	/// <summary>полоса Ephemeral — курсор/камера/превью/чат. Порядок любой,
	/// схлопывание по актору; в низкой очереди со Snapshot.</summary>
	Ephemeral = 512
}

/// <summary>полоса доставки хост→клиент. Порядок гарантируется только
/// ВНУТРИ World; между полосами — приоритет (Control/World выше) и правила
/// применения (снимки не трогают сущность, подтверждённую новее).</summary>
public enum MsgLane
{
	/// <summary>Сессия/джойн/квитанции входа. Выше World по приоритету.</summary>
	Control = 0,

	/// <summary>Подтверждения мира + ack. Строгий порядок.</summary>
	World = 1,

	/// <summary>Перезаписываемые снимки состояния. Квота справедливости.</summary>
	Snapshot = 2,

	/// <summary>Курсоры/камера/превью/чат. Схлопывание по актору.</summary>
	Ephemeral = 3
}

/// <summary>Право, которым гейтится команда на хосте (для ревалидации отложенных
/// операций при смене прав — Permissions.Revision). None = правовой гейт иной
/// (владение/деньги) или отсутствует.</summary>
public enum MsgRequiredPermission
{
	None,
	Buildings,
	Tracks,
	Demolish,
	Vehicles,
	Terrain,
	Electrification,
	// наука и лицензии — свои права, не «транспорт»/«здания» (отзыв машин
	// запрещал исследование — нелепость)
	Research,
	RegionLicense,
	Finance
}

/// <summary>Кто вправе ПРИСЛАТЬ сообщение. Диспетчер отбрасывает сообщение, пришедшее
/// не с той стороны, до вызова обработчика — обработчику не нужно проверять роль самому.</summary>
public enum MsgDirection
{
	/// <summary>Нет записи в таблице: мусорный/вне диапазона номер типа (таблица полна
	/// для всех членов енума — см. static-ctor и MSGCLASS). Не вправе прислать ни одна
	/// сторона: AcceptedBy — false, гейт направления отбрасывает.</summary>
	None = -1,

	/// <summary>Клиент → хост: интенты, запросы. Клиент, получив такое, отбрасывает.</summary>
	ToHost,

	/// <summary>Хост → клиент: подтверждения, снимки, служебные. Хост, получив такое, отбрасывает.</summary>
	ToClient,

	/// <summary>В обе стороны одним типом: команда клиента и она же как подтверждение хоста
	/// всем (пути, снос, сигналы…), либо ретрансляция через хост (курсор, чат).</summary>
	Both
}

public sealed class MsgClassEntry
{
	public MsgDirection Direction;
	public MsgClassFlags Flags;
	public MsgRequiredPermission Permission;
}

public static class MessageClassification
{
	// ЕДИНАЯ ТАБЛИЦА: каждый MsgType обязан иметь запись — направление обязательно,
	// флаги и право по необходимости. Читается как справочник протокола:
	// кто шлёт (Direction), как доставляется (Flags -> LaneOf), каким правом гейтится.
	// Тест MessageClassificationTests + static-ctor проверяют полноту.
	private static readonly Dictionary<MsgType, MsgClassEntry> Table = BuildTable();

	private static MsgClassEntry F(MsgDirection direction, MsgClassFlags flags = MsgClassFlags.None,
		MsgRequiredPermission perm = MsgRequiredPermission.None)
	{
		return new MsgClassEntry { Direction = direction, Flags = flags, Permission = perm };
	}

	private static Dictionary<MsgType, MsgClassEntry> BuildTable()
	{
		var t = new Dictionary<MsgType, MsgClassEntry>
		{
			// ── pump-флоу SaveSync (джойн/передача сейва) ──
			[MsgType.Hello] = F(MsgDirection.ToHost, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.SaveOffer] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.SaveRequest] = F(MsgDirection.ToHost, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.SaveChunk] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass | MsgClassFlags.Bulk),
			[MsgType.NoSaveAvailable] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			// хост гостю до отправки мира: ждите ответа / очередь / готовлю мир
			[MsgType.JoinStatus] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.SaveMatched] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.TransferStart] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			// Both: хост уведомляет об обрыве доставки чанка (NotifyTransferAborted), клиент —
			// об отказе от приёма (переполнение очереди, AbortTransferOnOverflow) — без этого
			// хост выталкивал бы весь сейв в соединение, которое клиент уже не читает
			[MsgType.TransferAbort] = F(MsgDirection.Both, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.HostSaveResult] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),
			[MsgType.HostSaveFileOffer] = F(MsgDirection.ToClient, MsgClassFlags.PumpFlow | MsgClassFlags.ReplayBypass),

			// ── bypass-replay, но диспетчер/джойн-логика ──
			[MsgType.CompanyAssignment] = F(MsgDirection.ToClient, MsgClassFlags.ReplayBypass | MsgClassFlags.WorldOrdered),

			// ── коллапсируемые в replay (последнее вхождение) ──
			[MsgType.TimeSync] = F(MsgDirection.ToClient, MsgClassFlags.ReplayCollapsible),
			// JSON-путь курсоров удалён: живой отправитель — бинарный kind 7 (CursorSync.SendMine),
			// хендлера нет, диспетчер молча пропускает. Полоса/коллапс сохранены — тип остаётся
			// эталоном Ephemeral + collapse-per-actor для тестов (LANE, replay-collapse)
			[MsgType.CursorPosition] = F(MsgDirection.Both,
				MsgClassFlags.LegacyDead | MsgClassFlags.ReplayCollapsible | MsgClassFlags.CollapsePerActor
				| MsgClassFlags.Ephemeral),
			// камера не коллапсировалась с самого появления — 1/с на игрока
			// копились в бэклоге джойна целиком
			[MsgType.CameraPosition] = F(MsgDirection.Both,
			MsgClassFlags.ReplayCollapsible | MsgClassFlags.CollapsePerActor | MsgClassFlags.Ephemeral),
			// JSON-путь позиций машин удалён: живой отправитель — бинарные kind 4/5
			// (BroadcastPositionBinary → PositionInbox/PositionBinInbox), хендлера нет,
			// диспетчер молча пропускает. Полоса/коллапс сохранены — тип остаётся
			// эталоном Bulk + replay-collapse для тестов (LANE, replay-collapse)
			[MsgType.VehiclePositions] = F(MsgDirection.ToClient,
			MsgClassFlags.LegacyDead | MsgClassFlags.ReplayCollapsible | MsgClassFlags.Bulk),
			[MsgType.BuildGhostSync] = F(MsgDirection.Both,
			MsgClassFlags.ReplayCollapsible | MsgClassFlags.CollapsePerActor | MsgClassFlags.Ephemeral),
			[MsgType.Ping] = F(MsgDirection.Both, MsgClassFlags.ReplayCollapsible),

			// ── командные типы (конвейер OpSeq/леджер/журнал) ──
			[MsgType.BuildIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.TrackBuildConfirmed] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Tracks),
			[MsgType.DemolishConfirmed] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Demolish),
			[MsgType.VehiclePurchaseIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			[MsgType.VehicleEditIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			[MsgType.RouteEditIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			[MsgType.RouteUnlinkIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			[MsgType.LabResearchIntent] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Research),
			[MsgType.RegionUnlockIntent] = F(MsgDirection.Both, MsgClassFlags.Command | MsgClassFlags.WorldOrdered,
			MsgRequiredPermission.RegionLicense),
			[MsgType.TerrainEditIntent] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Terrain),
			[MsgType.RailElectrificationIntent] = F(MsgDirection.Both, MsgClassFlags.Command | MsgClassFlags.WorldOrdered,
			MsgRequiredPermission.Electrification),
			[MsgType.ConveyorFlipIntent] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Tracks),
			[MsgType.TNTIntent] = F(MsgDirection.Both, MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Demolish),
			[MsgType.VehicleSetEnabledIntent] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Vehicles),
			[MsgType.DeviceRecipeIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.DeviceEnabledIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.DeviceSwapIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.FilterIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.MineEnabledIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.StorageItemIntent] = F(MsgDirection.Both,
			MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Buildings),
			[MsgType.RemovalAnalysisRequest] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Demolish),
			[MsgType.RemovalConfirm] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Demolish),
			// отмена своего плана сноса должна проходить и после отзыва права
			[MsgType.RemovalCancel] = F(MsgDirection.ToHost, MsgClassFlags.Command),
			[MsgType.RemovalStatusRequest] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Demolish),
			[MsgType.VehicleTowIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			// переоснащение вагона клиентом: применяется только хостом, клиент получает
			// результат снимком ProductionSync — поэтому ToHost без WorldOrdered
			// (WorldOrdered — полоса доставки хост→клиент, тест MSGDIR это проверяет)
			[MsgType.VehicleUnitStorageIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),
			[MsgType.LoanIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Finance),
			[MsgType.CityFundIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Finance),
			[MsgType.StorageLinkIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.HqUpgradeIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Finance),
			[MsgType.ReplacementSettingsIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Vehicles),

			// ── bulk-стримы состояния ──
			// CitySync/StatsSync/WorldStateSync/PlayersSync — ДЕЛЬТА-каналы
			// (батч изменившегося), коллапс целого сообщения теряет непересекающиеся
			// дельты (поймал sync-audit «disjoint city deltas»). Рост replay-бэклога
			// на длинном входе лечится пер-ключевым коллапсом — осознанно позже;
			// защита от 10000 уже есть (REPLAY-OVERFLOW → disconnect → fresh baseline)
			[MsgType.CitySync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.StatsSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.WorldStateSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.PlayersSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.StorageSnapshot] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.DeviceStatesSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorCargoSpawned] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorCargoDespawned] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorReset] = F(MsgDirection.ToClient, MsgClassFlags.Bulk | MsgClassFlags.WorldOrdered),
			[MsgType.RouteSyncMsg] = F(MsgDirection.ToClient, MsgClassFlags.Bulk | MsgClassFlags.WorldOrdered),
			[MsgType.VehicleFleet] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.BuildingFleet] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorSegments] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorSegmentSnapshot] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.VehicleTaskState] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.VehicleStatsSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.VersionSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorCargoCensus] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ConveyorCargoBatch] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),

			// ── легаси без обработчика (диспетчер молча пропускает) ──
			[MsgType.VehiclePositionsV2] = F(MsgDirection.ToClient, MsgClassFlags.LegacyDead | MsgClassFlags.Bulk),
			[MsgType.CityDemandSync] = F(MsgDirection.ToClient, MsgClassFlags.LegacyDead | MsgClassFlags.Bulk),
			[MsgType.HostSaveRequest] = F(MsgDirection.ToHost, MsgClassFlags.LegacyDead),
			// отправителя нет ни в одной сборке, а сетевой путь хендлера был заведомо
			// мёртв: Begin всегда отказывал «clients_connected» — клиент-отправитель
			// сам является audience (net.HasAudience). Живой путь миграции — UI хоста
			// напрямую (PlayersWindow → ModeMigration.Begin); хендлер удалён,
			// номер 89 зарезервирован протоколом
			[MsgType.ModeMigrationIntent] = F(MsgDirection.ToHost, MsgClassFlags.LegacyDead),

			// ── прочие диспетчеризуемые (подтверждения/запросы/уведомления) ──
			[MsgType.BuildConfirmed] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.MoneySync] = F(MsgDirection.ToClient),
			[MsgType.VehicleLifecycle] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.VehicleAttach] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.VehicleDepotMembership] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.CityBuildingBuilt] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.CityTrackBuilt] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.ResearchDone] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.ClientReady] = F(MsgDirection.ToHost),
			[MsgType.PermissionSync] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			// сигналы/провода — КОМАНДНЫЕ типы (OpSeq-дедуп, журнал, ack; прежде —
			// ручной BeginOp в хендлере, из-за которого отказ однажды не дошёл до игрока,
			// а повтор кадра ставил второй сигнал/провод)
			[MsgType.SignalSyncMsg] = F(MsgDirection.Both,
				MsgClassFlags.Command | MsgClassFlags.WorldOrdered, MsgRequiredPermission.Tracks),
			[MsgType.SignalStatesSync] = F(MsgDirection.ToClient),
			[MsgType.WireSyncMsg] = F(MsgDirection.Both, MsgClassFlags.Command | MsgClassFlags.WorldOrdered,
			MsgRequiredPermission.Electrification),
			[MsgType.VehicleResyncRequest] = F(MsgDirection.ToHost),
			[MsgType.BuildingResyncRequest] = F(MsgDirection.ToHost),
			[MsgType.ConveyorResyncRequest] = F(MsgDirection.ToHost),
			[MsgType.OperationResult] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.Tainted] = F(MsgDirection.ToClient),
			[MsgType.OperationSummary] = F(MsgDirection.ToClient),
			[MsgType.PartyRules] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.SaveRequestFromClient] = F(MsgDirection.ToHost),
			[MsgType.Chat] = F(MsgDirection.Both, MsgClassFlags.Ephemeral),
			[MsgType.ChatRejected] = F(MsgDirection.ToClient, MsgClassFlags.Ephemeral),
			// общий лог: пачка строк журнала Info/Error собеседника (никогда не применяется к миру)
			[MsgType.LogShare] = F(MsgDirection.Both, MsgClassFlags.Ephemeral),
			[MsgType.CompanySnapshot] = F(MsgDirection.ToClient),
			[MsgType.RenameIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Buildings),
			[MsgType.Renamed] = F(MsgDirection.ToClient),
			[MsgType.LookHere] = F(MsgDirection.Both, MsgClassFlags.Ephemeral),
			[MsgType.SessionClosing] = F(MsgDirection.ToClient),
			[MsgType.PlayerLeaving] = F(MsgDirection.Both, MsgClassFlags.WorldOrdered),
			[MsgType.CompanyResearchSync] = F(MsgDirection.ToClient),
			[MsgType.AuthorshipSync] = F(MsgDirection.ToClient),
			[MsgType.DepositSlotIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.RegionLicense),
			[MsgType.ContractSync] = F(MsgDirection.ToClient),
			[MsgType.StateHealRequest] = F(MsgDirection.ToHost),
			[MsgType.BuildingZones] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.BuildingZonesRequest] = F(MsgDirection.ToHost),
			[MsgType.TerrainProbe] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.TerrainTrimFailed] = F(MsgDirection.ToHost),
			[MsgType.ModStateSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ModFieldSync] = F(MsgDirection.ToClient, MsgClassFlags.Bulk),
			[MsgType.ContractIntent] = F(MsgDirection.ToHost, MsgClassFlags.Command, MsgRequiredPermission.Finance),
			[MsgType.ProductionResyncRequest] = F(MsgDirection.ToHost),
			[MsgType.OutcomeQuery] = F(MsgDirection.ToHost),
			[MsgType.VersionMismatch] = F(MsgDirection.ToClient),
			[MsgType.RemovalPlan] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.StatsRequest] = F(MsgDirection.ToHost),
			[MsgType.ReplacementSettingsSync] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered),
			[MsgType.DependencyQuery] = F(MsgDirection.ToHost),
			[MsgType.DependencyStatus] = F(MsgDirection.ToClient),
			[MsgType.ChronicleEvent] = F(MsgDirection.ToClient),
			[MsgType.ChronicleSnapshot] = F(MsgDirection.ToClient),
			[MsgType.AdmissionDenied] = F(MsgDirection.ToClient),
			[MsgType.ActionDenied] = F(MsgDirection.ToClient, MsgClassFlags.WorldOrdered)
		};
		return t;
	}

	static MessageClassification()
	{
		// ГРОМКАЯ проверка полноты при первом касании: новый член MsgType без записи
		// в таблице = Error в лог при старте + красный enforcement-тест
		var missing = new List<string>();
		foreach (MsgType msgType in Enum.GetValues(typeof(MsgType)))
		{
			if (!Table.ContainsKey(msgType))
			{
				missing.Add(msgType.ToString());
			}
		}
		if (missing.Count > 0)
		{
			MpLog.Error(
				$"MESSAGE-CLASSIFICATION: типы без записи в таблице: {string.Join(", ", missing)} — добавь явную классификацию (хоть "
					+ "MsgClassFlags.None)");
		}
	}

	public static IReadOnlyDictionary<MsgType, MsgClassEntry> Entries => Table;

	private static bool Has(MsgType t, MsgClassFlags flag)
	{
		return Table.TryGetValue(t, out var classification) && (classification.Flags & flag) != 0;
	}

	/// <summary>Командный тип (конвейер). Некорректные значения енума — false.</summary>
	public static bool IsCommand(MsgType t)
	{
		return Has(t, MsgClassFlags.Command);
	}

	/// <summary>Bulk-тип (low-очередь).</summary>
	public static bool IsBulk(MsgType t)
	{
		return Has(t, MsgClassFlags.Bulk);
	}

	/// <summary>Всегда мимо join-replay парковки.</summary>
	public static bool BypassesReplay(MsgType t)
	{
		return Has(t, MsgClassFlags.ReplayBypass);
	}

	/// <summary>Pump-флоу SaveSync (RouteDuringJoinWindow отдаёт напрямую).</summary>
	public static bool IsPumpFlow(MsgType t)
	{
		return Has(t, MsgClassFlags.PumpFlow);
	}

	public static bool IsLegacy(MsgType t)
	{
		return Has(t, MsgClassFlags.LegacyDead);
	}

	/// <summary>Коллапс в replay: по численному типу (парсится из json быстрее,
	/// чем десериализация). out perActor — ключ должен включать ActorPlayerId.
	/// Мусорный/вне диапазона номер — false (нет записи в таблице).</summary>
	public static bool IsCollapsible(int typeNumber, out bool perActor)
	{
		// отдельная проверка диапазона не нужна: таблица полна для всех членов
		// енума (static-ctor + MSGCLASS), мусорному номеру просто нет записи —
		// Has вернёт false без бокса (Enum.IsDefined(Type, object) боксил int
		// на каждом кадре дренируемого replay-бэклога)
		var msgType = (MsgType)typeNumber;
		perActor = false;
		if (!Has(msgType, MsgClassFlags.ReplayCollapsible))
		{
			return false;
		}
		perActor = Has(msgType, MsgClassFlags.CollapsePerActor);
		return true;
	}

	/// <summary>полоса доставки. Control — pump-flow/bypass/сессионные;
	/// World — флаг WorldOrdered; Ephemeral — флаг; остальное — Snapshot
	/// (перезаписываемое состояние). Восходящие (ToHost) всегда Control:
	/// полоса — понятие доставки хост→клиент, восходящие упорядочивает
	/// командный конвейер; Snapshot демотил бы команду клиента в low-очередь.</summary>
	public static MsgLane LaneOf(MsgType t)
	{
		if (!Table.TryGetValue(t, out var classification))
		{
			return MsgLane.Control;
		}
		// полоса — понятие доставки хост→клиент: восходящий (ToHost) тип не
		// ланнируется, его упорядочивает командный конвейер; Control, иначе outbox
		// демотит клиентскую команду в low-очередь рядом с курсор/камера-спамом
		if (classification.Direction == MsgDirection.ToHost)
		{
			return MsgLane.Control;
		}
		if ((classification.Flags & MsgClassFlags.WorldOrdered) != 0)
		{
			return MsgLane.World;
		}
		if ((classification.Flags & MsgClassFlags.Ephemeral) != 0)
		{
			return MsgLane.Ephemeral;
		}
		if ((classification.Flags & MsgClassFlags.PumpFlow) != 0 || (classification.Flags & MsgClassFlags.ReplayBypass) != 0)
		{
			return MsgLane.Control;
		}
		switch (t)
		{
			// сессионно-критичные ToClient/Both. ToHost-запросы и HostSaveResult/
			// HostSaveFileOffer здесь НЕ перечислять: ToHost закрывает ветка
			// Direction выше, HostSave* — ранняя ветка по флагу PumpFlow;
			// кейсы были мёртвым дублярованием классификации
			case MsgType.Tainted:
			case MsgType.SessionClosing:
			case MsgType.AdmissionDenied:
			case MsgType.VersionMismatch:
			case MsgType.Ping:
			case MsgType.DependencyStatus:
			case MsgType.CityDemandSync:
			case MsgType.VehiclePositionsV2:
				return MsgLane.Control;
			default:
				return MsgLane.Snapshot;
		}
	}

	/// <summary>World-полоса (для упорядоченной отправки).</summary>
	public static bool IsWorldLane(MsgType t)
	{
		return LaneOf(t) == MsgLane.World;
	}

	/// <summary>Направление типа. Значение вне таблицы (мусорный номер из сети —
	/// Json.NET допускает внедиапазонные енумы) — None: ни одна сторона не вправе прислать.</summary>
	public static MsgDirection DirectionOf(MsgType t)
	{
		return Table.TryGetValue(t, out var classification) ? classification.Direction : MsgDirection.None;
	}

	/// <summary>Вправе ли сторона ПОЛУЧИТЬ (и обработать) сообщение этого типа:
	/// хост — ToHost и Both, клиент — ToClient и Both; вне таблицы (None) — false.</summary>
	public static bool AcceptedBy(MsgType t, bool receiverIsHost)
	{
		var direction = DirectionOf(t);
		return direction == MsgDirection.Both || direction == (receiverIsHost ? MsgDirection.ToHost : MsgDirection.ToClient);
	}

	/// <summary>Право команды: гейт диспетчера на хосте и ревалидация deferred при смене прав.</summary>
	public static MsgRequiredPermission PermissionOf(MsgType t)
	{
		return Table.TryGetValue(t, out var classification) ? classification.Permission : MsgRequiredPermission.None;
	}
}

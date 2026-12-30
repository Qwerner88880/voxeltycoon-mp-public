using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Сгенерировано tools/_done/convert_dispatch.py из switch метода Handle():
// один кейс = один метод-хендлер; диспетчеризация — словарём в Handle().
public partial class ModEntry
{
	private Dictionary<MsgType, Action<NetMessage, int>> _msgHandlers;

	private void EnsureMsgHandlers()
	{
		if (_msgHandlers != null)
		{
			return;
		}
		// обработчики лежат рядом со своим предметом; здесь им отдаются части экземпляра
		var build = new BuildMessages(_remoteBuild, _wakeups);
		var world = new WorldMessages(_demolitionSync, _buildPreview);
		var economy = new EconomyMessages(_productionSync, _conveyorSync);
		var vehicles = new VehicleMessages(_vehicleSync);
		var session = new SessionMessages(_cursorSync, () => _guestCatchUp, HandleHostDisconnected);
		var social = new SocialMessages(_cursorSync, () => _liveTest);
		var handlers = new Dictionary<MsgType, Action<NetMessage, int>>
		{
			[MsgType.RemovalAnalysisRequest] = world.HandleCase_RemovalAnalysisRequest,
			[MsgType.RemovalPlan] = world.HandleCase_RemovalPlan,
			[MsgType.RemovalConfirm] = world.HandleCase_RemovalConfirm,
			[MsgType.RemovalCancel] = world.HandleCase_RemovalCancel,
			[MsgType.RemovalStatusRequest] = world.HandleCase_RemovalStatusRequest,
			[MsgType.StatsSync] = economy.HandleCase_StatsSync,
			[MsgType.VehicleTowIntent] = vehicles.HandleCase_VehicleTowIntent,
			[MsgType.WorldStateSync] = economy.HandleCase_WorldStateSync,
			[MsgType.CityFundIntent] = economy.HandleCase_CityFundIntent,
			[MsgType.StatsRequest] = economy.HandleCase_StatsRequest,
			[MsgType.HqUpgradeIntent] = economy.HandleCase_HqUpgradeIntent,
			[MsgType.ReplacementSettingsIntent] = vehicles.HandleCase_ReplacementSettingsIntent,
			[MsgType.ReplacementSettingsSync] = vehicles.HandleCase_ReplacementSettingsSync,
			[MsgType.StorageLinkIntent] = economy.HandleCase_StorageLinkIntent,
			[MsgType.VersionMismatch] = AdmissionMessages.HandleCase_VersionMismatch,
			[MsgType.AdmissionDenied] = AdmissionMessages.HandleCase_AdmissionDenied,
			[MsgType.Hello] = AdmissionMessages.HandleCase_Hello,
			[MsgType.SaveOffer] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.SaveRequest] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.SaveChunk] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.NoSaveAvailable] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.HostSaveResult] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.HostSaveFileOffer] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.SaveMatched] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.JoinStatus] = AdmissionMessages.HandleCase_SaveTransfer,
			// Вне входа (экспорт копии сейва готовому клиенту) pump спит и эти два типа
			// приходят сюда. Без записей клиент не узнавал номер передачи — бинарные чанки
			// копились в очереди и экспорт не завершался; отмена передачи терялась.
			[MsgType.TransferStart] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.TransferAbort] = AdmissionMessages.HandleCase_SaveTransfer,
			[MsgType.OperationResult] = session.HandleCase_OperationResult,
			[MsgType.TimeSync] = session.HandleCase_TimeSync,
			[MsgType.OperationSummary] = session.HandleCase_OperationSummary,
			[MsgType.VersionSync] = session.HandleCase_VersionSync,
			[MsgType.Tainted] = session.HandleCase_Tainted,
			[MsgType.SessionClosing] = session.HandleCase_SessionClosing,
			[MsgType.PlayerLeaving] = session.HandleCase_PlayerLeaving,
			[MsgType.CameraPosition] = social.HandleCase_CameraPosition,
			[MsgType.Ping] = session.HandleCase_Ping,
			[MsgType.PlayersSync] = session.HandleCase_PlayersSync,
			[MsgType.PartyRules] = session.HandleCase_PartyRules,
			[MsgType.SaveRequestFromClient] = session.HandleCase_SaveRequestFromClient,
			[MsgType.LoanIntent] = economy.HandleCase_LoanIntent,
			[MsgType.DeviceRecipeIntent] = economy.HandleCase_DeviceRecipeIntent,
			[MsgType.DeviceEnabledIntent] = economy.HandleCase_DeviceEnabledIntent,
			[MsgType.DeviceSwapIntent] = economy.HandleCase_DeviceSwapIntent,
			[MsgType.FilterIntent] = economy.HandleCase_FilterIntent,
			[MsgType.MineEnabledIntent] = economy.HandleCase_MineEnabledIntent,
			[MsgType.CompanyResearchSync] = economy.HandleCase_CompanyResearchSync,
			[MsgType.AuthorshipSync] = economy.HandleCase_AuthorshipSync,
			[MsgType.Chat] = social.HandleCase_Chat,
			[MsgType.ChatRejected] = social.HandleCase_ChatRejected,
			[MsgType.LookHere] = social.HandleCase_LookHere,
			[MsgType.BuildGhostSync] = world.HandleCase_BuildGhostSync,
			[MsgType.CitySync] = economy.HandleCase_CitySync,
			[MsgType.BuildingFleet] = world.HandleCase_BuildingFleet,
			[MsgType.DependencyQuery] = session.HandleCase_DependencyQuery,
			[MsgType.DependencyStatus] = session.HandleCase_DependencyStatus,
			[MsgType.OutcomeQuery] = session.HandleCase_OutcomeQuery,
			[MsgType.BuildingResyncRequest] = world.HandleCase_BuildingResyncRequest,
			[MsgType.TrackBuildConfirmed] = build.HandleCase_TrackBuildConfirmed,
			[MsgType.DemolishConfirmed] = world.HandleCase_DemolishConfirmed,
			[MsgType.VehicleLifecycle] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleAttach] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleDepotMembership] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleFleet] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleTaskState] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleStatsSync] = vehicles.HandleCase_VehicleSync,
			[MsgType.VehicleResyncRequest] = vehicles.HandleCase_VehicleResyncRequest,
			[MsgType.VehicleSetEnabledIntent] = vehicles.HandleCase_VehicleSetEnabledIntent,
			[MsgType.VehiclePurchaseIntent] = vehicles.HandleCase_VehiclePurchaseIntent,
			[MsgType.VehicleEditIntent] = vehicles.HandleCase_VehicleEditIntent,
			[MsgType.ClientReady] = session.HandleCase_ClientReady,
			[MsgType.StorageSnapshot] = economy.HandleCase_StorageSnapshot,
			[MsgType.DeviceStatesSync] = economy.HandleCase_DeviceStatesSync,
			[MsgType.ProductionResyncRequest] = economy.HandleCase_ProductionResyncRequest,
			[MsgType.CityBuildingBuilt] = world.HandleCase_CityBuildingBuilt,
			[MsgType.CityTrackBuilt] = world.HandleCase_CityTrackBuilt,
			[MsgType.StorageItemIntent] = economy.HandleCase_StorageItemIntent,
			[MsgType.VehicleUnitStorageIntent] = economy.HandleCase_VehicleUnitStorageIntent,
			[MsgType.ConveyorCargoSpawned] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoDespawned] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorReset] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoCensus] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoBatch] = economy.HandleCase_ConveyorCargo,
			// без этих записей манифест и части снимка v2-ресинка дропались
			// на «неизвестный тип», сверщик никогда не видел стрима (v2-цикл 15с вхолостую).
			[MsgType.ConveyorSegments] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorSegmentSnapshot] = economy.HandleCase_ConveyorCargo,
			[MsgType.ConveyorResyncRequest] = economy.HandleCase_ConveyorResyncRequest,
			[MsgType.RouteSyncMsg] = vehicles.HandleCase_RouteSyncMsg,
			[MsgType.TerrainEditIntent] = world.HandleCase_TerrainEditIntent,
			[MsgType.TNTIntent] = world.HandleCase_TNTIntent,
			[MsgType.RailElectrificationIntent] = world.HandleCase_RailElectrificationIntent,
			[MsgType.ConveyorFlipIntent] = world.HandleCase_ConveyorFlipIntent,
			[MsgType.RouteUnlinkIntent] = economy.HandleCase_EconomyIntent,
			[MsgType.LabResearchIntent] = economy.HandleCase_EconomyIntent,
			[MsgType.RegionUnlockIntent] = economy.HandleCase_EconomyIntent,
			[MsgType.DepositSlotIntent] = economy.HandleCase_EconomyIntent,
			[MsgType.ContractIntent] = economy.HandleCase_EconomyIntent,
			[MsgType.ContractSync] = economy.HandleCase_ContractSync,
			[MsgType.StateHealRequest] = economy.HandleCase_StateHealRequest,
			[MsgType.BuildingZones] = world.HandleCase_BuildingZones,
			[MsgType.BuildingZonesRequest] = world.HandleCase_BuildingZonesRequest,
			[MsgType.TerrainProbe] = TerrainVerifyMessages.HandleCase_TerrainProbe,
			[MsgType.TerrainTrimFailed] = TerrainVerifyMessages.HandleCase_TerrainTrimFailed,
			[MsgType.ModStateSync] = ModSyncMessages.HandleCase_ModStateSync,
			[MsgType.LogShare] = social.HandleCase_LogShare,
			[MsgType.CompanySnapshot] = economy.HandleCase_CompanySnapshot,
			[MsgType.RenameIntent] = world.HandleCase_RenameIntent,
			[MsgType.Renamed] = world.HandleCase_Renamed,
			[MsgType.ModFieldSync] = ModSyncMessages.HandleCase_ModFieldSync,
			[MsgType.CompanyAssignment] = session.HandleCase_CompanyAssignment,
			[MsgType.WireSyncMsg] = world.HandleCase_WireSyncMsg,
			[MsgType.ChronicleEvent] = social.HandleCase_ChronicleEvent,
			[MsgType.ChronicleSnapshot] = social.HandleCase_ChronicleSnapshot,
			[MsgType.SignalStatesSync] = world.HandleCase_SignalStatesSync,
			[MsgType.ActionDenied] = session.HandleCase_ActionDenied,
			[MsgType.SignalSyncMsg] = world.HandleCase_SignalSyncMsg,
			[MsgType.RouteEditIntent] = vehicles.HandleCase_RouteEditIntent,
			[MsgType.PermissionSync] = session.HandleCase_PermissionSync,
			[MsgType.ResearchDone] = economy.HandleCase_ResearchDone,
			[MsgType.BuildIntent] = build.HandleCase_BuildIntent,
			[MsgType.BuildConfirmed] = build.HandleCase_BuildConfirmed,
			[MsgType.MoneySync] = economy.HandleCase_MoneySync
		};
		_msgHandlers = handlers;
		// enforcement: тип без хендлера обязан быть помечен Legacy или PumpFlow
		// в MessageClassification — иначе его молча съедал бы Handle() (как было
		// с пятью типами до таблицы: Transfer*, HostSaveRequest, CityDemandSync,
		// VehiclePositionsV2 — теперь их статус ЯВНЫЙ)
		try
		{
			foreach (MsgType type in Enum.GetValues(typeof(MsgType)))
			{
				if (!handlers.ContainsKey(type) && !MessageClassification.IsLegacy(type) && !MessageClassification.IsPumpFlow(type))
				{
					MpLog.Error($"DISPATCH-COVERAGE: {type} без хендлера и без флага Legacy/PumpFlow — сообщения этого типа теряются");
				}
			}
		}
		catch (Exception exCoverage)
		{
			MpLog.Dbg($"Dispatch-coverage check failed: {exCoverage.Message}");
		}
	}
}

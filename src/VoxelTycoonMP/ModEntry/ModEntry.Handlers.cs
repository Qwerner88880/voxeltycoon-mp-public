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
		var handlers = new Dictionary<MsgType, Action<NetMessage, int>>
		{
			[MsgType.RemovalAnalysisRequest] = HandleCase_RemovalAnalysisRequest,
			[MsgType.RemovalPlan] = HandleCase_RemovalPlan,
			[MsgType.RemovalConfirm] = HandleCase_RemovalConfirm,
			[MsgType.RemovalCancel] = HandleCase_RemovalCancel,
			[MsgType.RemovalStatusRequest] = HandleCase_RemovalStatusRequest,
			[MsgType.StatsSync] = HandleCase_StatsSync,
			[MsgType.VehicleTowIntent] = HandleCase_VehicleTowIntent,
			[MsgType.WorldStateSync] = HandleCase_WorldStateSync,
			[MsgType.CityFundIntent] = HandleCase_CityFundIntent,
			[MsgType.StatsRequest] = HandleCase_StatsRequest,
			[MsgType.HqUpgradeIntent] = HandleCase_HqUpgradeIntent,
			[MsgType.ReplacementSettingsIntent] = HandleCase_ReplacementSettingsIntent,
			[MsgType.ReplacementSettingsSync] = HandleCase_ReplacementSettingsSync,
			[MsgType.StorageLinkIntent] = HandleCase_StorageLinkIntent,
			[MsgType.VersionMismatch] = HandleCase_VersionMismatch,
			[MsgType.AdmissionDenied] = HandleCase_AdmissionDenied,
			[MsgType.Hello] = HandleCase_Hello,
			[MsgType.SaveOffer] = HandleCase_SaveTransfer,
			[MsgType.SaveRequest] = HandleCase_SaveTransfer,
			[MsgType.SaveChunk] = HandleCase_SaveTransfer,
			[MsgType.NoSaveAvailable] = HandleCase_SaveTransfer,
			[MsgType.HostSaveResult] = HandleCase_SaveTransfer,
			[MsgType.HostSaveFileOffer] = HandleCase_SaveTransfer,
			[MsgType.SaveMatched] = HandleCase_SaveTransfer,
			[MsgType.JoinStatus] = HandleCase_SaveTransfer,
			// Вне входа (экспорт копии сейва готовому клиенту) pump спит и эти два типа
			// приходят сюда. Без записей клиент не узнавал номер передачи — бинарные чанки
			// копились в очереди и экспорт не завершался; отмена передачи терялась.
			[MsgType.TransferStart] = HandleCase_SaveTransfer,
			[MsgType.TransferAbort] = HandleCase_SaveTransfer,
			[MsgType.OperationResult] = HandleCase_OperationResult,
			[MsgType.TimeSync] = HandleCase_TimeSync,
			[MsgType.OperationSummary] = HandleCase_OperationSummary,
			[MsgType.VersionSync] = HandleCase_VersionSync,
			[MsgType.Tainted] = HandleCase_Tainted,
			[MsgType.SessionClosing] = HandleCase_SessionClosing,
			[MsgType.PlayerLeaving] = HandleCase_PlayerLeaving,
			[MsgType.CameraPosition] = HandleCase_CameraPosition,
			[MsgType.Ping] = HandleCase_Ping,
			[MsgType.PlayersSync] = HandleCase_PlayersSync,
			[MsgType.PartyRules] = HandleCase_PartyRules,
			[MsgType.SaveRequestFromClient] = HandleCase_SaveRequestFromClient,
			[MsgType.LoanIntent] = HandleCase_LoanIntent,
			[MsgType.DeviceRecipeIntent] = HandleCase_DeviceRecipeIntent,
			[MsgType.DeviceEnabledIntent] = HandleCase_DeviceEnabledIntent,
			[MsgType.DeviceSwapIntent] = HandleCase_DeviceSwapIntent,
			[MsgType.FilterIntent] = HandleCase_FilterIntent,
			[MsgType.MineEnabledIntent] = HandleCase_MineEnabledIntent,
			[MsgType.CompanyResearchSync] = HandleCase_CompanyResearchSync,
			[MsgType.AuthorshipSync] = HandleCase_AuthorshipSync,
			[MsgType.Chat] = HandleCase_Chat,
			[MsgType.ChatRejected] = HandleCase_ChatRejected,
			[MsgType.LookHere] = HandleCase_LookHere,
			[MsgType.BuildGhostSync] = HandleCase_BuildGhostSync,
			[MsgType.CitySync] = HandleCase_CitySync,
			[MsgType.BuildingFleet] = HandleCase_BuildingFleet,
			[MsgType.DependencyQuery] = HandleCase_DependencyQuery,
			[MsgType.DependencyStatus] = HandleCase_DependencyStatus,
			[MsgType.OutcomeQuery] = HandleCase_OutcomeQuery,
			[MsgType.BuildingResyncRequest] = HandleCase_BuildingResyncRequest,
			[MsgType.TrackBuildConfirmed] = HandleCase_TrackBuildConfirmed,
			[MsgType.DemolishConfirmed] = HandleCase_DemolishConfirmed,
			[MsgType.VehicleLifecycle] = HandleCase_VehicleSync,
			[MsgType.VehicleAttach] = HandleCase_VehicleSync,
			[MsgType.VehicleDepotMembership] = HandleCase_VehicleSync,
			[MsgType.VehicleFleet] = HandleCase_VehicleSync,
			[MsgType.VehicleTaskState] = HandleCase_VehicleSync,
			[MsgType.VehicleStatsSync] = HandleCase_VehicleSync,
			[MsgType.VehicleResyncRequest] = HandleCase_VehicleResyncRequest,
			[MsgType.VehicleSetEnabledIntent] = HandleCase_VehicleSetEnabledIntent,
			[MsgType.VehiclePurchaseIntent] = HandleCase_VehiclePurchaseIntent,
			[MsgType.VehicleEditIntent] = HandleCase_VehicleEditIntent,
			[MsgType.ClientReady] = HandleCase_ClientReady,
			[MsgType.StorageSnapshot] = HandleCase_StorageSnapshot,
			[MsgType.DeviceStatesSync] = HandleCase_DeviceStatesSync,
			[MsgType.ProductionResyncRequest] = HandleCase_ProductionResyncRequest,
			[MsgType.CityBuildingBuilt] = HandleCase_CityBuildingBuilt,
			[MsgType.CityTrackBuilt] = HandleCase_CityTrackBuilt,
			[MsgType.StorageItemIntent] = HandleCase_StorageItemIntent,
			[MsgType.VehicleUnitStorageIntent] = HandleCase_VehicleUnitStorageIntent,
			[MsgType.ConveyorCargoSpawned] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoDespawned] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorReset] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoCensus] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorCargoBatch] = HandleCase_ConveyorCargo,
			// без этих записей манифест и части снимка v2-ресинка дропались
			// на «неизвестный тип», сверщик никогда не видел стрима (v2-цикл 15с вхолостую).
			[MsgType.ConveyorSegments] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorSegmentSnapshot] = HandleCase_ConveyorCargo,
			[MsgType.ConveyorResyncRequest] = HandleCase_ConveyorResyncRequest,
			[MsgType.RouteSyncMsg] = HandleCase_RouteSyncMsg,
			[MsgType.TerrainEditIntent] = HandleCase_TerrainEditIntent,
			[MsgType.TNTIntent] = HandleCase_TNTIntent,
			[MsgType.RailElectrificationIntent] = HandleCase_RailElectrificationIntent,
			[MsgType.ConveyorFlipIntent] = HandleCase_ConveyorFlipIntent,
			[MsgType.RouteUnlinkIntent] = HandleCase_EconomyIntent,
			[MsgType.LabResearchIntent] = HandleCase_EconomyIntent,
			[MsgType.RegionUnlockIntent] = HandleCase_EconomyIntent,
			[MsgType.DepositSlotIntent] = HandleCase_EconomyIntent,
			[MsgType.ContractIntent] = HandleCase_EconomyIntent,
			[MsgType.ContractSync] = HandleCase_ContractSync,
			[MsgType.StateHealRequest] = HandleCase_StateHealRequest,
			[MsgType.BuildingZones] = HandleCase_BuildingZones,
			[MsgType.BuildingZonesRequest] = HandleCase_BuildingZonesRequest,
			[MsgType.TerrainProbe] = HandleCase_TerrainProbe,
			[MsgType.TerrainTrimFailed] = HandleCase_TerrainTrimFailed,
			[MsgType.ModStateSync] = HandleCase_ModStateSync,
			[MsgType.LogShare] = HandleCase_LogShare,
			[MsgType.CompanySnapshot] = HandleCase_CompanySnapshot,
			[MsgType.RenameIntent] = HandleCase_RenameIntent,
			[MsgType.Renamed] = HandleCase_Renamed,
			[MsgType.ModFieldSync] = HandleCase_ModFieldSync,
			[MsgType.CompanyAssignment] = HandleCase_CompanyAssignment,
			[MsgType.WireSyncMsg] = HandleCase_WireSyncMsg,
			[MsgType.ChronicleEvent] = HandleCase_ChronicleEvent,
			[MsgType.ChronicleSnapshot] = HandleCase_ChronicleSnapshot,
			[MsgType.SignalStatesSync] = HandleCase_SignalStatesSync,
			[MsgType.ActionDenied] = HandleCase_ActionDenied,
			[MsgType.SignalSyncMsg] = HandleCase_SignalSyncMsg,
			[MsgType.RouteEditIntent] = HandleCase_RouteEditIntent,
			[MsgType.PermissionSync] = HandleCase_PermissionSync,
			[MsgType.ResearchDone] = HandleCase_ResearchDone,
			[MsgType.BuildIntent] = HandleCase_BuildIntent,
			[MsgType.BuildConfirmed] = HandleCase_BuildConfirmed,
			[MsgType.MoneySync] = HandleCase_MoneySync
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

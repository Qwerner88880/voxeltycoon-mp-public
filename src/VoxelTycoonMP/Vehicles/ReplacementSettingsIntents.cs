using System;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Пороги автозамены: запрос гостя на хосте и применение рассылки у клиента.
public static class ReplacementSettingsIntents
{
	// Пороги автозамены из сети — только в разумном диапазоне: нулевой и отрицательный порог
	// износа означает «изношена всегда», и весь транспорт вечно ездит в депо на замену. Окно
	// игры предлагает множитель 1…2 и износ 10…300 процентов; здесь запас в разы
	private const float MaxReplacementMoneyThreshold = 100f;

	private const float MaxReplacementWearThreshold = 10f;

	private static bool ReplacementThresholdsSane(NetMessage msg)
	{
		if (msg.ReplacementMoneyThreshold != float.MinValue
			&& (float.IsNaN(msg.ReplacementMoneyThreshold) || msg.ReplacementMoneyThreshold <= 0f
				|| msg.ReplacementMoneyThreshold > MaxReplacementMoneyThreshold))
		{
			return false;
		}
		if (msg.ReplacementWearThreshold == float.MinValue)
		{
			return true;
		}
		return !float.IsNaN(msg.ReplacementWearThreshold) && msg.ReplacementWearThreshold > 0f
			&& msg.ReplacementWearThreshold <= MaxReplacementWearThreshold;
	}

	internal static void HandleReplacementSettingsIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			// права + per-company: раньше любой клиент менял пороги ВСЕМ компаниям
			// без проверок
			if (!ModEntry.ReplayingJournal && !Permissions.Vehicles)
			{
				MpOpContext.Reject("no_rights_vehicles");
				return;
			}
			string companyGuid = msg.CompanyGuid;
			if (!CompanyRegistry.IsSeparate && !string.IsNullOrEmpty(companyGuid))
			{
				// В coop нет per-company контекста: непустой GUID от клиента не должен
				// создавать политики/строки в мете и рассылаться другим клиентам.
				MpLog.Info("REPLACEMENT-SETTINGS-DENIED: per-company guid is not valid in coop mode");
				MpOpContext.Reject("apply_error: per-company replacement policy unavailable in coop");
				return;
			}
			if (CompanyRegistry.IsSeparate && string.IsNullOrEmpty(companyGuid))
			{
				// fail-closed: пустой guid в separate раньше проваливался в глобальную ветку —
				// пороги любого клиента применялись ВСЕМ компаниям (паттерн deny из CompanyRegions)
				MpLog.Info("REPLACEMENT-SETTINGS-DENIED: no company context in separate mode");
				MpOpContext.Reject("no_company_context");
				return;
			}
			if (!string.IsNullOrEmpty(companyGuid) && CompanyRegistry.IsSeparate)
			{
				var actor = MpOpContext.ActorCompany();
				if (actor == null || !string.Equals(actor.Guid, companyGuid, StringComparison.Ordinal))
				{
					MpLog.Info($"REPLACEMENT-SETTINGS-DENIED: actor '{actor?.Name ?? "?"}' не владеет компанией {companyGuid}");
					MpOpContext.Reject("no_rights_other_company");
					return;
				}
			}
			if (!ReplacementThresholdsSane(msg))
			{
				MpLog.Info(
					$"REPLACEMENT-SETTINGS-DENIED: thresholds out of range (money {msg.ReplacementMoneyThreshold}, wear {msg.ReplacementWearThreshold})");
				MpOpContext.RejectApply("apply_error: replacement thresholds out of range");
				return;
			}
			var replacementManager = LazyManager<VehicleReplacementManager>.Current;
			bool perCompany = !string.IsNullOrEmpty(companyGuid) && CompanyRegistry.IsSeparate;
			// VT205-10: политику резолвим ДО первой мутации: null-ветка не должна
			// оставаться Rejected уже после записи глобальных порогов.
			ReplacementPolicy.CompanyPolicy policy = null;
			if (!string.IsNullOrEmpty(companyGuid))
			{
				policy = ReplacementPolicy.GetOrCreate(companyGuid);
				if (policy == null)
				{
					MpOpContext.Reject("apply_error: replacement policy unavailable");
					return;
				}
			}
			MutationJournal.NoteUncovered("replacement settings; not invertible");
			// per-company политика НЕ трогает глобальные пороги игры —
			// раньше порог компании A протекал в дефолт и резал машины других
			// компаний без собственной политики
			if (!perCompany)
			{
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					var vehicleType = (VehicleType)msg.ReplacementVehicleType;
					replacementManager.SetMoneyThreshold(vehicleType, msg.ReplacementMoneyThreshold);
					MpLog.Info($"REPLACEMENT-SETTINGS: money {vehicleType} = {msg.ReplacementMoneyThreshold} (глобально)");
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					replacementManager.Defaults.WearThreshold = msg.ReplacementWearThreshold;
					replacementManager.Defaults.WearThresholdToggled = msg.ReplacementWearToggled;
					MpLog.Info(
						$"REPLACEMENT-SETTINGS: wear = {msg.ReplacementWearThreshold} toggled={msg.ReplacementWearToggled} (глобально)");
				}
			}
			// per-company политика (separate): свои пороги для машин своей компании
			if (policy != null)
			{
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					policy.MoneyMultiplier = msg.ReplacementMoneyThreshold;
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					policy.WearThreshold = msg.ReplacementWearThreshold;
					policy.WearToggled = msg.ReplacementWearToggled;
				}
			}
			// в краш-реплее Net==null — бродкасты в реплее гасятся ReplayingJournal-гвардом
			// (инвариант HostApplySide), а живому хосту без аудитории слать некому
			if (!ModEntry.ReplayingJournal && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ReplacementSettingsSync,
					ReplacementMoneyThreshold = msg.ReplacementMoneyThreshold,
					ReplacementVehicleType = msg.ReplacementVehicleType,
					ReplacementWearThreshold = msg.ReplacementWearThreshold,
					ReplacementWearToggled = msg.ReplacementWearToggled,
					CompanyGuid = companyGuid
				}));
			}
		}
		catch (Exception ex)
		{
			// без Reject сбой применения резолвился APPLIED — клиент получал ack OK
			// VT205-10: мутации порогов уже могли произойти — Failed → Rollback(нет
			// инверсий, NoteUncovered) → MpTaint, а не Rejected с живой мутацией.
			MpOpContext.Fail("apply_error", "HandleReplacementSettingsIntent", ex);
		}
	}

	internal static void ApplyReplacementSettingsSync(NetMessage msg)
	{
		try
		{
			if (!CompanyRegistry.IsSeparate && !string.IsNullOrEmpty(msg.CompanyGuid))
			{
				MpLog.Info("REPLACEMENT-SETTINGS-SYNC ignored: per-company guid in coop mode");
				return;
			}
			var replacementManager = LazyManager<VehicleReplacementManager>.Current;
			bool perCompanyApply = !string.IsNullOrEmpty(msg.CompanyGuid) && CompanyRegistry.IsSeparate;
			bool applying = VehicleReplacementManager_SetMoneyThreshold_Patch.Applying;
			VehicleReplacementManager_SetMoneyThreshold_Patch.Applying = true;
			try
			{
				// per-company НЕ пишет глобальные пороги (см. интент-хендлер)
				if (!perCompanyApply)
				{
					if (msg.ReplacementMoneyThreshold != float.MinValue)
					{
						var vehicleType = (VehicleType)msg.ReplacementVehicleType;
						replacementManager.SetMoneyThreshold(vehicleType, msg.ReplacementMoneyThreshold);
					}
					if (msg.ReplacementWearThreshold != float.MinValue)
					{
						replacementManager.Defaults.WearThreshold = msg.ReplacementWearThreshold;
						replacementManager.Defaults.WearThresholdToggled = msg.ReplacementWearToggled;
					}
				}
			}
			finally
			{
				VehicleReplacementManager_SetMoneyThreshold_Patch.Applying = applying;
			}
			// per-company политика приезжает тем же сообщением
			if (!string.IsNullOrEmpty(msg.CompanyGuid))
			{
				var policy = ReplacementPolicy.GetOrCreate(msg.CompanyGuid);
				if (policy == null)
				{
					return;
				}
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					policy.MoneyMultiplier = msg.ReplacementMoneyThreshold;
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					policy.WearThreshold = msg.ReplacementWearThreshold;
					policy.WearToggled = msg.ReplacementWearToggled;
				}
			}
			MpLog.Dbg("REPLACEMENT-SETTINGS-SYNC applied");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyReplacementSettingsSync: {ex.Message}");
		}
	}
}

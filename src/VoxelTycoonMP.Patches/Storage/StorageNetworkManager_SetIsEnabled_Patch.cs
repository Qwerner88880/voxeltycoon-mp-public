using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using VoxelTycoon.Buildings;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Включение и выключение связи между складами: клиент шлёт просьбу хосту, хост рассылает результат.
[HarmonyPatch(typeof(StorageNetworkManager), "SetIsEnabled")]
public static class StorageNetworkManager_SetIsEnabled_Patch
{
	private static bool _hostStateChanged;

	private static bool Prefix(IStorageNetworkNode source, IStorageNetworkNode target, bool isEnabled)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			// (a) загрузка сейва → оригинал (сеттер вызывается из Read);
			// (b) не Ready (реконнект) → блок: ни локального изменения, ни интента.
			if (SaveManager.LoadingMetadata != null)
			{
				return true;
			}
			// ApplyingLinks РАНЬШЕ CanSubmitCommands (как в DecideClientIntent):
			// сетевое применение состояния ссылок на клиенте в не-Ready (реплей/
			// реконнект) раньше блокировалось и расхождение жило до ручного события
			if (WorldStateSync.ApplyingLinks)
			{
				return true;
			}
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (net.IsHost)
			{
				_hostStateChanged = source != null
					&& target != null
					&& LazyManager<StorageNetworkManager>.Current.GetIsEnabled(source, target) != isEnabled;
				return true;
			}
			// чужой узел сети (источник или цель): блок на клиенте с объяснением —
			// до фикса интент уходил молча и хост его тихо отклонял
			if (CompanyRegistry.IsSeparate && Company.Current != null && (IsForeignStorageNode(source) || IsForeignStorageNode(target)))
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
				return false;
			}
			CityFundIntentSender.SendStorageLink(source, target, isEnabled);
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"PREFIX-FAIL StorageSetIsEnabled: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
	}

	private static bool IsForeignStorageNode(IStorageNetworkNode node)
	{
		try
		{
			var building = node as Building;
			return building != null && building.Company != null && building.Company != Company.Current;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StorageNetworkManager_SetIsEnabled_Patch.IsForeignStorageNode", swallowed);
			return false;
		}
	}

	private static void Postfix()
	{
		try
		{
			if (_hostStateChanged)
			{
				_hostStateChanged = false;
				var net = ModEntry.Net;
				if (net != null && net.IsActive && net.IsHost && net.HasAudience())
				{
					WorldStateSync.FlushNow();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StorageNetworkManager_SetIsEnabled_Patch.Postfix failed: {ex.Message}");
		}
	}
}

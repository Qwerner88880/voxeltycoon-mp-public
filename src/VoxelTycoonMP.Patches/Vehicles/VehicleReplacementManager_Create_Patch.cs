using System;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Создание правила автозамены: рецепт (from/to consist, маршруты) живёт только в
// VehicleReplacementManager той копии мира, где вызван Create — в сейв он попадает лишь
// с миром хоста, и замену исполняет только хост (TryDoMaintenance у клиента отключён).
// Рецепт-интента в протоколе нет, поэтому у клиента создание блокируется: раньше правило
// оставалось локальным — хост никогда не исполнял замену, а FleetWindow показывал
// значок «ожидает замены» по локальному рецепту клиента. Порог износа по-прежнему
// уходит хосту (ReplacementSettingsIntent), блок с тостом — как у продажи в депо.
[HarmonyPatch(typeof(VehicleReplacementManager), "Create")]
public static class VehicleReplacementManager_Create_Patch
{
	private static bool Prefix(VehicleConsist from, VehicleConsist to,
		List<VehicleRoute> routes, float? wearThreshold, bool ignoreStorages, object capacities)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
				}
				else
				{
					if (wearThreshold.HasValue)
					{
						ReplacementSettingsIntentSender.SendWear(wearThreshold.Value, toggled: true);
					}
					ModEntry.ShowNotification(MpStrings.Get("mp_action_host_only"));
				}
				return false;
			}
		}
		catch (Exception ex)
		{
			// при сбое гарда: хост/соло — локальная истина (Create работает как в ваниле),
			// клиент — блок: локальный рецепт и есть тот десинк, который патч запрещает
			MpLog.Error($"VehicleReplacementManager_Create_Patch.Prefix failed: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
		return true;
	}
}

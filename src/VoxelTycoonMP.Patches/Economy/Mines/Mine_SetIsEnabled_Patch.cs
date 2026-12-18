using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Включение и выключение шахты: клиент шлёт просьбу хосту; чужая шахта — отказ.
[HarmonyPatch(typeof(Mine), "set_IsEnabled")]
public static class Mine_SetIsEnabled_Patch
{
	private static bool Prefix(Mine __instance, bool value)
	{
		try
		{
			switch (ModEntry.DecideClientIntent())
			{
				case ModEntry.ClientIntentDecision.RunOriginal:
					return true;
				case ModEntry.ClientIntentDecision.Block:
					ModEntry.NotifyIntentBlocked();
					return false;
				default:
					if (CompanyRegistry.IsSeparate
						&& __instance.Company != null
						&& Company.Current != null
						&& __instance.Company != Company.Current)
					{
						ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
						return false;
					}
					if (!Permissions.Check(Permissions.Buildings, "mp_act_build_buildings"))
					{
						return false;
					}
					ProductionControlIntent.SendMineEnabled(__instance, value);
					return false;
			}
		}
		catch (System.Exception ex)
		{
			// Как у Device/Lab_SetIsEnabled_Patch: сбой префикса не должен молча глотать тумблер —
			// соло/хосту достаточно оригинала (локальное применение там авторитетно), клиенту
			// нельзя (рассинхрон) — только громкий Error-лог.
			MpLog.Error($"PREFIX-FAIL MineSetIsEnabled: {ex.Message}");
			var net = ModEntry.Net;
			return net == null || !net.IsActive || net.IsHost;
		}
	}
}

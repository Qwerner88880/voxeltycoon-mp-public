using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Тумблер лаборатории: Lab объявляет собственный IsEnabled (не Device), патч Device его
// физически не ловит — переключение на клиенте исполнялось локально и молча терялось.
// Клиент шлёт просьбу хосту; чужая лаборатория — отказ.
[HarmonyPatch(typeof(Lab), "set_IsEnabled")]
public static class Lab_SetIsEnabled_Patch
{
	private static bool Prefix(Lab __instance, bool value)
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
					ProductionControlIntent.SendLabEnabled(__instance, value);
					return false;
			}
		}
		catch (System.Exception ex)
		{
			// Как у Device_SetIsEnabled_Patch: сбой префикса не должен молча глотать тумблер —
			// соло/хосту достаточно оригинала (локальное применение там авторитетно), клиенту
			// нельзя (рассинхрон) — только громкий Error-лог.
			MpLog.Error($"PREFIX-FAIL LabSetIsEnabled: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
	}
}

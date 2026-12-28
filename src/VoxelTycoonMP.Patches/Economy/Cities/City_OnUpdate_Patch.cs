using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Логика города выполняется только на хосте. Но вместе с ней клиент терял показатели, которые
// выводятся из присланных хостом: статус (посёлок → город: вид ратуши, цена переименования),
// оценку роста и срок до следующего роста. Их клиент пересчитывает теми же методами игры.
[HarmonyPatch(typeof(City), "OnUpdate")]
public static class City_OnUpdate_Patch
{
	private static bool Prefix(City __instance, ref float ____satisfaction)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		try
		{
			if (__instance.Region.State == RegionState.Unlocked
				&& LazyManager<TimeManager>.Current.OncePerWorldTime(1.0, __instance.Birthday))
			{
				CitySync.RefreshClientFigures(__instance, ref ____satisfaction);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("City_OnUpdate_Patch: client figures", ex);
		}
		return false;
	}
}

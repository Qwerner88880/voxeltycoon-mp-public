using HarmonyLib;
using VoxelTycoon.Tools;

namespace VoxelTycoonMP.Patches;

// 0.90.0.1: TNTTool.Radius setter может уйти выше 48, а сетевой Apply/план
// ограничены 48 — иначе хост взорвал бы 60, гости применили 48, а цена
// считалась бы по 60. В активной сетевой игре ограничиваем сам инструмент,
// чтобы показанная цена, списание и взрыв совпадали; в solo не трогаем.
[HarmonyPatch(typeof(TNTTool), "set_Radius")]
public static class TNTTool_RadiusLimit_Patch
{
	private static void Prefix(ref int value)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && value > TntPlan.MaxNetworkRadius)
		{
			value = TntPlan.MaxNetworkRadius;
		}
	}
}

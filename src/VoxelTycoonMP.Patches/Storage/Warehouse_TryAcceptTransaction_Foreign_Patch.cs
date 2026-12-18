using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;

namespace VoxelTycoonMP.Patches;

// Склад не принимает груз чужой шахты (режим раздельных компаний): добытое принадлежит
// той компании, чья шахта его добыла. Источник по сети хранилищ — сама шахта; груз,
// привезённый машиной, в происхождении не помечен и этим правилом не отсекается.
[HarmonyPatch(typeof(Warehouse), "TryAcceptTransaction")]
public static class Warehouse_TryAcceptTransaction_Foreign_Patch
{
	private static bool Prefix(Warehouse __instance, NodeStoragePair source, ref bool __result)
	{
		var mine = source.Node as Mine;
		bool foreignMine = DepositClaims.Active
			&& mine != null
			&& mine.Company != null
			&& __instance.Company != null
			&& mine.Company != __instance.Company;
		if (foreignMine)
		{
			__result = false;
			return false;
		}
		return true;
	}
}

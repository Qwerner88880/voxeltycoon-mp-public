using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Deposits;

namespace VoxelTycoonMP.Patches;

// Месторождение «растёт» на 3 клетки за каждую купленную компаниями позицию: шахты можно
// ставить и в расширенной зоне (Mine.FindDeposit ищет месторождение через CloseEnough).
[HarmonyPatch(typeof(Deposit), "CloseEnough")]
public static class Deposit_CloseEnough_Patch
{
	private static void Postfix(Deposit __instance, Vector3 position, ref bool __result)
	{
		if (__result || !DepositClaims.Active)
		{
			return;
		}
		float extra = DepositClaims.ExtraRadius(__instance.Id);
		if (extra <= 0f)
		{
			return;
		}
		float dx = __instance.Position.X + 0.5f - position.x;
		float dz = __instance.Position.Z + 0.5f - position.z;
		float radius = __instance.Radius + extra;
		__result = dx * dx + dz * dz <= radius * radius;
	}
}

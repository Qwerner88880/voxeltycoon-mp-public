using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// 0.90: TNT.Explode создаёт выброс обломков (EmitEjecta), а TNT.OnUpdate при падении
// вызывает DepositEjecta -> RaiseHeight(emitDust:false) + SetVoxel(random color).
// Полёт и время падения зависят от кадров каждого процесса, поэтому в мультиплеере
// этот случайный локальный рельеф расходится. Кратер и сажа детерминированы и
// синхронизируются через TNTIntent; в мультиплеере отключаем только посадку обломков
// (визуальные частицы продолжают лететь), в solo поведение игры не меняется.
[HarmonyPatch(typeof(TNT), "DepositEjecta")]
public static class TNT_EjectaDeposit_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive;
	}
}

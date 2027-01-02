using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Крушение машины — только на хосте; клиент получает результат во флаге флота.
// Раньше локальный Wreck() на клиенте всё равно срабатывал (OnTrackRemoved,
// OnTriggerEnter, NotifyNearExplosion): юниты получали красные маркеры «разбит»,
// а флот-синк лишь сбрасывал IsWrecked, поэтому маркеры оставались и у гостя
// висел «красный поезд» при живом поезде у хоста (VEHTRACE ... wrecked=False).
// Теперь локальное крушение на клиенте подавлено, а состояние хоста применяет
// VehicleSync.ApplyFleetFlags (OnWrecked юнитов / восстановление после ложного крушения).
[HarmonyPatch(typeof(Vehicle), nameof(Vehicle.Wreck))]
public static class Vehicle_Wreck_Patch
{
	private static bool Prefix(Vehicle __instance)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				MpLog.Dbg($"CRASH-WRECK suppressed on client: vehicle={__instance?.Id}");
				return false;
			}
			return true;
		}
		catch (Exception ex)
		{
			// на хосте крушение обязано выполниться; на клиенте — только по флагу хоста
			MpLog.Error($"PREFIX-FAIL Wreck: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
	}

	private static void Postfix(Vehicle __instance)
	{
		if (__instance.IsWrecked)
		{
			ModEntry.HurryFleet();
		}
	}
}

// Взрыв с шансом 10 % отрывает вагону тележку сразу, а крушение у гостя ждёт слова хоста. Целый поезд без тележки
// игра не может ни поставить на путь, ни разбить: у гостя он замирал навсегда. Поэтому взрыв раскидывает
// у гостя только то, что уже разбито
[HarmonyPatch(typeof(VehicleUnit), nameof(VehicleUnit.NotifyNearExplosion))]
public static class VehicleUnit_NotifyNearExplosion_Patch
{
	private static bool Prefix(VehicleUnit __instance)
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost || __instance.Vehicle.IsWrecked;
	}
}

// Копии поездов у гостя на миг накладываются друг на друга при поправке места: игра принимала это
// за столкновение и играла грохот с обломками, хотя никто не разбился. Настоящую аварию
// показывает VehicleSync по слову хоста
[HarmonyPatch(typeof(VehicleUnit), "OnTriggerEnter")]
public static class VehicleUnit_OnTriggerEnter_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost;
	}
}

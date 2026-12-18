using System;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

/// <summary>«Кто построил» слева на заголовке — параллельно бейджу компании (OwnerBadge*,
/// справа, только separate). Этот работает и в coop: реестр авторства не зависит от режима
/// компаний, он про личность игрока, а не про Company. Тот же набор окон, что у OwnerBadge —
/// машины (VehicleWindow) не включены: реестр умеет и транспорт (ключи "veh:<id>",
/// AuthorOfVehicle — авторство составов читает OwnershipPolicy), так что это
/// решение UI, а не ограничение реестра.</summary>
public static class AuthorBadge_Patch
{
	// InitializeFrame — только Attach() (тут уже есть HeaderContainer). Bind() сюда специально
	// не входит: Location/Mine/Device/... на этой стадии ещё null — окно присваивает их в
	// приватном Initialize(...), который вызывается ПОСЛЕ InitializeFrame (см. ShowFor: сперва
	// CreateWindow<T>() — а значит InitializeFrame, — потом .Initialize(location)). Раньше Bind()
	// стоял здесь же и просто никогда не срабатывал (лог подтвердил: "attached to StationWindow"
	// есть, "Bind building=" — нет вообще, бейдж навсегда в состоянии hidden).
	[HarmonyPatch(typeof(DepotWindow), "InitializeFrame")]
	public static class DepotWindow_AuthorBadge_Patch
	{
		private static void Postfix(DepotWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(StationWindow), "InitializeFrame")]
	public static class StationWindow_AuthorBadge_Patch
	{
		private static void Postfix(StationWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(MineWindow), "InitializeFrame")]
	public static class MineWindow_AuthorBadge_Patch
	{
		private static void Postfix(MineWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(DeviceWindow), "InitializeFrame")]
	public static class DeviceWindow_AuthorBadge_Patch
	{
		private static void Postfix(DeviceWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(WarehouseWindow), "InitializeFrame")]
	public static class WarehouseWindow_AuthorBadge_Patch
	{
		private static void Postfix(WarehouseWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(LabWindow), "InitializeFrame")]
	public static class LabWindow_AuthorBadge_Patch
	{
		private static void Postfix(LabWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	// Приватный Initialize(...) — вызывается сразу после CreateWindow<T>(), т.е. уже после
	// InitializeFrame (презентер существует в дочерней иерархии окна к этому моменту, если
	// Attach не срезан гейтом неактивной сети — BindTo выходит по тому же условию).
	// Именно тут Location/Mine/Device/Warehouse/Lab впервые становятся не-null.
	[HarmonyPatch(typeof(DepotWindow), "Initialize", new Type[] { typeof(VehicleDepotLocation) })]
	public static class DepotWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(DepotWindow __instance)
		{
			BindTo(__instance, ((VehicleDestinationLocation)__instance.Location)?.Building);
		}
	}

	[HarmonyPatch(typeof(StationWindow), "Initialize", new Type[] { typeof(VehicleStationLocation) })]
	public static class StationWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(StationWindow __instance)
		{
			BindTo(__instance, ((VehicleDestinationLocation)__instance.Location)?.Building);
		}
	}

	[HarmonyPatch(typeof(MineWindow), "Initialize", new Type[] { typeof(Mine) })]
	public static class MineWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(MineWindow __instance)
		{
			BindTo(__instance, __instance.Mine);
		}
	}

	[HarmonyPatch(typeof(DeviceWindow), "Initialize", new Type[] { typeof(Device) })]
	public static class DeviceWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(DeviceWindow __instance)
		{
			BindTo(__instance, __instance.Device);
		}
	}

	[HarmonyPatch(typeof(WarehouseWindow), "Initialize", new Type[] { typeof(Warehouse) })]
	public static class WarehouseWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(WarehouseWindow __instance)
		{
			BindTo(__instance, __instance.Warehouse);
		}
	}

	[HarmonyPatch(typeof(LabWindow), "Initialize", new Type[] { typeof(Lab) })]
	public static class LabWindow_AuthorBadge_Bind_Patch
	{
		private static void Postfix(LabWindow __instance)
		{
			BindTo(__instance, __instance.Lab);
		}
	}

	// Гейт «сеть вообще не активна» — ровно то условие, по которому сам презентер прячет бейдж
	// в Refresh (net == null || !net.IsActive → SetBadgeVisible(false)). AuthorBadge, в отличие
	// от OwnerBadge с его IsSeparate, работает во всех сетевых режимах, поэтому гейт — по
	// активности сети: без него в чистой одиночке, где бейдж не может показаться никогда,
	// каждое открытое окно таскало скрытый GameObject с Update-тиком и Refresh раз в секунду.
	// Отключение/возврат сети при открытом окне не страдает: презентер, повешенный при живой
	// сети, переживает паузу и возвращается сам (CanvasGroup, см. SetBadgeVisible в презентере).
	private static void AttachBadge(Component window)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return;
		}
		AuthorBadgePresenter.Attach(window);
	}

	private static void BindTo(Component window, Building building)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				// Attach при неактивной сети презентер не вешал — искать нечего (иначе в одиночке
				// лог «bind skipped, no presenter» молотил бы на каждое открытое окно)
				return;
			}
			if (building == null)
			{
				return;
			}
			var badge = window.GetComponentInChildren<AuthorBadgePresenter>(true);
			if (badge != null)
			{
				badge.Bind(building);
			}
			else
			{
				MpLog.Info($"AuthorBadge: bind skipped, no presenter found on {window.GetType().Name}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"author badge bind failed: {ex.Message}");
		}
	}
}

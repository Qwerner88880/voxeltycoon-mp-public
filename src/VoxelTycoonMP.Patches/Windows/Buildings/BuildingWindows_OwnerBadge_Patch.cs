using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

/// <summary>Бейдж владельца на окнах зданий в отдельном режиме (шахты,
/// устройства, склады, лаборатории). Машины/станции/депо — отдельными
/// патчами; дороги/треки и городские объекты — без бейджа по определению.
/// Attach() — в InitializeFrame (там уже есть HeaderContainer). Bind() —
/// в приватном Initialize(...), т.к. Mine/Device/Warehouse/Lab становятся
/// не-null только там, уже ПОСЛЕ InitializeFrame (см. AuthorBadge_Patch.cs —
/// тот же баг обнаружен и разобран по логам на StationWindow).</summary>
public static class BuildingWindows_OwnerBadge_Patch
{
	[HarmonyPatch(typeof(MineWindow), "InitializeFrame")]
	public static class MineWindow_OwnerBadge_Patch
	{
		private static void Postfix(MineWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(DeviceWindow), "InitializeFrame")]
	public static class DeviceWindow_OwnerBadge_Patch
	{
		private static void Postfix(DeviceWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(WarehouseWindow), "InitializeFrame")]
	public static class WarehouseWindow_OwnerBadge_Patch
	{
		private static void Postfix(WarehouseWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(LabWindow), "InitializeFrame")]
	public static class LabWindow_OwnerBadge_Patch
	{
		private static void Postfix(LabWindow __instance)
		{
			AttachBadge(__instance);
		}
	}

	[HarmonyPatch(typeof(MineWindow), "Initialize", new Type[] { typeof(Mine) })]
	public static class MineWindow_OwnerBadge_Bind_Patch
	{
		private static void Postfix(MineWindow __instance)
		{
			BindBadge(__instance, __instance.Mine);
		}
	}

	[HarmonyPatch(typeof(DeviceWindow), "Initialize", new Type[] { typeof(Device) })]
	public static class DeviceWindow_OwnerBadge_Bind_Patch
	{
		private static void Postfix(DeviceWindow __instance)
		{
			BindBadge(__instance, __instance.Device);
		}
	}

	[HarmonyPatch(typeof(WarehouseWindow), "Initialize", new Type[] { typeof(Warehouse) })]
	public static class WarehouseWindow_OwnerBadge_Bind_Patch
	{
		private static void Postfix(WarehouseWindow __instance)
		{
			BindBadge(__instance, __instance.Warehouse);
		}
	}

	[HarmonyPatch(typeof(LabWindow), "Initialize", new Type[] { typeof(Lab) })]
	public static class LabWindow_OwnerBadge_Bind_Patch
	{
		private static void Postfix(LabWindow __instance)
		{
			BindBadge(__instance, __instance.Lab);
		}
	}

	private static void AttachBadge(UnityEngine.Component window)
	{
		try
		{
			// Гейт по активности сети, как у AuthorBadge (AttachBadge) и Depot/Station-патчей
			// этого же бейджа: сеть жива и в coop, и в separate, поэтому окно, открытое в coop,
			// получает бейдж сразу — после миграции coop→separate его покажет собственный Refresh
			// презентера (окно создаётся один раз: ShowUnique переиспользует его через FindWindow,
			// Initialize второй раз не вызовется; бывший гейт IsSeparate оставлял окно без бейджа
			// до переоткрытия). Пока режим не separate, Refresh прячет бейдж (CanvasGroup +
			// ignoreLayout). В чистой одиночке бейджа нет вовсе: без сети он не может появиться
			// никогда, а скрытый GameObject лишь таскал бы пустой ряд OwnershipRow и Update-тик.
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			OwnerBadgePresenter.Attach(window);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"{window.GetType().Name} badge failed: {ex.Message}");
		}
	}

	private static void BindBadge(UnityEngine.Component window, Building building)
	{
		try
		{
			// симметрично AttachBadge выше (как BindTo у AuthorBadge): сеть активна в любом
			// сетевом режиме, поэтому здание привязывается и в coop — после миграции coop→separate
			// Refresh бейджа покажет владельца уже открытого окна без его переоткрытия.
			// При неактивной сети Attach презентер не вешал — искать нечего.
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || building == null)
			{
				return;
			}
			var badge = window.GetComponentInChildren<OwnerBadgePresenter>(true);
			if (badge != null)
			{
				badge.Bind(building);
			}
			else
			{
				// Симметрично AuthorBadge_Patch.BindTo: до сюда мы дошли при живой сети, значит
				// Attach уже должен был создать презентер — его отсутствие регрессия.
				MpLog.Info($"OwnerBadge: bind skipped, no presenter found on {window.GetType().Name}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"{window.GetType().Name} badge bind failed: {ex.Message}");
		}
	}
}

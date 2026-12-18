using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Location ещё null в InitializeFrame — см. DepotWindow_OwnerBadge_Patch.cs / AuthorBadge_Patch.cs
[HarmonyPatch(typeof(StationWindow), "InitializeFrame")]
public static class StationWindow_OwnerBadge_Patch
{
	private static void Postfix(StationWindow __instance)
	{
		try
		{
			// Гейт по активности сети, как у эталонного AuthorBadge (AttachBadge) и как в
			// DepotWindow_OwnerBadge_Patch: сеть жива и в coop, и в separate, поэтому окно,
			// открытое в coop, получает бейдж сразу — после миграции coop→separate его покажет
			// собственный Refresh презентера (окно создаётся один раз: ShowFor переиспользует
			// его через FindWindow; бывший гейт IsSeparate оставлял окно без бейджа до
			// переоткрытия). В чистой одиночке бейджа нет вовсе: без сети он не может появиться
			// никогда, а скрытый GameObject лишь таскал бы пустой ряд OwnershipRow и Update-тик.
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			OwnerBadgePresenter.Attach(__instance);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StationWindow badge failed: {ex.Message}");
		}
	}
}

[HarmonyPatch(typeof(StationWindow), "Initialize", new Type[] { typeof(VehicleStationLocation) })]
public static class StationWindow_OwnerBadge_Bind_Patch
{
	private static void Postfix(StationWindow __instance)
	{
		try
		{
			// симметрично Attach выше (как BindTo у AuthorBadge): сеть активна в любом сетевом
			// режиме, поэтому здание привязывается и в coop — после миграции coop→separate
			// Refresh бейджа покажет владельца уже открытого окна без его переоткрытия.
			// При неактивной сети Attach презентер не вешал — искать нечего.
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			var building = ((VehicleDestinationLocation)__instance.Location)?.Building;
			if (building == null)
			{
				return;
			}
			var badge = __instance.GetComponentInChildren<OwnerBadgePresenter>(true);
			if (badge != null)
			{
				badge.Bind(building);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StationWindow badge bind failed: {ex.Message}");
		}
	}
}

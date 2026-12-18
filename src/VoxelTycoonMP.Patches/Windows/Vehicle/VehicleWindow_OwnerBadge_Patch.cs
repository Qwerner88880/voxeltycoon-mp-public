using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Бейдж компании-владельца в окне машины. У здания в coop владелец скрыт, но у машины
// это единственная нижняя строка, поэтому крепим бейдж и в coop; в одиночке без сети он не нужен.
// Vehicle присваивается окну только в Initialize (в InitializeFrame он ещё null),
// поэтому и крепление, и привязка бейджа делаются одним Postfix на Initialize —
// к этому моменту фрейм окна уже построен (InitializeFrame был раньше).
[HarmonyPatch(typeof(VehicleWindow), "Initialize", new Type[] { typeof(Vehicle) })]
public static class VehicleWindow_OwnerBadge_Patch
{
	private static void Postfix(VehicleWindow __instance)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			var vehicle = __instance.Vehicle;
			if (vehicle == null)
			{
				return;
			}
			var badge = OwnerBadgePresenter.Attach(__instance);
			if (badge != null)
			{
				badge.Bind(vehicle);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleWindow badge failed: {ex.Message}");
		}
	}
}

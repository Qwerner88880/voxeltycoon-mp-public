using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// В выборе маршрута не показываются маршруты других компаний.
[HarmonyPatch(typeof(VehicleRoutePickerItem), "Initialize")]
public static class VehicleRoutePickerItem_OwnFilter_Patch
{
	private static bool Prefix(VehicleRoutePickerItem __instance, VehicleRoute route)
	{
		if (ForeignReadOnly.IsForeignRoute(route))
		{
			UnityEngine.Object.Destroy(__instance.gameObject);
			return false;
		}
		return true;
	}
}

using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// В фильтре маршрутов не показываются маршруты других компаний.
[HarmonyPatch(typeof(VehicleRouteFilterPickerItem), "Initialize")]
public static class VehicleRouteFilterPickerItem_OwnFilter_Patch
{
	private static bool Prefix(VehicleRouteFilterPickerItem __instance, VehicleRoute route)
	{
		if (ForeignReadOnly.IsForeignRoute(route))
		{
			UnityEngine.Object.Destroy(__instance.gameObject);
			return false;
		}
		return true;
	}
}

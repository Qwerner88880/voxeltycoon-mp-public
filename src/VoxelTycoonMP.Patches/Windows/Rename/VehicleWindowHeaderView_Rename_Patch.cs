using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Переименование поезда или машины в её окне
[HarmonyPatch(typeof(VehicleWindowHeaderView), "Rename")]
public static class VehicleWindowHeaderView_Rename_Patch
{
	private static bool Prefix(string newName, Vehicle ____vehicle)
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost || string.IsNullOrWhiteSpace(newName)
			|| RenameSync.SendVehicleIntent(____vehicle, newName);
	}

	private static void Postfix(Vehicle ____vehicle)
	{
		VehicleSync.SendLifecycleAdded(____vehicle);
	}
}

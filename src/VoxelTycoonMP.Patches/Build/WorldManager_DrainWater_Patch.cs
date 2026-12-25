using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Инструмент «осушить воду» обновления 25.12 зовёт не FlattenHeight, а DrainWater.
// На клиенте не даём применить правку локально: та же очередь TerrainSync, что у рельефа.
[HarmonyPatch(typeof(WorldManager), "DrainWater")]
public static class WorldManager_DrainWater_Patch
{
	private static bool Prefix(Xz xz, bool preview = false)
	{
		if (preview || BuildCapture.Active || TrackCapture.Current != null)
		{
			return true;
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return true;
		}
		int groundHeight = Manager<WorldManager>.Current.GetGroundHeight(xz);
		if (TerrainSync.Capture(TerrainSync.Op.Drain, xz.X, groundHeight, xz.Z))
		{
			return false;
		}
		return true;
	}
}

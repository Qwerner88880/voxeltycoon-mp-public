using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Подъём рельефа инструментом: клиент не меняет сам, а отправляет правку хосту.
[HarmonyPatch(typeof(WorldManager), "RaiseHeight")]
public static class WorldManager_RaiseHeight_Patch
{
	private static bool Prefix(Xyz xyz, bool emitDust, bool preview)
	{
		if (!preview)
		{
			TerrainLinks.Touch(xyz.X, xyz.Z);
		}
		if (!emitDust || preview || BuildCapture.Active || TrackCapture.Current != null)
		{
			return true;
		}
		return !TerrainSync.Capture(TerrainSync.Op.Raise, xyz.X, xyz.Y, xyz.Z);
	}
}

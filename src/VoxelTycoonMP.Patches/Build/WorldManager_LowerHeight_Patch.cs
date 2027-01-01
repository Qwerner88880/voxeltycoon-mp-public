using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Опускание рельефа инструментом: клиент не меняет сам, а отправляет правку хосту.
[HarmonyPatch(typeof(WorldManager), "LowerHeight")]
public static class WorldManager_LowerHeight_Patch
{
	private static bool Prefix(Xyz xyz, bool emitDust, bool preview = false)
	{
		if (!preview)
		{
			TerrainLinks.Touch(xyz.X, xyz.Z);
		}
		if (!emitDust || preview || BuildCapture.Active || TrackCapture.Current != null)
		{
			return true;
		}
		return !TerrainSync.Capture(TerrainSync.Op.Lower, xyz.X, xyz.Y, xyz.Z);
	}
}

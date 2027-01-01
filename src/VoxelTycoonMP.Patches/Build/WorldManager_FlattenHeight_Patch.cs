using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Выравнивание клетки рельефа: внутри стройки запоминается для сообщения, иначе уходит хосту как правка рельефа.
[HarmonyPatch(typeof(WorldManager), "FlattenHeight")]
public static class WorldManager_FlattenHeight_Patch
{
	private static bool Prefix(Xyz xyz, bool emitDust, out bool __state, bool preview = false)
	{
		__state = false;
		if (!preview)
		{
			TerrainLinks.Touch(xyz.X, xyz.Z);
		}
		if (emitDust && !preview && TrackCapture.Current != null)
		{
			TrackBuildSync.RecordFlatten(xyz.X, xyz.Y, xyz.Z);
			return true;
		}
		var net = ModEntry.Net;
		if ((net?.IsActive ?? false) && emitDust && !preview && BuildCapture.Active)
		{
			BuildCapture.FlattenTargets.Add(xyz.X);
			BuildCapture.FlattenTargets.Add(xyz.Y);
			BuildCapture.FlattenTargets.Add(xyz.Z);
			return net.IsHost;
		}
		if (emitDust && !preview && net != null && net.IsActive && !BuildCapture.Active)
		{
			if (TerrainSync.Capture(TerrainSync.Op.Flatten, xyz.X, xyz.Y, xyz.Z))
			{
				return false;
			}
			if (net.IsHost && !TerrainSync.SuppressCapture)
			{
				// хост записал кваду op=0 и выполняет оригинал, а игровой FlattenHeight
				// сам зовёт LowerHeight/RaiseHeight с теми же аргументами (game_full
				// WorldManager.cs:53-59) — их префиксы записали бы ту же правку второй
				// раз (op=1/2). Гасим захват на время оригинала; Finalizer вернёт
				TerrainSync.SuppressCapture = true;
				__state = true;
			}
			return true;
		}
		return true;
	}

	// finally-семантика Harmony: выполняется и при исключении в оригинале, и при
	// пропущенном оригинале — иначе SuppressCapture залип бы и глушил все захваты
	// до конца сессии
	private static void Finalizer(bool __state)
	{
		if (__state)
		{
			TerrainSync.SuppressCapture = false;
		}
	}
}

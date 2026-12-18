using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Склад не регистрируется в сети складов дважды.
[HarmonyPatch(typeof(StorageNetworkManager), "RegisterStorage")]
public static class StorageNetworkManager_RegisterStorage_Patch
{
	private static readonly FieldInfo StoragesField = typeof(StorageNetworkManager).GetField("_storages",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static bool Prefix(StorageNetworkManager __instance, IStorage storage)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			// _storages — публичный UniqueList<IStorage> (game StorageNetworkManager.cs:115),
			// поэтому Contains вызывается напрямую, без reflection-поиска метода и Invoke на каждый вызов
			if (StoragesField?.GetValue(__instance) is UniqueList<IStorage> storages && storages.Contains(storage))
			{
				return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StorageNetworkManager_RegisterStorage_Patch.Prefix failed: {ex.Message}");
		}
		return true;
	}
}

using HarmonyLib;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Перед загрузкой другого мира текущая сессия закрывается.
[HarmonyPatch(typeof(SaveManager), "Load")]
public static class SaveManager_Load_Patch
{
	private static void Prefix()
	{
		SaveManager_StartNewGame_Patch.CloseLiveSessionBeforeWorldSwitch();
		SessionController.RecordLoadAttempt();
	}
}

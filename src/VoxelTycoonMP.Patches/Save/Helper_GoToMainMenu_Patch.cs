using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Выход в главное меню: хост закрывает сессию, клиент отключается и видит пункт «переподключиться».
[HarmonyPatch(typeof(Helper), "GoToMainMenu")]
public static class Helper_GoToMainMenu_Patch
{
	private static void Prefix()
	{
		try
		{
			if (SessionController.Role == SessionRole.Host)
			{
				SaveManager_StartNewGame_Patch.CloseLiveSessionBeforeWorldSwitch();
			}
			else if (SessionController.Role == SessionRole.Client && ModEntry.Net != null && ModEntry.Net.IsActive)
			{
				ModEntry.OpenReconnectMenuWindow();
				SaveManager_StartNewGame_Patch.CloseLiveSessionBeforeWorldSwitch();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"GoToMainMenu close failed: {ex.Message}");
		}
	}
}

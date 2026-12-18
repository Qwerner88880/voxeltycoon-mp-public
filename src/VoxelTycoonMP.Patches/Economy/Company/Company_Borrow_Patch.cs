using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Взять заём: клиент шлёт просьбу хосту; чужой компании — отказ.
[HarmonyPatch(typeof(Company), "Borrow")]
public static class Company_Borrow_Patch
{
	private static bool Prefix(Company __instance, int count)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		try
		{
			if (__instance == Company.Current)
			{
				// Неготовый клиент: заём не отправляется молча — сообщаем игроку
				// (как HqUpgradeIntentSender/ReplacementSettingsIntentSender)
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return false;
				}
				ModEntry.SendLoanIntent(borrow: true, count);
				return false;
			}
			ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"Company_Borrow patch: {ex.Message}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
			return false;
		}
	}
}

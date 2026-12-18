using System;
using HarmonyLib;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Клиент не делает автосохранений: мир хранит хост. Не делает их и мир, который ждёт
// восстановления после отката смены режима: постфикс объявил бы его «проверенным».
[HarmonyPatch(typeof(SaveManager), "Autosave")]
public static class SaveManager_Autosave_Patch
{
	private static bool Prefix(ref ExtendedSaveMetadata __result)
	{
		try
		{
			if (LiveTest.Active)
			{
				// живой прогон: мир тестового прогона не сохраняется — снимок для входа гостя
				// пишется отдельно (MpWorldSave), автосейв игры и мода молчит
				MpLog.Info("AUTOSAVE-BLOCKED: live test run");
				__result = null;
				return false;
			}
			if (ModeMigration.RollbackPending)
			{
				MpLog.Error("AUTOSAVE-BLOCKED: a rolled back mode change is pending — the world is not saved");
				__result = null;
				return false;
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				MpLog.Info("AUTOSAVE-BLOCKED: клиент не хранит локальных копий мира");
				// null из заблокированного автосейва никому не доходит: единственный
				// потребитель результата — «Reload game to apply changes» — на клиенте
				// перехватывается SettingsWindow_ReloadGame_Patch (уход в меню), а
				// таймерный вызыватель результат отбрасывает (GameController.TryAutosave)
				__result = null;
				return false;
			}
		}
		catch (Exception ex)
		{
			// сбой префикса ≠ отмена автосейва на хосте — теряли краш-безопасность
			MpLog.Error($"PREFIX-FAIL Autosave: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
		return true;
	}

	private static void Postfix(ExtendedSaveMetadata __result)
	{
		if (__result != null && !MpTaint.Active && !string.IsNullOrEmpty(__result.Filename))
		{
			MultiplayerState.LastVerifiedSave = __result.Filename;
			// фиксируем авторства и при автосейве (как в SaveManager_Save_Patch):
			// без MarkSaved рестарт с автосейва терял авторства построек, вошедших
			// в него (PersonalAuthorshipOnly делал их «чужими» навсегда)
			try
			{
				var netMark = ModEntry.Net;
				if (netMark != null && netMark.IsActive && netMark.IsHost)
				{
					MpMeta.MarkSaved(__result.Filename);
				}
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SaveManager_Autosave_Patch.Postfix: MarkSaved", swallowed);
			}
			// автосейв — тоже сохранение мира: журнал принадлежит ему (хук на Save
			// этот путь не покрывает)
			SaveManager_Save_Patch.OnWorldSaved(__result.Filename);
		}
		SaveManager_Save_Patch.PrecompressAfterHostSave(__result?.Filename);
	}
}

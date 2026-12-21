using System;
using System.IO;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.MainMenu.UI;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Штатная «Продолжить» берёт самый новый сейв без фильтра служебных _net-копий и грузит
// партию как обычный соло-мир. Для нашего resume-слота это второй, неочевидный путь:
// подменяем действие на тот же безопасный выбор, что и FindContinueSave, а если это
// сохранённая партия хоста — идём через ResumeParty (HostIntent, как у «Вернуться в партию»).
[HarmonyPatch(typeof(MainMenuFrame), "Continue")]
internal static class MainMenuFrame_Continue_Patch
{
	private static bool Prefix()
	{
		try
		{
			var metadata = SaveSync.FindContinueSave();
			if (metadata == null || !File.Exists(Path.Combine(SaveManager.SavesDirectory, metadata.Filename)))
			{
				return false;
			}
			string resumeSlot = MultiplayerState.ResumeHostSlot;
			if (string.IsNullOrEmpty(resumeSlot))
			{
				resumeSlot = MpSettings.Data.ResumeSlot;
			}
			if (!string.IsNullOrEmpty(resumeSlot)
				&& string.Equals(metadata.Filename, resumeSlot, StringComparison.OrdinalIgnoreCase))
			{
				MpConfirmDialogs.ShowLanHostWarning(ModEntry.ResumeParty);
				return false;
			}
			LoadGameHelper.TryLoad(metadata);
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MainMenuFrame.Continue prefix failed, falling back to native: {ex}");
			return true;
		}
	}
}

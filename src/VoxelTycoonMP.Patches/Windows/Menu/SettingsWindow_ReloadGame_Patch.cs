using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game;
using VoxelTycoon.Game.UI;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// «Reload game to apply changes» (смена языка/темы): ваниль перезагружает мир
// через автосейв, но на клиенте он заблокирован (SaveManager_Autosave_Patch), и
// TryLoad(null) падал NRE — перезагрузка молча не происходила. Клиент уходит в
// меню штатным путём выхода из мира: Helper_GoToMainMenu_Patch закрывает сессию
// и оставляет пункт «переподключиться», язык/тема применяются уже в меню.
[HarmonyPatch(typeof(SettingsWindow), "ReloadGame")]
public static class SettingsWindow_ReloadGame_Patch
{
	private static bool Prefix()
	{
		// Мир, который ждёт восстановления после отката смены режима, не сохраняется
		// (SaveManager_Autosave_Patch): автосейв вернёт null, и перезагрузка игры через
		// него молча умирала с ошибкой в корутине — у хоста и в соло так же, как у клиента.
		// Вместо перезагрузки — объяснение: загрузить сохранение ещё раз
		if (SceneController.Current is GameController && ModeMigration.RollbackPending)
		{
			MpLog.Info("RELOAD-GAME: the world is waiting for a restore after a rolled back mode change — reload the save instead");
			ModEntry.ShowNotification(MpStrings.Get("mp_save_unavailable_rollback"));
			return false;
		}
		// только живой клиент в мире: соло/хост перезагружаются как ваниль
		// (автосейв хоста разрешён), а в меню ReloadGame сейвов не касается
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost && SceneController.Current is GameController)
		{
			MpLog.Info("RELOAD-GAME: клиент применяет настройки через меню (мир ведёт хост)");
			Helper.GoToMainMenu();
			return false;
		}
		return true;
	}
}

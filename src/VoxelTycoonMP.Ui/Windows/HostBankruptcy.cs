using VoxelTycoon;
using VoxelTycoon.Game;
using VoxelTycoon.Game.UI;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Компания хоста обанкротилась: он выбирает, закончить игру для всех или играть дальше с долгом.
internal static class HostBankruptcy
{
	internal static void Ask()
	{
		var time = LazyManager<TimeManager>.Current;
		bool wasPaused = time.ForcedPause;
		bool finishing = false;
		time.ForcedPause = true;
		MpLog.Info("BANKRUPTCY host: asked to finish or to continue in debt");
		MpConfirmDialogs.ShowHostBankrupt(() =>
		{
			finishing = true;
			MpLog.Info("BANKRUPTCY host: finish");
			Finish();
		}, () =>
		{
			// закрытое без выбора окно — это «продолжить»: игра не должна пропасть случайно
			if (!finishing)
			{
				time.ForcedPause = wasPaused;
			}
		});
	}

	// тот же проигрыш, что в игре: итоги и выход в меню; сессию закрывает Helper_GoToMainMenu_Patch
	private static void Finish()
	{
		LazyManager<TimeManager>.Current.ForcedPause = true;
		((GameController)SceneController.Current).SuppressAutosave = true;
		LoosingWindow.Spawn().Closed += Helper.GoToMainMenu;
	}
}

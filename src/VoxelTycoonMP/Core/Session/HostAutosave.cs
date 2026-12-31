using System;
using VoxelTycoon.Game;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Автосейв хоста — правило партии: интервал хранится в MpMeta.Current.AutosaveMinutes,
// пишется в мету слота и рассылается клиентам сообщением PartyRules.
internal sealed class HostAutosave
{
	private bool _hostAutosaveSuppressed;

	// Пока хост раздаёт мир, автосейвом партии владеет только мод (интервал из
	// «Игроки → Игра»): ванильный TryAutosave иначе пишет свои слоты по 15 минутам
	// и после краха может перебить resume-слот в «Продолжить». После выхода из
	// хостинга возвращаем ванильный автосейв, если его не подавил taint/клиент.
	internal void SyncHostAutosaveSuppression()
	{
		var controller = SceneController.Current as GameController;
		if (controller == null)
		{
			return;
		}
		bool hosting = SessionController.Role == SessionRole.Host && SessionContext.Net != null && SessionContext.Net.IsActive && SessionContext.Net.IsHost;
		if (hosting)
		{
			if (!controller.SuppressAutosave)
			{
				controller.SuppressAutosave = true;
				_hostAutosaveSuppressed = true;
				MpLog.Info("Host: vanilla autosave suppressed — the mod autosave interval owns the party");
			}
			return;
		}
		if (!_hostAutosaveSuppressed)
		{
			return;
		}
		_hostAutosaveSuppressed = false;
		if (!MpTaint.Active && !(SessionContext.Net != null && SessionContext.Net.IsActive && !SessionContext.Net.IsHost))
		{
			controller.SuppressAutosave = false;
			MpLog.Info("Host: vanilla autosave restored after hosting");
		}
	}

	public static void SetAutosaveMinutes(int minutes)
	{
		try
		{
			if (minutes != 0 && minutes != 5 && minutes != 10 && minutes != 20 && minutes != 30)
			{
				MpLog.Error($"SetAutosaveMinutes: unsupported interval {minutes}");
				return;
			}
			NetSession net = SessionContext.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			// Сначала выравниваем кэш меты на текущий слот: SaveCurrentRules иначе
			// подхватил бы файл, записанный автосейвом в другой слот, и отбросил новое
			// значение интервала.
			string saveFilename = Permissions.MetaSaveFilename;
			if (!string.IsNullOrEmpty(saveFilename))
			{
				MpMeta.LoadOrCreate(saveFilename);
			}
			MpMeta.Current.AutosaveMinutes = minutes;
			bool rulesSaved = string.IsNullOrEmpty(saveFilename) || MpMeta.SaveCurrentRules(saveFilename);
			if (!rulesSaved)
			{
				MpToasts.Show(MpStrings.Get("mp_rules_save_failed"));
			}
			net.Broadcast(MpJson.Serialize(MpMeta.ToMessage()));
			MpLog.Info($"Autosave interval set to {minutes} min (rules saved={rulesSaved})");
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetAutosaveMinutes failed: {ex.Message}");
			MpToasts.Show(MpStrings.Get("mp_rules_save_failed"));
		}
	}
}

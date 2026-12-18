using System;
using VoxelTycoon;
using VoxelTycoon.Game;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Мир испорчен неоткатываемым сбоем: блокирует команды и выводит игроков из мира.
public static class MpTaint
{
	public static bool Active;

	private static bool Locked;

	private static bool _loadAttempted;

	public static readonly string TaintKickMarker = "MP_TAINT_KICK";

	public static bool CommandsBlocked => Active;

	public static void Begin(string reason)
	{
		if (Active)
		{
			return;
		}
		Active = true;
		MpLog.Error($"TAINTED: мир повреждён (частичная мутация без отката). Причина: {reason}");
		try
		{
			if (LazyManager<TimeManager>.IsInitialized)
			{
				LazyManager<TimeManager>.Current.ForcedPause = true;
			}
			try
			{
				UnityEngine.Object.FindObjectOfType<GameController>().SuppressAutosave = true;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MpTaint.Begin: Object.FindObjectOfType failed: {ex.Message}");
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.HasAudience())
			{
				// Кадр обязан встать в транспорт до остановки: за ним в том же стеке вызова
				// идёт загрузка проверенного сейва, а с ней EndHosting и Net.Stop — обычная
				// рассылка асинхронна и до гостей не доезжала
				net.BroadcastBeforeStop(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.Tainted,
					Reason = TaintKickMarker
				}));
			}
			ModEntry.NotifyStatic(MpStrings.Get("mp_tainted_message"));
		}
		catch (Exception ex)
		{
			MpLog.Error($"TAINTED notify failed: {ex.Message}");
		}
		if (_loadAttempted)
		{
			LockDown(MpStrings.Get("mp_taint_reason_refail"));
			return;
		}
		_loadAttempted = true;
		try
		{
			string verified = MultiplayerState.LastVerifiedSave;
			if (string.IsNullOrEmpty(verified))
			{
				LockDown(MpStrings.Get("mp_taint_reason_no_save"));
				return;
			}
			var metadata = SaveManager.GetAllMetadata<ExtendedSaveMetadata>()
				.Find(x => x.Filename == verified);
			if (metadata == null)
			{
				LockDown(MpStrings.Get("mp_taint_reason_missing_file", verified));
				return;
			}
			MpLog.Info($"TAINTED: загружаю проверенный сейв {verified}");
			EditSaveMetadataWindow.GetPacksForSave(metadata, out var packIds, out var missingPacks);
			if (missingPacks.Count > 0)
			{
				LockDown(MpStrings.Get("mp_taint_reason_packs"));
			}
			else
			{
				LoadGameHelper.Load(metadata, packIds);
			}
		}
		catch (Exception ex)
		{
			LockDown(MpStrings.Get("mp_taint_reason_load_failed", ex.Message));
		}
	}

	private static void LockDown(string reason)
	{
		Locked = true;
		MpLog.Error($"TAINTED LOCKED: {reason}");
		ModEntry.NotifyStatic(MpStrings.Get("mp_tainted_locked", reason));
	}

	public static void OnWorldStarted()
	{
		Active = Locked;
		_loadAttempted = Locked;
		MpLog.Info($"TAINTED: world started, active={Active} locked={Locked}");
	}

	/// <summary>Locked раньше не сбрасывался НИГДЕ — одна детекция порчи блокировала
	/// команды до перезапуска игры, даже в новых здоровых сессиях. Сброс при возврате
	/// в меню/старте новой сессии: lockdown уже сделал свою работу (выкинул из мира).</summary>
	public static void Reset()
	{
		if (Active || Locked)
		{
			MpLog.Info("TAINTED: state cleared on session/menu reset");
		}
		Active = false;
		Locked = false;
		_loadAttempted = false;
	}
}

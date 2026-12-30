using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Запрос хосту «впустить незнакомый Steam-аккаунт».
internal static class JoinRequests
{
	private sealed class State
	{
		// метки троттля не переживают смену сессии: первая попытка того же игрока
		// в новой партии — не «повтор в пределах 60 с»
		public readonly Dictionary<ulong, float> ShownAt = new();
	}

	private static readonly SessionData<State> World = new();

	private static Dictionary<ulong, float> _joinRequestShownAt => World.Current.ShownAt;

	private static NetSession Net => ModEntry.Net;

	private static SaveSync _saveSync => ModEntry.HostSaveSync;

	private static void ShowNotification(string message)
	{
		ModEntry.ShowNotification(message);
	}

	/// <summary>Хост: незнакомый Steam-аккаунт пытался войти при включённом списке доверенных.
	/// Показываем запрос; «Разрешить» добавляет игрока в общий список (во всех мирах хоста), и игрок,
	/// ждущий у двери, входит сам (SaveSync.TickDoor).</summary>
	public static void ShowJoinRequest(ulong steamId, string playerName, string releaseWatermark = null)
	{
		try
		{
			if (Net == null || !Net.IsActive || !Net.IsHost)
			{
				MpLog.Info("JOIN-REQUEST skipped: сеть не хостовая (" + steamId + ")");
				return;
			}
			if (SessionWhitelist.Contains(steamId))
			{
				MpLog.Info("JOIN-REQUEST skipped: " + steamId + " уже в списке доверенных");
				return;
			}
			float now = Time.unscaledTime;
			// ждущему у двери запрос показывается всегда: закрытое уведомление иначе оставляло бы его
			// ждать ответа, которого хост уже не может дать
			bool waiting = _saveSync?.IsWaitingAtDoor(steamId) == true;
			if (!waiting && _joinRequestShownAt.TryGetValue(steamId, out float shownAt) && now - shownAt < 60f)
			{
				MpLog.Info("JOIN-REQUEST skipped: повтор " + steamId + " в пределах 60 с");
				return;
			}
			_joinRequestShownAt[steamId] = now;
			string display = string.IsNullOrEmpty(playerName) ? steamId.ToString() : playerName;
			Action allow = () =>
			{
				string saveFilename = MpWorldSave.CurrentSlotFilename ?? MultiplayerState.LastVerifiedSave
					?? MultiplayerState.SelectedSaveFilename;
				bool added = SessionWhitelist.Add(steamId, playerName ?? "", saveFilename, out string addError);
				MpLog.Info("JOIN-REQUEST allow " + steamId + ": " + (added ? "добавлен" : "ошибка " + addError));
				if (added)
				{
					ShowNotification(MpStrings.Get(
						_saveSync?.IsWaitingAtDoor(steamId) == true ? "mp_wl_allowed_entering" : "mp_wl_allowed", display));
				}
				else
				{
					ShowNotification(MpStrings.Get("mp_wl_add_failed"));
				}
			};
			Action deny = () =>
			{
				MpLog.Info("JOIN-REQUEST deny " + steamId);
				_saveSync?.DeclineJoinRequest(steamId);
			};
			MpCornerNotifications.ShowJoinRequest(steamId, playerName, releaseWatermark, allow, deny);
			MpLog.Info("JOIN-REQUEST shown for " + steamId + " ('" + display + "')");
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("ModEntry.ShowJoinRequest", ex);
		}
	}
}

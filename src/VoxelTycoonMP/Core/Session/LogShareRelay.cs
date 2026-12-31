using System;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Общий лог: строки Info/Error обеих сторон складываются в один файл shared-*.log у каждого игрока
// (свои строки — с пометкой роли, чужие приходят сообщением LogShare). Объём мал: без VERBOSE.
internal static class LogShareRelay
{
	private sealed class LogShareState
	{
		public float NextAt;
	}

	private static readonly SessionData<LogShareState> LogShare = new();

	private static NetSession Net => SessionContext.Net;

	internal static void TickLogShare()
	{
		try
		{
			// LiveTest нуждается в постоянных LogShare-чанках даже при opt-in=false;
			// это только рантайм-флаг, MpSettings.Save() его не меняет.
			bool enabled = (MpSettings.Data.ShareLogs || LiveTest.Active) && Net != null && Net.IsActive;
			MpLog.ShareEnabled = enabled;
			if (!enabled || !Net.HasAudience() || Time.unscaledTime < LogShare.Current.NextAt)
			{
				return;
			}
			LogShare.Current.NextAt = Time.unscaledTime + 1.5f;
			string chunk = MpLog.TakeShareLines(300, 40000);
			if (string.IsNullOrEmpty(chunk))
			{
				return;
			}
			string label = Net.IsHost ? "host" : "guest";
			chunk = MpLog.RedactSharedText(chunk);
			MpLog.AppendShared(label + " (me)", chunk);
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.LogShare,
				LogText = chunk,
				LogFrom = label
			});
			if (Net.IsHost)
			{
				Net.BroadcastLow(json);
			}
			else
			{
				Net.SendToHost(json);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("ModEntry.TickLogShare", ex);
		}
	}
}

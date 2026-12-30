using System;
using VoxelTycoon;
using VoxelTycoon.Notifications;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Тост игроку: в мире — уведомление игры, в меню — диалог.
internal static class MpToasts
{
	internal static void Show(string message)
	{
		try
		{
			// Менеджер уведомлений живёт только в сцене мира. В главном меню тост было
			// некуда показать: отказ релизного гейта (срок, изменённый файл) оставался
			// невидимым — окно сети закрывалось, и ничего не происходило. Там то же
			// сообщение диалогом игры, каким меню пишет свой статус
			if (Manager<NotificationManager>.Current == null)
			{
				MpCornerNotifications.ShowMessage(message);
				return;
			}
			Manager<NotificationManager>.Current.Push(0, MpStrings.Get("mp_notification_title"), message, null, null);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Notify failed: {ex}");
		}
	}
}

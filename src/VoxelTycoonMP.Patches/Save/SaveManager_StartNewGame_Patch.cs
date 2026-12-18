using System;
using HarmonyLib;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Перед началом новой игры текущая сессия закрывается, текущий слот загрузки сбрасывается;
// resume последней партии хоста сохраняется (это отдельная кнопка главного меню).
[HarmonyPatch(typeof(SaveManager), "StartNewGame")]
public static class SaveManager_StartNewGame_Patch
{
	private static void Prefix()
	{
		CloseLiveSessionBeforeWorldSwitch();
		SessionController.RecordLoadAttempt();
		MpWorldSave.Reset();
	}

	internal static void CloseLiveSessionBeforeWorldSwitch()
	{
		try
		{
			if (SessionController.Role == SessionRole.Host)
			{
				// Испорченный мир (taintedWorld): полный разбор хостинга без чекпоинта,
				// resume-слота и SessionClosing — клиенты уже выкинуты Tainted-broadcast'ом
				// в MpTaint.Begin. Остальная очистка (Stop _saveSync, ResetStaticSessionState,
				// чат, курсоры) обязательна и здесь: раньше taint-ветка звала только Net.Stop +
				// ResetToSolo, и ~25 реестров прошлой сессии переживали смену мира (026-F2).
				ModEntry.EndHosting(taintedWorld: MpTaint.Active, worldSwitch: true);
			}
			else
			{
				if (SessionController.Role != SessionRole.Client || SaveSync.LoadingNetSave)
				{
					return;
				}
				ModEntry.OpenReconnectMenuWindow();
				try
				{
					var net = ModEntry.Net;
					if (net != null && net.IsActive && !net.IsHost && net.IsConnected)
					{
						// сеть останавливается следующей строкой: кадр ждёт постановки в транспорт
						net.SendBeforeStop(0, MpJson.Serialize(new NetMessage
						{
							Type = MsgType.PlayerLeaving,
							PlayerName = MpSettings.DisplayName
						}));
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SaveManager_StartNewGame_Patch.CloseLiveSessionBeforeWorldSwitch failed: {ex.Message}");
				}
				try
				{
					ModEntry.Net?.Stop();
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SaveManager_StartNewGame_Patch.CloseLiveSessionBeforeWorldSwitch: Net.Stop failed: {ex.Message}");
				}
				HostPeerRegistry.Clear();
				// ResetStaticSessionState обязателен при смене мира клиентом: _pending
				// в PendingCommands keyed ТОЛЬКО по opSeq, а новый хост шлёт ack с 1..
				// Тогда OnAck резолвил бы старую запись вместо новой — откатывал чужой
				// оптимистичный трек и запрашивал ресинк чужих obstacle'ов. Плюс
				// переживали LastTouchedByWorldSeq, _deferredConfirmWorldIds, буфер
				// релея призраков и метрики порядка (против нового хоста каждый
				// World-кадр давал ложный ORDER-GAP). Это прямое требование
				// PendingCommands.Reset: «Sent/Unknown записи не переживают смену мира».
				ModEntry.ResetStaticSessionStateForClientWorldSwitch();
				SessionController.ResetToSolo("client world switch");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CloseLiveSessionBeforeWorldSwitch failed: {ex.Message}");
		}
	}
}

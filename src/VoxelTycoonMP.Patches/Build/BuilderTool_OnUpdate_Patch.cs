using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Каждый кадр инструмента стройки: отдаёт призрак здания в предпросмотр для других игроков и завершает отложенное сообщение о постройке.
[HarmonyPatch(typeof(BuilderTool), "OnUpdate")]
public static class BuilderTool_OnUpdate_Patch
{
	private static readonly PropertyInfo GhostPropForPreview = AccessTools.Property(typeof(BuilderTool), "Ghost");

	private static void Postfix(BuilderTool __instance)
	{
		try
		{
			try
			{
				ModEntry.BuildPreview?.CaptureLocal(GhostPropForPreview?.GetValue(__instance, null), __instance);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuilderTool_OnUpdate_Patch.Postfix: BuildPreview.CaptureLocal failed: {ex.Message}");
			}
			FinishPendingBuildMessage();
		}
		finally
		{
			if (BuildCapture.Active)
			{
				BuildCapture.End();
			}
		}
	}

	// internal: драйвер живого прогона вызывает отправку сам — он подаёт призрак в BuildGhost без мыши
	// и без кадра инструмента (LiveTestScript.PlaceBuildingAsGuest)
	internal static void FinishPendingBuildMessage()
	{
		var net = ModEntry.Net;
		var pendingMsg = BuildCapture.PendingMsg;
		BuildCapture.PendingMsg = null;
		var pendingGhost = BuildCapture.PendingGhost;
		var pendingBuilt = BuildCapture.PendingBuilt;
		var pendingTool = BuildCapture.PendingTool;
		BuildCapture.PendingGhost = null;
		BuildCapture.PendingBuilt = null;
		BuildCapture.PendingTool = null;
		if (pendingMsg == null)
		{
			// Призрак без сообщения — клик, заблокированный по правам в Prefix BuildGhost:
			// утилизация отложена сюда, чтобы обвязка производного тула успела подписаться
			// на Removing (регистрация коннектора склада, локация станции/депо) — её снимет Remove().
			DisposePendingGhost(pendingGhost);
			return;
		}
		if (net == null || !net.IsActive)
		{
			return;
		}
		MpLog.Info($"FinishPendingBuildMessage: sending host build {pendingMsg.Type} asset={pendingMsg.AssetId}");
		if (BuildCapture.Take(out var flatten, out var obstacles))
		{
			pendingMsg.FlattenTargets = flatten ?? pendingMsg.FlattenTargets;
			pendingMsg.Obstacles = obstacles ?? pendingMsg.Obstacles;
		}
		if (!net.IsHost && pendingGhost != null)
		{
			var buildingExtraDto = BuildingExtraSync.Capture(pendingGhost);
			if (buildingExtraDto != null)
			{
				if (pendingTool != null)
				{
					BuildingExtraSync.CaptureFromTool(pendingTool, buildingExtraDto);
				}
				pendingMsg.Extra = buildingExtraDto;
			}
			BuilderTool_OnBuildingGhost_Patch.PutBack(pendingTool, pendingGhost);
			// Призрак больше не нужен: хост построит настоящий по интенту. Утилизация через
			// Remove() — снимает регистрации, навешанные обвязкой производного тула (018-F2).
			DisposePendingGhost(pendingGhost);
		}
		if (net.IsHost)
		{
			FinishHostBuild(pendingMsg, pendingBuilt, pendingTool);
			return;
		}
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
		}
		else
		{
			net.SendToHost(MpJson.Serialize(pendingMsg));
		}
	}

	// Доводка постройки хоста до конца: автор, Extra со построенного здания, seq, журнал,
	// широковещание. Общий код для инструмента стройки (postfix BuildGhost оставил pending)
	// и драйвера живого прогона (он строит призрак сам, минуя тул) — постройки хоста уходят
	// пирам и в журнал одним кодом.
	internal static void FinishHostBuild(NetMessage pendingMsg, Building pendingBuilt, BuilderTool pendingTool)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || pendingMsg == null)
		{
			return;
		}
		if (MpOpContext.CurrentOpSeq == 0)
		{
			OperationStreams.BumpWorldSeq();
		}
		if (pendingBuilt != null)
		{
			// Хост строит локально мимо серверного обработчика BuildIntent (тот прогоняет только
			// чужие постройки от клиентов) — там же обычно фиксируется автор в AuthorshipRegistry.
			// Для своих построек хоста эта регистрация иначе не срабатывает вообще (баг-репорт:
			// свежепостроенный склад хоста — "Построил: неизвестно" вместо ника хоста).
			try
			{
				AuthorshipRegistry.Record(pendingBuilt, MpSettings.IdentityGuid);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuilderTool_OnUpdate_Patch.FinishHostBuild: AuthorshipRegistry.Record failed: {ex.Message}");
			}
			try
			{
				Chronicle.RecordHost(Chronicle.Verb.Built, $"asset:{pendingMsg.AssetId}", 1,
					pendingMsg.X, pendingMsg.Z, pendingMsg.OperationId, MpOpContext.PartialApply);
				long lastEventId = Chronicle.LastEventId;
				string chronicleJson = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
				if (!string.IsNullOrEmpty(chronicleJson))
				{
					net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.ChronicleEvent,
						Reason = chronicleJson
					}));
				}
			}
			catch (Exception exChronicle)
			{
				MpLog.Error($"BuilderTool_OnUpdate_Patch.FinishHostBuild: Chronicle failed: {exChronicle.Message}");
			}
			var capturedExtra = BuildingExtraSync.Capture(pendingBuilt);
			if (capturedExtra != null)
			{
				if (pendingTool != null)
				{
					BuildingExtraSync.CaptureFromTool(pendingTool, capturedExtra);
				}
				var extra = pendingMsg.Extra;
				if (extra?.NeighborTracks != null)
				{
					capturedExtra.NeighborTracks = extra.NeighborTracks;
					capturedExtra.NeighborTrackKind = extra.NeighborTrackKind;
				}
				pendingMsg.Extra = capturedExtra;
			}
		}
		// WorldSeq в кадр — фильтр свежести флита защищает постройки хоста
		if (MpOpContext.CurrentOpSeq == 0)
		{
			try
			{
				// seq уже набампен выше по ходу метода — один бамп на действие
				// (эталон TrackBuildSync.Finish); второй бамп делал в журнале дыру S+1,
				// и краш-реплей отклонялся уже на границе автосейва
				pendingMsg.WorldSeq = OperationStreams.WorldSeq;
			}
			catch (Exception exSeq)
			{
				MpLog.Dbg($"BuilderWorldSeq: {exSeq.Message}");
			}
		}
		string json = MpJson.Serialize(pendingMsg);
		// хост строит локально мимо клиентского op-потока: без записи в журнал операций
		// краш-восстановление и реконнект-реплей теряли бы все здания, построенные
		// самим хостом после последнего автосейва (паттерн TrackBuildSync.Finish)
		if (MpOpContext.CurrentOpSeq == 0)
		{
			OpJournal.Append(OperationStreams.WorldSeq, json);
		}
		net.Broadcast(json);
	}

	// Утилизация клиентского призрака через Building.Remove(), а не Object.Destroy: Remove()
	// дополнительно поднимает событие Removing, через которое склад снимает регистрацию
	// коннектора, а менеджер локаций убирает локацию станции/депо — все подписки сделаны
	// обвязкой производного тула вокруг base.BuildGhost(). Голый Object.Destroy оставлял их
	// висеть до перезагрузки мира. Призрак не Built, поэтому Remove() не трогает списки
	// клеток и менеджеры — тот же путь, что у самой игры в BuilderTool.RemoveGhost().
	private static void DisposePendingGhost(Building pendingGhost)
	{
		if (pendingGhost == null || pendingGhost.IsDestroyed)
		{
			return;
		}
		try
		{
			pendingGhost.Remove();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuilderTool_OnUpdate_Patch.DisposePendingGhost: Remove failed: {ex.Message}");
		}
	}
}

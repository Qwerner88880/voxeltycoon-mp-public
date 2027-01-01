using System;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Обработчики сообщений мира: снос, призраки стройки, сверка зданий, рельеф, сигналы, провода, рост городов.
internal sealed class WorldMessages
{
	private readonly DemolitionSync _demolitionSync;

	private readonly BuildPreviewSync _buildPreview;

	internal WorldMessages(DemolitionSync demolitionSync, BuildPreviewSync buildPreview)
	{
		_demolitionSync = demolitionSync;
		_buildPreview = buildPreview;
	}

	// MsgType.RemovalAnalysisRequest
	internal void HandleCase_RemovalAnalysisRequest(NetMessage msg, int senderPeerKey)
	{
		// null-safe нет-гард — так же в RemovalConfirm/Cancel/StatusRequest ниже: Removal-команды
		// журалируются, краш-реплей идёт до BeginHosting (Net==null), и Net.IsHost бросал NRE,
		// ломая реплей записи; мутацию в реплей несёт payload (RemovalFlow.JournalPayloadForReplay),
		// команда тихо гасится
		if (ModEntry.Net != null && ModEntry.Net.IsHost)
		{
			RemovalFlow.OnAnalysisRequest(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalPlan
	internal void HandleCase_RemovalPlan(NetMessage msg, int senderPeerKey)
	{
		RemovalFlow.OnRemovalPlan(msg);
	}

	// MsgType.RemovalConfirm
	internal void HandleCase_RemovalConfirm(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net != null && ModEntry.Net.IsHost)
		{
			RemovalFlow.OnConfirm(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalCancel
	internal void HandleCase_RemovalCancel(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net != null && ModEntry.Net.IsHost)
		{
			RemovalFlow.OnCancel(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalStatusRequest
	internal void HandleCase_RemovalStatusRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net != null && ModEntry.Net.IsHost)
		{
			RemovalFlow.OnStatusRequest(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.BuildGhostSync
	internal void HandleCase_BuildGhostSync(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			msg.ActorPlayerId = OperationStreams.PlayerIdOf(senderPeerKey);
			// незарегистрированный пир (PlayerIdOf→0 = id ХОСТА): его призрак не должен
			// показываться как превью самого хоста и ретранслироваться от его имени —
			// тот же guard, что у чата (CHAT-DISCARDED) и LookHere (LOOKHERE-DISCARDED);
			// собственные призраки хост идут в Broadcast напрямую, этот путь — только клиентский
			if (msg.ActorPlayerId == 0)
			{
				MpLog.Info($"GHOST-DISCARDED: peer {senderPeerKey} not registered");
				return;
			}
			// «призрак убран» приходит один раз и часто сразу за последним обновлением: под общим окном он терялся,
			// и призрак висел у остальных, пока не погаснет сам. Лимит тот же, счёт свой
			if (!HostRequestThrottle.Allow(senderPeerKey, msg.GhostValid ? HostRequestThrottle.BuildGhost : HostRequestThrottle.BuildGhostEnd, 0.05f))
			{
				return;
			}
			const int MaxGhostJsonLength = 256 * 1024;
			string rawGhostJson = MpJson.Serialize(msg);
			if (rawGhostJson.Length > MaxGhostJsonLength)
			{
				MpLog.Info($"GHOST-INPUT-DROPPED: peer {senderPeerKey} raw json {rawGhostJson.Length} over {MaxGhostJsonLength}");
				return;
			}
			// релей только одиночного призрака,
			// санитизированного хостом: клиентский вложенный GhostJsonBatch не
			// применяется и не ретранслируется (при единственном призраке сообщение
			// уходит получателям как есть — батч исполнялся у них с подделанными
			// ActorPlayerId/PlayerName), имя из реестра, план клампится по размеру
			msg.PlayerName = PlayerRegistry.NameOf(msg.ActorPlayerId);
			msg.GhostJsonBatch = null;
			if (msg.TrackSegments != null && msg.TrackSegments.Length > 400)
			{
				Array.Resize(ref msg.TrackSegments, 400);
			}
			if (msg.Bridges != null && msg.Bridges.Length > 400)
			{
				Array.Resize(ref msg.Bridges, 400);
			}
			// Кап релея на кадр ЦЕЛИКОМ, а не только на TrackSegments/Bridges: остальные
			// поля (Extra со вложенными путями платформ, AssetName, LocationName) клампов
			// не имеют, а кадр до 32 МБ (MaxFrameSize) хост положил бы в релей и на каждом
			// FlushGhostRelay (10 Гц) рассылал каждому пиру. Максимум, который ещё допускают
			// клампы 400/400, и тяжёлый легитимный Extra станции — до ~120 КБ, потолок 256 КБ
			// берёт их с запасом; свыше — crafted-вход: призрак не показывается и не
			// ретранслируется (семантика «за потолком — отказ» BuildIntentPayloadOverCap)
			string ghostJson = MpJson.Serialize(msg);
			if (ghostJson.Length > MaxGhostJsonLength)
			{
				MpLog.Info($"GHOST-RELAY-DROPPED: peer {senderPeerKey} json {ghostJson.Length} over {MaxGhostJsonLength}");
				return;
			}
			_buildPreview.HandleRemote(msg);
			GhostRelay.Keep(senderPeerKey, ghostJson);
			return;
		}
		if (msg.GhostJsonBatch != null)
		{
			string[] ghostJsonBatch = msg.GhostJsonBatch;
			foreach (string json in ghostJsonBatch)
			{
				try
				{
					_buildPreview.HandleRemote(MpJson.Deserialize<NetMessage>(json));
				}
				catch (Exception ex)
				{
					// отображение одного игрока из батча не разобрано: следующий батч перезапишет
					MpLog.Swallowed("ModEntry.HandleCase_BuildGhostSync: batch item", ex);
				}
			}
		}
		else
		{
			_buildPreview.HandleRemote(msg);
		}
	}

	// MsgType.BuildingFleet
	internal void HandleCase_BuildingFleet(NetMessage msg, int senderPeerKey)
	{
		WorldSyncClient.OnFleet(msg);
		// прогресс ресинка закрывает только полная форма (BuildingRefs != null — тот же
		// дискриминатор, что в WorldSyncClient.OnFleet): heartbeat без списка (WorldSyncHost,
		// keepalive ≤15 c) не содержит ни одного здания и раньше закрывал _resyncGotBuildings
		// впустую — перепосылка BuildingResyncRequest прекращалась до получения флота
		if (msg.BuildingRefs != null)
		{
			WorldRecovery.MarkResyncProgress(buildings: true);
		}
	}

	// MsgType.BuildingResyncRequest
	internal void HandleCase_BuildingResyncRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			if (msg.BuildingRefs != null && msg.BuildingRefs.Length != 0)
			{
				// адресные батчи законно идут подряд (зависимости, удаление) — только потолок
				if (msg.BuildingRefs.Length > 4096)
				{
					Array.Resize(ref msg.BuildingRefs, 4096);
				}
				WorldSyncHost.AnswerResync(msg, senderPeerKey);
			}
			else
			{
				// полная выборка построек на главном потоке + новый поток на каждый запрос
				// полный список — тяжёлая операция: с чанка 0 не чаще раза в 30 с на клиента (резюм с чанка k>0 — как раньше)
				if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.BuildingStream, msg.ChunkIndex == 0 ? 30f : 3f))
				{
					return;
				}
				WorldSyncHost.StreamFleet(senderPeerKey, msg.ChunkIndex);
			}
		}
	}

	// MsgType.BuildingZonesRequest
	internal void HandleCase_BuildingZonesRequest(NetMessage msg, int senderPeerKey)
	{
		if (msg.StateHealGroups != null)
		{
			LinkCheckHost.Answer(msg, senderPeerKey);
			return;
		}
		WorldSyncHost.AnswerZonesRequest(msg, senderPeerKey);
	}

	// MsgType.BuildingZones
	internal void HandleCase_BuildingZones(NetMessage msg, int senderPeerKey)
	{
		if (msg.StateHealGroups != null)
		{
			LinkCheckGuest.OnMessage(msg);
			return;
		}
		WorldSyncClient.OnZones(msg, senderPeerKey);
	}

	// MsgType.DemolishConfirmed
	internal void HandleCase_DemolishConfirmed(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide — снос восстанавливается краш-реплеем
		if (ModEntry.HostApplySide)
		{
			if (_demolitionSync.Apply(msg) && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(msg));
			}
		}
		else
		{
			RenameSync.ForgetRemoved(msg.Obstacles);
			_demolitionSync.Apply(msg);
		}
	}

	// MsgType.CityBuildingBuilt
	internal void HandleCase_CityBuildingBuilt(NetMessage msg, int senderPeerKey)
	{
		CityGrowthSync.ApplyCityBuilding(msg);
	}

	// MsgType.CityTrackBuilt
	internal void HandleCase_CityTrackBuilt(NetMessage msg, int senderPeerKey)
	{
		CityGrowthSync.ApplyCityTrack(msg);
	}

	// MsgType.TerrainEditIntent
	internal void HandleCase_TerrainEditIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей идёт до BeginHosting — раньше ветка хоста
		// (и заряд денег) была недостижима в реплее, а Net==null давал NRE
		if (ModEntry.HostApplySide)
		{
			if (msg.FlattenTargets != null)
			{
				for (int i = 0; i + 3 < msg.FlattenTargets.Length; i += 4)
				{
					MpOpContext.NoteTouched(ObjectVersions.ZoneKey(msg.FlattenTargets[i + 1], msg.FlattenTargets[i + 3]));
				}
			}
			TerrainSync.ApplyIntentOnHost(msg);
		}
		else
		{
			TerrainSync.ApplyFromHost(msg);
		}
	}

	// MsgType.TNTIntent
	internal void HandleCase_TNTIntent(NetMessage msg, int senderPeerKey)
	{
		string side = (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost) ? "host"
			: (ModEntry.ReplayingJournal && ModEntry.Net == null) ? "crash-replay"
			: "client";
		MpLog.Info($"TNT @ {msg.X},{msg.Y},{msg.Z} radius={msg.BuildPrice} by {side}");
		// HostApplySide вместо Net.IsHost: краш-реплей идёт ДО BeginHosting
		// (Net==null) — старая проверка падала NRE и записанный TNT не применялся
		// (сторона — только метка лога выше). Обе стороны применяют одинаково; право
		// Demolish хост проверил в Handle()
		MiscIntents.ApplyTnt(msg);
	}

	// MsgType.RailElectrificationIntent
	internal void HandleCase_RailElectrificationIntent(NetMessage msg, int senderPeerKey)
	{
		MiscIntents.ApplyRailElectrification(msg);
	}

	// MsgType.ConveyorFlipIntent
	internal void HandleCase_ConveyorFlipIntent(NetMessage msg, int senderPeerKey)
	{
		MiscIntents.ApplyConveyorFlip(msg);
	}

	// MsgType.WireSyncMsg
	internal void HandleCase_WireSyncMsg(NetMessage msg, int senderPeerKey)
	{
		// тип командный — конвейер открыл контекст (актёр от пира,
		// из записи журнала при реплее); в клиентской ветке (broadcast хоста)
		// host-ветки Apply не работают, контекст не нужен
		WireSync.Apply(msg);
	}

	// MsgType.SignalStatesSync
	internal void HandleCase_SignalStatesSync(NetMessage msg, int senderPeerKey)
	{
		SignalSync.ApplyStates(msg);
	}

	// MsgType.SignalSyncMsg
	internal void HandleCase_SignalSyncMsg(NetMessage msg, int senderPeerKey)
	{
		MpLog.Info($"SIGNAL {(msg.SignalRemoved ? "REMOVE" : "PLACE")} conn={msg.SignalConnection?.ConnectionIndex}");
		// тип командный (v179-таблица) — конвейер открыл контекст, отказ
		// уходит штатным ack; ручной BeginOp/DenyNonCommand убраны (v179-правка
		// хендлера не легла из-за падения скрипта).
		SignalSync.Apply(msg);
	}

	// MsgType.RenameIntent
	internal void HandleCase_RenameIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей восстанавливает и переименования
		if (ModEntry.HostApplySide)
		{
			RenameSync.ApplyIntent(msg);
		}
	}

	// MsgType.Renamed
	internal void HandleCase_Renamed(NetMessage msg, int senderPeerKey)
	{
		// живому хосту подтверждение не нужно: своё переименование игра применила сама;
		// в краш-реплее запись журнала — истина
		if (ModEntry.ReplayingJournal || !ModEntry.HostApplySide)
		{
			RenameSync.ApplyConfirmed(msg);
		}
	}
}

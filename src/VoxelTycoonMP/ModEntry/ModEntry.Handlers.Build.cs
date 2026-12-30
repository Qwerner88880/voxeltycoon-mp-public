using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Обработчики сообщений стройки: здания, пути, снос, рельеф, сигналы, провода, рост городов.
public partial class ModEntry
{
	// MsgType.RemovalAnalysisRequest
	private void HandleCase_RemovalAnalysisRequest(NetMessage msg, int senderPeerKey)
	{
		// null-safe нет-гард — так же в RemovalConfirm/Cancel/StatusRequest ниже: Removal-команды
		// журалируются, краш-реплей идёт до BeginHosting (Net==null), и Net.IsHost бросал NRE,
		// ломая реплей записи; мутацию в реплей несёт payload (RemovalFlow.JournalPayloadForReplay),
		// команда тихо гасится
		if (Net != null && Net.IsHost)
		{
			RemovalFlow.OnAnalysisRequest(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalPlan
	private void HandleCase_RemovalPlan(NetMessage msg, int senderPeerKey)
	{
		RemovalFlow.OnRemovalPlan(msg);
	}

	// MsgType.RemovalConfirm
	private void HandleCase_RemovalConfirm(NetMessage msg, int senderPeerKey)
	{
		if (Net != null && Net.IsHost)
		{
			RemovalFlow.OnConfirm(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalCancel
	private void HandleCase_RemovalCancel(NetMessage msg, int senderPeerKey)
	{
		if (Net != null && Net.IsHost)
		{
			RemovalFlow.OnCancel(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.RemovalStatusRequest
	private void HandleCase_RemovalStatusRequest(NetMessage msg, int senderPeerKey)
	{
		if (Net != null && Net.IsHost)
		{
			RemovalFlow.OnStatusRequest(msg, MpOpContext.ActorPeerKey);
		}
	}

	// MsgType.BuildGhostSync
	private void HandleCase_BuildGhostSync(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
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
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.BuildGhost, 0.05f))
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
			lock (_ghostRelayLock)
			{
				_ghostRelayLatest[senderPeerKey] = ghostJson;
			}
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
	private void HandleCase_BuildingFleet(NetMessage msg, int senderPeerKey)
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
	private void HandleCase_BuildingResyncRequest(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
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
	private void HandleCase_BuildingZonesRequest(NetMessage msg, int senderPeerKey)
	{
		WorldSyncHost.AnswerZonesRequest(msg, senderPeerKey);
	}

	// MsgType.BuildingZones
	private void HandleCase_BuildingZones(NetMessage msg, int senderPeerKey)
	{
		WorldSyncClient.OnZones(msg, senderPeerKey);
	}

	// MsgType.TrackBuildConfirmed
	private void HandleCase_TrackBuildConfirmed(NetMessage msg, int senderPeerKey)
	{
		MpLog.Info(
			$"TRACK-BEGIN kind={msg.TrackKind} build={msg.TrackSegments?.Length ?? 0} "
				+ $"remove={msg.RemovedSegments?.Length ?? 0} price={msg.BuildPrice:F0}");
		// HostApplySide — краш-реплей идёт до BeginHosting (Net неактивен),
		// пути/рельсы были крупнейшим классом невосстанавливаемых операций.
		// Права в реплее не перепроверяются: журнал уже прошёл их до краха
		if (HostApplySide && !ReplayingJournal && ModeMigration.MutationsBlocked)
		{
			MpLog.Info("TrackBuildConfirmed: denied — mode migration in progress");
			MpOpContext.Reject("no_rights_tracks");
			return;
		}
		if (HostApplySide && !ReplayingJournal && senderPeerKey != 0 && !TrackFloodGuard.TryConsume(senderPeerKey, msg))
		{
			MpOpContext.Reject("track_rate_limited");
			return;
		}
		if (HostApplySide)
		{
			// CompanyId==0 — истина «весь батч бесхозяйный» (остатки городских дорог
			// после сноса); легитимного живого отправителя 0 в separate нет (клиентский
			// Finish несёт Current.Id либо срезается гейтом отправителя, отдельные
			// клиенты перестройку не репортят). Бесхозяйно применяем только НЕЖИВЫЕ
			// записи — реплей/host-local (ActorPeerKey==0, зеркально городским путям
			// CityGrowthSync.ApplyCityTrack): прежний код приписывал их компании хоста
			// через MainRecord, переворачивая владение. Живой пир с 0 — фордж или
			// поломанный клиент: остаётся на старом fail-closed пути ниже (атрибуция
			// актора со списанием, иначе reject) — бесхозяйное применение гасит списание
			// (BuildSegments/ChargeHost игнорируют null) и живому трафику его открывать
			// нельзя
			if (CompanyRegistry.IsSeparate && msg.CompanyId == 0
				&& (ReplayingJournal ? MpOpContext.ReplayHostLocal : MpOpContext.ActorPeerKey == 0))
			{
				TrackSync.Apply(msg, null);
				return;
			}
			var actorCompany = CompanyOfActorOrFallback(msg.CompanyId);
			if (actorCompany == null && (CompanyRegistry.IsSeparate || ReplayingJournal))
			{
				MpLog.Info($"TRACK-DENIED: actor without company assignment (seq={msg.OpSeq})");
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			if (actorCompany != null)
			{
				msg.CompanyId = actorCompany.Id;
			}
			TrackSync.Apply(msg, actorCompany);
			return;
		}
		// separate: фолбэка нет — как у зданий (ClientCompanyOfRemoteBuild): компания
		// автора регистрируется только у хоста, у отставшего клиента Resolve==null,
		// фолбэк приписывал чужой путь локальной компании (рассинхрон владения) и
		// обезвечивал штатный defer-on-unknown-company в TrackSync.Apply; в coop
		// (одна компания) фолбэк безвреден
		TrackSync.Apply(msg, CompanyRegistry.IsSeparate
			? CompanyResolver.Resolve(msg.CompanyId)
			: CompanyResolver.Resolve(msg.CompanyId) ?? Company.Current);
		// исход применения различаем — раньше этот хвост выполнялся и при defer
		// (компания ещё неизвестна: сегменты НЕ применены, конвейер сам поставит
		// кадр в deferred-очередь на повтор), и при дедупе по OperationId (Apply
		// молча пропускает повтор): уведомления зависимостей, свежесть ключей мира
		// (ложная пометка LastTouchedByWorldSeq блокирует дозапрос «тронуто после
		// снимка флота») и снятие ClientApplyBroken начислялись кадру без
		// фактического применения. Флаги — те же, что читает FinishClientConfirmation;
		// дедуп-ветка ничего не помечает, поэтому применение подтверждаем по миру
		if (MpOpContext.ApplyDeferred || MpOpContext.PartialApply || MpOpContext.RejectedThisOp
			|| !TrackSegmentsAllStanding(msg))
		{
			return;
		}
		NotifyTrackSegmentsApplied(msg);
		NoteWorldTouchedTracks(msg);
		// успешное применение путей тоже снимает ClientApplyBroken — раньше
		// флаг держался до первого успешного BuildConfirmed (здания), и пока игроки
		// строили только пути, клиент не подтверждал операции
		if (WorldRecovery.ClientApplyBroken && !HasResyncPending)
		{
			WorldRecovery.OnBuildConfirmedSuccess();
			MpLog.Info("CLIENT-APPLY restored: TrackBuildConfirmed applied, no pending resync");
		}
		if (!WorldRecovery.ClientApplyBroken || _resyncPendingRefs == null || msg.TrackSegments == null)
		{
			return;
		}
		bool trackPresent = true;
		var trackSegments = msg.TrackSegments;
		foreach (var segment in trackSegments)
		{
			if (segment == null)
			{
				continue;
			}
			string pendingRefKey = $"{segment.AssetId}@{segment.X},{segment.Y},{segment.Z}";
			if (_resyncPendingRefs.Contains(pendingRefKey))
			{
				if (BuildCapture.FindByRef(new BuildingRefDto
				{
					AssetId = segment.AssetId,
					X = segment.X,
					Y = segment.Y,
					Z = segment.Z,
					Rotation = segment.Rotation
				}) != null)
				{
					_resyncPendingRefs.Remove(pendingRefKey);
					continue;
				}
				trackPresent = false;
				MpLog.Dbg($"RESYNC-DEP: track segment not applied yet, dependency kept: {pendingRefKey}");
			}
		}
		if (trackPresent)
		{
			ResolveResyncDependenciesIfSettled();
		}
	}

	// Фактическое применение кадра путей по миру: после чистого прохождения
	// TrackSync.Apply каждый сегмент кадра обязан стоять (любой пропуск/сбой
	// сегмента помечается NotePartialApply), а дедуп по OperationId применяется
	// молча — без этой проверки повторный кадр проходил бы хвост «успешно
	// применено», ничего не построив. Пустой список сегментов (чистый снос) —
	// применён.
	private static bool TrackSegmentsAllStanding(NetMessage msg)
	{
		if (msg?.TrackSegments == null)
		{
			return true;
		}
		foreach (var segment in msg.TrackSegments)
		{
			if (segment == null)
			{
				continue;
			}
			var standing = BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = segment.AssetId,
				X = segment.X,
				Y = segment.Y,
				Z = segment.Z,
				Rotation = segment.Rotation
			});
			if (standing == null || !standing.IsBuilt)
			{
				return false;
			}
		}
		return true;
	}

	// MsgType.DemolishConfirmed
	private void HandleCase_DemolishConfirmed(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide — снос восстанавливается краш-реплеем
		if (HostApplySide)
		{
			if (_demolitionSync.Apply(msg) && Net != null && Net.IsActive && Net.HasAudience())
			{
				Net.Broadcast(MpJson.Serialize(msg));
			}
		}
		else
		{
			_demolitionSync.Apply(msg);
		}
	}

	// MsgType.CityBuildingBuilt
	private void HandleCase_CityBuildingBuilt(NetMessage msg, int senderPeerKey)
	{
		CityGrowthSync.ApplyCityBuilding(msg);
	}

	// MsgType.CityTrackBuilt
	private void HandleCase_CityTrackBuilt(NetMessage msg, int senderPeerKey)
	{
		CityGrowthSync.ApplyCityTrack(msg);
	}

	// MsgType.TerrainEditIntent
	private void HandleCase_TerrainEditIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей идёт до BeginHosting — раньше ветка хоста
		// (и заряд денег) была недостижима в реплее, а Net==null давал NRE
		if (HostApplySide)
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
	private void HandleCase_TNTIntent(NetMessage msg, int senderPeerKey)
	{
		string side = (Net != null && Net.IsActive && Net.IsHost) ? "host"
			: (ReplayingJournal && Net == null) ? "crash-replay"
			: "client";
		MpLog.Info($"TNT @ {msg.X},{msg.Y},{msg.Z} radius={msg.BuildPrice} by {side}");
		// HostApplySide вместо Net.IsHost: краш-реплей идёт ДО BeginHosting
		// (Net==null) — старая проверка падала NRE и записанный TNT не применялся
		// (сторона — только метка лога выше). Обе стороны применяют одинаково; право
		// Demolish хост проверил в Handle()
		MiscIntents.ApplyTnt(msg);
	}

	// MsgType.RailElectrificationIntent
	private void HandleCase_RailElectrificationIntent(NetMessage msg, int senderPeerKey)
	{
		MiscIntents.ApplyRailElectrification(msg);
	}

	// MsgType.ConveyorFlipIntent
	private void HandleCase_ConveyorFlipIntent(NetMessage msg, int senderPeerKey)
	{
		MiscIntents.ApplyConveyorFlip(msg);
	}

	// MsgType.WireSyncMsg
	private void HandleCase_WireSyncMsg(NetMessage msg, int senderPeerKey)
	{
		// тип командный — конвейер открыл контекст (актёр от пира,
		// из записи журнала при реплее); в клиентской ветке (broadcast хоста)
		// host-ветки Apply не работают, контекст не нужен
		WireSync.Apply(msg);
	}

	// MsgType.SignalStatesSync
	private void HandleCase_SignalStatesSync(NetMessage msg, int senderPeerKey)
	{
		SignalSync.ApplyStates(msg);
	}

	// MsgType.SignalSyncMsg
	private void HandleCase_SignalSyncMsg(NetMessage msg, int senderPeerKey)
	{
		MpLog.Info($"SIGNAL {(msg.SignalRemoved ? "REMOVE" : "PLACE")} conn={msg.SignalConnection?.ConnectionIndex}");
		// тип командный (v179-таблица) — конвейер открыл контекст, отказ
		// уходит штатным ack; ручной BeginOp/DenyNonCommand убраны (v179-правка
		// хендлера не легла из-за падения скрипта).
		SignalSync.Apply(msg);
	}

	// MsgType.RenameIntent
	private void HandleCase_RenameIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей восстанавливает и переименования
		if (HostApplySide)
		{
			RenameSync.ApplyIntent(msg);
		}
	}

	// MsgType.Renamed
	private void HandleCase_Renamed(NetMessage msg, int senderPeerKey)
	{
		// живому хосту подтверждение не нужно: своё переименование игра применила сама;
		// в краш-реплее запись журнала — истина
		if (ModEntry.ReplayingJournal || !HostApplySide)
		{
			RenameSync.ApplyConfirmed(msg);
		}
	}

	// MsgType.BuildIntent
	private void HandleCase_BuildIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей восстанавливает и постройки (цена/CanAfford/
		// списание — в TryApplyRemoteBuild на том же флаге); бродкасты в реплее
		// погашены ниже
		if (!HostApplySide)
		{
			return;
		}
		// дедуп по OperationId снесён как мёртвый: единственный продюсер BuildIntent
		// (BuilderTool_BuildGhost_Patch) поле не задаёт — guard не срабатывал никогда;
		// реальные дубли отсекает конвейер по (peer, nonce, opSeq) + хэшу содержимого
		// balance_before — касса актора (тот же резолв, что и списание в
		// TryApplyRemoteBuild), а не Company.Current: в separate-режиме строит
		// чужая компания, и баланс хоста в логе относился не к тому, кто платит
		var actorCompany = CompanyOfActorOrFallback(msg.CompanyId);
		MpLog.Info(
			$"BUILD-BEGIN op={msg.OperationId} asset={msg.AssetId} @ {msg.X},{msg.Y},{msg.Z} rot={msg.Rotation} price={msg.BuildPrice:F0} "
				+ $"obstacles={msg.Obstacles?.Length ?? 0} flatten={(msg.FlattenTargets != null ? (msg.FlattenTargets.Length / 3) : 0)} "
				+ $"extra={(msg.Extra != null ? "yes" : "no")} "
				+ $"balance_before={(actorCompany != null ? actorCompany.Money.ToString("F0") : "?")}");
		var roadsBefore = BuildingExtraSync.SnapshotTracksAround(new Xyz(msg.X, msg.Y, msg.Z), 10);
		MpOpContext.NoteTouched(ObjectVersions.ZoneKey(msg.X, msg.Z));
		// зоны препятствий и flatten-клеток входят в плановый набор (PlannedTouchedOf),
		// а бампился только центр постройки — версионный контракт остальных зон был
		// вакуумен: пересечение двух строек ловила лишь apply-валидация, а не
		// needs-refresh. Фактический набор бампится только при Applied
		// (CompleteHostOperation), поэтому замет до валидации не бампит отвергнутые
		if (msg.Obstacles != null)
		{
			for (int i = 0; i < msg.Obstacles.Length; i++)
			{
				var obstacle = msg.Obstacles[i];
				if (obstacle == null)
				{
					continue;
				}
				MpOpContext.NoteTouched(ObjectVersions.ZoneKey(obstacle.X, obstacle.Z));
			}
		}
		// тройки FlattenTargets постройки — x, h, z (четвёрки op, x, y, z — формат
		// только TerrainEditIntent, их зоны отмечает свой хендлер выше)
		if (msg.FlattenTargets != null)
		{
			for (int i = 0; i + 2 < msg.FlattenTargets.Length; i += 3)
			{
				MpOpContext.NoteTouched(ObjectVersions.ZoneKey(msg.FlattenTargets[i], msg.FlattenTargets[i + 2]));
			}
		}
		if (!BuildObstaclesAllowed(msg))
		{
			return;
		}
		if (!_remoteBuild.TryApplyRemoteBuild(msg, out var built))
		{
			MpLog.Error($"BuildIntent rejected (apply failed): {msg.AssetId} @ {msg.X},{msg.Y},{msg.Z}");
			// Отказ до каких-либо изменений мира остаётся отказом со своей причиной:
			// NotePartialApply поверх него показывал игроку «ошибку применения с откатом»
			// вместо причины (нет лицензии, правило месторождения, не хватает денег)
			bool cleanReject = MpOpContext.RejectedThisOp && !_remoteBuild.LastBuildTouchedWorld;
			if (!MpOpContext.ApplyDeferred && !cleanReject)
			{
				MpOpContext.NotePartialApply($"build_apply_failed: asset {msg.AssetId} @ {msg.X},{msg.Y},{msg.Z}");
			}
			return;
		}
		var confirmation = BuildConfirmationFrom(msg);
		if (built.Company != null)
		{
			confirmation.CompanyId = built.Company.Id;
		}
		var confirmedExtra = CaptureConfirmedExtra(msg, built, roadsBefore, _remoteBuild.LastBuildReplacedTracks);
		var foreignNeighborOwner = ForeignNeighborTrackOwner(confirmedExtra);
		if (foreignNeighborOwner != null)
		{
			MpLog.Info(
				$"BUILD-POST-DENIED: neighbor track of '{foreignNeighborOwner.Name}' affected by build @ {msg.X},{msg.Z} — rolling back");
			// Отказ уже ПОСЛЕ мутаций мира — NotePartialApply, а не Reject: отклонённая
			// (не Failed) операция конвейером не откатывается, а бывший ручной откат
			// возвращал только здание/рельеф/часть цены — снесённые препятствия и точное
			// списание оставались в мире хоста навсегда. Теперь мир откатывает
			// CompleteHostOperation журналом инверсий — тот же путь, что у «не сошлась
			// цена» в TrackSync.Apply: kind5 восстановит препятствия, kind2 — рельеф,
			// kind4 снесёт здание, kind3 вернёт списание целиком; неудачный откат честно
			// уводит сессию в MpTaint, а не оставляет мусор молча. Перестройку соседних
			// путей самой установкой постройки журнал не покрывает — её, как и раньше,
			// заживёт ближайшая сверка флота
			MpOpContext.NotePartialApply($"build_affected_foreign_neighbor: '{foreignNeighborOwner.Name}'");
			return;
		}
		// зависимости и паркованные конвейеры будим только после пост-проверки:
		// при build_affected_foreign_neighbor постройка откатывается выше, а у
		// NotifyKeyReady/WakeParkedByKey нет обратного хода — разбуженные ожидания
		// увидели бы «готовый» объект, который тут же исчез
		NotifyBuildingApplied(built);
		confirmation.Extra = confirmedExtra;
		if (!ReplayingJournal && Net != null && Net.IsActive && Net.HasAudience())
		{
			Net.Broadcast(MpJson.Serialize(confirmation));
		}
		if (ReplayingJournal)
		{
			return;
		}
		RecordBuildInChronicle(msg, _remoteBuild.LastBuildWasDuplicate);
	}

	// Всё, что постройка снесёт (препятствия и заменяемые встроенные пути), должно быть
	// разрешено сносить актору. false = операция отклонена.
	private static bool BuildObstaclesAllowed(NetMessage msg)
	{
		var affectedBuildings = new List<Building>();
		if (msg.Obstacles != null && msg.Obstacles.Length != 0)
		{
			for (int i = 0; i < msg.Obstacles.Length; i++)
			{
				var obstacleBuilding = BuildCapture.FindByRef(msg.Obstacles[i]);
				if (obstacleBuilding != null)
				{
					affectedBuildings.Add(obstacleBuilding);
				}
			}
		}
		// RemovedEmbeddedTracks валидируются ВСЕГДА, не только при непустых
		// Obstacles: иначе клиент мог снести чужой/занятый трек полем Extra,
		// минуя ownership-проверку
		if (msg.Extra?.RemovedEmbeddedTracks != null)
		{
			for (int i = 0; i < msg.Extra.RemovedEmbeddedTracks.Length; i++)
			{
				var removedTrack = msg.Extra.RemovedEmbeddedTracks[i];
				if (removedTrack != null)
				{
					var existingBuilding = BuildCapture.FindByRef(new BuildingRefDto
					{
						AssetId = removedTrack.AssetId,
						X = removedTrack.X,
						Y = removedTrack.Y,
						Z = removedTrack.Z,
						Rotation = removedTrack.Rotation
					});
					if (existingBuilding != null)
					{
						affectedBuildings.Add(existingBuilding);
					}
				}
			}
		}
		// реплей доверяет журналу: препятствия уже прошли валидацию до краха,
		// а ActorCompany в реплее пуст — повторная проверка отвергла бы запись
		if (affectedBuildings.Count == 0 || ReplayingJournal)
		{
			return true;
		}
		var report = OperationImpact.ValidateRemoval(affectedBuildings, MpOpContext.ActorCompany());
		if (report.IsForbidden)
		{
			MpLog.Info($"BUILD-OBSTACLES-DENIED: {string.Join("; ", report.ForbiddenReasons.ToArray())}");
			MpOpContext.Reject(OperationImpact.RejectCodeOf(report));
			return false;
		}
		if (report.HasConsequences)
		{
			MpLog.Info($"BUILD-OBSTACLES-IMPACT: {report.Describe()}");
		}
		return true;
	}

	// Extra для подтверждения: фактическое состояние построенного + то, что клиент прислал
	// про встроенные пути, + соседние дороги, изменившиеся от постройки.
	private static BuildingExtraDto CaptureConfirmedExtra(NetMessage msg, Building built, HashSet<string> roadsBefore,
		TrackSegmentDto[] replacedTracks)
	{
		var extra = BuildingExtraSync.Capture(built);
		if (extra != null && BuildingExtraSync.HasOwnTracks(built))
		{
			// вид путей снят с построенного здания: хост сам состыковал их с соседями
			BuildingExtraSync.CaptureOwnTracks(built, extra);
			extra.RemovedEmbeddedTracks = replacedTracks;
			var builtConnector = built as ConveyorConnector;
			if (builtConnector != null && builtConnector.StorageBuilding != null)
			{
				extra.ConnectorStorage = BuildCapture.RefOf(builtConnector.StorageBuilding);
			}
		}
		BuildingExtraSync.CaptureNeighborDiff(extra, new Xyz(msg.X, msg.Y, msg.Z), roadsBefore);
		return extra;
	}

	// Раздельные компании: постройка не должна менять соседние пути чужой компании.
	// Возвращает владельца первого задетого чужого пути либо null.
	private static CompanyRecord ForeignNeighborTrackOwner(BuildingExtraDto buildingExtraDto)
	{
		// реплей доверяет журналу: запись прошла этот пост-чек с живым актёром до краша,
		// а ActorCompany в реплее пуст (fail-closed) — без гварда собственные пути актора
		// выглядели бы чужими, и откат сносил корректно применённую постройку
		if (ReplayingJournal || !CompanyRegistry.IsSeparate || buildingExtraDto?.NeighborTracks == null || buildingExtraDto.NeighborTracks.Length == 0)
		{
			return null;
		}
		var actorCompany = MpOpContext.ActorCompany();
		for (int i = 0; i < buildingExtraDto.NeighborTracks.Length; i++)
		{
			var neighborBuilding = BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = buildingExtraDto.NeighborTracks[i].AssetId,
				X = buildingExtraDto.NeighborTracks[i].X,
				Y = buildingExtraDto.NeighborTracks[i].Y,
				Z = buildingExtraDto.NeighborTracks[i].Z,
				Rotation = buildingExtraDto.NeighborTracks[i].Rotation
			});
			if (neighborBuilding == null)
			{
				continue;
			}
			var neighborOwner = CompanyRegistry.OwnerOf(neighborBuilding);
			if (neighborOwner == null
				|| actorCompany != null && string.Equals(neighborOwner.Guid, actorCompany.Guid, StringComparison.Ordinal))
			{
				continue;
			}
			return neighborOwner;
		}
		return null;
	}

	// Хост: запись в летопись, авторство здания и рассылка события летописи.
	private static void RecordBuildInChronicle(NetMessage msg, bool duplicate)
	{
		if (duplicate)
		{
			// повторы одного клика (в логе 15.10 — 24 намерения на одно месторождение) не должны плодить записи летописи
			return;
		}
		Chronicle.RecordHost(Chronicle.Verb.Built, $"asset:{msg.AssetId}", 1, msg.X, msg.Z, msg.OperationId, MpOpContext.PartialApply);
		try
		{
			var authorBuilding = BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = msg.AssetId,
				X = msg.X,
				Y = msg.Y,
				Z = msg.Z,
				Rotation = msg.Rotation
			});
			AuthorshipRegistry.Record(authorBuilding, OwnershipPolicy.ActorIdentityOfCurrentOp());
		}
		catch (Exception exAuthor)
		{
			MpLog.Dbg($"ModEntry.RecordBuildInChronicle failed near BuildCapture.FindByRef: {exAuthor.Message}");
		}
		try
		{
			long lastEventId = Chronicle.LastEventId;
			string chronicleSnapshotJson = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(chronicleSnapshotJson))
			{
				Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = chronicleSnapshotJson
				}));
			}
		}
		catch (Exception chronicleError)
		{
			MpLog.Dbg($"ModEntry.RecordBuildInChronicle failed near Chronicle.SnapshotJsonAfter: {chronicleError.Message}");
		}
	}

	// MsgType.BuildConfirmed
	private void HandleCase_BuildConfirmed(NetMessage msg, int senderPeerKey)
	{
		bool buildApplied = _remoteBuild.TryApplyRemoteBuild(msg, out var built);
		if (buildApplied)
		{
			NotifyBuildingApplied(built);
		}
		if (!buildApplied)
		{
			MpLog.Error($"CLIENT BUILD FAILED asset={msg.AssetId} @ {msg.X},{msg.Y},{msg.Z}");
			if (!MpOpContext.ApplyDeferred)
			{
				MpOpContext.NotePartialApply($"client_apply_failed: asset {msg.AssetId} @ {msg.X},{msg.Y},{msg.Z}");
			}
			return;
		}
		MpLog.Info($"CLIENT BUILD OK asset={msg.AssetId} @ {msg.X},{msg.Y},{msg.Z}");
		NoteWorldTouched($"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}", msg.WorldSeq);
		if (WorldRecovery.ClientApplyBroken)
		{
			string confirmKey = $"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}";
			if (_resyncPendingRefs == null || _resyncPendingRefs.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				_resyncPendingRefs = null;
				MpLog.Info("CLIENT-APPLY restored: BuildConfirmed applied successfully");
			}
			else if (_resyncPendingRefs.Remove(confirmKey) && _resyncPendingRefs.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				_resyncPendingRefs = null;
				MpLog.Info("CLIENT-APPLY restored: last requested dependency applied");
			}
		}
	}

	private static NetMessage BuildConfirmationFrom(NetMessage intent)
	{
		return new NetMessage
		{
			OpSeq = intent.OpSeq,
			JoinNonce = intent.JoinNonce,
			OperationId = intent.OperationId,
			ActorPlayerId = intent.ActorPlayerId,
			Type = MsgType.BuildConfirmed,
			AssetId = intent.AssetId,
			X = intent.X,
			Y = intent.Y,
			Z = intent.Z,
			Rotation = intent.Rotation,
			CompanyId = intent.CompanyId,
			FlattenTargets = intent.FlattenTargets,
			Obstacles = intent.Obstacles,
			Extra = intent.Extra
		};
	}
}

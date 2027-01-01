using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Подтверждения стройки: постройка по намерению гостя, подтверждения зданий и путей.
internal sealed class BuildMessages
{
	private readonly RemoteBuild _remoteBuild;

	private readonly DependencyWakeups _wakeups;

	internal BuildMessages(RemoteBuild remoteBuild, DependencyWakeups wakeups)
	{
		_remoteBuild = remoteBuild;
		_wakeups = wakeups;
	}

	// MsgType.BuildIntent
	internal void HandleCase_BuildIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: краш-реплей восстанавливает и постройки (цена/CanAfford/
		// списание — в TryApplyRemoteBuild на том же флаге); бродкасты в реплее
		// погашены ниже
		if (!ModEntry.HostApplySide)
		{
			return;
		}
		// дедуп по OperationId снесён как мёртвый: единственный продюсер BuildIntent
		// (BuilderTool_BuildGhost_Patch) поле не задаёт — guard не срабатывал никогда;
		// реальные дубли отсекает конвейер по (peer, nonce, opSeq) + хэшу содержимого
		// balance_before — касса актора (тот же резолв, что и списание в
		// TryApplyRemoteBuild), а не Company.Current: в separate-режиме строит
		// чужая компания, и баланс хоста в логе относился не к тому, кто платит
		var actorCompany = CommandHelpers.CompanyOfActorOrFallback(msg.CompanyId);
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
		_wakeups.NotifyBuildingApplied(built);
		confirmation.Extra = confirmedExtra;
		if (!ModEntry.ReplayingJournal && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
		{
			ModEntry.Net.Broadcast(MpJson.Serialize(confirmation));
		}
		if (ModEntry.ReplayingJournal)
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
		if (affectedBuildings.Count == 0 || ModEntry.ReplayingJournal)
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
		if (ModEntry.ReplayingJournal || !CompanyRegistry.IsSeparate || buildingExtraDto?.NeighborTracks == null || buildingExtraDto.NeighborTracks.Length == 0)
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
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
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
	internal void HandleCase_BuildConfirmed(NetMessage msg, int senderPeerKey)
	{
		bool buildApplied = _remoteBuild.TryApplyRemoteBuild(msg, out var built);
		if (buildApplied)
		{
			RenameSync.OnBuildingAppeared(built);
			_wakeups.NotifyBuildingApplied(built);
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
		ModEntry.NoteWorldTouched($"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}", msg.WorldSeq);
		ResyncDependencies.OnBuildApplied(msg);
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

	// MsgType.TrackBuildConfirmed
	internal void HandleCase_TrackBuildConfirmed(NetMessage msg, int senderPeerKey)
	{
		MpLog.Info(
			$"TRACK-BEGIN kind={msg.TrackKind} build={msg.TrackSegments?.Length ?? 0} "
				+ $"remove={msg.RemovedSegments?.Length ?? 0} price={msg.BuildPrice:F0}");
		// HostApplySide — краш-реплей идёт до BeginHosting (Net неактивен),
		// пути/рельсы были крупнейшим классом невосстанавливаемых операций.
		// Права в реплее не перепроверяются: журнал уже прошёл их до краха
		if (ModEntry.HostApplySide && !ModEntry.ReplayingJournal && ModeMigration.MutationsBlocked)
		{
			MpLog.Info("TrackBuildConfirmed: denied — mode migration in progress");
			MpOpContext.Reject("no_rights_tracks");
			return;
		}
		if (ModEntry.HostApplySide && !ModEntry.ReplayingJournal && senderPeerKey != 0 && !TrackFloodGuard.TryConsume(senderPeerKey, msg))
		{
			MpOpContext.Reject("track_rate_limited");
			return;
		}
		if (ModEntry.HostApplySide)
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
				&& (ModEntry.ReplayingJournal ? MpOpContext.ReplayHostLocal : MpOpContext.ActorPeerKey == 0))
			{
				TrackSync.Apply(msg, null);
				return;
			}
			var actorCompany = CommandHelpers.CompanyOfActorOrFallback(msg.CompanyId);
			if (actorCompany == null && (CompanyRegistry.IsSeparate || ModEntry.ReplayingJournal))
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
		_wakeups.NotifyTrackSegmentsApplied(msg);
		NoteWorldTouchedTracks(msg);
		// успешное применение путей тоже снимает ClientApplyBroken — раньше
		// флаг держался до первого успешного BuildConfirmed (здания), и пока игроки
		// строили только пути, клиент не подтверждал операции
		if (WorldRecovery.ClientApplyBroken && !ResyncDependencies.HasPending)
		{
			WorldRecovery.OnBuildConfirmedSuccess();
			MpLog.Info("CLIENT-APPLY restored: TrackBuildConfirmed applied, no pending resync");
		}
		ResyncDependencies.OnTrackApplied(msg);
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

	// треки-подтверждение касается всех сегментов кадра
	private static void NoteWorldTouchedTracks(NetMessage msg)
	{
		if (msg == null || msg.TrackSegments == null || msg.WorldSeq <= 0)
		{
			return;
		}
		for (int i = 0; i < msg.TrackSegments.Length; i++)
		{
			var seg = msg.TrackSegments[i];
			if (seg != null)
			{
				ModEntry.NoteWorldTouched($"{seg.AssetId}@{seg.X},{seg.Y},{seg.Z}", msg.WorldSeq);
			}
		}
	}
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Захват стройки путей на стороне игрока: что построено, снесено и выровнено, мосты, цена — и отправка этого хосту.
internal static class TrackBuildSync
{
	internal sealed class Snapshot
	{
		public TrackKind Kind;

		public List<Track> ToBuild;

		public List<Track> ToRemove;

		public List<int> Flatten = new();

		// До-операционные высоты для отката оптимистичной стройки (x, высота ДО
		// выравнивания, z; первая запись на клетку в рамках операции). В сообщение
		// не идут — стор клиентский, ключ OperationId (FlattenUndoStore)
		public List<int> FlattenUndo;

		// internal, а не private: дедуп-набор пишет содержащий TrackBuildSync.NoteFlattenUndo,
		// а private-член вложенного класса для содержащего класса невидим (CS0122)
		internal HashSet<(int X, int Z)> _flattenUndoCells;

		// Отправлялся ли в этом вызове инструмента пин StageAwaiting (OnTrackCommitStart):
		// закрывать его StageClosed можно только тогда — при заблокированном Prefix
		// Postfix всё равно выполнится и закрыл бы чужое/протухшее превью (см. Rail-вариант)
		public bool PreviewPinSent;

		public double ExactPrice;

		public List<BridgeSegmentDto> Bridges;

		public List<ParentLinkDto> ParentLinks;

		public List<TrackSegmentDto> RemovedDto;

		// true = захват мостов/родителей/сносимых сегментов упал частично: репорт хосту
		// неполон, возможен десинк — Finish обязан громко об этом сказать
		public bool CaptureIncomplete;
	}

	private static long _trackOperationCounter;

	internal static bool BuildingTracks;

	/// <summary>вписать WorldSeq в NetMessage перед сериализацией (host-local
	/// бродкасты: фильтр свежести флита на клиенте сверяет lastTouched со seq кадра).</summary>
	internal static void InjectWorldSeq(NetMessage msg, long worldSeq)
	{
		try
		{
			if (msg != null && worldSeq > 0)
			{
				msg.WorldSeq = worldSeq;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"InjectWorldSeq: {ex.Message}");
		}
	}

	/// <summary>Postfix Finish не выполнится при исключении в патченном BuildGhosts —
	/// сброс застрявших флагов (иначе BuildingTracks==true навсегда глушит анализ
	/// десинка сноса в RemovalFlow). Зовут finalizer'ы патчей и Deinitialize.
	/// Заодно отбрасываются отложенные журнальные записи заглушек: очередь непуста
	/// только внутри синхронного применения команды хоста (finalizer инструмента
	/// застать её непустой не может), а пережившие конец сессии записи были бы
	/// сброшены FlushDeferredRebuildJournals в журнал уже нового мира.</summary>
	internal static void Reset()
	{
		BuildingTracks = false;
		TrackCapture.Current = null;
		DiscardDeferredRebuildJournals();
	}

	// Только на границе сессии: окончательный Reset выше зовут Harmony-финализаторы
	// BuildGhosts при любом исключении инструмента, а FlattenUndoStore ещё ждут
	// ответа хоста для отката рельефа других операций (RTT-секунды).
	internal static void ResetSessionState()
	{
		Reset();
		FlattenUndoStore.Reset();
	}

	internal static Snapshot Begin(TrackKind kind, object tool, PropertyInfo toBuildProp, PropertyInfo toRemoveProp)
	{
		BuildingTracks = true;
		var snapshot = new Snapshot
		{
			Kind = kind,
			ToBuild = CopyTracks(toBuildProp.GetValue(tool)),
			ToRemove = CopyTracks(toRemoveProp.GetValue(tool)),
			ExactPrice = ReadToolPrice(tool)
		};
		try
		{
			CaptureBridgesAndParents(snapshot, tool);
		}
		catch (Exception ex)
		{
			snapshot.CaptureIncomplete = true;
			MpLog.Error($"CaptureBridgesAndParents failed (репорт неполон — возможен десинк): {ex.Message}");
		}
		if (snapshot.ToRemove != null)
		{
			foreach (var track in snapshot.ToRemove)
			{
				try
				{
					if (track != null)
					{
						snapshot.RemovedDto ??= new List<TrackSegmentDto>();
						var removedDto = SegmentOf(track, snapshot.Kind, snapshot);
						// владелец снесённого куска снимается здесь, ПОКА кусок жив (после
						// операции читать уже не у кого): чужие куски откат оптимистичной
						// перестройки обязан вернуть своей компании, а не компании игрока
						removedDto.CompanyId = (byte)(track.Company != null ? track.Company.Id : 0);
						snapshot.RemovedDto.Add(removedDto);
					}
				}
				catch (Exception ex)
				{
					snapshot.CaptureIncomplete = true;
					MpLog.Error($"RemovedDto capture failed (репорт неполон — возможен десинк): {ex.Message}");
				}
			}
		}
		TrackCapture.Current = snapshot;
		return snapshot;
	}

	/// <summary>Перестройщик игры (RoadRebuilder/RailRebuilder/ConveyorRebuilder) после сноса поставил
	/// куски-замены: заглушку на новом конце дороги, поворот вместо развилки и т.п. Сам снос уже
	/// разослан по кускам (DemolitionSync), а замены раньше не уходили никому — у другой стороны
	/// оставались голые концы, и дорога «ломалась». Хост рассылает их всем, клиент — хосту.</summary>
	internal static void ReportRebuild(TrackKind kind, List<Track> built)
	{
		ReportPieces(kind, built, playerBuild: false);
	}

	/// <summary>Драйвер сценария (livetest) построил пути без инструмента: куски уже стоят в мире
	/// хоста, мод выдаёт подтверждение тем же кадром, что Finish после настоящего инструмента.
	/// Это настоящая постройка игрока (хост), поэтому — запись автора, журнал сразу (не отложенный,
	/// как у заглушек перестройщика) и запись в летопись.</summary>
	internal static void ReportPlayerBuild(TrackKind kind, List<Track> built)
	{
		ReportPieces(kind, built, playerBuild: true);
	}

	private static void ReportPieces(TrackKind kind, List<Track> built, bool playerBuild)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || built == null || built.Count == 0)
		{
			return;
		}
		var dtos = new List<TrackSegmentDto>(built.Count);
		byte companyId = 0;
		foreach (var track in built)
		{
			if (track == null || !track.IsBuilt)
			{
				continue;
			}
			dtos.Add(SegmentOf(track, kind));
			// собственные пути хоста мимо серверного обработчика: автор иначе не записывался,
			// и у клиента такие куски подписывались «автор не записан» (тот же шаг, что в Finish)
			if (playerBuild && net.IsHost)
			{
				AuthorshipRegistry.Record(track, VoxelTycoonMP.Ui.MpSettings.IdentityGuid);
			}
			if (companyId == 0 && track.Company != null)
			{
				companyId = (byte)track.Company.Id;
			}
		}
		if (dtos.Count == 0)
		{
			return;
		}
		// BuildingBuilt поднимается прямо на Build: эти куски уже могли лечь в буфер
		// запасного ловца — вычёркиваем их до своей отправки, иначе насос пришлёт пачку вторично
		TrackRebuildSync.DropReported(built);
		MpLog.Info(playerBuild
			? $"TRACK-PLAYER-BUILD: {kind} {dtos.Count} piece(s) built without tool, reported as host build"
			: $"TRACK-REBUILD: {kind} {dtos.Count} replacement piece(s) after removal");
		SubmitTrackBuild(net, new Snapshot { Kind = kind }, dtos, null, companyId, rebuild: !playerBuild);
	}

	// Инструмент постройки путей отработал: собрать, что реально построено и снесено, и
	// отправить TrackBuildConfirmed (хост — всем и в журнал, клиент — хосту).
	internal static void Finish(Snapshot snapshot)
	{
		BuildingTracks = false;
		TrackCapture.Current = null;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || snapshot == null)
		{
			return;
		}
		List<TrackSegmentDto> built = null;
		if (snapshot.ToBuild != null)
		{
			foreach (var track in snapshot.ToBuild)
			{
				if (track != null && track.IsBuilt)
				{
					built ??= new List<TrackSegmentDto>();
					built.Add(SegmentOf(track, snapshot.Kind, snapshot));
					// собственные пути хоста мимо серверного обработчика: автор иначе не записывался,
					// и у клиента такие куски подписывались «автор не записан»
					if (net.IsHost)
					{
						AuthorshipRegistry.Record(track, VoxelTycoonMP.Ui.MpSettings.IdentityGuid);
					}
				}
			}
		}
		var removed = VerifiedRemovedSegments(snapshot);
		if (snapshot.CaptureIncomplete)
		{
			MpLog.Error("TrackBuildSync: capture неполон — подтверждение отправлено с неполными данными, может понадобиться ресинк");
		}
		if (built != null && built.Count != 0
			|| removed != null && removed.Count != 0
			|| snapshot.Bridges != null && snapshot.Bridges.Count != 0)
		{
			SubmitTrackBuild(net, snapshot, built, removed);
		}
	}

	// верифицируем снос ПОСЛЕ операции (как ToBuild фильтруется по IsBuilt):
	// сегмент, который локально устоял, не репортим снесённым — иначе хост применит
	// снос, которого у клиента не было
	private static List<TrackSegmentDto> VerifiedRemovedSegments(Snapshot snapshot)
	{
		List<TrackSegmentDto> removed = null;
		if (snapshot.RemovedDto == null)
		{
			return null;
		}
		foreach (var removedSegment in snapshot.RemovedDto)
		{
			try
			{
				if (removedSegment == null || BuildCapture.FindByRef(removedSegment.ToBuildingRef()) == null)
				{
					removed ??= new List<TrackSegmentDto>();
					removed.Add(removedSegment);
				}
				else
				{
					snapshot.CaptureIncomplete = true;
					MpLog.Error(
						$"TrackBuildSync: сегмент @{removedSegment.X},{removedSegment.Z} "
							+ "пережил операцию сноса — НЕ репортим (возможен десинк)");
				}
			}
			catch (Exception ex)
			{
				snapshot.CaptureIncomplete = true;
				MpLog.Error($"TrackBuildSync verify-removed failed: {ex.Message}");
			}
		}
		return removed;
	}

	private static void SubmitTrackBuild(NetSession net, Snapshot snapshot, List<TrackSegmentDto> built, List<TrackSegmentDto> removed,
		byte? companyOverride = null, bool rebuild = false)
	{
		// fail-closed в separate — подтверждение без компании применилось бы
		// к чужому владельцу. Явный companyOverride репорта заглушек снят с реально
		// построенных кусков — компания известна, и сбрасывать такой репорт нельзя
		// (у клиентов остались бы голые концы). Бесхозяйный rebuild-батч (override==0)
		// здесь на практике не отбрасывается: в separate его отправляет только хост,
		// а Company.Current у хоста есть; истина же «компании нет вовсе» — это Finish
		// при Company.Current==null (Override нет, подставить нечего)
		if (Company.Current == null && CompanyRegistry.IsSeparate && (companyOverride == null || companyOverride == 0))
		{
			MpLog.Error("TrackBuildSync: текущая компания не определена (separate) — подтверждение НЕ отправлено");
			return;
		}
		var message = new NetMessage
		{
			Type = MsgType.TrackBuildConfirmed,
			TrackKind = snapshot.Kind,
			TrackSegments = built?.ToArray(),
			RemovedSegments = removed?.ToArray(),
			FlattenTargets = snapshot.Flatten.Count > 0 ? snapshot.Flatten.ToArray() : null,
			Bridges = snapshot.Bridges?.ToArray(),
			ParentLinks = snapshot.ParentLinks?.ToArray(),
			// companyOverride репорта заглушек — компания первого куска батча; 0 здесь —
			// ИСТИНА «весь батч бесхозяйный» (остатки городских дорог после сноса
			// наследуют Company==null у городских кусков), а не «не установлено»:
			// бесхозяйный батч обязан уйти с CompanyId=0 и применяется получателями
			// бесхозяйно (company=null — конвенция CityGrowthSync.ApplyCityTrack)
			CompanyId = companyOverride ?? (byte)(Company.Current != null ? Company.Current.Id : 0),
			BuildPrice = snapshot.ExactPrice,
			// player<<40|counter: 24-битный счётчик с uint-кастом переполнялся после ~16,7М
			OperationId = ((long)MultiplayerState.MyPlayerId << 40) | Interlocked.Increment(ref _trackOperationCounter)
		};
		// Откат высот: клиент строит оптимистично и выравнивает рельеф локально;
		// до-операционные высоты сняты в RecordFlatten и лежат под OperationId этого
		// сообщения (RestoreFlattenFor из RollbackLocalTrackRebuild). Клиент — всегда,
		// без CanSubmitCommands: подтверждение либо уйдёт хосту (отказ хоста → откат),
		// либо при заморозке уйдёт в локальный откат ветки ниже — высоты нужны обоим
		if (!net.IsHost && snapshot.FlattenUndo is { Count: >= 3 })
		{
						FlattenUndoStore.Add(message.OperationId, snapshot.FlattenUndo.ToArray());
		}
		MpLog.Info(
			$"Track build: {snapshot.Kind} built={built?.Count ?? 0} removed={removed?.Count ?? 0} bridges={snapshot.Bridges?.Count ?? 0} "
				+ $"price={snapshot.ExactPrice:0.#} op={message.OperationId}{(net.IsHost ? " (broadcast)" : " (to host)")}");
		string json = MpJson.Serialize(message);
		if (net.IsHost)
		{
			// журнал операций: собственные постройки хоста не проходят клиентский
			// op-поток — без этой записи краш-восстановление и реконнект-реплей
			// теряли бы всё, что построил сам хост
			OperationStreams.BumpWorldSeq();
			// WorldSeq в кадр — фильтр свежести флита защищает и постройки
			// хоста
			InjectWorldSeq(message, OperationStreams.WorldSeq);
			json = MpJson.Serialize(message);
			if (rebuild && MpOpContext.CurrentOpSeq != 0)
			{
				// Заглушки, возникшие применением чужой команды: Append сейчас лёг бы в
				// журнал ПЕРЕД записью самой команды (её пишет конвейер уже после хендлера),
				// и краш-реплей применял бы заглушки до сноса — на клетках ещё стоящих
				// кусков, где они не выживают. Запись откладывается и встаёт в файл сразу
				// ПОСЛЕ записи команды (FlushDeferredRebuildJournals из CompleteHostOperation);
				// при отказе/откате команды заглушки откатываются вместе с ней — Discard
				DeferRebuildJournal(json);
			}
			else
			{
				OpJournal.Append(OperationStreams.WorldSeq, json);
			}
			// заглушки/повороты после сноса — не «постройка» игрока, в летопись не пишем
			if (!rebuild)
			{
				var (anchorX, anchorZ) = Anchor(snapshot, removed);
				Chronicle.RecordHost(Chronicle.Verb.Built, DescribeTrackKind(snapshot.Kind), built?.Count ?? 0, anchorX, anchorZ,
					message.OperationId, snapshot.CaptureIncomplete);
				ChronicleBroadcast();
			}
			net.Broadcast(json);
		}
		else if (!SessionController.CanSubmitCommands)
		{
			// Отправить нельзя (заморозка/обрыв в окне Prefix→Postfix, заглушки
			// перестройщика при не-Ready), а мутации уже произошли: один NotifyIntentBlocked
			// оставлял бы рассинх без восстановления. Откатываем оптимистичную стройку тем же
			// механизмом, что и прямой reject хоста — снести построенное, восстановить
			// снесённое, вернуть высоты (FlattenUndo уже в сторе под этим OperationId)
			RemovalFlow.OnDirectTrackRejected(json);
			ModEntry.NotifyIntentBlocked();
		}
		else if (removed != null && removed.Count > 0 && CompanyRegistry.IsSeparate)
		{
			RemovalFlow.SendTrackRebuildAnalysis(message, removed.ToArray());
		}
		else
		{
			net.SendToHost(json);
		}
	}

	private static void CaptureBridgesAndParents(Snapshot snapshot, object tool)
	{
		// Pipe — тоже: у трубочного инструмента те же BridgesToBuild/TunnelsToBuild, а применяющая
		// сторона поддерживает PipeBridge/PipeTunnel; пропуск труб здесь = мосты труб не доезжают
		// до остальных игроков (рассинхрон, см. комментарий у Finish)
		if (tool == null || snapshot.Kind != TrackKind.Road && snapshot.Kind != TrackKind.Rail && snapshot.Kind != TrackKind.Conveyor && snapshot.Kind != TrackKind.Pipe)
		{
			return;
		}
		var type = tool.GetType();
		object listObj = type.GetProperty("BridgesToBuild", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tool, null);
		object tunnelsObj = type.GetProperty("TunnelsToBuild", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tool, null);
		snapshot.Bridges = CaptureBridgeList(listObj, snapshot.Kind, isTunnel: false, snapshot);
		var bridges = CaptureBridgeList(tunnelsObj, snapshot.Kind, isTunnel: true, snapshot);
		if (bridges != null)
		{
			snapshot.Bridges = snapshot.Bridges != null ? snapshot.Bridges : new List<BridgeSegmentDto>();
			snapshot.Bridges.AddRange(bridges);
		}
		// _parents объявлен private на базовом TrackBuilderTool<> — плоский GetField на
		// производном типе его не видит; ищем с обходом иерархии и кэшем, как _priceCounter
		if (FindFieldUpBase(type, "_parents")?.GetValue(tool) is not IDictionary parents)
		{
			return;
		}
		foreach (DictionaryEntry pair in parents)
		{
			object child = pair.Key;
			var building = child as Building;
			if (building != null)
			{
				object parentObject = pair.Value;
				var parent = parentObject as Building;
				if (parent != null)
				{
					snapshot.ParentLinks ??= new List<ParentLinkDto>();
					snapshot.ParentLinks.Add(new ParentLinkDto
					{
						Child = BuildCapture.RefOf(building),
						Parent = BuildCapture.RefOf(parent)
					});
				}
			}
		}
	}

	private static List<BridgeSegmentDto> CaptureBridgeList(object listObj, TrackKind kind, bool isTunnel, Snapshot snapshot)
	{
		if (listObj is not IEnumerable bridges)
		{
			return null;
		}
		List<BridgeSegmentDto> captured = null;
		foreach (object bridge in bridges)
		{
			try
			{
				var bridgeDto = BridgeDtoOf(bridge as Building, out _);
				if (bridgeDto != null)
				{
					captured ??= new List<BridgeSegmentDto>();
					captured.Add(bridgeDto);
				}
			}
			catch (Exception ex)
			{
				// несконвертировавшийся мост молча выпадает из подтверждения — принимающие
				// стороны должны узнать о неполноте: по конвенции файла (Begin/SegmentOf)
				// это CaptureIncomplete + Error, а не молчаливый Debug
				snapshot.CaptureIncomplete = true;
				MpLog.Error($"TrackBuildSync.CaptureBridgeList failed (репорт неполон — возможен десинк): {ex.Message}");
			}
		}
		return captured;
	}

	/// <summary>DTO моста/туннеля любого вида пути. Раньше захват знал только мосты
	/// дорог/рельс/конвейеров и туннели дорог/рельс: мосты и туннели труб и туннели
	/// конвейеров молча выпадали — у остальных игроков их не было (рассинхрон).
	/// Используется и адресным ресинком (там мост шёл общим путём без SetType).</summary>
	internal static BridgeSegmentDto BridgeDtoOf(Building building, out TrackKind kind)
	{
		kind = TrackKind.Rail;
		if (building == null)
		{
			return null;
		}
		var bridge = new BridgeSegmentDto
		{
			AssetId = building.AssetId,
			X = building.Position.X,
			Y = building.Position.Y,
			Z = building.Position.Z,
			Rotation = (int)building.Rotation
		};
		switch (building)
		{
			case RoadBridge roadBridge:
				kind = TrackKind.Road;
				bridge.BridgeType = (int)roadBridge.Type;
				bridge.TrackType = (int)roadBridge.RoadType;
				bridge.Height = roadBridge.Height;
				return bridge;
			case RailBridge railBridge:
				kind = TrackKind.Rail;
				bridge.BridgeType = (int)railBridge.Type;
				bridge.TrackType = (int)railBridge.RailType;
				bridge.Height = railBridge.Height;
				return bridge;
			case ConveyorBridge conveyorBridge:
				kind = TrackKind.Conveyor;
				bridge.BridgeType = (int)conveyorBridge.Type;
				bridge.TrackType = (int)conveyorBridge.ConveyorType;
				bridge.Height = conveyorBridge.Height;
				return bridge;
			case PipeBridge _:
				// у моста трубы своего состояния нет — ассет + поворот
				kind = TrackKind.Pipe;
				return bridge;
			case RoadTunnel roadTunnel:
				kind = TrackKind.Road;
				bridge.IsTunnel = true;
				bridge.BridgeType = (int)roadTunnel.Type;
				bridge.TrackType = 1;
				return bridge;
			case RailTunnel railTunnel:
				kind = TrackKind.Rail;
				bridge.IsTunnel = true;
				bridge.BridgeType = (int)railTunnel.Type;
				bridge.TrackType = 1;
				return bridge;
			case ConveyorTunnel conveyorTunnel:
				kind = TrackKind.Conveyor;
				bridge.IsTunnel = true;
				bridge.BridgeType = (int)conveyorTunnel.Type;
				bridge.TrackType = 1;
				return bridge;
			case PipeTunnel _:
				kind = TrackKind.Pipe;
				bridge.IsTunnel = true;
				return bridge;
			default:
				return null;
		}
	}

	// reflection кэшируется: BuildGhosts зовётся на каждый коммит инструмента
	private static readonly Dictionary<string, FieldInfo> _fieldCache = new();

	private static FieldInfo FindFieldUpBase(Type type, string name)
	{
		string cacheKey = $"{type.FullName}|{name}";
		lock (_fieldCache)
		{
			// null тоже читаем из кэша: отрицательный результат не должен перезапускать поиск
			if (_fieldCache.TryGetValue(cacheKey, out var cached))
			{
				return cached;
			}
		}
		var field = FindFieldUpBaseUncached(type, name);
		lock (_fieldCache)
		{
			_fieldCache[cacheKey] = field;
		}
		return field;
	}

	private static FieldInfo FindFieldUpBaseUncached(Type type, string name)
	{
		var current = type;
		while (current != null && current != typeof(object))
		{
			var field = current.GetField(name, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				return field;
			}
			current = current.BaseType;
		}
		return null;
	}

	private static string DescribeTrackKind(TrackKind kind)
	{
		try
		{
			return kind switch
			{
				TrackKind.Rail => "rail",
				TrackKind.Road => "road",
				TrackKind.Conveyor => "conveyor",
				TrackKind.Pipe => "pipe",
				_ => "track"
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackBuildSync.DescribeTrackKind", swallowed);
			return "track";
		}
	}

	// Якорь события летописи (куда прыгать по клику в ленте): первый построенный кусок,
	// при снос-only операции — первый реально снесённый (ToBuild пуст, якорь брался бы
	// мусорный int.MinValue — строка ленты была бы без прыжка); int.MinValue = «не прыгать»
	private static (int X, int Z) Anchor(Snapshot snapshot, List<TrackSegmentDto> removed)
	{
		try
		{
			if (snapshot.ToBuild != null && snapshot.ToBuild.Count > 0)
			{
				return (snapshot.ToBuild[0].Position.X, snapshot.ToBuild[0].Position.Z);
			}
			var firstRemoved = removed != null && removed.Count > 0 ? removed[0] : null;
			if (firstRemoved != null)
			{
				return (firstRemoved.X, firstRemoved.Z);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackBuildSync.Anchor", swallowed);
		}
		return (int.MinValue, int.MinValue);
	}

	/// <summary>Одно событие — один бродкаст всем (клиенты применяют с дедупом по EventId).</summary>
	private static void ChronicleBroadcast()
	{
		try
		{
			long lastEventId = Chronicle.LastEventId;
			string json = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(json))
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = json
				}));
			}
		}
		catch (Exception exChron)
		{
			MpLog.Dbg($"TrackBuildSync.ChronicleBroadcast failed: {exChron.Message}");
		}
	}

	internal static double ReadToolPrice(object tool)
	{
		try
		{
			var counterField = FindFieldUpBase(tool.GetType(), "_priceCounter");
			if (counterField != null)
			{
				object counter = counterField.GetValue(tool);
				var priceCounter = counter as PriceCounter;
				if (priceCounter != null)
				{
					return priceCounter.Value;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TrackBuildSync.ReadToolPrice failed: {ex.Message}");
		}
		return 0.0;
	}

	internal static void RecordFlatten(int x, int y, int z)
	{
		var snapshot = TrackCapture.Current;
		if (snapshot != null)
		{
			snapshot.Flatten.Add(x);
			snapshot.Flatten.Add(y);
			snapshot.Flatten.Add(z);
			NoteFlattenUndo(snapshot, x, z);
		}
	}

	/// <summary>Снять до-операционную высоту клетки: Prefix патча FlattenHeight выполняется
	/// раньше оригинала, так что HeightAt ещё возвращает старую высоту. При повторном
	/// выравнивании той же клетки в одной операции запись не затираем — восстановление
	/// должно вернуть клетку к высоте ДО операции, а не к промежуточной.</summary>
	private static void NoteFlattenUndo(Snapshot snapshot, int x, int z)
	{
		try
		{
			snapshot._flattenUndoCells ??= new HashSet<(int X, int Z)>();
			if (!snapshot._flattenUndoCells.Add((x, z)))
			{
				return;
			}
			snapshot.FlattenUndo ??= new List<int>();
			snapshot.FlattenUndo.Add(x);
			snapshot.FlattenUndo.Add(WorldManagerHeightHelper.HeightAt(x, z));
			snapshot.FlattenUndo.Add(z);
		}
		catch (Exception ex)
		{
			// без этих высот отказ хоста оставит локально выровненный рельеф навсегда — громко
			MpLog.Error($"TrackBuildSync.NoteFlattenUndo failed: {ex.Message}");
		}
	}

	/// <summary>Хранилище до-операционных высот клиента для отката оптимистичной стройки
	/// путей: ключ — OperationId отправленного подтверждения, значение — тройки
	/// x/высота/z. Лежит в слоте AppDomain (SharedState): это состояние сессии, а static
	/// у каждой загруженной копии сборки свой (инвариант README_DEV). Пишет и читает
	/// только клиент мировой копии; ёмкость ограничена, отказы приходят за секунды RTT.</summary>
	internal static class FlattenUndoStore
	{
		// OperationId = player<<40|монотонный счётчик копии: младший ключ = старейшая запись
		private const int Capacity = 16;

		private const string StoreKey = "VTMP.TrackFlattenUndo";

		private const string GateKey = "VTMP.TrackFlattenUndo.Gate";

		// В AppDomain-слоте лежит только BCL-словарь: обе копии сборки видят один
		// и тот же объект. Замок тоже AppDomain, иначе у копий были бы разные мониторы.
		private static Dictionary<long, int[]> Store =>
			SharedState.GetOrCreate<Dictionary<long, int[]>>(StoreKey, () => new Dictionary<long, int[]>());

		private static object Gate => SharedState.Gate(GateKey);

		public static void Add(long operationId, int[] undo)
		{
			if (operationId == 0 || undo == null || undo.Length < 3)
			{
				return;
			}
			lock (Gate)
			{
				Dictionary<long, int[]> store = Store;
				store[operationId] = undo;
				while (store.Count > Capacity)
				{
					long oldest = long.MaxValue;
					foreach (long key in store.Keys)
					{
						if (key < oldest)
						{
							oldest = key;
						}
					}
					if (oldest == long.MaxValue || !store.Remove(oldest))
					{
						break;
					}
				}
			}
		}

		public static int[] Take(long operationId)
		{
			if (operationId == 0)
			{
				return null;
			}
			lock (Gate)
			{
				Dictionary<long, int[]> store = Store;
				if (!store.TryGetValue(operationId, out int[] undo))
				{
					return null;
				}
				store.Remove(operationId);
				return undo;
			}
		}

		internal static void Reset()
		{
			lock (Gate)
			{
				Store.Clear();
			}
		}
	}

	/// <summary>Восстановить локально выровненный рельеф оптимистичной стройки после
	/// отказа хоста (зову́т из RollbackLocalTrackRebuild ПОСЛЕ отката сегментов —
	/// восстановление последним, чтобы пересборка снесённых кусков не выравнивала
	/// клетки заново). Подавление повторного захвата правок рельефа — внутри
	/// BuildCapture.RestoreFlatten.</summary>
	internal static void RestoreFlattenFor(long operationId)
	{
		try
		{
			var undo = FlattenUndoStore.Take(operationId);
			if (undo == null)
			{
				return;
			}
			BuildCapture.RestoreFlatten(undo);
			MpLog.Info($"TRACK-FLATTEN-UNDO: высоты операции {operationId} восстановлены ({undo.Length / 3} клеток)");
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackBuildSync.RestoreFlattenFor failed: {ex.Message}");
		}
	}

	// Отложенные журнальные записи заглушек-замен (см. SubmitTrackBuild). Главный поток;
	// опустошается каждым Complete применения команды (Flush/Discard)
	private static readonly List<KeyValuePair<string, MpOpContext.JournalActor>> _deferredRebuildJournals = new();

	private const int MaxDeferredRebuildJournals = 16;

	private static void DeferRebuildJournal(string json)
	{
		_deferredRebuildJournals.Add(new KeyValuePair<string, MpOpContext.JournalActor>(json, MpOpContext.CaptureJournalActor()));
		while (_deferredRebuildJournals.Count > MaxDeferredRebuildJournals)
		{
			MpLog.Error("TrackBuildSync: переполнение очереди отложенных журнальных записей заглушек — старейшая отброшена");
			_deferredRebuildJournals.RemoveAt(0);
		}
	}

	/// <summary>Записать отложенные журнальные записи заглушек сразу ПОСЛЕ записи самой
	/// команды (зовёт конвейер в ветке «операция применена»). Seq — свежий бамп на каждую:
	/// файл журнала остаётся строго растущим, а реплей применяет снос раньше заглушек.</summary>
	internal static void FlushDeferredRebuildJournals()
	{
		try
		{
			foreach (var deferred in _deferredRebuildJournals)
			{
				OperationStreams.BumpWorldSeq();
				OpJournal.Append(OperationStreams.WorldSeq, deferred.Key, deferred.Value);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackBuildSync.FlushDeferredRebuildJournals failed: {ex.Message}");
		}
		finally
		{
			_deferredRebuildJournals.Clear();
		}
	}

	/// <summary>Команда, внутри которой возникли заглушки, не применена (отказ/откат/
	/// defer): её мир откатывается вместе с заглушками — журналировать их нельзя.</summary>
	internal static void DiscardDeferredRebuildJournals()
	{
		if (_deferredRebuildJournals.Count > 0)
		{
			MpLog.Info($"TrackBuildSync: отброшено отложенных журнальных записей заглушек: {_deferredRebuildJournals.Count}");
			_deferredRebuildJournals.Clear();
		}
	}

	private static List<Track> CopyTracks(object value)
	{
		if (value is IEnumerable<Track> source)
		{
		var tracks = new List<Track>();
		foreach (var track in source)
		{
			tracks.Add(track);
		}
		return tracks;
		}
		return null;
	}

	private static TrackSegmentDto SegmentOf(Track track, TrackKind kind, Snapshot snapshot = null)
	{
		var segment = new TrackSegmentDto
		{
			AssetId = track.AssetId,
			X = track.Position.X,
			Y = track.Position.Y,
			Z = track.Position.Z,
			Rotation = (int)track.Rotation,
			RebuildMode = (int)track.RebuildMode,
			CityRef = TrackSync.CityRefOf(track)
		};
		switch (kind)
		{
			case TrackKind.Road:
				{
					var road = (Road)track;
					segment.TrackType = (int)road.Type;
					segment.WithEmbankment = road.WithEmbankment;
					break;
				}
			case TrackKind.Rail:
				{
					var rail = (Rail)track;
					segment.TrackType = (int)rail.Type;
					segment.WithEmbankment = rail.WithEmbankment;
					segment.Electrification = (int)rail.ElectrificationMode;
					break;
				}
			case TrackKind.Conveyor:
				{
					var conveyor = (Conveyor)track;
					segment.TrackType = (int)conveyor.Type;
					segment.WithEmbankment = conveyor.WithEmbankment;
					break;
				}
			case TrackKind.Pipe:
				{
					var pipe = (Pipe)track;
					segment.TrackType = (int)pipe.Type;
					segment.WithEmbankment = pipe.WithEmbankment;
					break;
				}
		}
		try
		{
			if (track.PathCount > 0)
			{
				bool[] flipped = new bool[track.PathCount];
				for (int i = 0; i < flipped.Length; i++)
				{
					flipped[i] = track.GetPath(i).IsFlipped;
				}
				segment.Flipped = flipped;
			}
		}
		catch (Exception ex)
		{
			// потеря Flipped = подтверждение уходит неполным: по конвенции файла
			// (Begin/Finish) это CaptureIncomplete + громкий Error, а не молчаливый Debug
			if (snapshot != null)
			{
				snapshot.CaptureIncomplete = true;
			}
			MpLog.Error($"TrackBuildSync.SegmentOf: захват Flipped не удался (репорт неполон — возможен десинк): {ex.Message}");
		}
		return segment;
	}
}

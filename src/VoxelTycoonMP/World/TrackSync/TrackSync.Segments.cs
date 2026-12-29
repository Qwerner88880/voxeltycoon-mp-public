using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;
// Стройка путей: постройка и снос отдельных сегментов, привязка коннектора конвейера к складу.
public static partial class TrackSync
{
	internal static void RemoveSegmentsPublic(TrackSegmentDto[] segments)
	{
		RemoveSegments(segments);
	}

	private static void RemoveSegments(TrackSegmentDto[] segments)
	{
		if (segments == null || segments.Length == 0)
		{
			return;
		}
		var refs = new BuildingRefDto[segments.Length];
		for (int i = 0; i < segments.Length; i++)
		{
			// null-элемент (Newtonsoft допускает) раньше валил весь батч NRE ещё
			// до FindByRefs — цикл единственный без per-item защиты; FindByRefs
			// null-рефы пропускает, оставляем дыру на месте элемента
			if (segments[i] == null)
			{
				continue;
			}
			refs[i] = new BuildingRefDto
			{
				AssetId = segments[i].AssetId,
				X = segments[i].X,
				Y = segments[i].Y,
				Z = segments[i].Z,
				Rotation = segments[i].Rotation
			};
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			var found = BuildCapture.FindByRefs(refs);
			// каждая постройка сносится один раз — как и считается в цене сноса
			var seen = new HashSet<Building>();
			for (int i = 0; i < found.Length; i++)
			{
				try
				{
					if (found[i] != null)
					{
						if (found[i].Parent != null)
						{
							MpLog.Info(
								"TrackSync remove: skipping parented piece (depot/bridge child) "
									+ $"asset={found[i].AssetId} @ {found[i].Position}");
							continue;
						}
						// та же постройка в списке дважды: сносится один раз
						if (!seen.Add(found[i]))
						{
							continue;
						}
						var building = found[i];
						// для отката нужен полный снимок (развороты путей, насыпь, тип конвейера/трубы):
						// по неполному SnapshotOf откат строил другой сегмент — тот же «восстановлен
						// не полностью», что потом чинит TRACK-RESYNC
						var removedSegment = (building is Track removedTrack ? SegmentDtoOf(removedTrack) : null) ?? SnapshotOf(building);
						MutationJournal.NoteRemovedTrack(removedSegment, KindOfTrack(building),
							(byte)(building.Company != null ? building.Company.Id : 0));
						found[i].Remove(true);
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"TrackSync remove failed for one segment: {ex.Message}");
					MpOpContext.NotePartialApply($"segment_remove_failed: {ex.Message}");
				}
			}
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
	}

	/// <summary>Город куска для TrackSegmentDto.CityRef: id + 1, 0 — не городской.</summary>
	internal static int CityRefOf(Building building)
	{
		try
		{
			// все DTO путей — в нумерации хоста: и отправка хосту, и локальный откат клиента (он применяет DTO
			// через CityIdMap.Find, как пришедшие от хоста; раньше откат гнал локальные номера через карту хоста)
			var city = building?.City;
			return city != null ? CityIdMap.ToHost(city.Id) + 1 : 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.CityRefOf", swallowed);
			return 0;
		}
	}

	private static void ApplyCityRef(Building building, int cityRef)
	{
		if (building == null)
		{
			return;
		}
		if (cityRef == 0)
		{
			// DTO говорит «не городской»: сеттер корректно отпускает и построенный
			// кусок из текущего города — раньше неверный город не снимался
			if (building.City != null)
			{
				building.City = null;
			}
			return;
		}
		try
		{
			var city = CityIdMap.Find(cityRef - 1);
			if (city != null)
			{
				building.City = city;
			}
			else
			{
				// город не найден (обычно регион ещё не открыт / карта не выучена): привязку НЕ снимаем —
				// кусок остаётся с прежним городом; снять привязку может только ветка cityRef == 0 выше
				var currentCity = building.City != null ? $"city {building.City.Id}" : "none";
				MpLog.Info(
					$"TRACK: city {cityRef - 1} not found for piece @ {building.Position} "
						+ $"— keeping current city binding ({currentCity})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackSync.ApplyCityRef: кусок @ {building.Position} не привязан к городу {cityRef - 1}: {ex.Message}");
		}
	}

	private static TrackSegmentDto SnapshotOf(Building building)
	{
		var segment = new TrackSegmentDto
		{
			AssetId = building.AssetId,
			X = building.Position.X,
			Y = building.Position.Y,
			Z = building.Position.Z,
			Rotation = (int)building.Rotation
		};
		try
		{
			if (building is Track snapshotTrack)
			{
				segment.RebuildMode = (int)snapshotTrack.RebuildMode;
			}
			segment.CityRef = CityRefOf(building);
			var road = building as Road;
			if (road != null)
			{
				segment.TrackType = (int)road.Type;
				segment.WithEmbankment = road.WithEmbankment;
			}
			else
			{
				var rail = building as Rail;
				if (rail != null)
				{
					segment.TrackType = (int)rail.Type;
					// насыпь обязательна и для рельса: Road-ветка и SegmentDtoOf заполняют,
					// откат по снимку без неё строил рельс без насыпи
					segment.WithEmbankment = rail.WithEmbankment;
					segment.Electrification = (int)rail.ElectrificationMode;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TrackSync.SnapshotOf failed: {ex.Message}");
		}
		return segment;
	}

	private static TrackKind KindOfTrack(Building building)
	{
		if (building is Road)
		{
			return TrackKind.Road;
		}
		if (building is Rail)
		{
			return TrackKind.Rail;
		}
		if (building is Conveyor)
		{
			return TrackKind.Conveyor;
		}
		if (building is Pipe)
		{
			return TrackKind.Pipe;
		}
		return TrackKind.Rail;
	}

	internal static StorageNetworkBuilding FindAdjacentStorageBuilding(ConveyorConnector connector, Xyz? centerOverride = null)
	{
		try
		{
			var xyz = centerOverride ?? connector.Position;
			int x = connector.Size.X;
			int z = connector.Size.Z;
			for (int i = -1; i < x + 1; i++)
			{
				for (int j = -1; j < z + 1; j++)
				{
					if ((i != -1 || j != -1) && (i != x || j != z) && (i != -1 || j != z) && (j != -1 || i != x))
					{
						var surface = Manager<WorldManager>.Current.GetSurface(new Xz(xyz.X + i, xyz.Z + j));
						var building = BuildingHelper.GetBuilding<StorageNetworkBuilding>(surface.Above);
						if (building != null
							&& LazyManager<StorageNetworkLayerManager>.Current.IsConnectable(connector.Layer, building.Layer))
						{
							return building;
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"FindAdjacentStorageBuilding: {ex.Message}");
		}
		return null;
	}

	public static void RebuildSingleSegment(TrackSegmentDto segment, TrackKind kind)
	{
		if (segment != null)
		{
			BuildSegments(new TrackSegmentDto[] { segment }, kind, null, charge: false);
		}
	}

	public static void RemoveTrackAtRef(BuildingRefDto built)
	{
		List<Building> descendants = null;
		try
		{
			var target = BuildCapture.FindByRef(built);
			if (target == null)
			{
				return;
			}
			var track = target as Track;
			if (track == null)
			{
				return;
			}
			if (BuildCapture.IsRemovalComplete(track))
			{
				MpLog.Dbg($"RemoveTrackAtRef: verified already removed/released @ {built.X},{built.Y},{built.Z}");
				return;
			}
			bool suppressSend = DemolitionSync.SuppressSend;
			DemolitionSync.SuppressSend = true;
			try
			{
				descendants = BuildCapture.SnapshotDescendants(track);
				track.Remove(true);
			}
			finally
			{
				DemolitionSync.SuppressSend = suppressSend;
			}
			if (BuildCapture.IsCascadeRemovalComplete(track, descendants))
			{
				return;
			}
			throw new Exception("track removal INCOMPLETE after Remove (target/cascade left over: "
				+ $"{BuildCapture.DescribeIncompleteDescendants( descendants)}) @ {built.X},{built.Y},{built.Z}");
		}
		catch (Exception ex)
		{
			bool removalVerified = false;
			try
			{
				var leftover = BuildCapture.FindByRef(built);
				// короткое замыкание «leftover == null || …» пропускало сверку потомков при уже
				// снесённом корне: осиротевший кусок оставался в мире при «успешном» откате.
				// IsCascadeRemovalComplete сам считает null-корень снесённым и всё равно
				// проходит по каскаду — отдельная ветка для null не нужна
				removalVerified = BuildCapture.IsCascadeRemovalComplete(leftover, descendants);
			}
			catch (Exception exSilent)
			{
				// проверка сноса действительно завершён: неудача трактуется как незавершённый — внешний catch бросит дальше
				MpLog.Swallowed("TrackSync.RemoveTrackAtRef: removal probe", exSilent);
			}
			if (removalVerified)
			{
				MpLog.Dbg($"RemoveTrackAtRef: threw but removal verified complete @ {built.X},{built.Y},{built.Z} ({ex.Message})");
				return;
			}
			MpLog.Error(
				$"RemoveTrackAtRef failed AND removal NOT complete (left over: {BuildCapture.DescribeIncompleteDescendants(descendants)} @ "
					+ $"{built.X},{built.Y},{built.Z}): {ex.Message}");
			throw;
		}
	}

	internal static bool SegmentMatches(Building existing, TrackSegmentDto segment)
	{
		try
		{
			// FindByRef с фолбэком находит и «развёрнутый на 180°» кусок: без сверки
			// поворота несимметричный кусок считался совпавшим и не пересобирался,
			// хотя его соединения другие. Симметричные куски после пересборки тем же
			// поворотом сходятся сразу (rot-ветка DescribeSegmentDiff оживляет лог)
			if ((int)existing.Rotation != segment.Rotation)
			{
				return false;
			}
			var track = existing as Track;
			if (track != null && segment.Flipped != null && segment.Flipped.Length != 0)
			{
				int pathCount = Math.Min(segment.Flipped.Length, track.PathCount);
				for (int i = 0; i < pathCount; i++)
				{
					if (track.GetPath(i).IsFlipped != segment.Flipped[i])
					{
						return false;
					}
				}
			}
			var road = existing as Road;
			if (road != null)
			{
				return (int)road.Type == segment.TrackType && road.WithEmbankment == segment.WithEmbankment;
			}
			var rail = existing as Rail;
			if (rail != null)
			{
				return (int)rail.Type == segment.TrackType
					&& rail.WithEmbankment == segment.WithEmbankment
					&& (int)rail.ElectrificationMode == segment.Electrification;
			}
			var conveyor = existing as Conveyor;
			if (conveyor != null)
			{
				return (int)conveyor.Type == segment.TrackType && conveyor.WithEmbankment == segment.WithEmbankment;
			}
			var pipe = existing as Pipe;
			if (pipe != null)
			{
				return (int)pipe.Type == segment.TrackType && pipe.WithEmbankment == segment.WithEmbankment;
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.SegmentMatches", swallowed);
			return true;
		}
	}

	public static TrackSegmentDto SegmentDtoOf(Track track)
	{
		try
		{
			var segment = new TrackSegmentDto
			{
				AssetId = track.AssetId,
				X = track.Position.X,
				Y = track.Position.Y,
				Z = track.Position.Z,
				Rotation = (int)track.Rotation,
				RebuildMode = (int)track.RebuildMode,
				CityRef = CityRefOf(track)
			};
			var road = track as Road;
			if (road != null)
			{
				segment.TrackType = (int)road.Type;
				segment.WithEmbankment = road.WithEmbankment;
				segment.TrackKindForRebuild = TrackKind.Road;
			}
			else
			{
				var rail = track as Rail;
				if (rail != null)
				{
					segment.TrackType = (int)rail.Type;
					segment.WithEmbankment = rail.WithEmbankment;
					segment.Electrification = (int)rail.ElectrificationMode;
					segment.TrackKindForRebuild = TrackKind.Rail;
				}
				else
				{
					var conveyor = track as Conveyor;
					if (conveyor != null)
					{
						segment.TrackType = (int)conveyor.Type;
						segment.WithEmbankment = conveyor.WithEmbankment;
						segment.TrackKindForRebuild = TrackKind.Conveyor;
					}
					else
					{
						var pipe = track as Pipe;
						if (pipe == null)
						{
							return null;
						}
						segment.TrackType = (int)pipe.Type;
						segment.WithEmbankment = pipe.WithEmbankment;
						segment.TrackKindForRebuild = TrackKind.Pipe;
					}
				}
			}
			try
			{
				int pathCount = track.PathCount;
				if (pathCount > 0)
				{
					bool[] flipped = new bool[pathCount];
					for (int i = 0; i < pathCount; i++)
					{
						flipped[i] = track.GetPath(i).IsFlipped;
					}
					segment.Flipped = flipped;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"TrackSync.SegmentDtoOf failed: {ex.Message}");
			}
			return segment;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.SegmentDtoOf", swallowed);
			return null;
		}
	}

	internal static double BuildSegments(TrackSegmentDto[] segments, TrackKind kind,
		Company company, bool charge = true, bool replacements = false)
	{
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			return BuildSegmentsInner(segments, kind, company, charge, replacements);
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
	}

	private static double BuildSegmentsInner(TrackSegmentDto[] segments, TrackKind kind, Company company, bool charge, bool replacements)
	{
		if (segments == null || segments.Length == 0)
		{
			return 0.0;
		}
		double totalPrice = 0.0;
		foreach (var segment in segments)
		{
			// кусок, уже взятый из пула и Place'нутый, но ещё не Build'нутый: если
			// шаг между Place и Build бросит, возвращаем его (Remove незbuilt трека —
			// это Release в пул), иначе сирота останется в мире: Place не регистрирует
			// кусок в BuildingManager, FindByRef его не видит, и повторное применение
			// того же DTO построит рядом дубликат
			Building pendingBuild = null;
			try
			{
				var standing = BuildCapture.FindByRef(new BuildingRefDto
				{
					AssetId = segment.AssetId,
					X = segment.X,
					Y = segment.Y,
					Z = segment.Z,
					Rotation = segment.Rotation
				});
				// уже стоит: совпадает — пропуск; неполно восстановлен — снести и построить заново
				bool standingMatches = standing != null && SegmentMatches(standing, segment);
				// «не совпал и не снёсся»: сегмент пропущен при неверном старом куске — как у
				// остальных путей пропуска, без пометки операция репортилась полностью
				// применённой при незаменённом куске. id — из застолбленной таблицы
				// RejectReasonCodes (снос куска не удался), новый код на проводе не вводим
				bool mismatchNotRemoved = standing != null && !standingMatches && !RemoveMismatchedSegment(standing, segment, company);
				if (standingMatches || mismatchNotRemoved)
				{
					if (mismatchNotRemoved)
					{
						MpOpContext.NotePartialApply($"segment_remove_failed: mismatched piece kept @ {segment.X},{segment.Y},{segment.Z}");
					}
					// режим перестройки не входит в SegmentMatches: догоняем у уже стоящего
					// куска в обе стороны — Default(0) тоже применяется, иначе застывший
					// Handle/Immutable у стоящего куска не снимался
					if (standing is Track standingTrack
						&& (int)standingTrack.RebuildMode != segment.RebuildMode
						&& RebuildModeInRange(segment))
					{
						standingTrack.RebuildMode = (RebuildMode)segment.RebuildMode;
					}
					// город тоже не входит в SegmentMatches: приводим к DTO в обе стороны —
					// неверный город у стоящего куска раньше не исправлялся
					ApplyCityRef(standing, segment.CityRef);
					continue;
				}
				var position = new Xyz(segment.X, segment.Y, segment.Z);
				// Клиент: подтверждение хоста — истина. Чужой для хоста кусок в той же клетке
				// (мир клиента неполон или отстал) сносим, иначе новый ляжет поверх него.
				if (ModEntry.Net != null && !ModEntry.Net.IsHost
					&& !RemoveStackedUnderSegment(segment, kind, standing))
				{
					// лишний кусок под сегментом не снёсся — сегмент пропущен: как у
					// остальных путей пропуска, без пометки операция репортилась
					// полностью применённой при непостроенном сегменте
					MpOpContext.NotePartialApply("stacked_under_not_removed");
					continue;
				}
				if (!TryPlaceTrack(kind, segment, position, out var built))
				{
					// неизвестный TrackKind (Newtonsoft приводит в enum любое число):
					// остаток батча не строится, а снос/выравнивание уже применены —
					// без пометки операция репортилась бы полностью применённой
					// при непостроенных сегментах (клиент пометит её Applied)
					MpOpContext.NotePartialApply($"segment_build_failed: unknown track kind {kind}");
					return 0.0;
				}
				pendingBuild = built;
				ApplyFlipped(built, segment.Flipped);
				if (built is Track builtTrack && segment.RebuildMode != 0 && RebuildModeInRange(segment))
				{
					builtTrack.RebuildMode = (RebuildMode)segment.RebuildMode;
				}
				// до Build: Building.Build сам зарегистрирует кусок в городе
				ApplyCityRef(built, segment.CityRef);
				built.Company = company;
				// Конвейерные коннекторы сюда не попадают: TryPlaceTrack даёт только Track-
				// подклассы (коннектор — Building), его привязка к складу — RemoteBuild
				built.Build(position, null);
				pendingBuild = null;
				MutationJournal.NoteBuiltTrack(BuildCapture.RefOf(built));
				if (charge && company != null)
				{
					totalPrice += built.Price;
					// инструмент игры берёт за новый переезд надбавку сверх цены кусков
					totalPrice += LevelCrossings.SurchargeCompletedBy(built);
					totalPrice += RailElectrification.DueFor(built, replacements);
				}
			}
			catch (Exception exSegment)
			{
				if (pendingBuild != null)
				{
					try
					{
						// незbuilt кусок уйдёт обратно в пул (Release), полубuilt — снесётся
						// тем же ванильным путём, что и в RemoveSegments; SuppressSend
						// здесь уже стоит (обёртка BuildSegments), зачистка не эхом
						pendingBuild.Remove(true);
					}
					catch (Exception exCleanup)
					{
						MpLog.Error($"TrackSync: cleanup of un-built piece failed @ {pendingBuild.Position}: {exCleanup.Message}");
					}
				}
				MpLog.Error($"TrackSync build failed for one segment: {exSegment.Message}");
				MpOpContext.NotePartialApply($"segment_build_failed: {exSegment.Message}");
			}
		}
		if (charge)
		{
			return totalPrice;
		}
		return 0.0;
	}

	// RebuildMode приходит числом из сети: мусорному значению нет имени enum'а — не кастим
	// вслепую (тот же гард, что у Behavior задач в RouteSync.BuildTask): авто-свойство
	// Track.RebuildMode молча принимает любой int, тот уехал бы в сейв и менял семантику
	// перестройки (BuilderToolTrackHandler сравнивает с Handle). false = поле не трогаем,
	// кусок остаётся с текущим режимом, операция честно помечается частично применённой
	private static bool RebuildModeInRange(TrackSegmentDto segment)
	{
		if (Enum.IsDefined(typeof(RebuildMode), segment.RebuildMode))
		{
			return true;
		}
		MpLog.Error(
			$"TrackSync: rebuild mode {segment.RebuildMode} is outside the enum @ {segment.X},{segment.Y},{segment.Z} — piece keeps its current mode");
		MpOpContext.NotePartialApply($"invalid rebuild mode {segment.RebuildMode}");
		return false;
	}

	// false = лишний кусок снести не удалось: сегмент пропускаем, дубликат не строим.
	private static bool RemoveStackedUnderSegment(TrackSegmentDto segment, TrackKind kind, Building standing)
	{
		// под всем габаритом сегмента, а не только под опорной клеткой — как на хосте
		var stacked = FindStackedUnderSegment(kind, segment, new HashSet<Building>(), standing);
		foreach (var occupant in stacked)
		{
			try
			{
				MpLog.Info(
					$"TRACK-CLIENT: removing stacked {occupant.GetType().Name} (asset {occupant.AssetId}) under host segment "
						+ $"{segment.AssetId} @ {segment.X},{segment.Y},{segment.Z}");
				occupant.Remove(true);
			}
			catch (Exception swallowed)
			{
				MpLog.Error($"TRACK-CLIENT: не удалось снести лишний кусок под сегментом: {swallowed.Message}");
				return false;
			}
			if (!BuildCapture.IsRemovalComplete(occupant))
			{
				MpLog.Error(
					$"TRACK-CLIENT: stacked piece NOT confirmed gone at {segment.X},{segment.Y},{segment.Z} — skip, no duplicate");
				return false;
			}
		}
		return true;
	}

	// Диагностика TRACK-RESYNC: ЧТО именно не совпало в стоящем сегменте (было->стало).
	// FindByRef сравнивает ассет/позицию (у путей — с фолбэком на обратный поворот),
	// поэтому расходиться могут поворот, разворот путей, вид пути, насыпь и электрификация.
	// "kind?" = несоответствие, которое SegmentMatches не проверяет (не Track) — само по себе сигнал.
	private static string DescribeSegmentDiff(Building existing, TrackSegmentDto segment)
	{
		try
		{
			var parts = new List<string>();
			if ((int)existing.Rotation != segment.Rotation)
			{
				parts.Add($"rot {(int)existing.Rotation}->{segment.Rotation}");
			}
			var track = existing as Track;
			if (track != null && segment.Flipped != null)
			{
				int pathCount = Math.Min(segment.Flipped.Length, track.PathCount);
				for (int i = 0; i < pathCount; i++)
				{
					if (track.GetPath(i).IsFlipped != segment.Flipped[i])
					{
						parts.Add($"flip[{i}] {track.GetPath(i).IsFlipped}->{segment.Flipped[i]}");
					}
				}
			}
			if (existing is Road road)
			{
				AppendKindDiff(parts, (int)road.Type, road.WithEmbankment, segment);
			}
			else if (existing is Rail rail)
			{
				AppendKindDiff(parts, (int)rail.Type, rail.WithEmbankment, segment);
				if ((int)rail.ElectrificationMode != segment.Electrification)
				{
					parts.Add($"elec {(int)rail.ElectrificationMode}->{segment.Electrification}");
				}
			}
			else if (existing is Conveyor conveyor)
			{
				AppendKindDiff(parts, (int)conveyor.Type, conveyor.WithEmbankment, segment);
			}
			else if (existing is Pipe pipe)
			{
				AppendKindDiff(parts, (int)pipe.Type, pipe.WithEmbankment, segment);
			}
			return parts.Count > 0 ? string.Join(", ", parts) : "kind?";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.DescribeSegmentDiff", swallowed);
			return "?";
		}
	}

	// вид пути и насыпь одинаково описываются для всех видов (у рельсов электрификация — отдельно)
	private static void AppendKindDiff(List<string> parts, int trackType, bool withEmbankment, TrackSegmentDto segment)
	{
		if (trackType != segment.TrackType)
		{
			parts.Add($"type {trackType}->{segment.TrackType}");
		}
		if (withEmbankment != segment.WithEmbankment)
		{
			parts.Add($"embankment {withEmbankment}->{segment.WithEmbankment}");
		}
	}

	// Стоящий сегмент не совпадает с DTO — сносим, чтобы построить заново.
	// false = снести не удалось (или хост отказал по владению/родителю), сегмент
	// пропускается (дубликат не строим).
	// Снос пишется в MutationJournal ДО Remove: тогда откат операции (например,
	// последующий нехваток денег/сбой) отстраивает кусок с прежней компанией, а не
	// оставляет чужой/встроенный путь снесённым без записи.
	private static bool RemoveMismatchedSegment(Building existing, TrackSegmentDto trackSegmentDto, Company company)
	{
		// Defence in depth: TrackSync.Apply уже прогнал MismatchedSegmentsAllowed до
		// мутаций, но BuildSegments зовут и минуя Apply. Живой хост не должен сносить
		// чужой/встроенный кусок даже здесь. company == null — хост-local/откат
		// (журнальный RebuildSingleSegment), им проверка владения не нужна.
		if (IsLiveHost && !ModEntry.ReplayingJournal && company != null)
		{
			if (existing.Parent != null)
			{
				MpLog.Info(
					$"REBUILD-DENIED: parented mismatch piece asset={existing.AssetId} @ {existing.Position} cannot be replaced");
				MpOpContext.Reject("track_occupied");
				return false;
			}
			var actorRecord = CompanyRegistry.ByGameId(company.Id);
			if (!OwnershipPolicy.CanModify(actorRecord, existing))
			{
				MpLog.Info(
					$"OWNERSHIP-DENIED track mismatch replace: asset={existing.AssetId} @ {existing.Position} is not owned by the actor");
				MpOpContext.Reject(actorRecord != null ? OwnershipPolicy.DenyReason(actorRecord, existing) : "no_company_assignment");
				return false;
			}
		}
		try
		{
			MpLog.Info(
				$"TRACK-RESYNC: segment mismatch at {trackSegmentDto.X},{trackSegmentDto.Y},{trackSegmentDto.Z} "
					+ $"({DescribeSegmentDiff(existing, trackSegmentDto)}) — rebuilding with full DTO (was restored incompletely)");
			// SegmentDtoOf/SnapshotOf сами ловят свои сбои (возвращают неполный снимок/null);
			// исключение здесь поймает внешний catch — снос тогда не начнётся.
			TrackSegmentDto removedSegment = (existing is Track removedTrack ? SegmentDtoOf(removedTrack) : null) ?? SnapshotOf(existing);
			if (removedSegment == null)
			{
				// без снимка откат невозможен — не покрываем мутацию молча (NoteUncovered
				// вне открытого журнала ничего не делает)
				MutationJournal.NoteUncovered("track mismatch: no snapshot for rollback");
			}
			else
			{
				MutationJournal.NoteRemovedTrack(removedSegment, KindOfTrack(existing),
					(byte)(existing.Company != null ? existing.Company.Id : 0));
			}
			existing.Remove(true);
		}
		catch (Exception swallowed)
		{
			// снос несовпадающего сегмента не удался: перестройку пропускаем, дубликат не строим — следующий снимок перепроверит
			MpLog.WorldFault("TrackSync.RemoveMismatchedSegment", swallowed);
			return false;
		}
		if (!BuildCapture.IsRemovalComplete(existing))
		{
			MpLog.Error(
				$"TRACK-RESYNC: old segment NOT confirmed gone at {trackSegmentDto.X},{trackSegmentDto.Y},{trackSegmentDto.Z} "
					+ $"(built={existing.IsBuilt} destroyed={existing.IsDestroyed} active={existing.gameObject.activeSelf}) — skip "
					+ "rebuild, no duplicate");
			return false;
		}
		return true;
	}

	// Берёт путь нужного вида у менеджера игры и ставит на место (без Build). false = неизвестный вид.
	private static bool TryPlaceTrack(TrackKind kind, TrackSegmentDto trackSegmentDto, Xyz position, out Building built)
	{
		switch (kind)
		{
			case TrackKind.Road:
				{
					var road = LazyManager<RoadManager>.Current.Take(trackSegmentDto.AssetId, (BuildingRotation)trackSegmentDto.Rotation,
						(RoadType)trackSegmentDto.TrackType, trackSegmentDto.WithEmbankment);
					road.Place(position, true);
					built = road;
					return true;
				}
			case TrackKind.Rail:
				{
					var rail = LazyManager<RailManager>.Current.Take(trackSegmentDto.AssetId, (BuildingRotation)trackSegmentDto.Rotation,
						(RailType)trackSegmentDto.TrackType, trackSegmentDto.WithEmbankment);
					rail.Place(position, true);
					// безусловно, включая None — как ванильный OnGhostBuild: пул не сбрасывает
					// _electrificationMode при Release, и Electrification==0 иначе строил бы
					// кусок по остаточному состоянию пула
					Rail_SetElectrificationMode_Patch.Applying = true;
					try
					{
						rail.ElectrificationMode = (RailElectrificationMode)trackSegmentDto.Electrification;
					}
					finally
					{
						Rail_SetElectrificationMode_Patch.Applying = false;
					}
					built = rail;
					return true;
				}
			case TrackKind.Conveyor:
				{
					var conveyor = LazyManager<ConveyorManager>.Current.Take(trackSegmentDto.AssetId,
						(BuildingRotation)trackSegmentDto.Rotation, (ConveyorType)trackSegmentDto.TrackType,
						trackSegmentDto.WithEmbankment);
					conveyor.Place(position, true);
					built = conveyor;
					return true;
				}
			case TrackKind.Pipe:
				{
					var pipe = LazyManager<PipeManager>.Current.Take(trackSegmentDto.AssetId, (BuildingRotation)trackSegmentDto.Rotation,
						(PipeType)trackSegmentDto.TrackType, trackSegmentDto.WithEmbankment);
					pipe.Place(position, true);
					built = pipe;
					return true;
				}
		default:
			built = null;
			return false;
		}
	}
}

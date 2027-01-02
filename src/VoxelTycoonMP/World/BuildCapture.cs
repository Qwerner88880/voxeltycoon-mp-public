using System;
using System.Collections.Generic;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Захват стройки на клиенте (что снесено и выровнено ради здания) и применение тех же побочных действий на другой стороне.
public static class BuildCapture
{
	public static bool Active;

	public static NetMessage PendingMsg;

	public static Building PendingGhost;

	public static Building PendingBuilt;

	public static BuilderTool PendingTool;

	public static readonly List<int> FlattenTargets = new();

	public static readonly List<BuildingRefDto> Obstacles = new();

	public static void Begin()
	{
		Active = true;
		FlattenTargets.Clear();
		Obstacles.Clear();
	}

	public static void End()
	{
		Active = false;
	}

	public static bool Take(out int[] flatten, out BuildingRefDto[] obstacles)
	{
		flatten = FlattenTargets.Count > 0 ? FlattenTargets.ToArray() : null;
		obstacles = Obstacles.Count > 0 ? Obstacles.ToArray() : null;
		FlattenTargets.Clear();
		Obstacles.Clear();
		if (flatten == null)
		{
			return obstacles != null;
		}
		return true;
	}

	public static BuildingRefDto RefOf(Building building)
	{
		return new BuildingRefDto
		{
			AssetId = building.AssetId,
			X = building.Position.X,
			Y = building.Position.Y,
			Z = building.Position.Z,
			Rotation = (int)building.Rotation,
			Shape = ShapeOf(building)
		};
	}

	public static bool ApplySideEffects(NetMessage msg, out int[] flattenUndo)
	{
		flattenUndo = CaptureFlattenUndo(msg.FlattenTargets);
		bool obstaclesApplied = ApplyObstacles(msg.Obstacles);
		if (!ApplyFlattenOnly(msg.FlattenTargets))
		{
			obstaclesApplied = false;
		}
		if (!obstaclesApplied)
		{
			RestoreFlatten(flattenUndo);
			flattenUndo = null;
			MpLog.Error("ApplySideEffects: частичный провал — рельеф восстановлен; снесённые препятствия (если были) уходят в resync");
		}
		return obstaclesApplied;
	}

	public static bool ApplySideEffects(NetMessage msg)
	{
		return ApplySideEffects(msg, out var flattenUndo);
	}

	private static int[] CaptureFlattenUndo(int[] flattenTargets)
	{
		if (flattenTargets == null || flattenTargets.Length < 3)
		{
			return null;
		}
		int[] undoHeights = new int[flattenTargets.Length];
		for (int i = 0; i + 2 < flattenTargets.Length; i += 3)
		{
			undoHeights[i] = flattenTargets[i];
			undoHeights[i + 1] = WorldManagerHeightHelper.HeightAt(flattenTargets[i], flattenTargets[i + 2]);
			undoHeights[i + 2] = flattenTargets[i + 2];
		}
		return undoHeights;
	}

	public static void RestoreFlatten(int[] flattenUndo)
	{
		if (flattenUndo == null)
		{
			return;
		}
		bool suppressCapture = TerrainSync.SuppressCapture;
		TerrainSync.SuppressCapture = true;
		try
		{
			for (int i = 0; i + 2 < flattenUndo.Length; i += 3)
			{
				try
				{
					if (flattenUndo[i + 1] != int.MinValue)
					{
						WorldManagerHeightHelper.Restore(flattenUndo[i], flattenUndo[i + 2], flattenUndo[i + 1]);
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"RestoreFlatten: {ex.Message}");
				}
			}
		}
		finally
		{
			TerrainSync.SuppressCapture = suppressCapture;
		}
	}

	public static bool IsRemovalComplete(Building b)
	{
		if (b == null)
		{
			return true;
		}
		if (b.IsBuilt)
		{
			return false;
		}
		if (b.IsDestroyed)
		{
			return true;
		}
		if (b is Track)
		{
			// Трек после Remove не уничтожается, а возвращается в пул своего менеджера:
			// Release делает gameObject.SetActive(false) и кладёт в _pooledTracks, Take —
			// наоборот (TrackManager<T,TTrack,TTrackType> в decompiled). Значит «в пуле» ==
			// «неактивен», и признак честного возврата — !activeSelf. Отдельная проверка
			// _pooledTracks рефлексией не нужна: поле приватное в generic-базе, с менеджеров
			// (RailManager/RoadManager/…) не находится и результат был бы эквивалентен.
			return !b.gameObject.activeSelf;
		}
		return false;
	}

	public static List<Building> SnapshotDescendants(Building root)
	{
		var descendants = new List<Building>();
		try
		{
			CollectDescendants(root, descendants);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SnapshotDescendants failed: {ex.Message}");
		}
		return descendants;
	}

	private static void CollectDescendants(Building b, List<Building> list)
	{
		for (int i = 0; i < b.ChildrenCount; i++)
		{
			var child = b.GetChild(i);
			if (child != null)
			{
				list.Add(child);
				CollectDescendants(child, list);
			}
		}
	}

	public static bool IsCascadeRemovalComplete(Building root, List<Building> descendants)
	{
		if (!IsRemovalComplete(root))
		{
			return false;
		}
		if (descendants == null)
		{
			return true;
		}
		for (int i = 0; i < descendants.Count; i++)
		{
			if (descendants[i] != null && !IsRemovalComplete(descendants[i]))
			{
				return false;
			}
		}
		return true;
	}

	public static string DescribeIncompleteDescendants(List<Building> descendants)
	{
		if (descendants == null)
		{
			return "<no snapshot>";
		}
		var sb = new StringBuilder();
		int listedCount = 0;
		for (int i = 0; i < descendants.Count; i++)
		{
			var building = descendants[i];
			if (building != null && !IsRemovalComplete(building))
			{
				if (listedCount++ > 0)
				{
					sb.Append("; ");
				}
				sb.Append(building.GetType().Name).Append(" @").Append(building.Position.X)
					.Append(",")
					.Append(building.Position.Z)
					.Append(" built=")
					.Append(building.IsBuilt)
					.Append(" destroyed=")
					.Append(building.IsDestroyed);
				if (listedCount >= 3)
				{
					sb.Append(" …");
					break;
				}
			}
		}
		if (listedCount <= 0)
		{
			return "<none>";
		}
		return sb.ToString();
	}

	public static bool ApplyObstacles(BuildingRefDto[] obstacles)
	{
		if (obstacles == null || obstacles.Length == 0)
		{
			return true;
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		bool success = true;
		try
		{
			var obstacleBuildings = FindByRefs(obstacles);
			var handled = new HashSet<Building>();
			for (int i = 0; i < obstacleBuildings.Length; i++)
			{
				if (obstacleBuildings[i] != null && obstacleBuildings[i].IsBuilt)
				{
					handled.Add(obstacleBuildings[i]);
				}
			}
			for (int i = 0; i < obstacleBuildings.Length; i++)
			{
				List<Building> descendants = null;
				try
				{
					var building = obstacleBuildings[i];
					if (building != null && !IsRemovalComplete(building) && (building.Parent == null || !handled.Contains(building.Parent)))
					{
						MutationJournal.NoteRemovedBuilding(RefOf(building), building);
						descendants = SnapshotDescendants(building);
						building.Remove(true);
						if (!IsRemovalComplete(building))
						{
							MpLog.Error(
								"ApplyObstacles: remove returned but object NOT gone (silent block/partial state) @ "
									+ $"{building.Position.X},{building.Position.Z} (built={building.IsBuilt} "
									+ $"destroyed={building.IsDestroyed})");
							success = false;
						}
						else if (!IsCascadeRemovalComplete(building, descendants))
						{
							MpLog.Error(
								$"ApplyObstacles: parent removed but cascade INCOMPLETE @ {building.Position.X},{building.Position.Z} — "
									+ $"left over: {DescribeIncompleteDescendants(descendants)}");
							success = false;
						}
					}
				}
				catch (Exception ex)
				{
					bool cascadeComplete = false;
					try
					{
						cascadeComplete = obstacleBuildings[i] != null && IsCascadeRemovalComplete(obstacleBuildings[i], descendants);
					}
					catch (Exception exSilent)
					{
						// проверка завершённости каскадного сноса: неудача трактуется как неполная и репортится ниже
						MpLog.Swallowed("BuildCapture.ApplyObstacles: cascade probe", exSilent);
					}
					if (cascadeComplete)
					{
						MpLog.Info($"ApplyObstacles: remove threw after full removal (idempotent) — verified: {ex.Message}");
						continue;
					}
					string failedAt = obstacleBuildings[i] != null
						? $"{obstacleBuildings[i].Position.X},{obstacleBuildings[i].Position.Z}"
						: "?";
					MpLog.Error(
						$"ApplyObstacles: remove failed AND removal NOT complete (partial @ {failedAt}, "
							+ $"left over: {DescribeIncompleteDescendants(descendants)}): {ex.Message}");
					success = false;
				}
			}
			return success;
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
	}

	public static bool ApplyFlattenOnly(int[] flattenTargets)
	{
		if (flattenTargets != null && flattenTargets.Length >= 3)
		{
			for (int i = 0; i + 2 < flattenTargets.Length; i += 3)
			{
				int x = flattenTargets[i];
				int z = flattenTargets[i + 2];
				MutationJournal.NoteTerrain(x, z, WorldManagerHeightHelper.HeightAt(x, z));
			}
		}
		if (flattenTargets == null || flattenTargets.Length < 3)
		{
			return true;
		}
		bool allFlattened = true;
		bool suppressCapture = TerrainSync.SuppressCapture;
		TerrainSync.SuppressCapture = true;
		try
		{
			return ApplyFlattenOnlyCore(flattenTargets);
		}
		finally
		{
			TerrainSync.SuppressCapture = suppressCapture;
		}
	}

	private static bool ApplyFlattenOnlyCore(int[] flattenTargets)
	{
		var worldManager = Manager<WorldManager>.Current;
		bool success = true;
		for (int i = 0; i + 2 < flattenTargets.Length; i += 3)
		{
			try
			{
				worldManager.FlattenHeight(new Xyz(flattenTargets[i], flattenTargets[i + 1], flattenTargets[i + 2]), true, false);
			}
			catch (Exception ex)
			{
				MpLog.Error($"ApplyFlattenOnlyCore: flatten failed: {ex.Message}");
				success = false;
			}
		}
		return success;
	}

	public static Building FindByRef(BuildingRefDto buildingRef)
	{
		if (buildingRef == null)
		{
			return null;
		}
		if (!BuildingIndex.TryGet(BuildRefKey.Of(buildingRef), out var standing))
		{
			return ScanByRef(buildingRef);
		}
		var found = Array.Find(standing, building => building != null && Matches(building, buildingRef))
			?? Array.Find(standing, building => building is Track track && track != null && IsFlippedEquivalent(track, buildingRef));
		// найденное ссылке подходит: раз игра числит его построенным, обход всего мира тоже что-нибудь найдёт
		if (BuildingIndex.ShouldVerify()
			&& (found == null || LazyManager<BuildingManager>.Current.FindById(found.Id) != found)
			&& (ScanByRef(buildingRef) != null) != (found != null))
		{
			MpLog.Error($"BUILD-INDEX: {buildingRef.AssetId}@{buildingRef.X},{buildingRef.Y},{buildingRef.Z} r{buildingRef.Rotation} "
				+ $"found={found != null} differs from the world");
		}
		return found;
	}

	// Обход всего мира — пока указателя нет
	private static Building ScanByRef(BuildingRefDto buildingRef)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var candidateBuilding = buildings[i];
			// сравнение Unity с null дороже всего остального: спрашиваем им одну найденную, а не каждую постройку мира
			if (candidateBuilding is not null && Matches(candidateBuilding, buildingRef) && candidateBuilding != null)
			{
				return candidateBuilding;
			}
		}
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is Track track && IsFlippedEquivalent(track, buildingRef))
			{
				return track;
			}
		}
		return null;
	}

	// Эквивалентность по перевёрнутому повороту: один и тот же прямой кусок игра хранит
	// в двух поворотах, и ссылка с «другим» поворотом должна находить свой кусок. Совпадение —
	// только с одноклеточным куском в клетке ссылки
	private static bool IsFlippedEquivalent(Track track, BuildingRefDto wanted)
	{
		var target = new Xz(wanted.X, wanted.Z);
		int reverseRotation = ((wanted.Rotation & 3) + 2) & 3;
		return track.AssetId == wanted.AssetId
			&& track.Position.Y == wanted.Y
			&& ((int)track.Rotation & 3) == reverseRotation
			&& FootprintContains(track, target)
			&& TrackEquivalentByFootprint(track, wanted);
	}

	private static bool TrackEquivalentByFootprint(Track candidate, BuildingRefDto wanted)
	{
		try
		{
			var footprint = candidate.TakeXzPositions();
			try
			{
				if (footprint.Count != 1)
				{
					return false;
				}
				return footprint[0] == new Xz(wanted.X, wanted.Z);
			}
			finally
			{
				((IDisposable)footprint)?.Dispose();
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildCapture.TrackEquivalentByFootprint", swallowed);
			return false;
		}
	}

	private static bool FootprintContains(Track track, Xz target)
	{
		try
		{
			var footprint = track.TakeXzPositions();
			try
			{
				for (int i = 0; i < footprint.Count; i++)
				{
					if (footprint[i] == target)
					{
						return true;
					}
				}
			}
			finally
			{
				((IDisposable)footprint)?.Dispose();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildCapture.FootprintContains failed: {ex.Message}");
		}
		return false;
	}

	public static Building[] FindByRefs(IEnumerable<BuildingRefDto> refs)
	{
		var requestedRefs = new List<BuildingRefDto>(refs);
		var resolvedBuildings = new Building[requestedRefs.Count];
		if (requestedRefs.Count == 0)
		{
			return resolvedBuildings;
		}
		if (BuildingIndex.TryGet(default, out _))
		{
			for (int i = 0; i < resolvedBuildings.Length; i++)
			{
				resolvedBuildings[i] = FindByRef(requestedRefs[i]);
			}
			return resolvedBuildings;
		}
		if (requestedRefs.Count > IndexedResolveThreshold)
		{
			return ResolveMany(requestedRefs);
		}
		int remaining = requestedRefs.Count;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		// проход 1: точное совпадение (remaining — живой early-exit)
		for (int i = 0; i < buildings.Count && remaining > 0; i++)
		{
			var candidateBuilding = buildings[i];
			if (candidateBuilding == null)
			{
				continue;
			}
			for (int j = 0; j < requestedRefs.Count; j++)
			{
				if (requestedRefs[j] != null && Matches(candidateBuilding, requestedRefs[j]))
				{
					resolvedBuildings[j] = candidateBuilding;
					requestedRefs[j] = null;
					remaining--;
				}
			}
		}
		// проход 2: fallback по перевёрнутому повороту трека — тот же, что FindByRef.
		// Батч-версия его теряла: RemoveSegments (TrackSync) молча пропускала снос трека
		// с аномальным поворотом -> permanent host/client desync
		for (int i = 0; i < requestedRefs.Count && remaining > 0; i++)
		{
			if (requestedRefs[i] == null)
			{
				continue;
			}
			var requested = requestedRefs[i];
			for (int j = 0; j < buildings.Count; j++)
			{
				if (buildings[j] is Track track && IsFlippedEquivalent(track, requested))
				{
					resolvedBuildings[i] = track;
					requestedRefs[i] = null;
					remaining--;
					break;
				}
			}
		}
		return resolvedBuildings;
	}

	// До этого размера партии прямой перебор дешевле: индекс стоит аллокаций, а при
	// нескольких ссылках вложенный цикл и сам дешёвый
	private const int IndexedResolveThreshold = 64;

	// Тот же результат, что прямой перебор (на каждую ссылку — первое по списку мира
	// совпадение), но линейный по миру: ссылки группируются по ключу совпадения, и мир
	// обходится один раз. Крупная партия ссылок из сети иначе стоила «здания × ссылки»
	// сравнений — на мире с сотнями тысяч объектов это минуты в главном потоке
	private static Building[] ResolveMany(List<BuildingRefDto> requestedRefs)
	{
		var resolvedBuildings = new Building[requestedRefs.Count];
		// проход 1: точное совпадение (поворот — в сравнении, как в Matches)
		var groups = BuildRefGroups.Of(requestedRefs);
		int remaining = groups.Count - ResolveExact(requestedRefs, resolvedBuildings, groups);
		if (remaining > 0)
		{
			// проход 2: fallback по перевёрнутому повороту трека — тот же, что FindByRef.
			// Одноклеточный кусок стоит своей клеткой: совпадение возможно только с куском
			// в клетке ссылки, поэтому группы те же
			ResolveFlipped(requestedRefs, resolvedBuildings, groups, remaining);
		}
		return resolvedBuildings;
	}

	// Возвращает число разрешённых ссылок
	private static int ResolveExact(List<BuildingRefDto> requestedRefs, Building[] resolvedBuildings, BuildRefGroups groups)
	{
		int resolved = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count && groups.Count > resolved; i++)
		{
			var candidateBuilding = buildings[i];
			if (candidateBuilding == null)
			{
				continue;
			}
			var indexes = groups.IndexesOf(candidateBuilding);
			if (indexes == null)
			{
				continue;
			}
			for (int k = 0; k < indexes.Length; k++)
			{
				int j = indexes[k];
				var wanted = requestedRefs[j];
				if (wanted != null && Matches(candidateBuilding, wanted))
				{
					resolvedBuildings[j] = candidateBuilding;
					requestedRefs[j] = null;
					resolved++;
				}
			}
		}
		return resolved;
	}

	// Тот же обход мира по группам, но берутся только пути и сверяется перевёрнутый
	// поворот; возвращает число разрешённых ссылок
	private static int ResolveFlipped(List<BuildingRefDto> requestedRefs, Building[] resolvedBuildings,
		BuildRefGroups groups, int remaining)
	{
		int resolved = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count && remaining > resolved; i++)
		{
			if (!(buildings[i] is Track track))
			{
				continue;
			}
			var indexes = groups.IndexesOf(track);
			if (indexes == null)
			{
				continue;
			}
			for (int k = 0; k < indexes.Length; k++)
			{
				int j = indexes[k];
				var wanted = requestedRefs[j];
				if (wanted == null)
				{
					continue;
				}
				if (IsFlippedEquivalent(track, wanted))
				{
					resolvedBuildings[j] = track;
					requestedRefs[j] = null;
					resolved++;
				}
			}
		}
		return resolved;
	}

	// Целевые высоты выравнивания (тройки x, h, z) — в пределах, из которых цену считает
	// игра: ToolHelper.GetFlattenPrice идёт циклом от текущей высоты клетки до цели, и
	// цель порядка ±2·10⁹ из сети замораживала хост на миллиардах итераций в главном
	// потоке. Запас двойной против высот игры [-32, 31] и регулировок инструментов
	internal static bool FlattenHeightsInRange(int[] flattenTargets)
	{
		for (int i = 1; i < flattenTargets.Length; i += 3)
		{
			if (flattenTargets[i] < -64 || flattenTargets[i] > 64)
			{
				return false;
			}
		}
		return true;
	}

	private static bool Matches(Building building, BuildingRefDto buildingRef)
	{
		var position = building.Position;
		if (position.X == buildingRef.X
			&& position.Z == buildingRef.Z
			&& position.Y == buildingRef.Y
			&& building.AssetId == buildingRef.AssetId)
		{
			// поворот растения игра выбирает случайно, на каждой стороне свой, и на вид он не влияет
			return ((int)building.Rotation == buildingRef.Rotation || building is Plant)
				&& (buildingRef.Shape == 0 || ShapeOf(building) == buildingRef.Shape);
		}
		return false;
	}

	// Концы первого соединения пути в мировых координатах (порядок не важен: перевёрнутый
	// кусок даёт то же число). 0 — не путь
	internal static int ShapeOf(Building building)
	{
		if (!(building is Track track) || track.ConnectionCount == 0)
		{
			return 0;
		}
		var connection = track.GetConnection(0);
		int first = PointHash(connection.Evaluate(0f));
		int second = PointHash(connection.Evaluate(1f));
		int shape = unchecked(Math.Min(first, second) * 486187739 + Math.Max(first, second));
		return shape == 0 ? 1 : shape;
	}

	private static int PointHash(UnityEngine.Vector3 point)
	{
		return unchecked(((int)Math.Round(point.x * 10f) * 73856093)
			^ ((int)Math.Round(point.y * 10f) * 19349663)
			^ ((int)Math.Round(point.z * 10f) * 83492791));
	}
}

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Что заденет снос: маршруты через сносимые пути, транспорт на них, чужие объекты. Даёт отчёт для диалога подтверждения.
public static class OperationImpact
{
	// Машиночитаемый вид причины запрета. Текст причины — только для лога и диалога
	// клиента (ReportView), его можно менять; вид — межфайловый контракт: по нему
	// RejectCodeOf выдаёт reject-код (раньше DemolitionSync/TrackSync матчили англ. текст причин).
	public enum ForbidReason
	{
		ForeignObject,

		NotAuthor,

		Occupancy,

		DepotBusy,

		AnalysisError
	}

	public class RemovalReport
	{
		public bool IsForbidden;

		public readonly List<string> ForbiddenReasons = new();

		// причина — «id: подробность»: id переводит окно гостя (MpStrings.Reason), подробность — для лога
		// вид каждой причины из ForbiddenReasons (параллельный список, заполняется вместе в Forbid)
		public readonly List<ForbidReason> ForbiddenKinds = new();

		public bool IsComplete = true;

		public readonly List<string> IncompleteReasons = new();

		public int KnownAffectedRoutes;

		public readonly List<int> AffectedRouteIds = new();

		public readonly List<string> AffectedRouteNames = new();

		public readonly List<string> VersionKeys = new();

		// номера целей запроса, которые не сносятся: они чужие (RemovalFlow.SkipForeignTargets)
		public readonly List<int> SkippedTargets = new();

		public bool HasConsequences
		{
			get
			{
				if (KnownAffectedRoutes <= 0)
				{
					return !IsComplete;
				}
				return true;
			}
		}

		public string Describe()
		{
			var sb = new StringBuilder();
			if (KnownAffectedRoutes > 0)
			{
				sb.Append("at least ").Append(KnownAffectedRoutes).Append(" route(s) affected");
				if (AffectedRouteNames.Count > 0)
				{
					sb.Append(" [").Append(string.Join(", ", AffectedRouteNames.ToArray())).Append("]");
				}
			}
			if (!IsComplete)
			{
				if (sb.Length > 0)
				{
					sb.Append("; ");
				}
				sb.Append("analysis incomplete: ").Append(string.Join("; ", IncompleteReasons.ToArray()));
			}
			if (sb.Length == 0)
			{
				sb.Append("no affected routes");
			}
			return sb.ToString();
		}
	}

	private enum BlockState
	{
		NotReserved,
		Reserved,
		Unknown
	}

	private enum PathScanResult
	{
		NoHit,
		Hit,
		Unreadable
	}

	private static FieldInfo _unitPathField;

	public static RemovalReport ValidateRemoval(List<Building> targets, CompanyRecord actor)
	{
		var report = new RemovalReport();
		var targetConnections = new HashSet<TrackConnection>();
		try
		{
			if (targets != null)
			{
				foreach (var target in targets)
				{
					if (target != null)
					{
						if (!OwnershipPolicy.CanModify(actor, target))
						{
							string denied = OwnershipPolicy.DenyReason(actor, target);
							Forbid(report, denied == "not_your_build" ? ForbidReason.NotAuthor : ForbidReason.ForeignObject,
								$"{denied}: {target.GetType().Name}");
							return report;
						}
						CollectTargetConnections(target, targetConnections, report);
					}
				}
			}
			if (targetConnections.Count > 0)
			{
				CollectAffectedRoutes(targetConnections, report);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ValidateRemoval failed: {ex.Message}");
			Forbid(report, ForbidReason.AnalysisError, $"apply_error: {ex.Message}");
		}
		return report;
	}

	/// <summary>Reject-код для отклонённого ValidateRemoval отчёта — единая точка
	/// классификации для DemolitionSync/Handlers.Build/TrackSync: чужой объект —
	/// нарушение прав, остальное (занятость пути/блока, машины в депо, сбой анализа —
	/// fail-closed) — «занято». Раньше потребители матчили англ. текст причин,
	/// и причины depot/rail-block-unverifiable выпадали в «чужая компания».</summary>
	public static string RejectCodeOf(RemovalReport report)
	{
		if (report.ForbiddenKinds.Contains(ForbidReason.NotAuthor))
		{
			return "not_your_build";
		}
		return report.ForbiddenKinds.Contains(ForbidReason.ForeignObject)
			? "no_rights_other_company"
			: "track_occupied";
	}

	private static void Forbid(RemovalReport report, ForbidReason kind, string reason)
	{
		report.IsForbidden = true;
		report.ForbiddenKinds.Add(kind);
		report.ForbiddenReasons.Add(reason);
	}

	private static void CollectTargetConnections(Building target, HashSet<TrackConnection> connections, RemovalReport report)
	{
		var track = target as Track;
		if (track != null)
		{
			// Обновление 25.12: Rail/Road.CanBeRemovedSafe дополнительно требует
			// CrossingSection.CanModify — свободны ВСЕ пути/дороги переезда и соседний gap.
			// Одного CheckOccupancy(target) мало: он видит только сам сегмент.
			try
			{
				if (!track.CanBeRemovedSafe)
				{
					Forbid(report, ForbidReason.Occupancy, "track_occupied: level crossing busy");
					return;
				}
			}
			catch (Exception ex)
			{
				Forbid(report, ForbidReason.AnalysisError, $"apply_error: CanBeRemovedSafe {ex.Message}");
				return;
			}
			if (CheckOccupancy(track, out var reason) != OccupancyState.Free)
			{
				Forbid(report, ForbidReason.Occupancy, $"track_occupied: {reason}");
				return;
			}
			int connectionCount = track.ConnectionCount;
			for (int i = 0; i < connectionCount; i++)
			{
				var connection = track.GetConnection(i);
				if (connection != null)
				{
					connections.Add(connection);
				}
			}
		}
		else
		{
			// правило самой игры (BuildingRemoverHandler): вокзал с поездом на путях не сносят, иначе поезд разобьётся.
			// Гость проверяет это в своём мире, а поезд мог прийти позже
			if (HasOccupiedTracks(target))
			{
				Forbid(report, ForbidReason.Occupancy, $"track_occupied: vehicle on the tracks of {target.GetType().Name}");
				return;
			}
			var depot = target as VehicleDepot;
			if (depot != null)
			{
				try
				{
					if (depot.GetAllVehicles().Count > 0)
					{
						Forbid(report, ForbidReason.DepotBusy, "depot_has_vehicles");
						return;
					}
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("OperationImpact.CollectTargetConnections", swallowed);
					Forbid(report, ForbidReason.DepotBusy, "apply_error: depot check");
					return;
				}
			}
		}
		if (!CollectBuildingConnections(target, connections))
		{
			report.IsComplete = false;
			report.IncompleteReasons.Add("building connections error");
		}
		report.VersionKeys.Add(ObjectVersions.ZoneKey(target.Position.X, target.Position.Z));
	}

	// в самой игре пути лежат прямо под вокзалом; глубже они могут оказаться у построек из других модов
	private static bool HasOccupiedTracks(Building building)
	{
		for (int i = 0; i < building.ChildrenCount; i++)
		{
			var child = building.GetChild(i);
			if (child is Track { CanBeRemovedSafe: false } || HasOccupiedTracks(child))
			{
				return true;
			}
		}
		return false;
	}

	public static OccupancyState CheckOccupancy(Track track, out string reason)
	{
		reason = null;
		try
		{
			int pathCount = track.PathCount;
			for (int i = 0; i < pathCount; i++)
			{
				var path = track.GetPath(i);
				if (path != null)
				{
					if (path.UnitCount > 0)
					{
						reason = "track occupied by vehicle";
						return OccupancyState.Occupied;
					}
					switch (IsBlockReserved(path))
					{
						case BlockState.Reserved:
							reason = "rail block reserved (signal block closed)";
							return OccupancyState.Reserved;
						case BlockState.Unknown:
							reason = "rail block reservation cannot be verified";
							return OccupancyState.Unknown;
					}
				}
			}
			return OccupancyState.Free;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OperationImpact.CheckOccupancy", swallowed);
			reason = "occupancy unknown";
			return OccupancyState.Unknown;
		}
	}

	private static BlockState IsBlockReserved(TrackPath path)
	{
		var railPath = path as RailPath;
		if (railPath == null)
		{
			return BlockState.NotReserved;
		}
		var connection = railPath.Connection1;
		var railConnection = connection as RailConnection;
		var otherConnection = railPath.Connection2;
		var otherRailConnection = otherConnection as RailConnection;
		if (railConnection == null && otherRailConnection == null)
		{
			return BlockState.Unknown;
		}
		var accumulated = BlockState.NotReserved;
		if (CheckConnectionBlock(railConnection, ref accumulated) == BlockState.Reserved
			|| CheckConnectionBlock(otherRailConnection, ref accumulated) == BlockState.Reserved)
		{
			return BlockState.Reserved;
		}
		return accumulated;
	}

	private static BlockState CheckConnectionBlock(RailConnection c, ref BlockState accumulated)
	{
		if (c == null)
		{
			return BlockState.NotReserved;
		}
		if (!c.Track.IsBuilt)
		{
			return BlockState.NotReserved;
		}
		// Снос соседнего рельса сбрасывает блок до конца кадра. GetBlockValue собирает его сразу, тем же
		// расчётом, что и в конце кадра: без этого второй из двух рельсов, снесённых подряд, получал отказ.
		int value = c.GetBlockValue();
		if (c.Block == null)
		{
			accumulated = BlockState.Unknown;
			return BlockState.Unknown;
		}
		if (value > 0)
		{
			return BlockState.Reserved;
		}
		return BlockState.NotReserved;
	}

	// Какие маршруты проходят по сносимым путям. Маршрут, который не удалось проверить целиком,
	// попадает в IncompleteReasons — отчёт тогда неполный, а не «чистый».
	private static void CollectAffectedRoutes(HashSet<TrackConnection> connections, RemovalReport report)
	{
		try
		{
			// Current сам создаёт менеджер при первом доступе и null не возвращает (LazyManager<T>);
			// если доступ всё же упадёт — наружный catch пометит отчёт неполным (fail-closed)
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			for (int i = 0; i < routes.Count; i++)
			{
				var route = routes[i];
				if (route == null)
				{
					continue;
				}
				bool routeAffected = false;
				bool routeIncomplete = false;
				try
				{
					// доступ к Vehicles внутри маршрутного try: исключение на одном маршруте
					// НЕ должно обрывать скан остальных (раньше outer-catch съедал маршруты 11-50)
					ScanRoute(route, connections, ref routeAffected, ref routeIncomplete);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("OperationImpact.CollectAffectedRoutes", swallowed);
					routeIncomplete = true;
				}
				if (routeAffected)
				{
					report.KnownAffectedRoutes++;
					report.AffectedRouteIds.Add(route.Id);
					if (report.AffectedRouteNames.Count < 5)
					{
						report.AffectedRouteNames.Add(route.Name ?? ($"#{route.Id}"));
					}
				}
				else if (routeIncomplete)
				{
					string routeName = route.Name ?? ($"#{route.Id}");
					if (!report.IncompleteReasons.Contains(routeName))
					{
						report.IncompleteReasons.Add(routeName);
					}
				}
			}
			if (report.IncompleteReasons.Count > 0)
			{
				report.IsComplete = false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CollectAffectedRoutes: {ex.Message}");
			report.IsComplete = false;
			report.IncompleteReasons.Add($"route analysis error: {ex.Message}");
		}
	}

	// Маршрут задет, если сносимый путь встречается в задачах любой его машины или на её
	// текущем пути следования. Останавливается на первом попадании. Маршрут без машин и
	// машина в депо (не attached — Detach() очищает Path, текущего пути просто нет)
	// считаются проверенными ПОЛНОСТЬЮ, а не «неполными»: у них не остаётся непроверенного,
	// а безусловное incomplete раньше почти всегда делало отчёт неполным и отключало
	// авто-применение в RemovalFlow (пустой маршрут/машина в депо — обычные состояния мира).
	private static void ScanRoute(VehicleRoute vehicleRoute,
		HashSet<TrackConnection> connections, ref bool routeAffected, ref bool routeIncomplete)
	{
		for (int i = 0; i < vehicleRoute.Vehicles.Count; i++)
		{
			if (routeAffected)
			{
				break;
			}
			var vehicle = vehicleRoute.Vehicles[i];
			if (vehicle.OrNull()?.Schedule == null)
			{
				// машину не проверили — маршрут неполный, а не «чистый»
				routeIncomplete = true;
				continue;
			}
			var tasks = vehicle.Schedule.GetTasks();
			for (int j = 0; j < tasks.Count; j++)
			{
				if (routeAffected)
				{
					break;
				}
				var taskConnections = GetTaskConnections(tasks[j]);
				if (taskConnections == null)
				{
					// извлечение connections упало: список неполный — НЕ «чистый»
					routeIncomplete = true;
					break;
				}
				foreach (var taskConnection in taskConnections)
				{
					if (connections.Contains(taskConnection))
					{
						routeAffected = true;
						break;
					}
				}
			}
			if (!routeAffected && vehicle.IsAttached)
			{
				switch (ScanUnitPath(vehicle, connections))
				{
					case PathScanResult.Hit:
						routeAffected = true;
						break;
					case PathScanResult.Unreadable:
						routeIncomplete = true;
						break;
				}
			}
		}
	}

	// Рефлексия нужна только на чтение защищённого поля TrackUnit.Path: сам PathCollection
	// публичен, его RearIndex/FrontIndex/индексатор читаются напрямую — без аллокаций
	// object[] и поисков PropertyInfo на каждый элемент пути каждой машины
	private static PathScanResult ScanUnitPath(TrackUnit unit, HashSet<TrackConnection> connections)
	{
		try
		{
			var path = UnitPathField()?.GetValue(unit) as PathCollection;
			if (path == null)
			{
				return PathScanResult.Unreadable;
			}
			int rearIndex = path.RearIndex;
			int frontIndex = path.FrontIndex;
			if (frontIndex < rearIndex)
			{
				return PathScanResult.Unreadable;
			}
			for (int i = rearIndex; i <= frontIndex; i++)
			{
				var connection = path[i];
				if (connection != null && connections.Contains(connection))
				{
					return PathScanResult.Hit;
				}
			}
			return PathScanResult.NoHit;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OperationImpact.ScanUnitPath", swallowed);
			return PathScanResult.Unreadable;
		}
	}

	private static FieldInfo UnitPathField()
	{
		if (_unitPathField == null)
		{
			_unitPathField = typeof(TrackUnit).GetField("Path", BindingFlags.Instance | BindingFlags.NonPublic);
		}
		return _unitPathField;
	}

	private static void AddStationConnections(VehicleStation station, ICollection<TrackConnection> list)
	{
		var platforms = station?.Platforms;
		if (platforms == null)
		{
			return;
		}
		foreach (var platform in platforms)
		{
			if (platform != null && platform.Stop1 != null)
			{
				list.Add(platform.Stop1);
			}
			if (platform != null && platform.Stop2 != null)
			{
				list.Add(platform.Stop2);
			}
		}
	}

	private static void AddDepotConnections(VehicleDepot depot, ICollection<TrackConnection> list)
	{
		if (depot == null)
		{
			return;
		}
		if (depot.SpawnConnection != null)
		{
			list.Add(depot.SpawnConnection);
		}
		if (depot.DespawnConnection != null)
		{
			list.Add(depot.DespawnConnection);
		}
	}

	// null = извлечение упало и список НЕПОЛОН (вызывающий обязан пометить маршрут
	// неполным); пустой список = всё проверено, связей нет
	private static List<TrackConnection> GetTaskConnections(RootTask task)
	{
		var trackConnections = new List<TrackConnection>();
		try
		{
			var stationTask = task as VehicleStationTask;
			if (stationTask != null)
			{
				var destination = stationTask.Destination;
				var location = destination?.Location;
				var station = location?.VehicleStation;
				if (station != null)
				{
					AddStationConnections(station, trackConnections);
				}
			}
			else
			{
				var depotTask = task as VehicleDepotTask;
				if (depotTask != null)
				{
					var depotDestination = depotTask.Destination;
					var depotLocation = depotDestination?.Location;
					AddDepotConnections(depotLocation?.Depot, trackConnections);
				}
			}
			return trackConnections;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OperationImpact.GetTaskConnections failed: {ex.Message}");
			return null;
		}
	}

	// false = извлечение упало: набор связей цели неполон, отчёт обязан стать неполным
	private static bool CollectBuildingConnections(Building building, HashSet<TrackConnection> conns)
	{
		try
		{
			var station = building as VehicleStation;
			if (station != null)
			{
				AddStationConnections(station, conns);
				return true;
			}
			var depot = building as VehicleDepot;
			if (depot != null)
			{
				AddDepotConnections(depot, conns);
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OperationImpact.CollectBuildingConnections failed: {ex.Message}");
			return false;
		}
	}
}

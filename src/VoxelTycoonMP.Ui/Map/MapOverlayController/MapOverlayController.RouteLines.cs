using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Карта: линии маршрутов между станциями и отметки тоннелей.
internal static partial class MapOverlayController
{
	private const float RouteSnapshotSeconds = 3f;

	/// <summary>Слой маршрутов на ПОЛНОЙ карте: полилиния
	/// станция→станция по цепочке остановок каждого маршрута, цвет — цвет маршрута
	/// игры. Снапшот раз в 3с (обход Routes→Tasks→Destination.Location.Building),
	/// репозиция сегментов — каждый кадр по RENDERED-виду; сегмент — тонкий
	/// RectTransform с pivot-низ, повёрнутый к следующей точке.</summary>
	private static void UpdateRouteLines()
	{
		if (!_rendered.Valid || _badgeLayer == null)
		{
			return;
		}
		try
		{
			// оба слоя выключены (маршруты и тоннели — раздельные тумблеры,
			// аудит 042-F4): погасить оставшиеся с прошлого показа сегменты и
			// выйти ДО снапшота/пересборки — иначе каждые 3с делались бы полный
			// обход Routes→Tasks→Buildings и Destroy+Create всех сегментов,
			// которые тут же прятались (аудит 042-F2)
			if (!_showRoutes && !_showTunnels)
			{
				for (int i = 0; i < _routeLines.Count; i++)
				{
					if (_routeLines[i].Go != null && _routeLines[i].Go.activeSelf)
					{
						_routeLines[i].Go.SetActive(false);
					}
				}
				return;
			}
			float now = Time.unscaledTime;
			if (_routePoints == null || now >= _nextRouteSnapshotAt)
			{
				_nextRouteSnapshotAt = now + RouteSnapshotSeconds;
				int routeCount = SnapshotRoutes();
				RebuildRouteLines(routeCount);
			}
			var rect = _badgeLayer.rect;
			if (rect.width < 1f || rect.height < 1f)
			{
				return;
			}
			var view = CurrentDisplayView();
			for (int i = 0; i < _routeLines.Count; i++)
			{
				var line = _routeLines[i];
				if (line.Go == null)
				{
					continue;
				}
				var uvA = MapViewTransform.WorldToUv(in view, line.WorldA.x, line.WorldA.y);
				var uvB = MapViewTransform.WorldToUv(in view, line.WorldB.x, line.WorldB.y);
				var start = new Vector2(rect.xMin + uvA.x * rect.width, rect.yMin + uvA.y * rect.height);
				var end = new Vector2(rect.xMin + uvB.x * rect.width, rect.yMin + uvB.y * rect.height);
				var delta = end - start;
				float len = delta.magnitude;
				// маршруты и тоннели — раздельные тумблеры: сегмент тоннеля
				// гасится _showTunnels, а не флагом слоя маршрутов (аудит 042-F4)
				bool visible = len > 2f && (line.Tunnel ? _showTunnels : _showRoutes);
				line.Go.SetActive(visible);
				if (!visible)
				{
					continue;
				}
				line.Rt.localPosition = new Vector3(start.x, start.y, 0f);
				line.Rt.sizeDelta = new Vector2(2.5f, len);
				// pivot — (0.5, 0): поворот локальной «вверх» к точке B
				line.Rt.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(delta.y, delta.x) * 57.29578f - 90f);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdateRouteLines: {ex.Message}");
		}
	}

	// Возвращает число маршрутных полилиний в начале _routePoints: всё, что
	// дописано после них (SnapshotTunnels), — тоннели; RebuildRouteLines помечает
	// их сегменты Tunnel под раздельный тумблер _showTunnels (аудит 042-F4).
	private static int SnapshotRoutes()
	{
		_routePoints = new List<List<Vector2>>();
		_routeColors = new List<Color>();
		try
		{
			var routeManager = LazyManager<VehicleRouteManager>.Current;
			if (routeManager == null)
			{
				// тоннели не зависят от маршрутов (читаются из BuildingManager):
				// ранний return пропускал SnapshotTunnels в конце метода, и отметки
				// тоннелей исчезали, пока менеджер маршрутов не создан
				SnapshotTunnels();
				return 0;
			}
			var routes = routeManager.Routes;
			for (int i = 0; i < routes.Count; i++)
			{
				var route = routes[i];
				if (route == null || route.Vehicles.Count == 0)
				{
					continue;
				}
				var points = new List<Vector2>();
				// как RouteSync: расписание — у первой машины маршрута
				ImmutableList<RootTask> tasks;
				try
				{
					var templateVehicle = route.Vehicles[0];
					if (templateVehicle == null)
					{
						continue;
					}
					tasks = templateVehicle.Schedule.GetTasks();
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("MapOverlayController.SnapshotRoutes near Schedule.GetTasks", swallowed);
					continue;
				}
				if (tasks == null)
				{
					continue;
				}
				for (int j = 0; j < tasks.Count; j++)
				{
					var task = tasks[j];
					Building building = null;
					try
					{
						var stationTask = task as VehicleStationTask;
						if (stationTask != null && stationTask.Destination != null && stationTask.Destination.Location != null)
						{
							building = stationTask.Destination.Location.Building;
						}
						else
						{
							var depotTask = task as VehicleDepotTask;
							if (depotTask != null && depotTask.Destination != null && depotTask.Destination.Location != null)
							{
								building = depotTask.Destination.Location.Building;
							}
						}
					}
					catch (Exception swallowed)
					{
						MpLog.Swallowed("MapOverlayController.SnapshotRoutes", swallowed);
						building = null;
					}
					if (building == null)
					{
						continue;
					}
					var position = building.Position;
					var size = building.Size;
					var point = new Vector2(position.X + size.X * 0.5f, position.Z + size.Z * 0.5f);
					// подряд дублирующиеся остановки не рисуем дважды
					if (points.Count == 0 || (points[points.Count - 1] - point).sqrMagnitude > 1f)
					{
						points.Add(point);
					}
				}
				if (points.Count >= 2)
				{
					_routePoints.Add(points);
					var color = route.Color;
					color.a = 0.75f;
					_routeColors.Add(color);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SnapshotRoutes: {ex.Message}");
		}
		// границу маршрутов взять ДО тоннелей: тоннели дописываются в конец пула
		int routeCount = _routePoints.Count;
		SnapshotTunnels();
		return routeCount;
	}

	/// <summary>Туннели на полной карте (карта v2, roadmap): TrackTunnel —
	/// прямая глухая линия по длинной оси футпринта, серым. Живёт в общем пуле
	/// сегментов слоя маршрутов и обновляется с тем же снапшотом 3с.</summary>
	private static void SnapshotTunnels()
	{
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				var tunnel = building as TrackTunnel;
				if (tunnel == null || !building.IsBuilt)
				{
					continue;
				}
				var position = building.Position;
				var size = building.Size;
				float cx = position.X + Mathf.Max(1, size.X) * 0.5f;
				float cz = position.Z + Mathf.Max(1, size.Z) * 0.5f;
				// длинная сторона футпринта — ось туннеля (вращение учтено размером игры)
				float lenX = Mathf.Max(1, size.X);
				float lenZ = Mathf.Max(1, size.Z);
				Vector2 start;
				Vector2 end;
				if (lenX >= lenZ)
				{
					start = new Vector2(cx - lenX * 0.5f, cz);
					end = new Vector2(cx + lenX * 0.5f, cz);
				}
				else
				{
					start = new Vector2(cx, cz - lenZ * 0.5f);
					end = new Vector2(cx, cz + lenZ * 0.5f);
				}
				_routePoints.Add(new List<Vector2> { start, end });
				_routeColors.Add(new Color(0.35f, 0.38f, 0.42f, 0.55f));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SnapshotTunnels: {ex.Message}");
		}
	}

	// Пересобрать сегменты под свежий снапшот: GameObject-ы переиспользуются
	// из пула (как маркеры транспорта в RefreshVehicleMarkerPool), Destroy/new —
	// только на дельту числа сегментов, а не весь слой раз в 3с (аудит 042-F3).
	// Первые routeCount полилиний снапшота — маршруты, остальные — тоннели:
	// тоннельные сегменты помечаются Tunnel и гасятся отдельным тумблером
	// _showTunnels, а не флагом слоя маршрутов (аудит 042-F4).
	private static void RebuildRouteLines(int routeCount)
	{
		if (_routeLayer == null)
		{
			var layer = new GameObject("Routes", typeof(RectTransform));
			layer.transform.SetParent(_badgeLayer, false);
			_routeLayer = layer.GetComponent<RectTransform>();
			_routeLayer.anchorMin = Vector2.zero;
			_routeLayer.anchorMax = Vector2.one;
			_routeLayer.offsetMin = Vector2.zero;
			_routeLayer.offsetMax = Vector2.zero;
		}
		int segmentIndex = 0;
		if (_routePoints != null)
		{
			for (int routeIndex = 0; routeIndex < _routePoints.Count; routeIndex++)
			{
				var points = _routePoints[routeIndex];
				var color = (_routeColors != null && routeIndex < _routeColors.Count)
					? _routeColors[routeIndex]
					: new Color(0.4f, 0.6f, 0.9f, 0.75f);
				// тоннели дописаны в конец пула после маршрутных полилиний
				bool tunnel = routeIndex >= routeCount;
				for (int pointIndex = 0; pointIndex + 1 < points.Count; pointIndex++)
				{
					var line = segmentIndex < _routeLines.Count ? _routeLines[segmentIndex] : null;
					if (line == null || line.Go == null)
					{
						// пул короче, либо Go снесён извне: создать сегмент заново
						// (позицию/длину/поворот выставит покадровая репозиция в UpdateRouteLines)
						var segment = new GameObject("RL", typeof(Image));
						segment.transform.SetParent(_routeLayer, false);
						var img = segment.GetComponent<Image>();
						img.raycastTarget = false;
						var rt = segment.GetComponent<RectTransform>();
						rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
						rt.pivot = new Vector2(0.5f, 0f);
						line = new RouteLine { Go = segment, Rt = rt, Img = img };
						if (segmentIndex < _routeLines.Count)
						{
							_routeLines[segmentIndex] = line;
						}
						else
						{
							_routeLines.Add(line);
						}
					}
					line.WorldA = points[pointIndex];
					line.WorldB = points[pointIndex + 1];
					// сегмент мог перейти к другому маршруту — перекрашивать при каждой раскладке
					line.Img.color = color;
					// сегмент пула в прошлой раскладке мог быть другим типом — метка выставляется заново
					line.Tunnel = tunnel;
					segmentIndex++;
				}
			}
		}
		// маршрутная сеть стала короче — лишние сегменты снести
		while (_routeLines.Count > segmentIndex)
		{
			var stale = _routeLines[_routeLines.Count - 1];
			if (stale.Go != null)
			{
				UnityEngine.Object.Destroy(stale.Go);
			}
			_routeLines.RemoveAt(_routeLines.Count - 1);
		}
	}
}

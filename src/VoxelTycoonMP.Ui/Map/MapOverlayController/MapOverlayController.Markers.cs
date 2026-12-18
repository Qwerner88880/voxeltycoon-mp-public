using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Маркеры игроков (полная карта + миникарта) и станций/производств.
internal static partial class MapOverlayController
{
	private static float _nextStationRefreshAt;

	private const int VehicleMarkerCap = 500;

	/// <summary>Транспорт на ПОЛНОЙ карте: точки 4px, цвет — компании-владельца
	/// (серый — общее/не определено). Список вагонов обновляется раз в 0.3с
	/// (AllVehicles строит List), позиции — каждый кадр из transform без аллокаций.
	/// Слой включается боковой кнопкой; кап 500 маркеров (дальше — серые точки
	/// не плодим, логируем один раз).</summary>
	private static void UpdateVehicleMarkers()
	{
		if (!_rendered.Valid || _badgeLayer == null)
		{
			return;
		}
		try
		{
			float now = Time.unscaledTime;
			if (_vehicleList == null || now >= _nextVehicleListAt)
			{
				RefreshVehicleMarkerPool(now);
			}
			var rect = _badgeLayer.rect;
			if (rect.width < 1f || rect.height < 1f)
			{
				return;
			}
			PlaceVehicleMarkers(rect);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdateVehicleMarkers: {ex.Message}");
		}
	}

	// Перечитать список машин, подогнать число маркеров под него и перекрасить по владельцу.
	private static void RefreshVehicleMarkerPool(float now)
	{
		_vehicleList = VehicleSync.AllVehicles();
		_nextVehicleListAt = now + 0.3f;
		int count = _vehicleList?.Count ?? 0;
		if (count > VehicleMarkerCap && !_vehicleCapLogged)
		{
			_vehicleCapLogged = true;
			MpLog.Info($"MAP: транспорт {count} > капа {VehicleMarkerCap} — показаны первые {VehicleMarkerCap}");
		}
		// подгонка пула маркеров под список (цвет переустанавливается здесь же)
		int needed = Mathf.Min(count, VehicleMarkerCap);
		while (_vehicleMarkers.Count > needed)
		{
			var marker = _vehicleMarkers[_vehicleMarkers.Count - 1];
			if (marker.Go != null)
			{
				UnityEngine.Object.Destroy(marker.Go);
			}
			_vehicleMarkers.RemoveAt(_vehicleMarkers.Count - 1);
		}
		while (_vehicleMarkers.Count < needed)
		{
			var markerObject = new GameObject("V", typeof(Image));
			markerObject.transform.SetParent(_badgeLayer, false);
			var image = markerObject.GetComponent<Image>();
			image.sprite = GetMarkerSprite(MarkerShape.Dot);
			image.raycastTarget = false;
			var markerRect = markerObject.GetComponent<RectTransform>();
			markerRect.anchorMin = markerRect.anchorMax = markerRect.pivot = new Vector2(0.5f, 0.5f);
			markerRect.sizeDelta = new Vector2(7f, 7f);
			_vehicleMarkers.Add(new VehicleMarker
			{
				Go = markerObject,
				Rt = markerRect,
				Img = image,
				V = null
			});
		}
		for (int i = 0; i < _vehicleMarkers.Count; i++)
		{
			var marker = _vehicleMarkers[i];
			var vehicle = _vehicleList[i];
			marker.V = vehicle;
			// Go/Img могли быть уничтожены извне (снос слоя): пропускаем маркер,
			// не роняя перекраску остального пула (как PlaceVehicleMarkers ниже)
			if (marker.Go == null || marker.Img == null)
			{
				continue;
			}
			var color = new Color(0.62f, 0.64f, 0.66f, 0.85f);
			try
			{
				var company = vehicle.OrNull()?.Company;
				if (company != null)
				{
					var record = CompanyRegistry.ByGameId(company.Id);
					if (record != null)
					{
						color = MpUi.ColorOf(record.ColorHex, record.Name);
						color.a = 0.95f;
					}
				}
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("MapOverlayController.UpdateVehicleMarkers", swallowed);
			}
			marker.Img.color = color;
		}
	}

	// Каждый кадр: маркер — в точку карты, где сейчас машина; за пределами карты — скрыть.
	private static void PlaceVehicleMarkers(Rect rect)
	{
		var view = CurrentDisplayView();
		for (int i = 0; i < _vehicleMarkers.Count; i++)
		{
			var marker = _vehicleMarkers[i];
			if (marker.Go == null)
			{
				continue;
			}
			if (!_showVehicles)
			{
				if (marker.Go.activeSelf)
				{
					marker.Go.SetActive(false);
				}
				continue;
			}
			var vehicle = marker.V;
			if (vehicle == null)
			{
				if (marker.Go.activeSelf)
				{
					marker.Go.SetActive(false);
				}
				continue;
			}
			var position = vehicle.transform.position;
			var uv = MapViewTransform.WorldToUv(in view, position.x, position.z);
			float x = rect.xMin + uv.x * rect.width;
			float y = rect.yMin + uv.y * rect.height;
			bool isVisible = x >= rect.xMin - 8f && x <= rect.xMax + 8f && y >= rect.yMin - 8f && y <= rect.yMax + 8f;
			// SetActive только при смене состояния: безусловный вызов на каждый маркер
			// каждый кадр — лишний заход в native при неизменном activeSelf
			if (marker.Go.activeSelf != isVisible)
			{
				marker.Go.SetActive(isVisible);
			}
			if (isVisible)
			{
				marker.Rt.localPosition = new Vector3(x, y, 0f);
			}
		}
	}

	private static bool _vehicleCapLogged;

	/// <summary>Слой построек v2 (§8.1): 4 категории — станция (циан, имя «Город N»),
	/// депо (оранжевый, имя «Депо»), склад (песочный, без имени), производство (фиолетовый,
	/// без имени). Пороги зума по категории; пересканирование раз в 5 с.</summary>
	private static void EnsureStationMarkers()
	{
		if (Time.unscaledTime < _nextStationRefreshAt)
		{
			return;
		}
		_nextStationRefreshAt = Time.unscaledTime + 5f;
		try
		{
			if (_stationLayer == null)
			{
				return;
			}
			var buildingManager = LazyManager<BuildingManager>.Current;
			if (buildingManager == null)
			{
				return;
			}
			var vehicleStations = buildingManager.GetAll<VehicleStation>().ToList();
			var vehicleDepots = buildingManager.GetAll<VehicleDepot>().ToList();
			var storageNetworkBuildings = buildingManager.GetAll<StorageNetworkBuilding>().ToList();
			var devices = buildingManager.GetAll<Device>().ToList();
			// РЕВЬЮ: сверка ПО ID (Building.Id), не по Count — «снёс одну, построил другую»
			// давало тот же Count и маркеры не актуализировались
			var buildingIds = CollectMarkedBuildingIds(vehicleStations, vehicleDepots,
				storageNetworkBuildings, devices, out int storageBuildingCount);
			if (buildingIds.SetEquals(_buildingIds))
			{
				// тот же набор построек — пересборки нет, но владение могло измениться:
				// реестр компаний догружается/обновляется независимо от построек (040-F7)
				RefreshMarkerOwnership();
				return;
			}
			RebuildBuildingMarkers(vehicleStations, vehicleDepots, storageNetworkBuildings, devices);
			// кэш фиксируется ПОСЛЕ успешной пересборки: раньше присваивали до, и
			// исключение внутри rebuild'а навсегда блокировало повтор при том же
			// наборе id — слой маркеров оставался частично пустым
			_buildingIds = buildingIds;
			MpLog.Info(
				$"MAP: маркеры построек — {_stationMarkers.Count} (станций {vehicleStations.Count}, депо {vehicleDepots.Count}, складов "
					+ $"{storageBuildingCount}, производств {devices.Count})");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.EnsureStationMarkers: {ex.Message}");
		}
	}

	// Перечитать владение существующих маркеров (НЕ замораживать на момент постройки):
	// опоздавший LoadFrom реестра компаний, обновление цвета/имени компании или смерть
	// компании отражаются при очередном 5-секундном скане — так же, как перекраска
	// транспорта раз в 0.3с, но без пересборки самих маркеров (040-F7)
	private static void RefreshMarkerOwnership()
	{
		for (int i = 0; i < _stationMarkers.Count; i++)
		{
			var marker = _stationMarkers[i];
			if (marker.Go == null)
			{
				continue;
			}
			bool hasOwner = TryResolveOwnerColor(marker.OwnerSource, marker.CatColor, out var ownerColor);
			// потерявший владельца маркер веткой HasOwner в UpdateStationMarkers уже
			// не перекрашивается — категорийный цвет возвращаем здесь же
			if (marker.HasOwner && !hasOwner && marker.Img != null)
			{
				marker.Img.color = marker.CatColor;
			}
			marker.OwnerColor = ownerColor;
			marker.HasOwner = hasOwner;
			_stationMarkers[i] = marker;
		}
	}

	// Резолв цвета компании-владельца постройки (владелец — чужая, не главная компания):
	// отсутствие/сбой резолва — категорийный цвет и false. Единая точка правила
	// для постройки маркера (AddBuildingMarker) и пере-резолва (RefreshMarkerOwnership)
	private static bool TryResolveOwnerColor(Building ownerSource, Color catColor, out Color ownerColor)
	{
		try
		{
			var ownerRecord = ownerSource != null ? CompanyRegistry.OwnerOf(ownerSource) : null;
			if (ownerRecord != null && !ownerRecord.IsMain)
			{
				ownerColor = MpUi.ColorOf(ownerRecord.ColorHex, ownerRecord.Name);
				return true;
			}
		}
		catch (Exception exOwner)
		{
			MpLog.Dbg($"MAP owner tint: {exOwner.Message}");
		}
		ownerColor = catColor;
		return false;
	}

	// Id всех построек, которым положен маркер (станция — тоже склад, считается один раз как станция).
	private static HashSet<int> CollectMarkedBuildingIds(List<VehicleStation> vehicleStations, List<VehicleDepot> vehicleDepots,
		List<StorageNetworkBuilding> storageNetworkBuildings, List<Device> devices, out int storageBuildingCount)
	{
		var buildingIds = new HashSet<int>();
		storageBuildingCount = 0;
		for (int i = 0; i < vehicleStations.Count; i++)
		{
			if (vehicleStations[i] != null)
			{
				buildingIds.Add(vehicleStations[i].Id);
			}
		}
		for (int i = 0; i < vehicleDepots.Count; i++)
		{
			if (vehicleDepots[i] != null)
			{
				buildingIds.Add(vehicleDepots[i].Id);
			}
		}
		for (int i = 0; i < storageNetworkBuildings.Count; i++)
		{
			if (storageNetworkBuildings[i] != null && storageNetworkBuildings[i] is not VehicleStation)
			{
				buildingIds.Add(storageNetworkBuildings[i].Id);
				storageBuildingCount++;
			}
		}
		for (int i = 0; i < devices.Count; i++)
		{
			if (devices[i] != null)
			{
				buildingIds.Add(devices[i].Id);
			}
		}
		return buildingIds;
	}

	// Категории маркеров построек (третий аргумент AddBuildingMarker).
	private const byte MarkerStation = 0;

	private const byte MarkerDepot = 1;

	private const byte MarkerStorage = 2;

	private const byte MarkerProduction = 3;

	private static void RebuildBuildingMarkers(List<VehicleStation> vehicleStations, List<VehicleDepot> vehicleDepots,
		List<StorageNetworkBuilding> storageNetworkBuildings, List<Device> devices)
	{
		foreach (var marker in _stationMarkers)
		{
			if (marker.Go != null)
			{
				UnityEngine.Object.Destroy(marker.Go);
			}
		}
		_stationMarkers.Clear();
		// станции у одного города нумеруются: «Город», «Город 2», «Город 3»…
		var stationsPerCity = new Dictionary<string, int>();
		foreach (var station in vehicleStations)
		{
			if (station == null)
			{
				continue;
			}
			string cityName = (station.ClosestCity != null && !string.IsNullOrEmpty(station.ClosestCity.Name))
				? station.ClosestCity.Name
				: "—";
			stationsPerCity.TryGetValue(cityName, out var count);
			stationsPerCity[cityName] = count + 1;
			// cityName непуст по построению выше (имя города под охраной IsNullOrEmpty либо «—»)
			AddBuildingMarker(count == 0 ? cityName : $"{cityName} {count + 1}",
				station.HintPosition, MarkerStation, station);
		}
		foreach (var depot in vehicleDepots)
		{
			if (depot != null)
			{
				AddBuildingMarker(MpStrings.Get("mp_map_depot"), depot.HintPosition, MarkerDepot, depot);
			}
		}
		foreach (var storageBuilding in storageNetworkBuildings)
		{
			if (storageBuilding != null && storageBuilding is not VehicleStation)
			{
				AddBuildingMarker(null, storageBuilding.HintPosition, MarkerStorage, storageBuilding);
			}
		}
		foreach (var device in devices)
		{
			if (device != null)
			{
				AddBuildingMarker(null, device.HintPosition, MarkerProduction, device);
			}
		}
	}

	private static void AddBuildingMarker(string label, Vector3 hintPos, byte category, Building ownerSource = null)
	{
		var markerObject = new GameObject($"B{category}", typeof(Image));
		markerObject.transform.SetParent(_stationLayer, false);
		var image = markerObject.GetComponent<Image>();
		image.sprite = GetMarkerSprite(category switch
		{
			1 => MarkerShape.Depot,
			2 => MarkerShape.Storage,
			3 => MarkerShape.Production,
			_ => MarkerShape.Station,
		});
		var catColor = category switch
		{
			1 => new Color(1f, 0.6f, 0.2f, 0.95f),
			2 => new Color(0.8f, 0.66f, 0.4f, 0.9f),
			3 => new Color(0.72f, 0.5f, 0.92f, 0.9f),
			_ => new Color(0.31f, 0.76f, 0.97f, 0.95f),
		};
		image.color = catColor;
		image.raycastTarget = false;
		var rect = markerObject.GetComponent<RectTransform>();
		rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
		float markerSize = category switch
		{
			1 => 13f,
			2 => 10f,
			3 => 12f,
			_ => 15f,
		};
		rect.sizeDelta = new Vector2(markerSize, markerSize);
		Text markerLabel = null;
		if (!string.IsNullOrEmpty(label))
		{
			markerLabel = MpUi.MakeText(markerObject.transform, label, 10);
			markerLabel.raycastTarget = false;
			markerLabel.color = new Color(0.92f, 0.96f, 1f, 0.95f);
			AddLabelOutline(markerLabel);
			var labelRect = markerLabel.GetComponent<RectTransform>();
			labelRect.anchorMin = labelRect.anchorMax = new Vector2(0.5f, 0.5f);
			labelRect.pivot = new Vector2(0.5f, 0f);
			labelRect.anchoredPosition = new Vector2(0f, markerSize * 0.5f + 2f);
			labelRect.sizeDelta = new Vector2(160f, 14f);
		}
		bool hasOwner = TryResolveOwnerColor(ownerSource, catColor, out var ownerColor);
		_stationMarkers.Add(new StationMarker
		{
			Go = markerObject,
			Rt = rect,
			Label = markerLabel,
			Img = image,
			CatColor = catColor,
			OwnerColor = ownerColor,
			HasOwner = hasOwner,
			OwnerSource = ownerSource,
			Anchor = new Vector2(hintPos.x, hintPos.z),
			Category = category
		});
	}

	private static void UpdateStationMarkers()
	{
		if (!_rendered.Valid || _stationLayer == null || _stationMarkers.Count == 0)
		{
			return;
		}
		try
		{
			var bounds = _boundsValid ? _bounds : DefaultBounds();
			float fitSize = MapViewTransform.FitSize(in bounds, _rendered.View.Aspect);
			var rect = _stationLayer.rect;
			if (rect.width < 1f || rect.height < 1f)
			{
				return;
			}
			var view = CurrentDisplayView();
			foreach (var marker in _stationMarkers)
			{
				var go = marker.Go;
				if (go == null)
				{
					continue;
				}
				bool showMarker = marker.Category switch
				{
					0 => _showStations && view.Size < fitSize * 0.6f,
					1 => _showStations && view.Size < fitSize * 0.6f,
					2 => _showBuildings && view.Size < fitSize * 0.45f,
					_ => _showBuildings && view.Size < fitSize * 0.35f,
				};
				if (!showMarker)
				{
					if (go.activeSelf)
					{
						go.SetActive(false);
					}
					continue;
				}
				var uv = MapViewTransform.WorldToUv(in view, marker.Anchor.x, marker.Anchor.y);
				float x = rect.xMin + uv.x * rect.width;
				float y = rect.yMin + uv.y * rect.height;
				bool isVisible = x >= rect.xMin - 40f && x <= rect.xMax + 40f && y >= rect.yMin - 20f && y <= rect.yMax + 20f;
				if (go.activeSelf != isVisible)
				{
					go.SetActive(isVisible);
				}
				// тумблер «Владение»: цвет компании-хозяина вместо категорийного
				// (пер-кадрово — переключение мгновенное, без пересборки маркеров)
				if (marker.Img != null && marker.HasOwner)
				{
					var color = (_showOwnership && CompanyRegistry.IsSeparate) ? marker.OwnerColor : marker.CatColor;
					if (marker.Img.color != color)
					{
						marker.Img.color = color;
					}
				}
				if (isVisible)
				{
					marker.Rt.localPosition = new Vector3(x, y, 0f);
					if (marker.Label != null)
					{
						marker.Label.gameObject.SetActive(view.Size < fitSize * 0.3f);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdateStationMarkers: {ex.Message}");
		}
	}
}

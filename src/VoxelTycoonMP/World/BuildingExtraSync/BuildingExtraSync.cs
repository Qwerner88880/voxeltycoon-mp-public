using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Дополнительные данные здания (BuildingExtraDto): захват при постройке и применение на другой стороне.
public static partial class BuildingExtraSync
{
	private static readonly PropertyInfo ToolRoadHandlerProperty = typeof(BuilderTool).GetProperty("RoadHandler",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly PropertyInfo ToolRailHandlerProperty = typeof(BuilderTool).GetProperty("RailHandler",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo StationSetLocationMethod = typeof(VehicleStation).GetMethod("SetLocation",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo DepotSetLocationMethod = typeof(VehicleDepot).GetMethod("SetLocation",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo StationGetRecipesMethod = typeof(VehicleStationBuilderTool).GetMethod("GetRecipes",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo StationGetTrackMethod = typeof(VehicleStationBuilderTool).GetMethod("GetTrack",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo DepotGetRecipesMethod = typeof(VehicleDepotBuilderTool).GetMethod("GetRecipes",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo DepotGetTrackMethod = typeof(VehicleDepotBuilderTool).GetMethod("GetTrack",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly PropertyInfo CityProperty = typeof(Building).GetProperty("City");

	private static readonly PropertyInfo PlatformsProperty = typeof(VehicleStation).GetProperty("Platforms");

	// Непустая коллекция fieldName («_tracksToBuild»/«_tracksToRemove») дорожного или рельсового
	// хендлера тулзы — первый непустой из двух; null, если ни у кого нет элементов. Возвращаем
	// саму коллекцию (а не хендлера), чтобы потребитель не искал поле по иерархии повторно.
	private static ICollection FindHandlerTrackItems(object tool, string fieldName)
	{
		try
		{
			object roadHandler = ToolRoadHandlerProperty?.GetValue(tool, null);
			var roadItems = TrackItemsOf(roadHandler, fieldName);
			if (roadItems != null)
			{
				return roadItems;
			}
			object railHandler = ToolRailHandlerProperty?.GetValue(tool, null);
			return TrackItemsOf(railHandler, fieldName);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildingExtraSync.FindHandlerTrackItems", swallowed);
			return null;
		}
	}

	private static ICollection TrackItemsOf(object handler, string fieldName)
	{
		if (handler == null)
		{
			return null;
		}
		try
		{
			var field = FindFieldUpBase(handler.GetType(), fieldName);
			if (field == null || field.GetValue(handler) is not ICollection items || items.Count == 0)
			{
				return null;
			}
			return items;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildingExtraSync.TrackItemsOf", swallowed);
			return null;
		}
	}

	private static FieldInfo FindFieldUpBase(Type type, string name)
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

	private static List<Track> CollectHandlerTracks(object tool)
	{
		return CollectTracksFromHandler(tool, "_tracksToBuild");
	}

	private static List<Track> CollectHandlerRemovedTracks(BuilderTool tool)
	{
		return CollectTracksFromHandler(tool, "_tracksToRemove");
	}

	private static List<Track> CollectTracksFromHandler(object tool, string fieldName)
	{
		var tracks = new List<Track>();
		try
		{
			var handlerTracks = FindHandlerTrackItems(tool, fieldName);
			if (handlerTracks != null)
			{
				foreach (object handlerTrack in handlerTracks)
				{
					var track = handlerTrack as Track;
					if (track != null)
					{
						tracks.Add(track);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CollectTracksFromHandler({fieldName}) failed: {ex.Message}");
		}
		return tracks;
	}

	public static BuildingRecipe ResolveRecipe(int assetId, BuildingExtraDto extra, out string problem)
	{
		problem = null;
		if (!LazyManager<BuildingRecipeManager>.Current.TryGet(assetId, out var recipe) || recipe == null)
		{
			problem = "unknown_asset";
			return null;
		}
		int width = extra?.StationWidth ?? 0;
		int length = extra?.StationLength ?? 0;
		var building = recipe.Building;
		var railStation = building as RailStation;
		// нулевые/отсутствующие размеры (захват не послал их) — такой же отказ: дефолтный
		// рецепт менеджера построил бы станцию чужого габарита — тихий рассинк (no silent default)
		if (railStation != null)
		{
			var sharedData = railStation.SharedData;
			if (width <= 0
				|| length <= 0
				|| width < sharedData.MinWidth
				|| width > sharedData.MaxWidth
				|| length < sharedData.MinLength
				|| length > sharedData.MaxLength)
			{
				problem = "station_size_out_of_range";
				MpLog.Error(
					$"ResolveRecipe: station {assetId} dims {width}x{length} invalid (allowed {sharedData.MinWidth}..{sharedData.MaxWidth} "
						+ $"x {sharedData.MinLength}..{sharedData.MaxLength}) — refusing (no silent default)");
				return null;
			}
			try
			{
				var stationRecipe = RailStationRecipe.GenerateRecipe(width, length, railStation);
				stationRecipe.Hidden = recipe.Hidden;
				stationRecipe.Research = recipe.Research;
				return stationRecipe;
			}
			catch (Exception ex)
			{
				problem = "apply_error";
				MpLog.Error($"ResolveRecipe: GenerateRecipe({width}x{length}, asset {assetId}) failed: {ex.Message} — refusing");
				return null;
			}
		}
		return recipe;
	}

	public static BuildingExtraDto Capture(Building ghost)
	{
		try
		{
			var station = ghost as VehicleStation;
			if (station != null)
			{
				var stationExtra = new BuildingExtraDto
				{
					StationPlatforms = CapturePlatforms(station)
				};
				var location = station.Location;
				stationExtra.LocationName = location?.Name;
				var railStation = station as RailStation;
				if (railStation != null)
				{
					try
					{
						railStation.GetDimensions(out var xyz, out int width, out int length);
						var sharedData = railStation.SharedData;
						if (width > 0
							&& length > 0
							&& width >= sharedData.MinWidth
							&& width <= sharedData.MaxWidth
							&& length >= sharedData.MinLength
							&& length <= sharedData.MaxLength)
						{
							stationExtra.StationWidth = width;
							stationExtra.StationLength = length;
						}
						else if (width > 0 || length > 0)
						{
							MpLog.Error($"Capture(station): dims {width}x{length} out of bounds — not sent (asset {station.AssetId})");
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"Capture(station): GetDimensions failed: {ex.Message}");
					}
				}
				CaptureEmbeddedTracks(CollectStationTracks(station), stationExtra);
				return stationExtra;
			}
			var depot = ghost as VehicleDepot;
			if (depot != null)
			{
				var spawnRef = RefOfConnection(depot.SpawnConnection);
				var despawnRef = RefOfConnection(depot.DespawnConnection);
				if (spawnRef == null != (depot.SpawnConnection == null) || MpLog.Verbose)
				{
					MpLog.Dbg(
						$"Capture(depot): SpawnConnection={Describe(depot.SpawnConnection, spawnRef)} "
							+ $"DespawnConnection={Describe(depot.DespawnConnection, despawnRef)}");
				}
				var depotExtra = new BuildingExtraDto
				{
					DepotSpawn = spawnRef,
					DepotDespawn = despawnRef
				};
				var depotLocation = depot.Location;
				depotExtra.LocationName = depotLocation?.Name;
				CaptureEmbeddedTracks(CollectDepotTracks(depot), depotExtra);
				return depotExtra;
			}
			var conveyorOperator = ghost as ConveyorOperator;
			if (conveyorOperator != null)
			{
				return new BuildingExtraDto
				{
					ConveyorSpawnConnections = RefsOfConnections(conveyorOperator.SpawnConnections)
				};
			}
			var headquarters = ghost as Headquarters;
			if (headquarters != null && headquarters.City != null)
			{
				return new BuildingExtraDto
				{
			// клиент шлёт хосту номер в нумерации хоста (на хосте ToHost ничего не меняет)
				CityId = CityIdMap.ToHost(headquarters.City.Id)
				};
			}
			// Шахты (Mine) extra не несут: Mine.Initialize() выводит месторождение из геометрии
			// и затирает любое переданное значение — раньше сюда писался DepositId, который
			// на приёме никто не читал (write-only на проводе)
		}
		catch (Exception exCapture)
		{
			MpLog.Error($"BuildingExtraSync.Capture failed: {exCapture.Message}");
		}
		return null;
	}

	public static void ApplyVisualOnly(Building building, BuildingExtraDto extra)
	{
		if (extra == null || building == null)
		{
			return;
		}
		try
		{
			if (extra.CityId >= 0 && building is Headquarters)
			{
				var city = CityIdMap.Find(extra.CityId);
				if (city != null)
				{
					SetCity(building, city);
				}
			}
			var station = building as VehicleStation;
			if (station != null && extra.StationPlatforms != null)
			{
				// isPreview: неразрешённые стопы здесь норма (EnsureEmbeddedTracksBuilt в превью
				// не выполняется) — без лога на каждый стоп и DescribeNearby по всем зданиям
				ApplyPlatforms(station, extra.StationPlatforms, isPreview: true);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyVisualOnly failed: {ex.Message}");
		}
	}

	public static void Apply(Building building, BuildingExtraDto extra)
	{
		if (extra == null || building == null)
		{
			return;
		}
		try
		{
			EnsureEmbeddedTracksBuilt(building, extra);
			if (extra.CityId >= 0 && building is Headquarters)
			{
				var city = CityIdMap.Find(extra.CityId);
				if (city != null)
				{
					SetCity(building, city);
				}
			}
			var depot = building as VehicleDepot;
			if (depot != null)
			{
				var spawnConnection = ResolveConnection(extra.DepotSpawn);
				if (spawnConnection != null)
				{
					depot.SpawnConnection = spawnConnection;
				}
				var despawnConnection = ResolveConnection(extra.DepotDespawn);
				if (despawnConnection != null)
				{
					depot.DespawnConnection = despawnConnection;
				}
				else if (extra.DepotDespawn != null)
				{
					// DTO без деспоуна (RefOfConnection пишет null за отсутствием) — легитимный случай:
					// у строителя его тоже не было, фоллбэк игры симметричен, расхождения нет.
					// А вот «у строителя был, здесь путь не нашёлся» — тихий рассинк: игра в
					// OnBuiltOrRestored молча подставит SpawnConnection.InnerConnection
					// (VehicleDepot.GetFallbackDespawnConnection), и поезда двух миров будут
					// исчезать в разных местах. Обрыв spawn роллбечит вызывающий
					// (BuildApply.cs:243-251), despawn он не проверяет — диагностируем здесь,
					// по месту, где ещё известно, ЧТО затирается (голый ResolveConnection
					// ошибку пишет, но не называет ни депо, ни последствие)
					MpLog.Error(
						$"Apply(depot): despawn connection did not resolve (AssetId={extra.DepotDespawn.AssetId} @ "
							+ $"{extra.DepotDespawn.X},{extra.DepotDespawn.Y},{extra.DepotDespawn.Z} rot={extra.DepotDespawn.Rotation}) — "
							+ "game will silently fall back to SpawnConnection.InnerConnection, despawn point diverges from the builder's world");
				}
			}
			var conveyorOperator = building as ConveyorOperator;
			if (conveyorOperator != null && extra.ConveyorSpawnConnections != null)
			{
				conveyorOperator.SpawnConnections = ResolveConnections(extra.ConveyorSpawnConnections);
			}
			var station = building as VehicleStation;
			if (station != null && extra.StationPlatforms != null)
			{
				ApplyPlatforms(station, extra.StationPlatforms);
			}
		}
		catch (Exception exApply)
		{
			MpLog.Error($"BuildingExtraSync.Apply failed: {exApply.Message}");
		}
	}

	public static void ApplyLocation(Building building, BuildingExtraDto extra, bool generateNameIfMissing = false)
	{
		if (building == null)
		{
			return;
		}
		string locationName = extra?.LocationName;
		try
		{
			var station = building as VehicleStation;
			if (station != null && station.Location == null)
			{
				if (StationSetLocationMethod == null)
				{
					// CreateLocation регистрирует локацию в менеджере (AddLocation) ещё до присваивания:
					// без сеттера локация осталась бы сиротой в менеджере, а станция — без Location.
					// Проверяем ДО создания (и до генерации имени) и отказываемся с логом, а не тихим «?.»
					MpLog.Error(
						$"ApplyLocation: VehicleStation.SetLocation не найден рефлексией (сменилась игра?) — локация не создана, станция {station.AssetId} остаётся без Location");
					return;
				}
				if (string.IsNullOrEmpty(locationName))
				{
					if (!generateNameIfMissing)
					{
						return;
					}
					locationName = LazyManager<VehicleDestinationLocationManager>.Current.GetNextName(station,
						station.SharedData.UseSimpleNames);
				}
				var location = LazyManager<VehicleDestinationLocationManager>.Current.CreateLocation(station,
					locationName);
				StationSetLocationMethod.Invoke(station, new object[] { location });
				return;
			}
			var depot = building as VehicleDepot;
			if (depot == null || depot.Location != null)
			{
				return;
			}
			if (DepotSetLocationMethod == null)
			{
				// симметрично станционной ветке: не регистрировать в менеджере сироту без здания
				MpLog.Error(
					$"ApplyLocation: VehicleDepot.SetLocation не найден рефлексией (сменилась игра?) — локация не создана, депо {depot.AssetId} остаётся без Location");
				return;
			}
			if (string.IsNullOrEmpty(locationName))
			{
				if (!generateNameIfMissing)
				{
					return;
				}
				locationName = LazyManager<VehicleDestinationLocationManager>.Current.GetNextName(depot);
			}
			var depotLocation = LazyManager<VehicleDestinationLocationManager>.Current.CreateLocation(depot, locationName);
			DepotSetLocationMethod.Invoke(depot, new object[] { depotLocation });
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingExtraSync.ApplyLocation failed: {ex.Message}");
		}
	}

	private static PlatformDto[] CapturePlatforms(VehicleStation station)
	{
		var platforms = station.Platforms;
		if (platforms == null || platforms.Length == 0)
		{
			return null;
		}
		var dtos = new PlatformDto[platforms.Length];
		for (int i = 0; i < platforms.Length; i++)
		{
			var platform = platforms[i];
			var platformDto = new PlatformDto
			{
				Stop1 = RefOfConnection(platform.Stop1),
				Stop2 = RefOfConnection(platform.Stop2)
			};
			if (platform.Tracks != null && platform.Tracks.Length != 0)
			{
				platformDto.Tracks = new BuildingRefDto[platform.Tracks.Length];
				for (int j = 0; j < platform.Tracks.Length; j++)
				{
					platformDto.Tracks[j] = BuildCapture.RefOf(platform.Tracks[j]);
				}
			}
			dtos[i] = platformDto;
		}
		return dtos;
	}

	private static void ApplyPlatforms(VehicleStation station, PlatformDto[] platformDtos, bool isPreview = false)
	{
		// клиентские массивы без капа замораживали хост: каждый элемент — линейный скан
		// всех зданий (FindByRef); соседние ветки капятся так же (16/64)
		if (platformDtos.Length > 16)
		{
			MpLog.Error($"ApplyPlatforms: StationPlatforms {platformDtos.Length} > 16 — обрезано (подозрительная заявка)");
			Array.Resize(ref platformDtos, 16);
		}
		var platforms = new VehicleStationPlatform[platformDtos.Length];
		int platformCount = 0;
		for (int i = 0; i < platformDtos.Length; i++)
		{
			var platformDto = platformDtos[i];
			if (platformDto == null)
			{
				// легитимный захват null не шлёт (CapturePlatforms создаёт DTO на каждую платформу);
				// null в массиве приходит только по сети, и сеттер станции бросает на null-платформу —
				// пропускаем, чтобы не вышло тихого NRE/ArgumentNullException без части платформ
				MpLog.Error($"ApplyPlatforms: StationPlatforms[{i}] == null — пропущено (подозрительная заявка)");
				continue;
			}
			var platform = new VehicleStationPlatform
			{
				Stop1 = ResolveConnection(platformDto.Stop1, isPreview),
				Stop2 = ResolveConnection(platformDto.Stop2, isPreview),
				VehicleStation = station
			};
			if (platformDto.Tracks != null && platformDto.Tracks.Length != 0)
			{
				var tracks = platformDto.Tracks;
				if (tracks.Length > 64)
				{
					MpLog.Error($"ApplyPlatforms: platform Tracks {tracks.Length} > 64 — обрезано (подозрительная заявка)");
					Array.Resize(ref tracks, 64);
				}
				var platformTracks = new Track[tracks.Length];
				int resolvedCount = 0;
				for (int j = 0; j < tracks.Length; j++)
				{
					var building = BuildCapture.FindByRef(tracks[j]);
					var track = building as Track;
					if (track != null)
					{
						platformTracks[resolvedCount++] = track;
					}
				}
				if (resolvedCount != platformTracks.Length)
				{
					var trimmed = new Track[resolvedCount];
					Array.Copy(platformTracks, trimmed, resolvedCount);
					platformTracks = trimmed;
				}
				platform.Tracks = platformTracks;
			}
			platforms[platformCount++] = platform;
		}
		// как с треками выше: уплотняем, чтобы сеттер не получил null-дырку в массиве
		if (platformCount != platforms.Length)
		{
			var trimmed = new VehicleStationPlatform[platformCount];
			Array.Copy(platforms, trimmed, platformCount);
			platforms = trimmed;
		}
		SetPlatforms(station, platforms);
	}

	// города хоста, которых нет в этом мире: пишем ОДИН раз на номер, а не на каждое здание
	// (в логе 15.10 — 6300 ошибок «key not present» подряд)
	private static readonly HashSet<int> _missingCityIds = new();

	public static void ResetMissingCities()
	{
		_missingCityIds.Clear();
	}

	public static void SetCityForSync(Building building, int cityId)
	{
		try
		{
			var city = CityIdMap.Find(cityId);
			if (city != null)
			{
				SetCity(building, city);
				return;
			}
			// карта городов может узнать этот номер позже (CitySync с координатами) — поэтому не кэшируем отказ, только лог
			if (_missingCityIds.Add(cityId))
			{
				MpLog.Info($"SetCityForSync: города {cityId} нет в этом мире — здания этого города остаются без привязки (лог один раз)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetCityForSync failed: {ex.Message}");
		}
	}

	private static void SetCity(Building building, City city)
	{
		try
		{
			var cityProperty = CityProperty;
			if (cityProperty != null && cityProperty.CanWrite)
			{
				cityProperty.SetValue(building, city, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetCity failed: {ex.Message}");
		}
	}

	private static void SetPlatforms(VehicleStation station, VehicleStationPlatform[] platforms)
	{
		try
		{
			var platformsProperty = PlatformsProperty;
			if (platformsProperty != null && platformsProperty.CanWrite)
			{
				platformsProperty.SetValue(station, platforms, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetPlatforms failed: {ex.Message}");
		}
	}
}

using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Применение чужих строек на клиенте: TryApplyRemoteBuild, цена/подтверждение, резолв ссылок.
public partial class ModEntry
{
	// Порядок: рецепт -> компания -> дубликат -> лицензия региона -> зависимости коннектора ->
	// цена (хост) -> подготовка площадки -> Extra -> Place/Build -> проверки после постройки -> списание.
	// Любой отказ после Instantiate убирает здание; после подготовки площадки — ещё и возвращает рельеф.
	// последняя постройка уже стояла на месте (повтор намерения: игрок кликал снова, пока подтверждение ехало)
	private bool _lastBuildWasDuplicate;

	// применение дошло до изменений мира (препятствия, рельеф, сама постройка): отказ после
	// этого обязан уходить в откат, а не выдавать себя за чистый отказ с причиной
	private bool _lastBuildTouchedWorld;

	// Потолки клиентских массивов BuildIntent (класс M-90: каждый элемент препятствий —
	// линейный поиск по всем зданиям в BuildObstaclesAllowed/ObstaclesInsideFootprint/
	// HostPriceOfRemoteBuild/TryReparentEmbeddedTracks, каждая тройка FlattenTargets —
	// чтение высоты и FlattenHeight). Кадр до 32 МБ вмещает сотни тысяч ссылок: без
	// потолка одно сообщение от гостя замораживало главный поток хоста на минуты.
	// Легитимный продюсер (BuilderTool) ограничен футпринтом постройки; потолки взяты
	// с многократным запасом (платформы и конвейерные коннекторы капятся в 64).
	private const int MaxObstaclesPerBuild = 256;

	private const int MaxRemovedEmbeddedTracksPerBuild = 128;

	private const int MaxEmbeddedTracksPerBuild = 64;

	private const int MaxFlattenCellsPerBuild = 1024;

	// Потолки остальных команд с массивами ссылок: каждая ссылка — работа хоста и
	// запись в журнале, а длину массива задаёт отправитель. Легитимный продюсер шлёт
	// один провод на сообщение (снимок проводов гостю идёт от хоста и воротами команды
	// не проходит), выбранные одним росчерком конвейеры и расписание из десятков задач
	internal const int MaxWirePairsPerCommand = 256;

	public const int MaxFlipStatesPerIntent = 1024;

	internal const int MaxRouteTasksPerIntent = 512;

	internal const int MaxTerrainFlattenInts = 3072;

	internal const int MaxRailRefsPerIntent = 4096;

	internal const int MaxTrackPayloadArraySum = 8192;

	internal const int MaxTrackFlattenInts = 8192;

	// T-18 nested DTO arrays: верхние массивы уже ограничены выше, но вложенные
	// массивы DTO (Flipped, SectionCounts, Tasks.SubTasks/UnitIndexes,
	// PathFlips, Extra.*) тоже должны иметь явный потолок.
	private const int MaxTrackFlipFlagsPerSegment = 64;

	private const int MaxTrackFlipFlagsTotal = 32768;

	private const int MaxVehicleSectionCountsPerItem = 256;

	private const int MaxVehicleSectionCountsTotal = 4096;

	private const int MaxRouteVehicleIdsPerIntent = 1024;

	private const int MaxRouteNestedArrayElements = 65536;

	private const int MaxFlipPathFlagsPerState = 1024;

	private const int MaxFlipPathFlagsTotal = 32768;

	private const int MaxConveyorSpawnConnectionsPerBuild = 256;

	private const int MaxStationPlatformsPerBuild = 64;

	private const int MaxPlatformTracksPerPlatform = 256;

	private const int MaxPlatformTracksTotalPerBuild = 4096;

	private const int MaxNeighborTracksPerBuild = 1024;

	// снос: план сноса раздельного режима ограничен тремя тысячами целей — потолок выше
	internal const int MaxObstaclesPerDemolition = 4096;

	// true = полезная нагрузка BuildIntent за потолком (crafted-вход), исполнять нельзя.
	// Зовётся воротами хоста (HostCommandAdmitted) ДО хендлера: первый линейный проход
	// (BuildObstaclesAllowed) идёт раньше TryApplyRemoteBuild, кап внутри применяющих
	// методов опаздывал бы.
	internal static bool BuildIntentPayloadOverCap(NetMessage msg)
	{
		if (msg == null || msg.Type != MsgType.BuildIntent)
		{
			return false;
		}
		if (msg.Obstacles != null && msg.Obstacles.Length > MaxObstaclesPerBuild)
		{
			return true;
		}
		if (msg.FlattenTargets != null && msg.FlattenTargets.Length > MaxFlattenCellsPerBuild * 3)
		{
			return true;
		}
		if (msg.Extra != null)
		{
			if (msg.Extra.EmbeddedTracks != null && msg.Extra.EmbeddedTracks.Length > MaxEmbeddedTracksPerBuild)
			{
				return true;
			}
			if (msg.Extra.RemovedEmbeddedTracks != null
				&& msg.Extra.RemovedEmbeddedTracks.Length > MaxRemovedEmbeddedTracksPerBuild)
			{
				return true;
			}
		}
		return false;
	}

	// true = массив ссылок команды за потолком (crafted-вход), исполнять нельзя.
	// Стоит в тех же воротах хоста, что и BuildIntentPayloadOverCap
	internal static bool ReferencePayloadOverCap(NetMessage msg)
	{
		if (msg == null)
		{
			return false;
		}
		if (msg.Type == MsgType.ConveyorFlipIntent)
		{
			return msg.FlipStates != null && msg.FlipStates.Length > MaxFlipStatesPerIntent;
		}
		if (msg.Type == MsgType.RouteEditIntent)
		{
			return msg.Route != null && msg.Route.Tasks != null && msg.Route.Tasks.Length > MaxRouteTasksPerIntent;
		}
		if (msg.Type == MsgType.DemolishConfirmed)
		{
			return msg.Obstacles != null && msg.Obstacles.Length > MaxObstaclesPerDemolition;
		}
		if (msg.Type != MsgType.WireSyncMsg)
		{
			return false;
		}
		return (msg.WireA != null && msg.WireA.Length > MaxWirePairsPerCommand)
			|| (msg.WireB != null && msg.WireB.Length > MaxWirePairsPerCommand);
	}

	// T-18: структурные массивы остальных command-типов. Проверка вызывается из
	// CheckHostCommandGate, поэтому действует и на первом входе, и на deferred-повторе.
	internal static bool CommandPayloadOverCap(NetMessage msg)
	{
		if (msg == null)
		{
			return false;
		}
		switch (msg.Type)
		{
			case MsgType.TerrainEditIntent:
				return msg.FlattenTargets != null
					&& (msg.FlattenTargets.Length > MaxTerrainFlattenInts || msg.FlattenTargets.Length % 4 != 0);
			case MsgType.RailElectrificationIntent:
				return msg.RailRefs != null && msg.RailRefs.Length > MaxRailRefsPerIntent;
			case MsgType.TrackBuildConfirmed:
				return TrackBuildPayloadOverCap(msg);
			case MsgType.BuildIntent:
				return BuildExtraNestedOverCap(msg.Extra);
			case MsgType.RouteEditIntent:
				return RouteEditNestedOverCap(msg.Route);
			case MsgType.ConveyorFlipIntent:
				return ConveyorFlipNestedOverCap(msg.FlipStates);
			case MsgType.VehiclePurchaseIntent:
			case MsgType.VehicleEditIntent:
				return VehicleConsistNestedOverCap(msg.Vehicle);
			default:
				return false;
		}
	}

	private static bool TrackBuildPayloadOverCap(NetMessage msg)
	{
		if (msg.FlattenTargets != null && msg.FlattenTargets.Length > MaxTrackFlattenInts)
		{
			return true;
		}
		long total = (msg.TrackSegments?.Length ?? 0) + (msg.RemovedSegments?.Length ?? 0)
			+ (msg.Bridges?.Length ?? 0) + (msg.ParentLinks?.Length ?? 0);
		if (total > MaxTrackPayloadArraySum)
		{
			return true;
		}
		long flipTotal = 0;
		return TrackFlipFlagsOver(msg.TrackSegments, ref flipTotal)
			|| TrackFlipFlagsOver(msg.RemovedSegments, ref flipTotal);
	}

	private static bool TrackFlipFlagsOver(TrackSegmentDto[] segments, ref long total)
	{
		if (segments == null)
		{
			return false;
		}
		for (int i = 0; i < segments.Length; i++)
		{
			bool[] flips = segments[i]?.Flipped;
			if (flips == null)
			{
				continue;
			}
			if (flips.Length > MaxTrackFlipFlagsPerSegment)
			{
				return true;
			}
			total += flips.Length;
			if (total > MaxTrackFlipFlagsTotal)
			{
				return true;
			}
		}
		return false;
	}

	private static bool BuildExtraNestedOverCap(BuildingExtraDto extra)
	{
		if (extra == null)
		{
			return false;
		}
		if (extra.ConveyorSpawnConnections != null
			&& extra.ConveyorSpawnConnections.Length > MaxConveyorSpawnConnectionsPerBuild)
		{
			return true;
		}
		if (extra.StationPlatforms != null)
		{
			if (extra.StationPlatforms.Length > MaxStationPlatformsPerBuild)
			{
				return true;
			}
			long tracksTotal = 0;
			for (int i = 0; i < extra.StationPlatforms.Length; i++)
			{
				BuildingRefDto[] tracks = extra.StationPlatforms[i]?.Tracks;
				if (tracks == null)
				{
					continue;
				}
				if (tracks.Length > MaxPlatformTracksPerPlatform)
				{
					return true;
				}
				tracksTotal += tracks.Length;
				if (tracksTotal > MaxPlatformTracksTotalPerBuild)
				{
					return true;
				}
			}
		}
		if (extra.NeighborTracks != null && extra.NeighborTracks.Length > MaxNeighborTracksPerBuild)
		{
			return true;
		}
		long flipTotal = 0;
		return TrackFlipFlagsOver(extra.EmbeddedTracks, ref flipTotal)
			|| TrackFlipFlagsOver(extra.RemovedEmbeddedTracks, ref flipTotal)
			|| TrackFlipFlagsOver(extra.NeighborTracks, ref flipTotal);
	}

	private static bool RouteEditNestedOverCap(RouteDto route)
	{
		if (route == null)
		{
			return false;
		}
		if (route.VehicleIds != null && route.VehicleIds.Length > MaxRouteVehicleIdsPerIntent)
		{
			return true;
		}
		if (route.Tasks == null)
		{
			return false;
		}
		if (route.Tasks.Length > MaxRouteTasksPerIntent)
		{
			return true;
		}
		long nested = 0;
		for (int i = 0; i < route.Tasks.Length; i++)
		{
			RouteTaskDto task = route.Tasks[i];
			if (task == null)
			{
				continue;
			}
			if (task.PlatformIndexes != null)
			{
				nested += task.PlatformIndexes.Length;
				if (nested > MaxRouteNestedArrayElements)
				{
					return true;
				}
			}
			if (task.SubTasks == null)
			{
				continue;
			}
			nested += task.SubTasks.Length;
			if (nested > MaxRouteNestedArrayElements)
			{
				return true;
			}
			for (int j = 0; j < task.SubTasks.Length; j++)
			{
				int[] units = task.SubTasks[j]?.UnitIndexes;
				if (units == null)
				{
					continue;
				}
				nested += units.Length;
				if (nested > MaxRouteNestedArrayElements)
				{
					return true;
				}
			}
		}
		return false;
	}

	private static bool ConveyorFlipNestedOverCap(FlipStateDto[] states)
	{
		if (states == null)
		{
			return false;
		}
		if (states.Length > MaxFlipStatesPerIntent)
		{
			return true;
		}
		long total = 0;
		for (int i = 0; i < states.Length; i++)
		{
			bool[] flips = states[i]?.PathFlips;
			if (flips == null)
			{
				continue;
			}
			if (flips.Length > MaxFlipPathFlagsPerState)
			{
				return true;
			}
			total += flips.Length;
			if (total > MaxFlipPathFlagsTotal)
			{
				return true;
			}
		}
		return false;
	}

	private static bool VehicleConsistNestedOverCap(VehicleDto vehicle)
	{
		VehicleConsistItemDto[] consist = vehicle?.Consist;
		if (consist == null)
		{
			return false;
		}
		if (consist.Length > 64)
		{
			return true;
		}
		long total = 0;
		for (int i = 0; i < consist.Length; i++)
		{
			int[] counts = consist[i]?.SectionCounts;
			if (counts == null)
			{
				continue;
			}
			if (counts.Length > MaxVehicleSectionCountsPerItem)
			{
				return true;
			}
			total += counts.Length;
			if (total > MaxVehicleSectionCountsTotal)
			{
				return true;
			}
		}
		return false;
	}

	private bool TryApplyRemoteBuild(NetMessage msg, out Building built)
	{
		built = null;
		_lastBuildWasDuplicate = false;
		_lastBuildTouchedWorld = false;
		// HostApplySide (не Net.IsHost): краш-реплей применяется по-хозяйски —
		// цена, CanAfford и списание обязаны работать и в нём
		bool isHostApply = HostApplySide;
		Building buildingToRollback = null;
		int[] flattenUndo = null;
		_lastBuildFlattenUndo = null;
		_lastBuildHostPrice = 0.0;
		_lastBuildObstacleCost = 0.0;
		try
		{
			var buildRecipe = ResolveRemoteBuildRecipe(msg);
			if (buildRecipe == null)
			{
				return false;
			}
			var actorCompany = isHostApply
				? CompanyOfActorOrFallback(msg.CompanyId)
				: ClientCompanyOfRemoteBuild(msg.CompanyId);
			if (actorCompany == null)
			{
				MpLog.Error("Remote build: no company resolvable");
				MpOpContext.Reject("no_company_context");
				return false;
			}
			var standing = ResolveBuildingRefMsg(msg);
			if (standing != null)
			{
				MpLog.Dbg($"Remote build: already exists at {msg.X},{msg.Y},{msg.Z}, skipping (duplicate)");
				built = standing;
				_lastBuildWasDuplicate = true;
				return true;
			}
			// Лицензия региона и препятствия — барьер ХОСТА против чужих намерений. Клиент
			// применяет уже подтверждённое хостом: свои лицензии у него могут быть пусты
			// (расширение сейва не прочиталось — другой pack-id у хоста и клиента), и тогда
			// проверка по пустому списку отвергала здание хоста: «CLIENT BUILD FAILED»,
			// здание не появлялось, склад не получал остаток.
			var footprintCells = RemoteBuildFootprint(buildRecipe, msg);
			if (isHostApply && !ValidateBuildSite(msg, actorCompany, footprintCells, buildRecipe))
			{
				return false;
			}
			var newBuilding = buildRecipe.Instantiate();
			buildingToRollback = newBuilding;
			newBuilding.SetRotation((BuildingRotation)msg.Rotation);
			newBuilding.Company = actorCompany;
			StorageNetworkBuilding attachedStorage = null;
			var connector = newBuilding as ConveyorConnector;
			if (connector != null
				&& (!TryResolveConnectorStorage(msg, connector, isHostApply, actorCompany, out attachedStorage) || !ConnectorConveyorsPresent(msg)))
			{
				newBuilding.Remove(true);
				return false;
			}
		double totalBuildPrice = 0.0;
		if (isHostApply)
			{
				totalBuildPrice = HostPriceOfRemoteBuild(msg, newBuilding, actorCompany);
				if (!CanAfford(actorCompany, totalBuildPrice))
				{
					MpLog.Info($"BUILD-DENIED: host price {totalBuildPrice:F0} unaffordable (client claimed {msg.BuildPrice:F0})");
					MpOpContext.Reject("not_enough_money");
					newBuilding.Remove(true);
					return false;
				}
				MpLog.Info($"BUILD-PRICE host={totalBuildPrice:F0} client_claimed={msg.BuildPrice:F0} asset={msg.AssetId}");
			}
			_lastBuildTouchedWorld = true;
		if (!BuildCapture.ApplySideEffects(msg, out flattenUndo))
			{
				MpOpContext.RejectApply("prep_incomplete");
				MpLog.Error($"Remote build: preparation side effects incomplete, refusing at {msg.X},{msg.Y},{msg.Z}");
				newBuilding.Remove(true);
				return false;
			}
			if (!ConfigurePlaceAndBuild(msg, newBuilding, connector, attachedStorage, buildRecipe))
			{
				RollbackRemoteBuild(newBuilding, flattenUndo);
				return false;
			}
			BuildingExtraSync.ApplyLocation(newBuilding, msg.Extra, isHostApply);
			var depot = newBuilding as VehicleDepot;
			if (depot != null)
			{
				TrackSync.RepairDepot(depot);
			}
			BuildingExtraSync.EnsureNeighborTracksBuilt(newBuilding, msg.Extra);
			ChargeHostForRemoteBuild(actorCompany, newBuilding, totalBuildPrice);
			_lastBuildFlattenUndo = flattenUndo;
			_lastBuildHostPrice = totalBuildPrice;
			built = newBuilding;
			MpLog.Info($"Remote build OK: asset={msg.AssetId} @ {msg.X},{msg.Y},{msg.Z} rot={msg.Rotation}");
			return true;
		}
		catch (Exception buildError)
		{
			MpLog.Error($"Remote build failed: {buildError}");
			try
			{
				BuildCapture.RestoreFlatten(flattenUndo);
			}
			catch (Exception restoreFlattenError)
			{
				// откат выравнивания после сбоя постройки не удался: операция уже отвергается наружным catch, остаток рельефа останется у хоста
				MpLog.WorldFault("ModEntry.TryApplyRemoteBuild: RestoreFlatten", restoreFlattenError);
			}
			try
			{
				if (buildingToRollback != null && !buildingToRollback.IsDestroyed)
				{
					buildingToRollback.Remove(true);
				}
			}
			catch (Exception rollbackError)
			{
				MpLog.Error($"Remote build rollback failed: {rollbackError.Message}");
			}
			return false;
		}
	}

	// Настройки из Extra -> проверки связей -> Place -> привязка коннектора к складу -> Build ->
	// проверка после постройки. false = построить не удалось (причина уже в логе и в контексте
	// операции); снять здание и вернуть рельеф должен вызывающий.
	private static bool ConfigurePlaceAndBuild(NetMessage msg, Building newBuilding, ConveyorConnector connector,
		StorageNetworkBuilding attachedStorage, BuildingRecipe buildRecipe)
	{
		BuildingExtraSync.SetPlacementAnchor(new Xyz(msg.X, msg.Y, msg.Z));
		try
		{
			return ConfigurePlaceAndBuildCore(msg, newBuilding, connector, attachedStorage, buildRecipe);
		}
		finally
		{
			BuildingExtraSync.ClearPlacementAnchor();
		}
	}

	private static bool ValidateRemoteBuildExtraOrReject(NetMessage msg, Building newBuilding, BuildingRecipe buildRecipe)
	{
		if (BuildingExtraSync.ValidateRequestedExtra(msg, newBuilding, buildRecipe, out var extraProblem))
		{
			return true;
		}
		MpLog.Error($"Remote build: Extra refs denied ({extraProblem}) at {msg.X},{msg.Y},{msg.Z}");
		MpOpContext.Reject(extraProblem ?? "apply_error");
		return false;
	}

	private static bool ConfigurePlaceAndBuildCore(NetMessage msg, Building newBuilding, ConveyorConnector connector,
		StorageNetworkBuilding attachedStorage, BuildingRecipe buildRecipe)
	{
	// VT205-15: ссылки Extra (DepotSpawn/DepotDespawn, StationPlatforms.Stop1/Stop2/Tracks,
	// ConveyorSpawnConnections) — только свои/рецептные пути ДО мутаций Extra. Иначе гость
	// привязывал станцию/депо/конвейер к чужому пути и портил маршруты/собственность жертвы.
	if (HostApplySide && !ReplayingJournal && !ValidateRemoteBuildExtraOrReject(msg, newBuilding, buildRecipe))
	{
		return false;
	}
	// VT205-25: имя локации из сети — санитизируем и ограничиваем ДО ApplyLocation/
	// записи в сейв и рассылку (причина отказа по сырому размеру уже дана валидацией).
	if (msg.Extra != null)
	{
		msg.Extra.LocationName = NetText.CleanName(msg.Extra.LocationName);
	}
	// набор рецепта нужен и перепривязке уже стоящих путей — его возвращает ApplyExtra
	if (!ApplyExtra(msg, newBuilding, out var recipeTracks))
	{
		return false;
	}
		if (connector != null && !SpawnConnectionsResolved(connector, msg.Extra?.ConveyorSpawnConnections))
		{
			MpLog.Error(
				"Remote build: conveyor connector has broken/empty SpawnConnections after Extra.Apply (exporter would be dead), rolling "
					+ $"back at {msg.X},{msg.Y},{msg.Z}");
			MpOpContext.RejectApply("apply_error: connector spawn connections unresolved");
			return false;
		}
		if (!TryReparentEmbeddedTracks(msg, newBuilding, recipeTracks))
		{
			return false;
		}
		var depot = newBuilding as VehicleDepot;
		if (depot != null && depot.SpawnConnection == null)
		{
			MpLog.Error(
				"Remote build: depot's spawn connection did not resolve (referenced track "
					+ $"not found), rolling back at {msg.X},{msg.Y},{msg.Z}");
			MpOpContext.RejectApply("apply_error: depot spawn connection unresolved");
			return false;
		}
		MutationJournal.NoteBuiltBuilding(new BuildingRefDto
		{
			AssetId = msg.AssetId,
			X = msg.X,
			Y = msg.Y,
			Z = msg.Z,
			Rotation = msg.Rotation
		}, msg.Extra?.EmbeddedTracks);
		newBuilding.Place(new Xyz(msg.X, msg.Y, msg.Z), true);
		if (connector != null)
		{
			try
			{
				if (connector.StorageBuilding == null)
				{
					attachedStorage.RegisterConnector(connector);
				}
			}
			catch (Exception registrationError)
			{
				MpLog.Error($"Remote build: connector registration failed, rolling back: {registrationError.Message}");
				MpOpContext.RejectApply("connector_register_failed");
				return false;
			}
		}
		newBuilding.Build(newBuilding.Position, null);
		if (connector != null
			&& (connector.StorageBuilding == null
				|| connector.SpawnConnections == null
				|| connector.SpawnConnections.Length == 0
				|| connector.SpawnConnections[0] == null))
		{
		MpLog.Error(
			"Remote build: conveyor connector lost storage binding or spawn connection "
				+ $"after Build, rolling back at {msg.X},{msg.Y},{msg.Z}");
		MpOpContext.RejectApply("connector_lost_binding");
		return false;
		}
		return true;
	}

	private static void RollbackRemoteBuild(Building newBuilding, int[] flattenUndo)
	{
		newBuilding.Remove(true);
		BuildCapture.RestoreFlatten(flattenUndo);
	}

	// null = строить нечем: рецепт отклонён (размер станции) либо ассет неизвестен —
	// тогда объект вычёркивается из ожидаемых ресинком как невосстановимый.
	private static BuildingRecipe ResolveRemoteBuildRecipe(NetMessage msg)
	{
		var buildRecipe = BuildingExtraSync.ResolveRecipe(msg.AssetId, msg.Extra, out var problem);
		if (buildRecipe != null && buildRecipe.Building != null)
		{
			return buildRecipe;
		}
		if (problem is "station_size_out_of_range" or "apply_error")
		{
			MpLog.Error(
				$"Remote build: recipe refused (asset {msg.AssetId} w={msg.Extra?.StationWidth ?? 0} l={msg.Extra?.StationLength ?? 0} "
					+ $"problem={problem}) — rejecting");
			MpOpContext.Reject(problem);
			return null;
		}
		MpLog.Error($"Remote build: unknown asset {msg.AssetId}");
		_unrestorableAssets.Add(msg.AssetId);
		string pendingRefKey = $"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}";
		if (_resyncPendingRefs != null && _resyncPendingRefs.Remove(pendingRefKey))
		{
			_lostResyncObjects.Add($"{pendingRefKey} (asset {msg.AssetId} unavailable)");
			ResolveResyncDependenciesIfSettled();
		}
		return null;
	}

	// Клетки под зданием (для проверки лицензии региона). При сбое расчёта — сколько успели.
	private static List<Xyz> RemoteBuildFootprint(BuildingRecipe buildRecipe, NetMessage msg)
	{
		var footprintCells = new List<Xyz>();
		try
		{
			var stationRecipe = buildRecipe as RailStationRecipe;
			Xyz footprintSize;
			if (stationRecipe != null)
			{
				var size = ((RailStation)stationRecipe.Building).GetSize(stationRecipe.Width, stationRecipe.Length);
				footprintSize = size.RotateSize((BuildingRotation)msg.Rotation);
			}
			else
			{
				footprintSize = buildRecipe.Building != null
					? buildRecipe.Building.GetSize((BuildingRotation)msg.Rotation)
					: new Xyz(1, 1, 1);
			}
			for (int i = 0; i < Math.Max(1, footprintSize.X); i++)
			{
				for (int j = 0; j < Math.Max(1, footprintSize.Z); j++)
				{
					footprintCells.Add(new Xyz(msg.X + i, msg.Y, msg.Z + j));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.RemoteBuildFootprint failed: {ex.Message}");
		}
		return footprintCells;
	}

	// Место стройки: лицензия региона + месторождения + препятствия под футпринтом +
	// клетки выравнивания (FlattenTargetsAllowed). Проверки чисто геометрические/
	// лицензионные, ни одна не зависит от компании — в coop CanModify пропускает любой
	// объект, и без них BuildIntent становился примитивом для сноса/терраформа
	// произвольной точки мира. Прототип для правил месторождений берём из уже
	// разрешённого TryApplyRemoteBuild'ом рецепта (ResolveRemoteBuildRecipe):
	// повторный ResolveRecipe гонял бы GenerateRecipe станции ещё раз на каждую
	// постройку, а его бросок молча выключал проверку (CheckBuilding(null) = «разрешено»).
	private static bool ValidateBuildSite(NetMessage msg, Company actorCompany, List<Xyz> footprintCells,
		BuildingRecipe buildRecipe)
	{
		var actorGuid = CompanyRegistry.ByGameId(actorCompany.Id)?.Guid;
		if (!RegionLicensePolicy.AreaLicensed(footprintCells, actorGuid))
		{
			MpLog.Info($"REGION-LICENSE-DENIED: build at {msg.X},{msg.Z} without license");
			MpOpContext.Reject("region_no_license");
			return false;
		}
		string depositReason = DepositRules.CheckBuilding(buildRecipe?.Building, footprintCells, actorCompany);
		if (depositReason != null)
		{
			MpLog.Info($"DEPOSIT-RULE-DENIED: {depositReason} at {msg.X},{msg.Z}");
			MpOpContext.Reject(depositReason);
			return false;
		}
		if (!FlattenTargetsAllowed(msg, actorCompany, footprintCells, buildRecipe?.Building))
		{
			return false;
		}
		return ObstaclesInsideFootprint(msg, footprintCells);
	}

	// Запас от габарита здания для клеток выравнивания: дети-пути рецепта (платформы
	// станций, куски депо) выступают за футпринт — тот же запас, что EnsureEmbeddedTracksBuilt
	// держит для рефов этих путей.
	private const int FlattenFootprintMargin = 24;

	// Клетки выравнивания BuildIntent (тройки x, целевая высота, z) — тот же класс барьера,
	// что TrackSync.FlattenTargetsAllowed для путей и TerrainSync.TerrainCellsAllowed для
	// правки рельефа: до правки массив применялся вовсе без географической проверки
	// (ValidateBuildSite смотрел только футпринт, HostPriceOfRemoteBuild лишь тарифицировал),
	// и crafted-клиент менял рельеф до 1024 клеток за сообщение в любой точке мира.
	//
	// Геометрия: легитимный продюсер (BuilderTool.Flatten) выравнивает футпринт призрака и
	// футпринты детей-путей рецепта — клетка дальше запаса от габарита = подделка; проверяются
	// ВСЕ клетки, включая no-op. Лицензия региона, чужие постройки и месторождения — только
	// по клеткам, РЕАЛЬНО меняющим рельеф (цель != текущая высота): no-op записи под стоящими
	// путями/постройками — унаследованный рельеф, отвергать их нельзя (мигрированные миры;
	// тот же инвариант, что у TrackSync.FlattenTargetsAllowed). Месторождения — правилом
	// постройки (шахта-добытчик в своей зоне легальна), не правилом пути.
	private static bool FlattenTargetsAllowed(NetMessage msg, Company actorCompany, List<Xyz> footprintCells,
		Building recipeBuilding)
	{
		var targets = msg.FlattenTargets;
		if (targets == null || targets.Length < 3)
		{
			return true;
		}
		// реплей доверяет журналу: валидация прошла до краха, геометрия с тех пор могла измениться
		if (ReplayingJournal)
		{
			return true;
		}
		// Цель по высоте — в пределах, из которых цену считает игра (BuildCapture.FlattenHeightsInRange):
		// расчёт цены идёт до изменений мира и до проверки денег, и цель порядка ±2·10⁹ из
		// сети замораживала хост на миллиардах итераций в главном потоке
		if (!BuildCapture.FlattenHeightsInRange(targets))
		{
			MpLog.Info($"BUILD-DENIED: flatten target height out of range ({targets.Length / 3} cells) at {msg.X},{msg.Z}");
			MpOpContext.Reject("terrain_height_out_of_range");
			return false;
		}
		FootprintBounds(footprintCells, out int minX, out int minZ, out int maxX, out int maxZ);
		for (int i = 0; i + 2 < targets.Length; i += 3)
		{
			int flattenX = targets[i];
			int flattenZ = targets[i + 2];
			if (flattenX < minX - FlattenFootprintMargin || flattenX > maxX + FlattenFootprintMargin
				|| flattenZ < minZ - FlattenFootprintMargin || flattenZ > maxZ + FlattenFootprintMargin)
			{
				MpLog.Info(
					$"BUILD-FLATTEN-OUTSIDE: cell {flattenX},{flattenZ} не у стройки {msg.AssetId} @ {msg.X},{msg.Z} — отклонено");
				MpOpContext.Reject("build_flatten_outside_footprint");
				return false;
			}
		}
		// только клетки с реальным изменением рельефа (см. комментарий над методом);
		// HeightAt не бросает: сбой чтения даёт сентинел int.MinValue ≠ любой цели
		var changes = new List<Xyz>();
		for (int i = 0; i + 2 < targets.Length; i += 3)
		{
			if (targets[i + 1] != WorldManagerHeightHelper.HeightAt(targets[i], targets[i + 2]))
			{
				changes.Add(new Xyz(targets[i], targets[i + 1], targets[i + 2]));
			}
		}
		if (changes.Count == 0)
		{
			return true;
		}
		var actor = CompanyRegistry.ByGameId(actorCompany.Id);
		if (!RegionLicensePolicy.AreaLicensed(changes, actor?.Guid))
		{
			MpLog.Info($"REGION-LICENSE-DENIED: build flatten without license ({changes.Count} cells) at {msg.X},{msg.Z}");
			MpOpContext.Reject("region_no_license");
			return false;
		}
		if (CompanyRegistry.IsSeparate)
		{
			for (int i = 0; i < changes.Count; i++)
			{
				if (OwnershipPolicy.ForeignBuildingCovers(changes[i].X, changes[i].Z, actor))
				{
					MpLog.Info($"OWNERSHIP-DENIED build flatten: cell under foreign footprint @ {changes[i].X},{changes[i].Z}");
					MpOpContext.Reject("terrain_foreign_support");
					return false;
				}
			}
		}
		string flattenDepositReason = DepositRules.CheckBuilding(recipeBuilding, changes, actorCompany);
		if (flattenDepositReason != null)
		{
			MpLog.Info($"DEPOSIT-RULE-DENIED: build flatten {flattenDepositReason} ({changes.Count} cells) at {msg.X},{msg.Z}");
			MpOpContext.Reject(flattenDepositReason);
			return false;
		}
		return true;
	}

	// Габарит футпринта по клеткам. Футпринты зданий прямоугольные — бокс совпадает с футпринтом;
	// пустой/неизвестный футпринт даёт вырожденный бокс, у которого не проходит ни одна клетка
	// (легитимного выравнивания без футпринта не бывает, fail-closed).
	private static void FootprintBounds(List<Xyz> footprintCells, out int minX, out int minZ, out int maxX, out int maxZ)
	{
		minX = int.MaxValue;
		minZ = int.MaxValue;
		maxX = int.MinValue;
		maxZ = int.MinValue;
		if (footprintCells == null)
		{
			return;
		}
		for (int i = 0; i < footprintCells.Count; i++)
		{
			var cell = footprintCells[i];
			minX = Math.Min(minX, cell.X);
			minZ = Math.Min(minZ, cell.Z);
			maxX = Math.Max(maxX, cell.X);
			maxZ = Math.Max(maxZ, cell.Z);
		}
	}

	// Запас от габарита стройки для препятствий сноса: габарит препятствия обязан
	// пересекаться с футпринтом с этим запасом по каждой оси.
	private const int ObstacleFootprintMargin = 1;

	// Препятствие сноса обязано лежать ПОД строящимся зданием.
	//
	// Без этой проверки BuildIntent — примитив для сноса чего угодно: msg.Obstacles целиком
	// под контролем клиента, а CanModify в coop (одна компания) пропускает любой объект
	// (OwnershipPolicy.CanModify). Единственный барьер был CanModify + ValidateRemoval,
	// то есть в coop гость одним BuildIntent сносил произвольную постройку в любой точке
	// мира. Собственная семантика игры такая же: BuilderToolHandler собирает _obstacles
	// по позиции призрака, то есть это клетки футпринта (BuilderTool_RemoveObstacles_Patch).
	//
	// Совпадение — по ГАБАРИТУ препятствия (AABB Position+Size — та же конвенция покрытия,
	// что в OwnershipPolicy.ForeignBuildingCovers/BuildingSpatialIndex), а не по origin-клетке
	// рефа: игра собирает препятствия по клеткам призрака, а реф несёт origin многоклеточного
	// объекта, и origin-only сравнение ложно отвергало препятствие, чьё тело под футпринтом,
	// а origin дальше края (легитимная перестройка падала с build_obstacle_outside_footprint).
	//
	// Запас в одну клетку: многоклеточный объект, чьё начало оказалось сразу за краем
	// футпринта, — штатная ситуация для больших зданий, и её отвергло бы зря.
	private static bool ObstaclesInsideFootprint(NetMessage msg, List<Xyz> footprintCells)
	{
		if (msg?.Obstacles == null || msg.Obstacles.Length == 0
			|| footprintCells == null || footprintCells.Count == 0)
		{
			return true;
		}
		// реплей доверяет журналу: операция прошла валидацию до краша, а повторная
		// геометрическая проверка отвергла бы запись при изменившемся футпринте
		if (ReplayingJournal)
		{
			return true;
		}
		// Футпринт прямоугольный (RemoteBuildFootprint), поэтому «футпринт ± запас» —
		// его бокс, расширенный по каждой оси: пересечение с ним габарита препятствия
		// равноценно «хотя бы одна клетка тела под стройкой». O(1) на препятствие,
		// без перебора клеток габарита — кап 256 препятствий не даёт crafted-массиву
		// ссылок на крупные здания гонять цикл по их площади.
		FootprintBounds(footprintCells, out int minX, out int minZ, out int maxX, out int maxZ);
		for (int i = 0; i < msg.Obstacles.Length; i++)
		{
			var obstacleBuilding = BuildCapture.FindByRef(msg.Obstacles[i]);
			if (obstacleBuilding == null)
			{
				continue;
			}
			var position = obstacleBuilding.Position;
			var size = obstacleBuilding.Size;
			int lastX = position.X + Math.Max(1, size.X) - 1;
			int lastZ = position.Z + Math.Max(1, size.Z) - 1;
			if (lastX < minX - ObstacleFootprintMargin || position.X > maxX + ObstacleFootprintMargin
				|| lastZ < minZ - ObstacleFootprintMargin || position.Z > maxZ + ObstacleFootprintMargin)
			{
				MpLog.Info(
					$"BUILD-OBSTACLE-OUTSIDE: {obstacleBuilding.AssetId} @ {position.X},{position.Z} "
					+ $"(габарит {Math.Max(1, size.X)}×{Math.Max(1, size.Z)}) не под футпринтом "
					+ $"стройки {msg.AssetId} @ {msg.X},{msg.Z} — отклонено");
				MpOpContext.Reject("build_obstacle_outside_footprint");
				return false;
			}
		}
		return true;
	}

	private static long CellKey(int x, int z)
	{
		return ((long)x << 32) ^ (uint)z;
	}

	// Хранилище, к которому крепится коннектор конвейера. Клиент берёт то, что привязал хост;
	// если оно ещё не приехало — применение откладывается и запрашивается досылка.
	// Иначе — уже привязанное либо соседнее. false = строить нельзя (здание убирает вызывающий).
	private static bool TryResolveConnectorStorage(NetMessage msg, ConveyorConnector connector, bool isHostApply,
		Company actorCompany, out StorageNetworkBuilding attachedStorage)
	{
		attachedStorage = null;
		var hostBoundStorage = msg.Extra?.ConnectorStorage;
		if (!isHostApply && hostBoundStorage != null)
		{
			var storageCandidate = BuildCapture.FindByRef(hostBoundStorage);
			var resolvedStorage = storageCandidate as StorageNetworkBuilding;
			if (resolvedStorage == null)
			{
				MpLog.Info(
					$"Remote build: connector storage dependency not yet received (host bound {hostBoundStorage.AssetId} @ "
						+ $"{hostBoundStorage.X},{hostBoundStorage.Z}) — deferring");
				MpOpContext.DeferApply("connector storage missing on client", new BuildingRefDto[] { hostBoundStorage },
					new DependencyRegistry.DepKind[1], new int[1]);
				RequestBuildingResync(new BuildingRefDto
				{
					AssetId = hostBoundStorage.AssetId,
					X = hostBoundStorage.X,
					Y = hostBoundStorage.Y,
					Z = hostBoundStorage.Z,
					Rotation = hostBoundStorage.Rotation
				}, "connector storage missing");
				return false;
			}
			attachedStorage = resolvedStorage;
		}
		if (attachedStorage == null)
		{
			try
			{
				attachedStorage = connector.StorageBuilding != null
					? connector.StorageBuilding
					: TrackSync.FindAdjacentStorageBuilding(connector, (Xyz?)new Xyz(msg.X, msg.Y, msg.Z));
			}
			catch (Exception storageSearchError)
			{
				MpLog.Error($"Remote build: connector storage search failed: {storageSearchError.Message}");
			}
			if (attachedStorage == null)
			{
				MpLog.Error(
					"Remote build: conveyor connector has NO adjacent storage building (game would refuse: ShouldBeAttachedToStorage), "
						+ $"refusing at {msg.X},{msg.Y},{msg.Z}");
				MpOpContext.Reject("connector_no_storage");
				return false;
			}
		}
		// Коннектор крепится только к складу, доступному актору: игра берёт первый соседний
		// склад не спрашивая владельца, и в separate гость подключал ленту к чужому складу —
		// выкачивал из него или сваливал в него груз
		if (isHostApply && !OwnershipPolicy.EnsureCanModifyBuilding(CompanyRegistry.ByGameId(actorCompany.Id), attachedStorage, "conveyor connector storage"))
		{
			return false;
		}
		return true;
	}

	// Конвейеры, к которым подключён коннектор, должны уже стоять в мире либо приехать в этом же
	// сообщении (EmbeddedTracks). Нет — применение откладывается и запрашивается досылка сегментов.
	private static bool ConnectorConveyorsPresent(NetMessage msg)
	{
		var spawnConnections = msg.Extra?.ConveyorSpawnConnections;
		if (spawnConnections == null || spawnConnections.Length == 0)
		{
			return true;
		}
		// Кап на валидационный цикл: применение ограничено 64 коннектами, а валидация
		// раньше гоняла FindByRef по каждому элементу клиентского массива без предела —
		// одно сообщение могло заморозить хост линейным поиском (M-90)
		if (spawnConnections.Length > 64)
		{
			MpLog.Info($"Remote build: {spawnConnections.Length} connector conveyors — over cap 64, rejecting");
			MpOpContext.Reject("too_many_connector_conveyors");
			return false;
		}
		var embeddedTracks = msg.Extra.EmbeddedTracks;
		foreach (var conveyorRef in spawnConnections)
		{
			if (conveyorRef == null || IsEmbeddedTrack(embeddedTracks, conveyorRef))
			{
				continue;
			}
			if (BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = conveyorRef.AssetId,
				X = conveyorRef.X,
				Y = conveyorRef.Y,
				Z = conveyorRef.Z,
				Rotation = conveyorRef.Rotation
			}) == null)
			{
				MpLog.Info(
					$"Remote build: connector conveyor dependency missing (asset {conveyorRef.AssetId} @ "
						+ $"{conveyorRef.X},{conveyorRef.Y},{conveyorRef.Z}) — deferring + requesting segments");
				RequestBuildingResync(new BuildingRefDto
				{
					AssetId = conveyorRef.AssetId,
					X = conveyorRef.X,
					Y = conveyorRef.Y,
					Z = conveyorRef.Z,
					Rotation = conveyorRef.Rotation
				}, "connector conveyor missing");
				MissingRefsOf(spawnConnections, embeddedTracks, out var refs, out var kinds, out var connections);
				MpOpContext.DeferApply("connector conveyor missing", refs, kinds, connections);
				return false;
			}
		}
		return true;
	}

	private static bool IsEmbeddedTrack(TrackSegmentDto[] embeddedTracks, TrackRefDto trackRef)
	{
		int embeddedTrackIndex = 0;
		while (embeddedTracks != null && embeddedTrackIndex < embeddedTracks.Length)
		{
			var embeddedTrack = embeddedTracks[embeddedTrackIndex];
			if (embeddedTrack != null
				&& embeddedTrack.AssetId == trackRef.AssetId
				&& embeddedTrack.X == trackRef.X
				&& embeddedTrack.Y == trackRef.Y
				&& embeddedTrack.Z == trackRef.Z)
			{
				return true;
			}
			embeddedTrackIndex++;
		}
		return false;
	}

	// Хост считает цену сам: здание + снос препятствий + выравнивание. Заявленной клиентом не верим.
	private double HostPriceOfRemoteBuild(NetMessage msg, Building newBuilding, Company actorCompany)
	{
		double totalBuildPrice = newBuilding.Price;
		if (msg.Obstacles != null)
		{
			// msg.Obstacles — массив целиком под контролем клиента. ApplyObstacles идемпотентен
			// (повторный ref пропускается по IsRemovalComplete), а цена без дедупа считала
			// один и тот же объект N раз: GetRemovePrice для СВОЕЙ компании возвращает
			// минус (возврат), и в coop, где компания одна, итог уходил в минус — CanAfford
			// при price <= 0 баланс не проверяет, а ChargeHostForRemoteBuild AddMoney(0 - price)
			// ЗАЧИСЛЯЛ гостю деньги за единственный фактический снос. Дедуп по экземпляру
			// повторяет семантику ApplyObstacles: платим ровно за то, что реально снесётся.
			var pricedObstacles = new HashSet<Building>();
			// Цена сноса в игре зависит от Company.Current (своё — возврат, чужое — полная
			// цена), а Current на хосте — компания ХОСТА: в separate-режиме снос гостем
			// СВОЕГО препятствия ценился как чужой (+полная цена вместо возврата), а
			// препятствие хоста — наоборот по возврату. Считаем от компании актора —
			// того, кто строит и платит; клиент локально считает так же.
			using (ScopedCompany.Push(actorCompany))
			{
				for (int i = 0; i < msg.Obstacles.Length; i++)
				{
					var obstacleBuilding = BuildCapture.FindByRef(msg.Obstacles[i]);
					if (obstacleBuilding != null && pricedObstacles.Add(obstacleBuilding))
					{
						double removePrice = RemoveHelper.GetRemovePrice(obstacleBuilding.Company,
							obstacleBuilding.BuildTime, obstacleBuilding.Price);
						totalBuildPrice += removePrice;
						_lastBuildObstacleCost += removePrice;
					}
				}
			}
		}
		if (msg.FlattenTargets != null)
		{
			// Одна клетка — один тариф, «платим ровно за то, что реально применится»
			// (принцип дедупа препятствий выше; игра тарифицирует выравнивание по
			// уникальным клеткам — BuilderTool.InvalidateCanFlatten). Ключ — клетка
			// (x,z) без высоты: при конфликте высот у одной клетки применится
			// ПОСЛЕДНЯЯ тройка (ApplyFlattenOnlyCore исполняет их по порядку),
			// и тариф — по ней, окончательно применяемой высоте: проход с конца,
			// ранние дубли клетки пропускаются. Без дедупа расчёт ДО применения брал
			// каждую повторную клетку кратно от исходной высоты; а first-wins
			// тарифицировал бы no-op и пропускал реальное изменение (crafted
			// [x, текущая, z, x, h2, z] менял мир на h2 бесплатно).
			var pricedCells = new HashSet<long>();
			for (int i = msg.FlattenTargets.Length / 3 * 3 - 3; i >= 0; i -= 3)
			{
				int flattenX = msg.FlattenTargets[i];
				int targetHeight = msg.FlattenTargets[i + 1];
				int flattenZ = msg.FlattenTargets[i + 2];
				if (!pricedCells.Add(CellKey(flattenX, flattenZ)))
				{
					continue;
				}
				int height = Manager<WorldManager>.Current.GetHeight(new Xz(flattenX, flattenZ), false);
				totalBuildPrice += ToolHelper.GetFlattenPrice(new Xyz(flattenX, height, flattenZ), targetHeight);
			}
		}
		return totalBuildPrice;
	}

	// Набор рефов непостроенных детей-путей рецепта фиксируется ДО их уничтожения в Drop
	// (после — уже не достать): EnsureEmbeddedTracksBuilt на стороне применения строит только
	// его, заявки сверх рецепта не покрыты ценой постройки. Набор потоковый и живёт в границах
	// одного применения — finally снимает его при любом исходе (застрявший отвергал бы
	// следующую постройку). recipeTracks — копия набора для перепривязки уже стоящих путей
	private static bool ApplyExtra(NetMessage msg, Building newBuilding, out HashSet<string> recipeTracks)
	{
		recipeTracks = null;
		BuildingExtraSync.SetExpectedEmbedded(newBuilding);
		recipeTracks = BuildingExtraSync.SnapshotExpectedEmbedded();
		try
		{
			if (!DropUnbuiltEmbeddedTrackChildren(msg, newBuilding))
			{
				return false;
			}
			BuildingExtraSync.Apply(newBuilding, msg.Extra);
			return true;
		}
		finally
		{
			BuildingExtraSync.ClearExpectedEmbedded();
		}
	}

	// Пути, приехавшие отдельными сегментами (EmbeddedTracks), уже стоят в мире: непостроенные
	// копии-дети из рецепта убираем, чтобы Extra.Apply и Build не задвоили их. false = сбой чистки
	// (операция отклонена, откат делает вызывающий): проглотить его — продолжить применение
	// с невыгруженными копиями и задвоить пути молчаливым рассинхроном (073-F2), поэтому сбой
	// фатален, как в TryReparentEmbeddedTracks ниже.
	private static bool DropUnbuiltEmbeddedTrackChildren(NetMessage msg, Building newBuilding)
	{
		if (msg.Extra?.EmbeddedTracks == null || msg.Extra.EmbeddedTracks.Length == 0)
		{
			return true;
		}
		try
		{
			for (int childIndex = newBuilding.ChildrenCount - 1; childIndex >= 0; childIndex--)
			{
				var child = newBuilding.GetChild(childIndex);
				if (child is Track && !child.IsBuilt)
				{
					child.Parent = null;
					UnityEngine.Object.Destroy(child.gameObject);
				}
			}
			return true;
		}
		catch (Exception childCleanupError)
		{
			MpLog.Error(
				$"Remote build: embedded-dedup children cleanup failed, rolling back at {msg.X},{msg.Y},{msg.Z}: {childCleanupError.Message}");
			MpOpContext.RejectApply("apply_error: embedded dedup");
			return false;
		}
	}

	private static bool SpawnConnectionsResolved(ConveyorConnector connector, TrackRefDto[] expectedSpawnConnections)
	{
		if (expectedSpawnConnections == null
			|| expectedSpawnConnections.Length == 0
			|| connector.SpawnConnections == null
			|| connector.SpawnConnections.Length != expectedSpawnConnections.Length)
		{
			return false;
		}
		for (int i = 0; i < connector.SpawnConnections.Length; i++)
		{
			if (connector.SpawnConnections[i] == null)
			{
				return false;
			}
		}
		return true;
	}

	// Уже стоящие пути из EmbeddedTracks без родителя становятся детьми нового здания —
	// только путь на позиции пути рецепта (BuildingExtraSync.CanAdoptEmbedded).
	// false = сбой (операция отклонена, откат делает вызывающий).
	private static bool TryReparentEmbeddedTracks(NetMessage msg, Building newBuilding, HashSet<string> recipeTracks)
	{
		if (msg.Extra?.EmbeddedTracks == null || msg.Extra.EmbeddedTracks.Length == 0)
		{
			return true;
		}
		try
		{
			var orphans = AdoptableOrphans(msg, newBuilding, recipeTracks);
			if (orphans == null)
			{
				MpOpContext.RejectApply("apply_error: embedded reparent");
				return false;
			}
			for (int i = 0; i < orphans.Count; i++)
			{
				orphans[i].Parent = newBuilding;
			}
			return true;
		}
		catch (Exception reparentError)
		{
			MpLog.Error($"Remote build: embedded re-parenting failed, rolling back at {msg.X},{msg.Y},{msg.Z}: {reparentError.Message}");
			MpOpContext.RejectApply("apply_error: embedded reparent");
			return false;
		}
	}

	// Стоящие без родителя пути заявки, которые можно сделать детьми, — или null, если
	// такая заявка не допускается. Отказ приходит до первой перепривязки: раньше он
	// случался внутри цикла, и откат сносил уже привязанные куски вместе со зданием
	private static List<Building> AdoptableOrphans(NetMessage msg, Building newBuilding, HashSet<string> recipeTracks)
	{
		var orphans = new List<Building>();
		if (recipeTracks == null)
		{
			// набор рецепта не построился: пути остаются без родителя, постройку не отказываем
			MpLog.Error($"Remote build: recipe track set unavailable — standing pieces are not reparented at {msg.X},{msg.Y},{msg.Z}");
			return orphans;
		}
		var embedded = msg.Extra.EmbeddedTracks;
		Building[] found = BuildCapture.FindByRefs(EmbeddedRefsOf(embedded));
		for (int i = 0; i < found.Length; i++)
		{
			var orphan = found[i];
			if (orphan == null || orphan.Parent != null)
			{
				continue;
			}
			if (!BuildingExtraSync.CanAdoptEmbedded(newBuilding, embedded[i], orphan, recipeTracks))
			{
				MpLog.Error(
					$"Remote build: standing piece is not a piece of the recipe @{embedded[i].X},{embedded[i].Y},{embedded[i].Z}, rejecting {msg.X},{msg.Y},{msg.Z}");
				return null;
			}
			orphans.Add(orphan);
		}
		return orphans;
	}

	// ссылки путей заявки в виде ссылок построек (все одним батчем — без поиска мира на каждый)
	private static BuildingRefDto[] EmbeddedRefsOf(TrackSegmentDto[] embedded)
	{
		var references = new BuildingRefDto[embedded.Length];
		for (int i = 0; i < embedded.Length; i++)
		{
			if (embedded[i] != null)
			{
				references[i] = new BuildingRefDto
				{
					AssetId = embedded[i].AssetId,
					X = embedded[i].X,
					Y = embedded[i].Y,
					Z = embedded[i].Z,
					Rotation = embedded[i].Rotation
				};
			}
		}
		return references;
	}

	private static Company CompanyOfActorOrFallback(byte dtoCompanyId)
	{
		try
		{
			var actor = MpOpContext.ActorCompany();
			if (actor != null)
			{
				var registeredCompany = CompanyRegistry.GameCompany(actor);
				if (registeredCompany != null)
				{
					return registeredCompany;
				}
			}
			// Краш-реплей без доверенного актора из заголовка журнала — fail-closed:
			// CompanyId/Vehicle.CompanyId из клиентского JSON плательщика не называют.
			if (ReplayingJournal)
			{
				return null;
			}
			// separate — fail-closed: актор неизвестен, компании не будет. История
			// (FIX_LOG): фолбэк на Company.Current превращал все проверки val==null
			// выше по потоку в мёртвые, а доверие dtoCompanyId вне реплея брало
			// компанию из сообщения клиента. Отдельного реплейного фолбэка на
			// Resolve(dtoCompanyId) больше нет: реплей берёт компанию только из заголовка.
			if (CompanyRegistry.IsSeparate)
			{
				return null;
			}
			return CompanyResolver.Resolve(dtoCompanyId) ?? Company.Current;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.CompanyOfActorOrFallback", swallowed);
			return null;
		}
	}

	// Компания чужой постройки на клиенте. В separate-режиме фолбэк на Company.Current
	// приписывал локальной компании постройку компании, созданной уже ПОСЛЕ захода клиента
	// (новые компании регистрируются только в CompanyManager хоста, CompanyAssignment
	// приходит лишь заходящему пиру) — рассинхрон владения. Хостовой путь выше fail-closed,
	// клиентский обязан быть таким же; в coop (одна компания) фолбэк безвреден.
	private static Company ClientCompanyOfRemoteBuild(byte dtoCompanyId)
	{
		if (CompanyRegistry.IsSeparate)
		{
			return CompanyResolver.Resolve(dtoCompanyId);
		}
		return CompanyResolver.Resolve(dtoCompanyId) ?? Company.Current;
	}

	private static void ChargeHostForRemoteBuild(Company company, Building building, double exactPrice = 0.0)
	{
		if (!HostApplySide || building == null)
		{
			return;
		}
		try
		{
			double chargeAmount = (double.IsNaN(exactPrice) || double.IsInfinity(exactPrice)) ? building.Price : exactPrice;
			if (chargeAmount != 0.0)
			{
				long eventId = ((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq;
				string companyGuid = CompanyRegistry.ByGameId(company.Id)?.Guid;
				if (!EconomyRouter.Post(eventId, companyGuid, EconomyRouter.Category.Build, 0.0 - chargeAmount, "build opseq"))
				{
					MpLog.Info($"LEDGER dup suppressed: build charge opseq={eventId}");
					return;
				}
				MutationJournal.NoteMoney(chargeAmount, company.Id);
				company.AddMoney(0.0 - chargeAmount, BudgetItem.Buildings, false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChargeHostForRemoteBuild failed: {ex.Message}");
		}
	}

	private static Building ResolveBuildingRefMsg(NetMessage msg)
	{
		if (msg == null)
		{
			return null;
		}
		return BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = msg.AssetId,
			X = msg.X,
			Y = msg.Y,
			Z = msg.Z,
			Rotation = msg.Rotation
		});
	}

	// Lookup предмета по числовому AssetId для cargo/demand-интентов из
	// ModEntry.Intents (фильтры конвейеров, склады, фондирование городов) —
	// build-путь этого файла его не зовёт. Тот же игровой словарь _assets
	// (O(1), без List-аллокации на вызов), что и в копиях StatsSync /
	// WorldStateSync; TryGet развязывает и легаси-id (RegisterBinding);
	// по отсутствующему id — null, прежний контракт.
	private static Item FindItemById(int assetId)
	{
		try
		{
			return Manager<AssetLibrary>.Current.TryGet<Item>(assetId, out var item) ? item : null;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.FindItemById failed: {ex.Message}");
		}
		return null;
	}

	// В краш-реплее цена не проверяется: операция уже прошла проверку до краха,
	// а баланс сейва старее заработанного после него дохода
	private static bool CanAfford(Company company, double price)
	{
		if (!BalanceChecked || company == null || price <= 0.0)
		{
			return true;
		}
		return company.Money >= price;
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

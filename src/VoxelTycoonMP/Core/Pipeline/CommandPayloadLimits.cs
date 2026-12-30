using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Потолки массивов в командах гостя: длину задаёт отправитель, а каждая ссылка — работа
/// хоста. Проверяются воротами хоста (ModEntry.HostCommandAdmitted) до обработчика.</summary>
internal static class CommandPayloadLimits
{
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
}

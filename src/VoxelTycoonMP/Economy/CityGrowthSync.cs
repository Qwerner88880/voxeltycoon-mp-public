using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Electricity;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Рост городов: хост рассылает построенные городом здания и дороги, клиент строит то же самое.
public static class CityGrowthSync
{
	public static bool SuppressRestore;

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		// (road, момент добавления): дедлайн считается от добавления КОНКРЕТНОЙ дороги,
		// иначе дорога, добавленная в t=4,9с, дропалась в t=5,1с по чужой метке
		internal readonly List<(Road road, float since)> PendingRoads = new();

		// номер города хоста -> (building, момент добавления), старые первыми: привязка, не нашедшая город в карте
		// (и здание из CityBuildingBuilt, и дорога из CityTrackBuilt). Оба идут полосой World и могут
		// обогнать CitySync-батч с координатами нового города (полоса Bulk, порядок между полосами
		// не гарантируется) — дожидаемся Learn на ретрае
		internal readonly Dictionary<int, List<(Building building, float since)>> PendingCityBindings = new();
	}

	private static readonly SessionData<State> Session = new();

	public static void Reset()
	{
		Session.Reset();
	}

	public static void OnBuildingBuilt(Building building)
	{
		// куски путей, поставленные перестройщиком игры (заглушки/повороты после сноса) — запасной путь рассылки
		VoxelTycoonMP.Patches.TrackRebuildSync.OnTrackBuilt(building);
		if (SuppressRestore)
		{
			return;
		}
		try
		{
			var net = ModEntry.Net;
			if (net == null
				|| !net.IsActive
				|| !net.IsHost
				|| !net.HasAudience()
				|| building == null
				|| building.Company != null
				|| building.City == null && building is not Plant && building is not Pole)
			{
				return;
			}
			if (RegionOpening.Active)
			{
				RegionOpening.NoteBuilt(building);
				return;
			}
			var road = building as Road;
			if (road != null)
			{
				// IsBuilt — сигнал «дорога реально стоит», а не «позиция ещё не присвоена»
				// (образец — TrackRebuildSync.FlushEventPending): (0,0,0) — валидная мировая
				// координата, раньше такие дороги дропались по таймауту навсегда
				if (road.Position.X != 0 || road.Position.Y != 0 || road.Position.Z != 0 || road.IsBuilt)
				{
					SendCityTrack(road, building.City?.Id ?? 0);
				}
				else
				{
					bool alreadyPending = false;
					for (int pendingIndex = 0; pendingIndex < Session.Current.PendingRoads.Count; pendingIndex++)
					{
						if (Session.Current.PendingRoads[pendingIndex].road == road)
						{
							alreadyPending = true;
							break;
						}
					}
					if (!alreadyPending)
					{
						Session.Current.PendingRoads.Add((road, Time.unscaledTime));
					}
				}
			}
			else
			{
				// постройки НЕ-дороги получают позицию при Build явно: origin-фильтр молча
				// съедал реальные здания в (0,0,0), не имея оправдания «позиция не готова»
				net.Broadcast(MpJson.Serialize(MessageOf(building)));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CityGrowthSync.OnBuildingBuilt failed: {ex.Message}");
		}
	}

	/// <summary>Сообщение гостям о постройке города.</summary>
	internal static NetMessage MessageOf(Building building)
	{
		if (building is Road road)
		{
			return TrackMessageOf(road, road.City?.Id ?? 0);
		}
		return new NetMessage
		{
			Type = MsgType.CityBuildingBuilt,
			AssetId = building.AssetId,
			X = building.Position.X,
			Y = building.Position.Y,
			Z = building.Position.Z,
			Rotation = (int)building.Rotation,
			CityId = building.City?.Id ?? 0
		};
	}

	public static void Tick()
	{
		if (Session.Current.PendingRoads.Count == 0)
		{
			return;
		}
		for (int index = Session.Current.PendingRoads.Count - 1; index >= 0; index--)
		{
			var road = Session.Current.PendingRoads[index].road;
			bool timedOut = Time.unscaledTime - Session.Current.PendingRoads[index].since > 5f;
			bool resolved = false;
			try
			{
				if (road == null || road.IsDestroyed)
				{
					resolved = true;
				}
				else if (road.Position.X != 0 || road.Position.Y != 0 || road.Position.Z != 0 || road.IsBuilt)
				{
					// IsBuilt: дорога стоит в origin — это её настоящая позиция, отправляем
					SendCityTrack(road, road.City?.Id ?? 0);
					resolved = true;
				}
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("CityGrowthSync.Tick", swallowed);
				resolved = true;
			}
			if (resolved || timedOut)
			{
				if (timedOut && !resolved)
				{
					MpLog.Info($"CityTrack: дорога без позиции дольше 5с — дроп (asset {(road != null ? road.AssetId.ToString() : "?")})");
				}
				Session.Current.PendingRoads.RemoveAt(index);
			}
		}
	}

	private static void SendCityTrack(Road road, int cityId)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || road == null)
		{
			return;
		}
		net.Broadcast(MpJson.Serialize(TrackMessageOf(road, cityId)));
	}

	private static NetMessage TrackMessageOf(Road road, int cityId)
	{
		bool[] flipped = null;
		try
		{
			if (road.PathCount > 0)
			{
				flipped = new bool[road.PathCount];
				for (int i = 0; i < flipped.Length; i++)
				{
					flipped[i] = road.GetPath(i).IsFlipped;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.WorldFault("CityGrowthSync.TrackMessageOf", ex);
		}
		return new NetMessage
		{
			Type = MsgType.CityTrackBuilt,
			CityId = cityId,
			CityTrack = new TrackSegmentDto
			{
				AssetId = road.AssetId,
				X = road.Position.X,
				Y = road.Position.Y,
				Z = road.Position.Z,
				Rotation = (int)road.Rotation,
				TrackType = (int)road.Type,
				WithEmbankment = road.WithEmbankment,
				Flipped = flipped
			}
		};
	}

	public static void ApplyCityBuilding(NetMessage msg)
	{
		Building building = null;
		try
		{
			// каждое входящее сообщение роста — заодно насос отложенных привязок города:
			// дедуп-выход ниже не должен глушить ретрай зданий, ждущих карту
			RetryPendingCityBindings();
			if (BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = msg.AssetId,
				X = msg.X,
				Y = msg.Y,
				Z = msg.Z,
				Rotation = msg.Rotation
			}) != null)
			{
				return;
			}
			if (LazyManager<BuildingRecipeManager>.Current.TryGet(msg.AssetId, out var recipe))
			{
				building = recipe.Instantiate();
			}
			else
			{
				try
				{
					building = UnityEngine.Object.Instantiate(LazyManager<BuildingManager>.Current.GetRotatedAsset<Building>(msg.AssetId,
						(BuildingRotation)msg.Rotation));
				}
				catch (Exception ex)
				{
					// клиент: ассет здания города не разрешён — здание пропускается, ресинк построек доставит
					MpLog.WorldFault("CityGrowthSync.ApplyCityBuilding: asset resolve", ex);
					return;
				}
			}
			building.SetRotation((BuildingRotation)msg.Rotation);
			if (msg.CityId != 0)
			{
				BindCity(building, msg.CityId);
			}
			// LiveTest-диагностика: население города до постройки — пересчёт делает игра внутри Build
			// (City.Capture -> OnBuildingCollectionChanged), поэтому «до» берём до, а «после» — после
			int popBefore = TracePopulation(msg.CityId);
			// Build расчищает место (деревья, мусор) через Building.Remove: без подавления эти удаления копились
			// в PendingRemovals клиента и уходили хосту «сносом» на десятки тысяч объектов (хост зависал)
			bool suppressSend = DemolitionSync.SuppressSend;
			DemolitionSync.SuppressSend = true;
			try
			{
				if (building is not Plant && building is not Pole)
				{
					LevelGround(new Xyz(msg.X, msg.Y, msg.Z), building.Size);
				}
				building.Build(new Xyz(msg.X, msg.Y, msg.Z), null);
			}
			finally
			{
				DemolitionSync.SuppressSend = suppressSend;
			}
			TraceBuilt(msg, popBefore);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyCityBuilding failed: {ex.Message}");
			// исключение после Instantiate оставляло осиротевшее полупостроенное здание
			// на клиенте навсегда (образец отката — buildingToRollback в RemoteBuild)
			try
			{
				if (building != null && !building.IsDestroyed)
				{
					building.Remove(true);
				}
			}
			catch (Exception rollbackError)
			{
				MpLog.Error($"ApplyCityBuilding rollback failed: {rollbackError.Message}");
			}
		}
	}

	// Город перед стройкой ровняет под ней землю (CityRoadSpawner, CityBuildingSpawner), а постройка
	// приходит гостю без рельефа: клетки не на той высоте оставались у него прежними. Место, где игра
	// ровнять не дала бы (под клеткой стоит другая постройка), не трогаем
	private static void LevelGround(Xyz position, Xyz size)
	{
		if (LiveTest.Active)
		{
			MpLog.Info($"CITY-LEVEL: @{position.X},{position.Y},{position.Z} size={size.X}x{size.Z}");
		}
		if (!FlattenHelper.CanFlatten(position, size))
		{
			MpLog.Dbg($"CityGrowth: землю под постройкой @{position.X},{position.Y},{position.Z} не выровнять — место занято");
			return;
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			FlattenHelper.Flatten(position, size);
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
	}

	// Привязка города: карта может ещё не знать номер города хоста (CityBuildingBuilt/CityTrackBuilt
	// обгоняет CitySync-батч с координатами). Раньше SetCityForSync в этом случае молча бросал
	// привязку — постройка навсегда оставалась без города; теперь запоминаем и перепривязываем
	// на первом же ретрае: входящем сообщении роста или CitySync-батче, выучившем номер (RetryPendingCityBindings).
	private static void BindCity(Building building, int cityId)
	{
		if (CityIdMap.Find(cityId) != null)
		{
			BuildingExtraSync.SetCityForSync(building, cityId);
			return;
		}
		MpLog.Dbg($"CityGrowth: город {cityId} ещё не в карте — привязка отложена (asset {building.AssetId})");
		if (!Session.Current.PendingCityBindings.TryGetValue(cityId, out var waiting))
		{
			Session.Current.PendingCityBindings[cityId] = waiting = new List<(Building building, float since)>();
		}
		waiting.Add((building, Time.unscaledTime));
	}

	// Клиент: перепривязать здания, ждущие город в карте; сбой одного не роняет остальные. Дёргают входящие
	// сообщения роста (ApplyCityBuilding/ApplyCityTrack) и CitySync.ApplyBatch сразу после Learn — сам момент,
	// когда карта выучивает номер. Карта учит города батчами CitySync (каждые 5с), поэтому дедлайн 60с —
	// несколько периодов батча. Открытие региона присылает тысячи построек раньше их городов: на каждое
	// сообщение проверяются города, а не все ждущие постройки.
	internal static void RetryPendingCityBindings()
	{
		if (Session.Current.PendingCityBindings.Count == 0)
		{
			return;
		}
		List<int> finished = null;
		foreach (var pair in Session.Current.PendingCityBindings)
		{
			if (CityIdMap.Find(pair.Key) != null)
			{
				foreach (var pending in pair.Value)
				{
					BindPending(pending.building, pair.Key);
				}
				pair.Value.Clear();
			}
			else
			{
				DropExpired(pair.Key, pair.Value);
			}
			if (pair.Value.Count == 0)
			{
				(finished ??= new List<int>()).Add(pair.Key);
			}
		}
		if (finished != null)
		{
			foreach (int cityId in finished)
			{
				Session.Current.PendingCityBindings.Remove(cityId);
			}
		}
	}

	private static void BindPending(Building building, int cityId)
	{
		try
		{
			if (building != null && !building.IsDestroyed)
			{
				BuildingExtraSync.SetCityForSync(building, cityId);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("CityGrowthSync.BindPending", swallowed);
		}
	}

	private static void DropExpired(int cityId, List<(Building building, float since)> waiting)
	{
		int expired = 0;
		while (expired < waiting.Count && Time.unscaledTime - waiting[expired].since > 60f)
		{
			expired++;
		}
		if (expired > 0)
		{
			waiting.RemoveRange(0, expired);
			MpLog.Info($"CityGrowth: город {cityId} не появился в карте за 60с — привязка сброшена (построек {expired})");
		}
	}

	public static void ApplyCityTrack(NetMessage msg)
	{
		try
		{
			if (msg.CityTrack == null)
			{
				return;
			}
			// насос отложенных привязок — симметрично ApplyCityBuilding: каждое входящее
			// сообщение роста ретраит ждущих карту (новый район начинается с дорог —
			// следующего CityBuildingBuilt можно не дождаться за дедлайн 60с)
			RetryPendingCityBindings();
			// @ (0,0,0) больше не отсеивается: хост отправляет origin-дороги только
			// по IsBuilt (реально стоящие), мусорных CityTrack @0,0,0 больше не бывает
			var trackMessage = new NetMessage
			{
				Type = MsgType.TrackBuildConfirmed,
				TrackKind = TrackKind.Road,
				TrackSegments = new TrackSegmentDto[] { msg.CityTrack }
			};
			// размер зависит от вида куска (перекрёсток 3x3), по одному номеру ассета его не узнать
			var asset = LazyManager<RoadManager>.Current.GetAsset(msg.CityTrack.AssetId,
				(BuildingRotation)msg.CityTrack.Rotation, (RoadType)msg.CityTrack.TrackType, msg.CityTrack.WithEmbankment);
			LevelGround(new Xyz(msg.CityTrack.X, msg.CityTrack.Y, msg.CityTrack.Z), asset.Size);
			TrackSync.Apply(trackMessage, null);
			if (msg.CityId != 0)
			{
				var building = BuildCapture.FindByRef(new BuildingRefDto
				{
					AssetId = msg.CityTrack.AssetId,
					X = msg.CityTrack.X,
					Y = msg.CityTrack.Y,
					Z = msg.CityTrack.Z,
					Rotation = msg.CityTrack.Rotation
				});
				if (building != null)
				{
					// BindCity, а не SetCityForSync: дорога, построенная до Learn, ждала бы город
					// вечно (SetCityForSync молча бросает привязку) — откладываем, как здания
					BindCity(building, msg.CityId);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyCityTrack failed: {ex.Message}");
		}
	}

	// LiveTest-диагностика: население города по его номеру хоста; -1 — диагностика выключена
	// или города нет в карте (тогда «до/после» не интерпретируется)
	private static int TracePopulation(int hostCityId)
	{
		if (!LiveTest.Active)
		{
			return -1;
		}
		var city = CityIdMap.Find(hostCityId);
		return city != null ? city.Population : -1;
	}

	// LiveTest-диагностика: пересчёт населения города постройкой, построенной гостом (LIVETEST_PLAN, пункт 12)
	private static void TraceBuilt(NetMessage msg, int popBefore)
	{
		if (LiveTest.Active)
		{
			MpLog.Info($"CITY-BUILD-POP: city={msg.CityId} pop={popBefore}->{TracePopulation(msg.CityId)} asset={msg.AssetId}");
		}
	}
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Ядро: Reset, интервалы/лимиты, reflection-поля, поиск вагонов, санитайзеры скорости/резолв соединений.
public partial class VehicleSync
{
	/// <summary>Сброс между сессиями: словари и ссылки не переживают выгрузку мира
	/// (аналог Reset() соседних синк-классов; зовётся из ModEntry.Deinitialize).</summary>
	public void Reset()
	{
		_fleetMisses.Clear();
		_resyncRequestedAt.Clear();
		_pendingDepotMembership.Clear();
		// статик между сессиями: без сброса жалоба на тот же id в новом мире
		// молча подавлялась
		_complained.Clear();
		// статик между сессиями: транзитный сбой AllVehicles() не должен
		// отключать флит в следующих мирах; реальный отказ реестра
		// поднимет флаг повторно первым же вызовом (одним свежим Error-логом)
		AllVehiclesBroken = false;
		_lastPositionSend = 0f;
		_lastFleetSend = 0f;
		_fleetHurried = false;
		_lastMissCheck = 0f;
		try
		{
			// _lastAcceptedSeq не переживает смену сессии — иначе клиент
			// отбрасывает все пакеты нового хоста как устаревшие (позиции заморожены)
			Positions.ResetClientState(null);
		}
		catch (Exception exPos)
		{
			MpLog.Dbg($"VehicleSync.Reset positions failed: {exPos.Message}");
		}
	}

	private const float FleetIntervalSeconds = 8f;

	private const float HurriedFleetSeconds = 0.25f;

	private const int FleetMissLimit = 3;

	private float _lastPositionSend;

	private float _lastFleetSend;

	private bool _fleetHurried;

	private float _lastMissCheck;

	private readonly Dictionary<int, int> _fleetMisses = new();

	private readonly Dictionary<int, float> _resyncRequestedAt = new();

	// membership депо, пришедшее раньше завершения отложенного спавна (M-84):
	// применяется сразу после успешного SpawnFresh
	private readonly Dictionary<int, NetMessage> _pendingDepotMembership = new();

	private const float ResyncRequestCooldownSeconds = 10f;

	private static readonly HashSet<int> _complained = new();

	private static readonly FieldInfo TrackUnitsField = typeof(TrackUnitManager).GetField("_trackUnits",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo LastIdField = typeof(TrackUnitManager).GetField("_lastId",
		BindingFlags.Instance | BindingFlags.NonPublic);

	public readonly VehiclePositionStream Positions = new();

	/// <summary>Reflection по реестру юнитов недоступен или перечисление бросило
	/// исключение (обновление игры?): AllVehicles() дальше возвращает пустой
	/// или частичный список НЕ как факт «это весь парк» — такой флит нельзя
	/// рассылать как авторитетный: клиенты после трёх сверок удалили бы
	/// «пропавшие» машины (M-85).</summary>
	public static bool AllVehiclesBroken { get; private set; }

	public static List<Vehicle> AllVehicles()
	{
		var vehicles = new List<Vehicle>();
		try
		{
			if (TrackUnitsField?.GetValue(LazyManager<TrackUnitManager>.Current) is IDictionary units)
			{
				foreach (object unit in units.Values)
				{
					var vehicle = unit as Vehicle;
					if (vehicle != null)
					{
						vehicles.Add(vehicle);
					}
				}
			}
			else
			{
				// прежде эта ветка проходила молча: пустой список становился
				// «авторитетным» флитом и тихо убивал синхронизацию машин
				if (!AllVehiclesBroken)
				{
					MpLog.Error(
						"VehicleSync: реестр юнитов недоступен (reflection _trackUnits пуст — обновление игры?) — синхронизация машин отключена");
				}
				AllVehiclesBroken = true;
			}
		}
		catch (Exception ex)
		{
			// исключение посреди перечисления даёт ЧАСТИЧНЫЙ список: без флага
			// SendFleet рассылал бы его как авторитетный флит, и клиенты после
			// трёх сверок удалили бы «пропавшие» машины (M-85, catch-ветка).
			// Жалоба однократна: перечисление повторяется каждые 0.25 с
			if (!AllVehiclesBroken)
			{
				MpLog.Error($"AllVehicles failed: {ex.Message} — рассылка флита отключена");
			}
			AllVehiclesBroken = true;
		}
		return vehicles;
	}

	public static void EnsureIdAbove(int id)
	{
		try
		{
			object manager = LazyManager<TrackUnitManager>.Current;
			if (LastIdField?.GetValue(manager) is int lastId && id > lastId)
			{
				LastIdField.SetValue(manager, id);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"EnsureIdAbove failed: {ex.Message}");
		}
	}

	/// <summary>Краш-реплей: машина получает тот номер, под которым её знают остальные записи журнала.
	/// Окна покупки и правки тоже занимают номера, но в журнал не попадают, и без этого маршрут одной
	/// машины доставался другой.</summary>
	internal static Vehicle CreateWithId(VehicleDepot depot, int id)
	{
		object manager = LazyManager<TrackUnitManager>.Current;
		if (id <= 0 || VehicleDrafts.IsGuestDraft(id) || LastIdField?.GetValue(manager) is not int lastId
			|| TrackUnitsField?.GetValue(manager) is not IDictionary units || units.Contains(id))
		{
			MpLog.Error($"OPJOURNAL REPLAY: vehicle number {id} is not available, a new one is given");
			return depot.CreateVehicle();
		}
		LastIdField.SetValue(manager, id - 1);
		try
		{
			return depot.CreateVehicle();
		}
		finally
		{
			EnsureIdAbove(lastId);
		}
	}

	public static Vehicle FindByIdSafe(int id)
	{
		return FindVehicle(id);
	}

	private static Vehicle FindVehicle(int id)
	{
		try
		{
			var trackUnit = LazyManager<TrackUnitManager>.Current.FindById(id);
			return trackUnit as Vehicle;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.FindVehicle", swallowed);
			return null;
		}
	}

	public static float SanitizeVelocityPublic(float v)
	{
		return SanitizeVelocity(v);
	}

	// Множитель «мировая скорость → внутренняя»: обратная величина игрового
	// ScaleDistance (distance / 5f), WorldVelocity = Velocity / 5
	// (game_full/VoxelTycoon.Tracks/Vehicle.cs:1693–1696 и :432). Смена масштаба
	// игрой молча разъедет скорость клиента — сверять при обновлении игры
	private const float WorldVelocityScaleFactor = 5f;

	public static void SetVelocityPublic(Vehicle vehicle, float worldVelocity)
	{
		SetVehicleVelocity(vehicle, worldVelocity * WorldVelocityScaleFactor);
	}

	public static TrackConnection ResolveConnectionPublic(TrackRefDto connectionRef)
	{
		return ResolveConnection(connectionRef);
	}

	public static Vehicle FindVehiclePublic(int id)
	{
		return FindVehicle(id);
	}

	public static void ComplainOncePublic(int vehicleId, string message)
	{
		ComplainOnce(vehicleId, message);
	}

	// Защитный потолок мировой скорости из сети (м/с ≈ 144 км/ч). Превышение клампится,
	// а не обнуляется: хост шлёт WorldVelocity без верхнего предела, и легально быстрый
	// поезд получал бы 0 в каждом кадровом пакете
	private const float MaxSanitizedVelocity = 40f;

	private static float SanitizeVelocity(float v)
	{
		if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f)
		{
			if (float.IsNaN(v) || float.IsInfinity(v))
			{
				MpLog.Error("SanitizeVelocity: garbage velocity from network, clamped to 0");
			}
			return 0f;
		}
		return v > MaxSanitizedVelocity ? MaxSanitizedVelocity : v;
	}

	private static TrackConnection ResolveConnection(TrackRefDto connectionRef)
	{
		if (connectionRef == null)
		{
			return null;
		}
		var building = BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = connectionRef.AssetId,
			X = connectionRef.X,
			Y = connectionRef.Y,
			Z = connectionRef.Z,
			Rotation = connectionRef.Rotation,
			Shape = connectionRef.Shape
		});
		var track = building as Track;
		if (track == null)
		{
			return null;
		}
		try
		{
			var connection = track.GetConnection(connectionRef.ConnectionIndex);
			return TrackSync.IsSaneConnection(connection) ? connection : null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.ResolveConnection", swallowed);
			return null;
		}
	}

	private static void ComplainOnce(int vehicleId, string message)
	{
		if (_complained.Add(vehicleId))
		{
			MpLog.Error($"Vehicle {vehicleId}: {message}");
		}
	}
}

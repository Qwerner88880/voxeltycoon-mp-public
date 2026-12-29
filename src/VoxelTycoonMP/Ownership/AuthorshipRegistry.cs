using System;
using System.Collections.Generic;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Реестр авторства объектов.
/// Ключ объекта = AssetId:X,Y,Z:Rotation (совпадает с идентификацией BuildingRefDto —
/// переживает перезагрузку мира, т.к. координаты неизменны). Значение = PlayerGuid автора
/// (стабильная личность из MpSettings). Хост пишет авторство при подтверждении постройки;
/// сохраняется с миром (MpMeta); объекты без автора в личном режиме запрещены кроме хоста,
/// хост может назначить автора или сделать объект общим (PlayerGuid="" → общий).</summary>
public static class AuthorshipRegistry
{
	public sealed class AuthorRecord
	{
		public string ObjectKey;

		public string AuthorGuid;

		public long AtUtcTicks;
	}

	private static readonly object _gate = new();

	private sealed class State
	{
		public Dictionary<string, AuthorRecord> ByKey = new();

		// ключи, изменённые с последней рассылки клиентам (AuthorshipSync): рассылаем дельту,
		// а не весь реестр после каждой постройки
		public readonly HashSet<string> Dirty = new();
	}

	private static readonly WorldData<State> World = new(_gate);

	public static readonly string PublicAuthor = "";

	public static int Count
	{
		get
		{
			lock (_gate)
			{
				return World.Current.ByKey.Count;
			}
		}
	}

	/// <summary>Хост: зафиксировать автора объекта (при подтверждении постройки).
	/// Пустой автор не записывается — «общий» ставится только явным SetAuthor.</summary>
	public static void Record(Building building, string authorGuid)
	{
		if (building == null || string.IsNullOrEmpty(authorGuid))
		{
			return;
		}
		// запись и пометка «грязно» — в единой точке SetAuthor (исключения глотает она)
		SetAuthor(building, authorGuid);
	}

	/// <summary>Автор объекта: PlayerGuid, "" = общий, null = неизвестен (не в реестре).</summary>
	public static string AuthorOf(Building building)
	{
		string key = KeyOf(building);
		if (string.IsNullOrEmpty(key))
		{
			return null;
		}
		return AuthorOfKey(key);
	}

	// ── Авторство вагонов ──────────────────────────
	// Ключ "veh:<id>": id хоста монотонный и не переиспользуется (EnsureIdAbove),
	// поэтому для машин он стабилен в пределах мира — личный режим теперь работает
	// и для составов. Записывается при покупке (актор), забывается при продаже.

	private static readonly string VehicleKeyPrefix = "veh:";

	public static void RecordVehicle(int vehicleId, string authorGuid)
	{
		try
		{
			if (vehicleId == 0 || string.IsNullOrEmpty(authorGuid))
			{
				return;
			}
			lock (_gate)
			{
				World.Current.ByKey[VehicleKeyPrefix + vehicleId] = new AuthorRecord
				{
					ObjectKey = VehicleKeyPrefix + vehicleId,
					AuthorGuid = authorGuid,
					AtUtcTicks = DateTime.UtcNow.Ticks
				};
				World.Current.Dirty.Add(VehicleKeyPrefix + vehicleId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorshipRegistry.RecordVehicle: {ex.Message}");
		}
	}

	public static string AuthorOfVehicle(int vehicleId)
	{
		return AuthorOfKey(VehicleKeyPrefix + vehicleId);
	}

	public static void ForgetVehicle(int vehicleId)
	{
		try
		{
			lock (_gate)
			{
				World.Current.ByKey.Remove(VehicleKeyPrefix + vehicleId);
				World.Current.Dirty.Add(VehicleKeyPrefix + vehicleId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorshipRegistry.ForgetVehicle: {ex.Message}");
		}
	}

	public static string AuthorOfKey(string key)
	{
		lock (_gate)
		{
			return World.Current.ByKey.TryGetValue(key, out var record) ? record.AuthorGuid : null;
		}
	}

	/// <summary>Хост: установить запись авторства (null или "" = общий объект).
	/// Единая точка записи для зданий: сюда замкнут Record (подтверждение постройки),
	/// сюда же подключается явный инструмент хоста «назначить автора/сделать общим».</summary>
	public static void SetAuthor(Building building, string authorGuid)
	{
		try
		{
			string key = KeyOf(building);
			if (string.IsNullOrEmpty(key))
			{
				return;
			}
			lock (_gate)
			{
				// пустой автор (null или "") = общий объект (PublicAuthor и есть "")
				World.Current.ByKey[key] = new AuthorRecord
				{
					ObjectKey = key,
					AuthorGuid = authorGuid ?? PublicAuthor,
					AtUtcTicks = DateTime.UtcNow.Ticks
				};
				World.Current.Dirty.Add(key);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorshipRegistry.SetAuthor: {ex.Message}");
		}
	}

	/// <summary>Хост: удалить запись снесённого здания (DemolitionSync.OnBuildingRemoved) —
	/// не даёт реестру расти бесконечно в длинных сессиях, а надгробие в дельте чистит
	/// зеркала клиентов. Записи не было — надгробие не нужно: снос не входившего в реестр
	/// объекта (замена городских зданий) не должен шуметь в дельте.</summary>
	public static void Forget(Building building)
	{
		try
		{
			string key = KeyOf(building);
			if (!string.IsNullOrEmpty(key))
			{
				lock (_gate)
				{
					if (World.Current.ByKey.Remove(key))
					{
						World.Current.Dirty.Add(key);
					}
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("AuthorshipRegistry.Forget", swallowed);
		}
	}

	/// <summary>Хост: накопленные изменения для рассылки. Удалённый ключ — запись с
	/// AuthorGuid == null (надгробие).</summary>
	public static List<AuthorRecord> TakeDirtyDelta()
	{
		var delta = new List<AuthorRecord>();
		lock (_gate)
		{
			foreach (string key in World.Current.Dirty)
			{
				delta.Add(World.Current.ByKey.TryGetValue(key, out var record)
					? new AuthorRecord { ObjectKey = key, AuthorGuid = record.AuthorGuid, AtUtcTicks = record.AtUtcTicks }
					: new AuthorRecord { ObjectKey = key, AuthorGuid = null });
			}
			World.Current.Dirty.Clear();
		}
		return delta;
	}

	/// <summary>Клиент: применить записи хоста (без пометки «грязно» — эхо не нужно).
	/// full — заменить набор целиком.</summary>
	public static void ApplyRemote(List<AuthorRecord> records, bool full)
	{
		lock (_gate)
		{
			if (full)
			{
				World.Current.ByKey = new Dictionary<string, AuthorRecord>();
			}
			if (records == null)
			{
				return;
			}
			foreach (var record in records)
			{
				if (record == null || string.IsNullOrEmpty(record.ObjectKey))
				{
					continue;
				}
				if (record.AuthorGuid == null)
				{
					World.Current.ByKey.Remove(record.ObjectKey);
				}
				else
				{
					World.Current.ByKey[record.ObjectKey] = new AuthorRecord
					{
						ObjectKey = record.ObjectKey,
						AuthorGuid = record.AuthorGuid,
						AtUtcTicks = record.AtUtcTicks
					};
				}
			}
		}
	}

	public static List<AuthorRecord> Snapshot()
	{
		var authorRecords = new List<AuthorRecord>();
		lock (_gate)
		{
			foreach (var pair in World.Current.ByKey)
			{
				authorRecords.Add(new AuthorRecord
				{
					ObjectKey = pair.Value.ObjectKey,
					AuthorGuid = pair.Value.AuthorGuid,
					AtUtcTicks = pair.Value.AtUtcTicks
				});
			}
		}
		return authorRecords;
	}

	public static void LoadFrom(List<AuthorRecord> records)
	{
		lock (_gate)
		{
			World.Current.ByKey = new Dictionary<string, AuthorRecord>();
			if (records == null)
			{
				return;
			}
			foreach (var record in records)
			{
				// AuthorGuid == null — надгробие, как в ApplyRemote: записи нет.
				// «Общий» объект — только явный PublicAuthor ("") из данных.
				if (record == null || string.IsNullOrEmpty(record.ObjectKey) || record.AuthorGuid == null)
				{
					continue;
				}
				World.Current.ByKey[record.ObjectKey] = new AuthorRecord
				{
					ObjectKey = record.ObjectKey,
					AuthorGuid = record.AuthorGuid,
					AtUtcTicks = record.AtUtcTicks
				};
			}
		}
	}

	public static void Reset()
	{
		lock (_gate)
		{
			// вместе с неотправленной дельтой: у клиента её вообще никто не забирает
			World.Reset();
		}
	}

	public static string KeyOf(Building building)
	{
		try
		{
			if (building == null)
			{
				return null;
			}
			return $"{building.AssetId}:{building.Position.X},{building.Position.Y},{building.Position.Z},{(int)building.Rotation}";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("AuthorshipRegistry.KeyOf", swallowed);
			return null;
		}
	}

	public static string KeyOf(BuildingRefDto dto)
	{
		try
		{
			if (dto == null)
			{
				return null;
			}
			return $"{dto.AssetId}:{dto.X},{dto.Y},{dto.Z},{dto.Rotation}";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("AuthorshipRegistry.KeyOf (#2)", swallowed);
			return null;
		}
	}
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Net;

/// <summary>Отдельный урезанный файл мира для передачи клиенту (TerrainTrim). Слот хоста
/// остаётся полным: копия пишется рядом под служебным именем `<слот>_nettxN.sav`, отдаётся
/// клиенту под именем слота и удаляется после передачи. Имя заносится в NetCopyMarker, поэтому
/// остатки (краш, обрыв) убираются на старте игры.</summary>
internal static class TransferCopies
{
	private static readonly string Marker = "_nettx";

	private static readonly object _gate = new();

	// имя слота -> имя файла копии
	private static readonly Dictionary<string, string> _byFilename = new(StringComparer.OrdinalIgnoreCase);

	private static readonly List<KeyValuePair<string, DateTime>> _created = new();

	// имя копии -> число активных передач: AcquireForTransfer инкрементирует, Release
	// декрементирует, и файл удаляет только ПОСЛЕДНЯЯ завершившаяся передача. Без
	// счётчика первый Release удалял копию из-под File.ReadAllBytes параллельной
	// передачи того же файла (экспорт двум клиентам) — mp_sm_send_failed
	private static readonly Dictionary<string, int> _transferRefs = new(StringComparer.OrdinalIgnoreCase);

	private static int _counter;

	/// <summary>Сохранить урезанную копию мира для передачи. null — копия не сделана
	/// (урезание выключено или не удалось): тогда отдаётся обычный файл слота.</summary>
	public static string Create(ExtendedSaveMetadata slot)
	{
		if (slot == null || string.IsNullOrEmpty(slot.Filename))
		{
			return null;
		}
		PurgeOld();
		string copyName = $"{Path.GetFileNameWithoutExtension(slot.Filename)}{Marker}{Interlocked.Increment(ref _counter)}.sav";
		string path = Path.Combine(SaveManager.SavesDirectory, copyName);
		NetCopyMarker.Add(copyName);
		try
		{
			// TerrainTrim (скрытый TrimTerrainOnTransfer) на мире 38 МБ тратит ~8 с на
			// перебор генератора, тогда как полный снимок — 11 мс, а сжатая передача
			// 19 МБ идёт 0.1 с. Для быстрой выдачи копии trim не используем; настройка
			// остаётся совместимой, но игнорируется при создании снимка.
			if (VoxelTycoonMP.Ui.MpSettings.Data.TrimTerrainOnTransfer)
			{
				MpLog.Info("TRANSFER-SNAPSHOT: TrimTerrainOnTransfer ignored — ~8s trim is slower than sending the full snapshot");
			}
			File.Copy(Path.Combine(SaveManager.SavesDirectory, slot.Filename), path, overwrite: true);
			if (!File.Exists(path))
			{
				Discard(copyName);
				return null;
			}
			lock (_gate)
			{
				_byFilename[slot.Filename] = copyName;
				_created.Add(new KeyValuePair<string, DateTime>(copyName, DateTime.UtcNow));
			}
			MpLog.Info($"TRANSFER-SNAPSHOT: {copyName} ({new FileInfo(path).Length}B) для слота {slot.Filename}");
			return copyName;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TRANSFER-COPY failed, отдаётся полный слот: {ex.Message}");
			Discard(copyName);
			return null;
		}
	}

	/// <summary>Путь урезанной копии для слота; null — копии нет, отдавать сам слот.</summary>
	public static string PathFor(string slotFilename)
	{
		if (string.IsNullOrEmpty(slotFilename))
		{
			return null;
		}
		lock (_gate)
		{
			if (_byFilename.TryGetValue(slotFilename, out string copyName))
			{
				string path = Path.Combine(SaveManager.SavesDirectory, copyName);
				if (File.Exists(path))
				{
					return path;
				}
			}
		}
		return null;
	}

	/// <summary>Путь копии для передачи клиенту: резолв + захват счётчиком (парный
	/// <see cref="Release"/> в finally потока отправки). Пока счётчик больше нуля, файл
	/// не удаляется; снятие последней ссылки рвёт маппинг той же критической секцией,
	/// поэтому здесь нельзя получить путь копии, обречённой на удаление. null — копии
	/// нет, отдавать сам слот.</summary>
	public static string AcquireForTransfer(string slotFilename)
	{
		if (string.IsNullOrEmpty(slotFilename))
		{
			return null;
		}
		lock (_gate)
		{
			if (_byFilename.TryGetValue(slotFilename, out string copyName))
			{
				string path = Path.Combine(SaveManager.SavesDirectory, copyName);
				if (File.Exists(path))
				{
					_transferRefs[copyName] = _transferRefs.TryGetValue(copyName, out int refs) ? refs + 1 : 1;
					return path;
				}
			}
		}
		return null;
	}

	/// <summary>Передача завершена: копия больше не нужна. При параллельных передачах
	/// одной копии файл удаляет только последняя завершившаяся (по счётчику захватов).
	/// Решение о сносе и разрыв маппинга — ОДНА критическая секция: acquire, вклинившийся
	/// между снятием последней ссылки и удалением файла, получает null (полный слот),
	/// а не путь копии, которую уже удаляют.</summary>
	public static void Release(string path)
	{
		string name = Path.GetFileName(path ?? "");
		if (string.IsNullOrEmpty(name) || !name.Contains(Marker))
		{
			return;
		}
		// Удаляем только файлы, созданные ЭТИМ классом (запись в _created). Раньше
		// условие было подстрокой имени: слот/экспорт пользователя с «_nettx» в
		// названии после передачи удалялся безвозвратно вместе с .tmp/.mpmeta.json.
		lock (_gate)
		{
			if (!_created.Exists(item => string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase)))
			{
				return;
			}
			if (_transferRefs.TryGetValue(name, out int refs))
			{
				if (refs > 1)
				{
					_transferRefs[name] = refs - 1;
					return;
				}
				_transferRefs.Remove(name);
			}
			// последняя ссылка снята (или непарный release без захвата): решение о
			// сносе принято — рвём маппинг В ЭТОЙ же критической секции, иначе acquire
			// в зазоре до Discard получит путь копии, которой уже пора удалиться
			DropMapping(name);
		}
		Discard(name);
	}

	private static void PurgeOld()
	{
		var stale = new List<string>();
		lock (_gate)
		{
			foreach (var item in _created)
			{
				if (_transferRefs.TryGetValue(item.Key, out int refs) && refs > 0)
				{
					continue;
				}
				if (DateTime.UtcNow - item.Value > TimeSpan.FromMinutes(10))
				{
					stale.Add(item.Key);
				}
			}
		}
		foreach (string name in stale)
		{
			Discard(name);
		}
	}

	// Только под _gate: разорвать маппинг слот→копия для данной копии. Вызывают
	// Release (в момент принятия решения о сносе — той же критической секцией) и
	// Discard (повторно; идемпотентно)
	private static void DropMapping(string copyName)
	{
		var drop = new List<string>();
		foreach (var pair in _byFilename)
		{
			if (pair.Value == copyName)
			{
				drop.Add(pair.Key);
			}
		}
		foreach (string key in drop)
		{
			_byFilename.Remove(key);
		}
	}

	private static void Discard(string copyName)
	{
		try
		{
			string path = Path.Combine(SaveManager.SavesDirectory, copyName);
			foreach (string candidate in new[] { path, path + ".tmp", path + ".mpmeta.json" })
			{
				if (File.Exists(candidate))
				{
					File.Delete(candidate);
				}
			}
			NetCopyMarker.Remove(copyName);
			lock (_gate)
			{
				// счётчик захватов теряет смысл: копии (и её записи) больше нет —
				// опоздавший Release этой копии выйдет выше по ours=false
				_transferRefs.Remove(copyName);
				_created.RemoveAll(item => string.Equals(item.Key, copyName, StringComparison.OrdinalIgnoreCase));
				DropMapping(copyName);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TransferCopies.Discard", swallowed);
		}
	}
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace VoxelTycoonMP.Net;

/// <summary>Запасные копии партии хоста.
///
/// Пока хост раздаёт мир, автосейвы игры выключены и партия живёт в одном файле, который каждый раз
/// пишется поверх. Испорченный мир или сбой записи оставлял бы хоста ни с чем. После сохранения файл
/// партии вместе с её настройками (.mpmeta.json) копируется в отдельную папку — в списке сохранений игры
/// этих копий не видно. Возврат создаёт новый файл сохранения, нынешний не меняется.
///
/// Здесь только файлы, без игры: папки приходят параметрами.</summary>
public static class PartyBackups
{
	public sealed class Backup
	{
		public string Path;

		/// <summary>Файл партии, с которого снята копия.</summary>
		public string Slot;

		public DateTime SavedAtUtc;

		public long Bytes;
	}

	internal const int KeepPerParty = 6;

	// каждый вход гостя сохраняет мир: без паузы все копии были бы об одних и тех же минутах
	internal static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);

	// на все партии вместе; дальше уходят самые старые копии
	internal const long MaxTotalBytes = 3L * 1024 * 1024 * 1024;

	// место, которое копии обязаны оставить самой игре
	internal const long MinFreeBytes = 2L * 1024 * 1024 * 1024;

	private const string StampFormat = "yyyyMMdd-HHmmss";

	private const string MetaSuffix = ".mpmeta.json";

	private const string TempSuffix = ".tmp";

	private const string RestoredSuffix = @"_back\d{8}-\d{6}(_\d+)?$";

	/// <summary>Партия сохранена: снять копию в фоне.</summary>
	public static void AfterPartySaved(string slotFilename, string savesDirectory, string backupsDirectory)
	{
		string slotPath = Path.Combine(savesDirectory, Path.GetFileName(slotFilename));
		DateTime now = DateTime.UtcNow;
		if (!IsDue(backupsDirectory, slotFilename, now))
		{
			return;
		}
		var worker = new Thread(() =>
		{
			try
			{
				string made = SaveFileGate.Read(() => Create(slotPath, backupsDirectory, now, FreeBytes(backupsDirectory)));
				MpLog.Info(made != null
					? $"PARTY-BACKUP: {Path.GetFileName(slotPath)} -> {Path.GetFileName(made)}"
					: $"PARTY-BACKUP: skipped for {Path.GetFileName(slotPath)}: too little free disk space");
			}
			catch (Exception ex)
			{
				// партия уже сохранена; без копии остаётся прежнее поведение
				MpLog.Error($"PARTY-BACKUP failed: {ex.Message}");
			}
		})
		{
			IsBackground = true,
			Name = "VTMP party backup",
			Priority = ThreadPriority.BelowNormal
		};
		worker.Start();
	}

	internal static bool IsDue(string backupsDirectory, string slotFilename, DateTime nowUtc)
	{
		var existing = ListFor(backupsDirectory, slotFilename);
		// часы, переведённые назад, не должны выключить копии до «будущего»
		return existing.Count == 0 || (nowUtc - existing[0].SavedAtUtc).Duration() >= MinInterval;
	}

	/// <summary>Копия файла партии и её настроек. null — на диске мало места.</summary>
	internal static string Create(string slotPath, string backupsDirectory, DateTime nowUtc, long freeBytes)
	{
		long size = new FileInfo(slotPath).Length;
		if (freeBytes - size < MinFreeBytes)
		{
			return null;
		}
		string directory = Path.Combine(backupsDirectory, Path.GetFileNameWithoutExtension(slotPath));
		Directory.CreateDirectory(directory);
		// игру закрыли посреди прошлого копирования: недописанный файл копией не станет
		foreach (string unfinished in Directory.GetFiles(directory, "*" + TempSuffix))
		{
			File.Delete(unfinished);
		}
		string target = Path.Combine(directory, nowUtc.ToString(StampFormat, CultureInfo.InvariantCulture) + ".sav");
		CopyPair(slotPath, target);
		Thin(backupsDirectory, Path.GetFileName(slotPath));
		TrimTotal(backupsDirectory, MaxTotalBytes);
		return target;
	}

	/// <summary>Копии всех партий, новые первыми.</summary>
	public static List<Backup> List(string backupsDirectory)
	{
		var found = new List<Backup>();
		if (!Directory.Exists(backupsDirectory))
		{
			return found;
		}
		foreach (string directory in Directory.GetDirectories(backupsDirectory))
		{
			foreach (string file in Directory.GetFiles(directory, "*.sav"))
			{
				if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), StampFormat, CultureInfo.InvariantCulture,
					DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime savedAt))
				{
					found.Add(new Backup
					{
						Path = file,
						Slot = Path.GetFileName(directory) + ".sav",
						SavedAtUtc = savedAt,
						Bytes = new FileInfo(file).Length
					});
				}
			}
		}
		found.Sort((left, right) => right.SavedAtUtc.CompareTo(left.SavedAtUtc));
		return found;
	}

	public static List<Backup> ListFor(string backupsDirectory, string slotFilename)
	{
		string slot = Path.GetFileNameWithoutExtension(slotFilename) + ".sav";
		return List(backupsDirectory).FindAll(backup => string.Equals(backup.Slot, slot, StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>Вернуть копию в папку сохранений отдельным файлом; ответ — его имя.</summary>
	public static string Restore(Backup backup, string savesDirectory)
	{
		string party = Regex.Replace(Path.GetFileNameWithoutExtension(backup.Slot), RestoredSuffix, "");
		string name = party + "_back" + backup.SavedAtUtc.ToString(StampFormat, CultureInfo.InvariantCulture);
		string candidate = name + ".sav";
		for (int i = 2; File.Exists(Path.Combine(savesDirectory, candidate)); i++)
		{
			candidate = $"{name}_{i}.sav";
		}
		CopyPair(backup.Path, Path.Combine(savesDirectory, candidate));
		return candidate;
	}

	// Настройки партии идут первыми, сам сейв последним и сразу целиком: файл сейва без них открылся бы
	// с правами по умолчанию, а оборванная запись выглядела бы обычным сохранением.
	private static void CopyPair(string source, string target)
	{
		if (File.Exists(source + MetaSuffix))
		{
			File.Copy(source + MetaSuffix, target + MetaSuffix, overwrite: true);
		}
		string temp = target + TempSuffix;
		File.Copy(source, temp, overwrite: true);
		File.Delete(target);
		File.Move(temp, target);
	}

	// Уходит копия, без которой промежуток между её соседками растёт меньше всего относительно их
	// возраста: свежие копии остаются частыми, старые — редкими. Новейшая и самая старая остаются.
	private static void Thin(string backupsDirectory, string slotFilename)
	{
		var copies = ListFor(backupsDirectory, slotFilename);
		while (copies.Count > KeepPerParty)
		{
			DateTime newest = copies[0].SavedAtUtc;
			int victim = 1;
			double smallest = double.MaxValue;
			for (int i = 1; i < copies.Count - 1; i++)
			{
				double newer = Math.Max(MinInterval.TotalSeconds, (newest - copies[i - 1].SavedAtUtc).TotalSeconds);
				double step = (newest - copies[i + 1].SavedAtUtc).TotalSeconds / newer;
				if (step < smallest)
				{
					smallest = step;
					victim = i;
				}
			}
			Delete(copies[victim]);
			copies.RemoveAt(victim);
		}
	}

	internal static void TrimTotal(string backupsDirectory, long maxBytes)
	{
		var copies = List(backupsDirectory);
		long total = 0;
		foreach (var copy in copies)
		{
			total += copy.Bytes;
		}
		// последняя копия вообще остаётся всегда, даже если мир один больше предела
		for (int i = copies.Count - 1; i > 0 && total > maxBytes; i--)
		{
			total -= copies[i].Bytes;
			Delete(copies[i]);
		}
	}

	private static void Delete(Backup backup)
	{
		File.Delete(backup.Path);
		File.Delete(backup.Path + MetaSuffix);
	}

	private static long FreeBytes(string directory)
	{
		try
		{
			return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))).AvailableFreeSpace;
		}
		catch (Exception ex)
		{
			// сетевой или необычный диск: размера не узнать, а копия нужнее
			MpLog.Dbg($"PARTY-BACKUP: free space is unknown: {ex.Message}");
			return long.MaxValue;
		}
	}
}

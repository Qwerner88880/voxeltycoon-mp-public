using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Net;

/// <summary>Список одноразовых сетевых копий мира (`*_net.sav`) на диске клиента. Копия пишется в
/// папку сейвов, чтобы игра её загрузила, и удаляется после загрузки мира; если игру закрыли или
/// она упала раньше, файл оставался бы навсегда. Имя записывается СРАЗУ ПЕРЕД записью файла,
/// снимается после удаления; на первом старте процесса всё, что осталось в списке, удаляется.
/// Резервные копии («скачать копию») в список не попадают и не удаляются.</summary>
internal static class NetCopyMarker
{
	/// <summary>Каталог сейвов; тесты подменяют его отдельной папкой.</summary>
	internal static Func<string> SavesDirectory = () => SaveManager.SavesDirectory;

	private static readonly object _gate = new();

	private static string MarkerPath => Path.Combine(SavesDirectory(), "mp_pending_net.txt");

	public static void Add(string fileName)
	{
		Change(fileName, add: true);
	}

	public static void Remove(string fileName)
	{
		Change(fileName, add: false);
	}

	/// <summary>Файл — зарегистрированная служебная сетевая копия (клиентская *_net или
	/// хостовая *_nettx). Такая копия обречена на удаление (загрузка мира, конец передачи,
	/// старт-свип), поэтому «продолжить» её выбирать нельзя. Точная проверка по списку,
	/// а не по подстроке имени: сейв пользователя с «_net» в названии списком не помечен
	/// и не прячется.</summary>
	public static bool IsMarked(string fileName)
	{
		string name = Path.GetFileName(fileName ?? "");
		if (string.IsNullOrEmpty(name))
		{
			return false;
		}
		lock (_gate)
		{
			return Read().Contains(name);
		}
	}

	private static void Change(string fileName, bool add)
	{
		try
		{
			string name = Path.GetFileName(fileName ?? "");
			if (string.IsNullOrEmpty(name))
			{
				return;
			}
			lock (_gate)
			{
				var names = Read();
				bool changed = add ? names.Add(name) : names.Remove(name);
				if (changed)
				{
					Write(names);
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetCopyMarker.Change", swallowed);
		}
	}

	/// <summary>Один раз за процесс при старте: удалить одноразовые копии, оставшиеся от прошлой
	/// сессии. Копию, которую сейчас готовятся грузить (PendingNetSavePath), не трогаем.</summary>
	public static void SweepStale()
	{
		// флаг в общем состоянии процесса: сборка мода перезагружается на каждой постройке меню
		if (SharedState.Get<bool>("VTMP.NetCopySwept"))
		{
			return;
		}
		try
		{
			lock (_gate)
			{
				var names = Read();
				if (names.Count == 0)
				{
					SharedState.Set("VTMP.NetCopySwept", true);
					return;
				}
				string pending = Path.GetFileName(MultiplayerState.PendingNetSavePath ?? "");
				var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (string name in names)
				{
					if (string.Equals(name, pending, StringComparison.OrdinalIgnoreCase))
					{
						kept.Add(name);
						continue;
					}
					if (!name.Contains("_net"))
					{
						continue;
					}
					string path = Path.Combine(SavesDirectory(), name);
					int removed = 0;
					foreach (string candidate in new[] { path, path + ".tmp", path + ".mpmeta.json" })
					{
						if (File.Exists(candidate))
						{
							try
							{
								File.Delete(candidate);
								removed++;
							}
							catch (Exception swallowed)
							{
								MpLog.Swallowed("NetCopyMarker.SweepStale: File.Delete", swallowed);
								kept.Add(name);
							}
						}
					}
					MpLog.Info($"NETCOPY-SWEEP: остаток прошлой сессии {name} удалён (файлов: {removed})");
				}
				Write(kept);
				SharedState.Set("VTMP.NetCopySwept", true);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetCopyMarker.SweepStale", swallowed);
		}
	}

	private static HashSet<string> Read()
	{
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string path = MarkerPath;
		if (File.Exists(path))
		{
			foreach (string line in File.ReadAllLines(path))
			{
				string name = Path.GetFileName(line.Trim());
				if (!string.IsNullOrEmpty(name))
				{
					names.Add(name);
				}
			}
		}
		return names;
	}

	private static void Write(HashSet<string> names)
	{
		string path = MarkerPath;
		if (names.Count == 0)
		{
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			return;
		}
		// tmp+замена (как MpMeta.Save): краш посреди прямой записи обрезал список —
		// имена сетевых копий терялись безвозвратно, и остатки больше никогда
		// не вычищались (механизм очистки после краша сам не переживал краш)
		string tempPath = $"{path}.tmp";
		File.WriteAllLines(tempPath, names);
		if (File.Exists(path))
		{
			File.Replace(tempPath, path, null);
		}
		else
		{
			File.Move(tempPath, path);
		}
	}
}

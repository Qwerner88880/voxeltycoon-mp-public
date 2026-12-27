using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Отпечатки файлов самой игры (Content/base), от которых зависит мир. Версия игры у двух
/// игроков может совпадать, а файлы — нет: недокачанное обновление, правка руками. С другими
/// биомами тот же мир строится с другой землёй, поэтому файлы сверяются до скачивания мира.
/// Сравнивается содержимое по видам файлов; картинки, звук, модели и переводы на мир не влияют.</summary>
internal static class GameFiles
{
	internal const string KeyPrefix = "base/";

	// от этих видов зависит сама земля: рельеф, цвет, деревья, залежи
	private const string LandKinds = " biome plant heightmap deposit ";

	// Перечислены нужные виды, а не исключены лишние: посторонний файл в папке игры (Thumbs.db,
	// копия «на всякий случай») не должен закрывать вход
	private const string OtherKinds =
		" trainunit carunit research item caraxle passengerstorages citystorespawninfo recipe heapstorages stackstorages "
		+ "citybuildingspawninfo storages decoration trainbogie itemgroup house store recipetarget device roadstation mine "
		+ "warehouse traincoupling railstation roaddepot raildepot railbridge carcoupling roadbridge railsignal pole lab "
		+ "chainrailsignal roadtunnel road railtunnel rail pipe headquarters crossing conveyortunnel conveyorfilter "
		+ "conveyorconnector conveyorbuffer conveyorbridge conveyor cityhall trainrecipe category uribindings ";

	// строки «вид=отпечаток»; файлы игры за время её работы не меняются, поэтому считаются один раз
	// на процесс, а не в каждой копии сборки
	private static readonly string Slot = "VTMP.GameFiles";

	internal static bool IsLandKind(string kind)
	{
		return LandKinds.IndexOf(" " + kind + " ", StringComparison.Ordinal) >= 0;
	}

	private static bool IsWorldKind(string kind)
	{
		return IsLandKind(kind) || OtherKinds.IndexOf(" " + kind + " ", StringComparison.Ordinal) >= 0;
	}

	/// <summary>Посчитать заранее, в фоне: первое чтение сотен файлов с медленного диска занимает
	/// секунды, а нужны отпечатки посреди входа.</summary>
	public static void Prepare()
	{
		if (SharedState.Raw(Slot) != null)
		{
			return;
		}
		string root = BaseDirectory();
		if (root != null)
		{
			ThreadPool.QueueUserWorkItem(_ => Load(root));
		}
	}

	/// <summary>Вид файлов → отпечаток; null — файлы игры прочитать не удалось.</summary>
	public static Dictionary<string, string> Current()
	{
		if (SharedState.Raw(Slot) is not string[] lines)
		{
			string root = BaseDirectory();
			lines = root == null ? null : Load(root);
		}
		return lines?.Select(line => line.Split('=')).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
	}

	private static string BaseDirectory()
	{
		try
		{
			return LazyManager<PackManager>.Current.GetPacks(PacksQuery.IncludeDisabled).OfType<BasePack>()
				.FirstOrDefault()?.Directory?.FullName;
		}
		catch (Exception ex)
		{
			MpLog.Error($"GAME-FILES: папка игры не найдена, файлы не сверяются: {ex.Message}");
			return null;
		}
	}

	private static string[] Load(string root)
	{
		try
		{
			lock (SharedState.Gate("VTMP.GameFiles.Gate"))
			{
				if (SharedState.Raw(Slot) is string[] ready)
				{
					return ready;
				}
				var lines = FingerprintsOf(root).Select(pair => $"{pair.Key}={pair.Value}").ToArray();
				SharedState.Set(Slot, lines);
				MpLog.Info($"GAME-FILES: {string.Join(" ", lines.Where(line => IsLandKind(line.Split('=')[0])))} (всего видов {lines.Length})");
				return lines;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"GAME-FILES: файлы игры не прочитаны и не сверяются: {ex.Message}");
			return null;
		}
	}

	/// <summary>Отпечаток каждого вида файлов: пути и содержимое. Переводы строк не учитываются —
	/// в сборках игры для других систем они могут отличаться.</summary>
	internal static SortedDictionary<string, string> FingerprintsOf(string root)
	{
		var files = new DirectoryInfo(root).GetFiles("*", SearchOption.AllDirectories)
			.Select(file => (Path: file.FullName.Substring(root.Length).Replace('\\', '/').TrimStart('/').ToLowerInvariant(),
				Kind: file.Extension.TrimStart('.').ToLowerInvariant(), file.FullName))
			.Where(item => IsWorldKind(item.Kind))
			.OrderBy(item => item.Path, StringComparer.Ordinal);
		var hashes = new Dictionary<string, ulong>(StringComparer.Ordinal);
		foreach (var item in files)
		{
			if (!hashes.TryGetValue(item.Kind, out ulong hash))
			{
				hash = 14695981039346656037UL;
			}
			hash = ModCompatibility.Mix(hash, item.Path);
			foreach (byte value in File.ReadAllBytes(item.FullName))
			{
				if (value != (byte)'\r')
				{
					hash = unchecked((hash ^ value) * 1099511628211UL);
				}
			}
			hashes[item.Kind] = hash;
		}
		var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var pair in hashes)
		{
			result[pair.Key] = pair.Value.ToString("x16");
		}
		return result;
	}

	/// <summary>Виды файлов, которые у гостя не такие, как у хоста. Если одна из сторон прочитать свои
	/// файлы не смогла, сравнивать нечего: мир всё равно сверяется после загрузки.</summary>
	internal static List<string> Differences(IDictionary<string, string> host, IDictionary<string, string> local)
	{
		var different = new List<string>();
		if (host == null || host.Count == 0 || local == null || local.Count == 0)
		{
			return different;
		}
		foreach (var pair in host)
		{
			if (!local.TryGetValue(pair.Key, out string own) || own != pair.Value)
			{
				different.Add(pair.Key);
			}
		}
		different.AddRange(local.Keys.Where(kind => !host.ContainsKey(kind)));
		different.Sort(StringComparer.Ordinal);
		return different;
	}
}

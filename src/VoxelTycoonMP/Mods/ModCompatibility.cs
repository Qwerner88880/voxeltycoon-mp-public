using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Совместимость модов хоста и клиента. Идентификаторы ассетов в игре выводятся из их URI
/// (AssetInfo.Id), поэтому синхронизация по AssetId работает, пока у обоих одни и те же паки в
/// одних и тех же версиях. Хост шлёт манифест включённых паков мира (идентификатор, название,
/// отпечаток содержимого) и версию игры в оффере сейва; клиент сверяет его ДО скачивания мира и,
/// если чего-то не хватает или версия отличается, показывает список и не входит.</summary>
internal static class ModCompatibility
{
	public sealed class Entry
	{
		public string Key;

		public string Title;

		public string Fingerprint;
	}

	public sealed class Report
	{
		public readonly List<string> Missing = new();

		public readonly List<string> Different = new();

		// те же моды, если они из Workshop: на них можно подписаться
		public readonly List<WorkshopMods.Item> Workshop = new();

		// с чем сверяли: после загрузки модов сверка повторяется
		public string[] HostManifest;

		// виды файлов самой игры (GameFiles), которые не такие, как у хоста
		public List<string> GameFiles = new();

		public string HostGame;

		public string LocalGame;

		public bool GameDiffers;

		// непустое значение = сверку не удалось выполнить (исключение при чтении
		// локальных паков): отчёт обязан быть не-Ok, иначе клиент входит без сверки
		public string Failure;

		public bool OnlyGameFiles => GameFiles.Count > 0 && Failure == null && Missing.Count == 0 && Different.Count == 0;

		/// <summary>После загрузки осталось то, чего Workshop не даст: локальный мод хоста или снятый с публикации.
		/// У остальных у гостя уже последняя версия.</summary>
		internal bool NeedsHostFiles =>
			Missing.Count + Different.Count > Workshop.FindAll(item => item.Step == WorkshopMods.Step.Installed).Count;

		internal void Add(string packKey, string title, bool missing)
		{
			(missing ? Missing : Different).Add(title);
			if (WorkshopMods.TryParseId(packKey, out ulong id))
			{
				Workshop.Add(new WorkshopMods.Item { Id = id, Title = title, Missing = missing });
			}
		}

		public bool Ok => Failure == null && Missing.Count == 0 && Different.Count == 0 && GameFiles.Count == 0 && !GameDiffers;
	}

	private static readonly string GamePrefix = "game=";

	// ---------------------------------------------------------------- чистая часть (тестируется)

	public static string[] Serialize(string game, IList<Entry> entries)
	{
		var lines = new List<string>(entries.Count + 1) { GamePrefix + (game ?? "") };
		foreach (var entry in entries)
		{
			lines.Add($"{Clean(entry.Key)}|{Clean(entry.Title)}|{Clean(entry.Fingerprint)}");
		}
		return lines.ToArray();
	}

	public static bool TryParse(string[] manifest, out string game, out List<Entry> entries)
	{
		game = null;
		entries = new List<Entry>();
		if (manifest == null || manifest.Length == 0)
		{
			return false;
		}
		bool gameLineSeen = false;
		foreach (string line in manifest)
		{
			if (line == null)
			{
				continue;
			}
			// строка версии игры — только первая строка манифеста (Serialize всегда
			// пишет её первой): ключ пака, начинающийся с «game=», иначе съедается
			// как версия игры и запись пака теряется
			if (!gameLineSeen)
			{
				gameLineSeen = true;
				if (line.StartsWith(GamePrefix, StringComparison.Ordinal))
				{
					game = line.Substring(GamePrefix.Length);
					continue;
				}
			}
			string[] parts = line.Split('|');
			if (parts.Length >= 3 && parts[0].Length > 0)
			{
				entries.Add(new Entry { Key = parts[0], Title = parts[1], Fingerprint = parts[2] });
			}
		}
		return true;
	}

	/// <summary>Сверка манифеста хоста с тем, что установлено локально (ключ → запись).</summary>
	public static Report Compare(string[] hostManifest, string localGame, IDictionary<string, Entry> localByKey,
		IDictionary<string, string> localGameFiles = null)
	{
		var report = new Report { LocalGame = localGame, HostManifest = hostManifest };
		if (!TryParse(hostManifest, out string hostGame, out var hostEntries))
		{
			return report;
		}
		report.HostGame = hostGame;
		report.GameDiffers = !string.IsNullOrEmpty(hostGame) && !string.IsNullOrEmpty(localGame)
			&& !string.Equals(hostGame, localGame, StringComparison.Ordinal);
		var hostGameFiles = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var host in hostEntries)
		{
			if (host.Key.StartsWith(VoxelTycoonMP.GameFiles.KeyPrefix, StringComparison.Ordinal))
			{
				hostGameFiles[host.Key.Substring(VoxelTycoonMP.GameFiles.KeyPrefix.Length)] = host.Fingerprint;
				continue;
			}
			string title = string.IsNullOrEmpty(host.Title) ? host.Key : host.Title;
			if (!localByKey.TryGetValue(host.Key, out var local))
			{
				report.Add(host.Key, title, missing: true);
			}
			// пустой отпечаток (null у клиента, "" у хоста — Clean превращает null в пустую
			// строку при сериализации) = не удалось вычислить: совпадение двух «неизвестных»
			// не доказывает одинаковость пака, поэтому считаем это расхождением (fail-closed)
			else if (string.IsNullOrEmpty(host.Fingerprint) || string.IsNullOrEmpty(local.Fingerprint)
				|| !string.Equals(local.Fingerprint, host.Fingerprint, StringComparison.Ordinal))
			{
				report.Add(host.Key, title, missing: false);
			}
		}
		// при разных версиях игры файлы отличаются и так — сказать надо про версию
		if (!report.GameDiffers)
		{
			report.GameFiles = VoxelTycoonMP.GameFiles.Differences(hostGameFiles, localGameFiles);
		}
		return report;
	}

	private static string Clean(string value)
	{
		return (value ?? "").Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
	}

	// ---------------------------------------------------------------- часть, зависящая от игры

	private static readonly string SlotGameVersion = "VTMP.GameVersion";

	/// <summary>Версия игры читается на главном потоке и запоминается: сверка модов идёт
	/// из потока приёма сейва, где обращаться к API Unity нельзя.</summary>
	public static void CacheGameVersion()
	{
		try
		{
			SharedState.Set(SlotGameVersion, Application.version);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModCompatibility.CacheGameVersion", swallowed);
		}
	}

	internal static string GameVersion()
	{
		// без фолбэка: кэш заполняется на главном потоке (MainMenuEntry/Initialize),
		// а отсюда нас зовут и из потока приёма сейва, где Application.version нельзя
		return SharedState.Get<string>(SlotGameVersion) ?? "";
	}

	/// <summary>Манифест паков текущего мира хоста (без самого мультиплеер-мода; базовая игра —
	/// отпечатками своих файлов, см. GameFiles).
	/// Берём именно паки мира (EnabledPacksPerSaveHelper), а не все глобально включённые: игрок
	/// может запустить мир без модов при включённых в лаунчере/подписках паках, и старый вариант
	/// требовал от гостя моды, которых в мире нет. Намеренно без try/catch: исключение сборки
	/// уходит вызывающему (сейв-оффер в SaveSync.Pump), где его обработчик честно отказывает гостю
	/// (NoSaveAvailable) — симметрия с fail-closed в Check. Раньше исключение глоталось и
	/// возвращался null: хост слал оффер без манифеста, и клиент молча пропускал сверку (fail-open).</summary>
	public static string[] BuildManifest()
	{
		var entries = new List<Entry>();
		foreach (var pack in LazyManager<PackManager>.Current.GetPacks(EnabledPacksPerSaveHelper.GetEnabledPackIds()))
		{
			var entry = EntryOf(pack);
			if (entry != null)
			{
				entries.Add(entry);
			}
		}
		foreach (var file in GameFiles.Current() ?? new Dictionary<string, string>())
		{
			entries.Add(new Entry { Key = GameFiles.KeyPrefix + file.Key, Title = "", Fingerprint = file.Value });
		}
		entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
		return Serialize(GameVersion(), entries);
	}

	/// <summary>Клиент: сверить манифест хоста с установленными модами.</summary>
	public static Report Check(string[] hostManifest)
	{
		var report = new Report { LocalGame = GameVersion() };
		try
		{
			if (hostManifest == null || hostManifest.Length == 0)
			{
				// старый хост без манифеста: сверять нечего, остаётся проверка при загрузке
				MpLog.Info("MODS: хост не прислал манифест модов — сверка пропущена");
				return report;
			}
			var installed = new Dictionary<string, Entry>(StringComparer.Ordinal);
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks(PacksQuery.IncludeDisabled))
			{
				var entry = EntryOf(pack);
				if (entry != null)
				{
					installed[entry.Key] = entry;
				}
			}
			report = Compare(hostManifest, GameVersion(), installed, GameFiles.Current());
		}
		catch (Exception swallowed)
		{
			// fail-closed: раньше исключение оставляло отчёт с Ok=true, и клиент
			// входил в мир вовсе без сверки модов
			MpLog.Swallowed("ModCompatibility.Check", swallowed);
			report.Failure = "Не удалось сверить моды с хостом — вход отклонён (подробности в логе).";
		}
		return report;
	}

	/// <summary>Одна строка на пак: для отчёта сведений.</summary>
	public static string Describe()
	{
		var text = new StringBuilder();
		try
		{
			text.AppendLine($"Игра: {GameVersion()}");
			int count = 0;
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks(EnabledPacksPerSaveHelper.GetEnabledPackIds()))
			{
				var entry = EntryOf(pack);
				if (entry != null)
				{
					count++;
					text.AppendLine($"  {entry.Title} [{entry.Key}] отпечаток {entry.Fingerprint ?? "неизвестен"}");
				}
			}
			if (count == 0)
			{
				text.AppendLine("  (дополнительных модов нет)");
			}
		}
		catch (Exception swallowed)
		{
			text.AppendLine($"(список модов не собран: {swallowed.Message})");
		}
		return text.ToString();
	}

	/// <summary>Окно со списком проблем модов. Один экран, без возможности «войти всё равно»:
	/// с чужим набором модов мир гарантированно расходится.</summary>
	public static void ShowProblem(Report report)
	{
		try
		{
			MpModsWindow.Show(report);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModCompatibility.ShowProblem", swallowed);
		}
	}

	private static Entry EntryOf(Pack pack)
	{
		if (pack == null || pack is BasePack || pack.Directory == null || ActivePackResolver.IsMultiplayerPack(pack))
		{
			return null;
		}
		return new Entry
		{
			Key = ActivePackResolver.SlotKeyOf(pack.Id),
			Title = string.IsNullOrEmpty(pack.Title) ? pack.Name : pack.Title,
			Fingerprint = FingerprintOf(pack.Directory)
		};
	}

	/// <summary>Отпечаток содержимого пака: относительные пути и размеры файлов (кроме превью).
	/// Различает версии мода без чтения всего содержимого.</summary>
	internal static string FingerprintOf(DirectoryInfo directory)
	{
		try
		{
			string root = directory.FullName;
			var files = directory.GetFiles("*", SearchOption.AllDirectories)
				.Where(file => !string.Equals(file.Name, "preview.png", StringComparison.OrdinalIgnoreCase))
				.Select(file => (Path: file.FullName.Substring(root.Length).Replace('\\', '/').TrimStart('/').ToLowerInvariant(), file.Length))
				.OrderBy(item => item.Path, StringComparer.Ordinal);
			ulong hash = 14695981039346656037UL;
			foreach (var item in files)
			{
				hash = Mix(hash, item.Path);
				hash = Mix(hash, item.Length.ToString());
			}
			return hash.ToString("x16");
		}
		catch (Exception swallowed)
		{
			// null = отпечаток не вычислен (права, длина пути): Compare обязан трактовать
			// его как расхождение, а не сравнивать с чужим «неизвестным» значением
			MpLog.Swallowed("ModCompatibility.FingerprintOf", swallowed);
			return null;
		}
	}

	internal static ulong Mix(ulong hash, string text)
	{
		unchecked
		{
			foreach (char c in text)
			{
				hash ^= c;
				hash *= 1099511628211UL;
			}
			hash ^= '|';
			hash *= 1099511628211UL;
		}
		return hash;
	}
}

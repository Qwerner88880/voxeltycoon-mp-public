using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using VoxelTycoonMP.Ui;
using System.Collections.Concurrent;
using System.Text;

namespace VoxelTycoonMP.Net;

// Лог мода: собственный файл с ротацией (пишется всё и всегда) и консоль Unity; версия протокола и сборки.
public static class MpLog
{
	private static readonly string Prefix = "[VoxelTycoonMP] ";

	// 31: WLSeq в кадре (полоса World упорядочена), граница сейва S у клиента
	// 32: VehicleUnitStorageIntent — переоснащение вагона у клиента через хост
	// 34: CitySync несёт координаты городов (CityXs/CityZs) — сопоставление номеров городов хоста и клиента
	// 35: PlayerIdentityGuids/AuthorshipJson несут публичные wire-ключи вместо настоящих
	//     GUID личностей (свой GUID видит только его владелец) — старый клиент сводил бы
	//     авторство мимо ростера, смешанные версии недопустимы
	// 36: ContractIntent несёт компанию автора (краш-реплей операций с контрактами);
	//     CompanySnapshot — новая компания доходит и до клиентов, вошедших раньше её
	//     игрока; RenameIntent/Renamed — переименование станции, депо и лаборатории
	//     через хост. Смешанные версии недопустимы: старый клиент не знает новых типов
	// 38: TimeSync получил LightingHour/LightingHold — динамическое время суток
	// обновления 25.12 синхронизируется от хоста; старый клиент поле не знает.
	// 39: вход переделан — JoinStatus (хост держит гостя у двери и сообщает, что готовит мир)
	public const int Version = 39;

	public static readonly string ModVersion = "v213";

	public static readonly string BuildId = ComputeBuildId();

	private static bool? _verbose;

	public static bool Verbose
	{
		get
		{
			if (!_verbose.HasValue)
			{
				try
				{
					_verbose = Environment.GetEnvironmentVariable("VTMP_VERBOSE") == "1"
						|| File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vtmp.verbose"));
				}
				catch
				{
					_verbose = false;
				}
			}
			return _verbose.Value;
		}
	}

	// Полные логи сессии: собственный ротируемый файл мода. В него пишется ВСЁ
	// (Info/Error/Dbg) всегда, независимо от verbose — verbose регулирует только
	// консоль Unity. Файл переживает перезапуски игры (Player.log затирается).
	// Гейт — из SharedState.Gate, а не new(): файл один на процесс (KeyMainPath),
	// а копий сборки (меню и мир) может быть две, у каждой свои статики — обычный
	// static-объект сериализовал бы записи только внутри одной копии, и обе копии
	// писали бы с расходящихся позиций FileStream, затирая чужие байты.
	private static readonly object FileGate = SharedState.Gate("VTMP.Log.FileGate");

	private static StreamWriter _fileWriter;

	private static string _filePath;

	private static long _fileBytes;

	private static bool _fileBroken;

	private const long MaxFileBytes = 26214400; // 25 МБ

	private const int KeepFiles = 4;

	// Тестовые переопределения (headless-проверки стока в patchtest).
	internal static string LogDirectoryOverride;

	internal static long MaxFileBytesOverride;

	// Повтор открытия после сбоя: не «навсегда сломан», а раз в 60с (папка могла
	// стать доступной позже — Steam-валидация, антивирус, права).
	private static float _fileRetryAt;

	private static long FileSizeLimit => MaxFileBytesOverride > 0 ? MaxFileBytesOverride : MaxFileBytes;

	// dataPath читаем ОДИН раз и кэшируем: LogDirectory достижима из фоновых потоков
	// (WriteFile→EnsureFile — write-loop TCP, outbox-воркер, передача сейва), а Unity API
	// не потокобезопасен и из фона в ряде конфигураций бросает «can only be called from
	// the main thread» — EnsureFile поймал бы, пометил сток сломанным на 60с и молча
	// терял строки (ротация срабатывает как раз на «говорящем» фоновом потоке). Первое
	// обращение — загрузка мода, с главного потока; гонка первых обращений безвредна:
	// оба вычислят одно и то же (как у Verbose).
	private static string _dataPath;

	// Папка логов. Открыта (internal) для кнопки «Открыть логи» (MpDiagnostics.OpenLogFolder):
	// путь к логам знает только логгер — запись и открытие папки не должны разойтись
	internal static string LogDirectory()
	{
		if (!string.IsNullOrEmpty(LogDirectoryOverride))
		{
			return LogDirectoryOverride;
		}
		// dataPath для standalone-плеера = <корень>/VoxelTycoon_Data -> корень игры
		_dataPath ??= Application.dataPath;
		string gameDir = Path.GetDirectoryName(_dataPath);
		// Логи ВНЕ пакета мода: папка внутри пакета ломает Workshop-загрузку
		return Path.Combine(gameDir, "mp" + "_logs");
	}

	private static void EnsureFile()
	{
		if (_fileWriter != null)
		{
			return;
		}
		float nowSeconds = (float)(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
		// сломан -> тихо ждём окна повтора; не сломан (первое открытие) -> сразу
		if (_fileBroken && nowSeconds < _fileRetryAt)
		{
			return;
		}
		_fileRetryAt = nowSeconds + 60f;
		try
		{
			string directory = LogDirectory();
			Directory.CreateDirectory(directory);
			// Игра грузит мод новой копией сборки на каждую постройку меню (и при переходе меню→мир), статики
			// копий свои: каждая копия открывала СВОЙ файл, и лог одной сессии рвался на куски (игровая
			// часть уезжала в файл, которого игрок не видел). Путь общий на процесс — копии дописывают
			// один файл.
			string sharedMain = SharedState.Raw(KeyMainPath) as string;
			if (!string.IsNullOrEmpty(sharedMain) && string.IsNullOrEmpty(LogDirectoryOverride) && File.Exists(sharedMain))
			{
				_filePath = sharedMain;
			}
			else
			{
				_filePath = Path.Combine(directory, $"mp-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.log");
				if (string.IsNullOrEmpty(LogDirectoryOverride))
				{
					SharedState.Set(KeyMainPath, _filePath);
				}
			}
			// FileShare.ReadWrite: активный (незакрытый) файл можно читать снаружи
			// (tail/notepad/тесты) — иначе текущий лог недоступен до ротации.
			_fileWriter = new StreamWriter(new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
			{
				AutoFlush = true
			};
			_fileBroken = false;
			_fileBytes = new FileInfo(_filePath).Length;
			_fileWriter.WriteLine($"=== VoxelTycoonMP session {DateTime.UtcNow:o} mod={ModVersion} proto={Version} build={BuildId} ===");
		}
		catch
		{
			// файл лога не открылся — работаем без него, повтор через 60с
			// (логгер не имеет права ломать игру)
			_fileBroken = true;
			_fileWriter = null;
		}
	}

	private static void RotateFileIfNeeded()
	{
		if (_fileBytes <= FileSizeLimit)
		{
			return;
		}
		try
		{
			_fileWriter?.Close();
		}
		catch
		{
			// молча: старый файл лога мог уже закрыться сам, ротация продолжается
		}
		_fileWriter = null;
		try
		{
			var files = new DirectoryInfo(Path.GetDirectoryName(_filePath)).GetFiles("mp-*.log");
			Array.Sort(files, (a, b) => string.CompareOrdinal(a.Name, b.Name));
			while (files.Length >= KeepFiles)
			{
				try
				{
					files[0].Delete();
				}
				catch
				{
					break;
				}
				var fileInfos = new FileInfo[files.Length - 1];
				Array.Copy(files, 1, fileInfos, 0, fileInfos.Length);
				files = fileInfos;
			}
		}
		catch
		{
			// молча: не удалось перечислить или удалить старые логи — лишние файлы не мешают писать новый
		}
		_fileBytes = 0;
		// Ротация уводит с этого файла — снять его с общего слота, иначе EnsureFile
		// переиспользует путь из KeyMainPath и переоткроет только что закрытый
		// переполненный файл (без этого ротация в проде не работала). Снимаем только
		// свой путь: если слот уже указывает на другой файл (его ротировала другая
		// копия сборки) — не трогаем, EnsureFile переиспользует его свежий файл.
		if (string.IsNullOrEmpty(LogDirectoryOverride) && (SharedState.Raw(KeyMainPath) as string) == _filePath)
		{
			SharedState.Set(KeyMainPath, null);
		}
		EnsureFile();
	}

	internal static void ResetFileSinkForTests()
	{
		try
		{
			_fileWriter?.Close();
		}
		catch
		{
			// молча: тесту важно только сбросить состояние
		}
		_fileWriter = null;
		_filePath = null;
		_fileBytes = 0;
		_fileBroken = false;
		_fileRetryAt = 0f;
	}

	internal static string CurrentLogFilePathForTests => _filePath;

	private static void WriteFile(string line, bool share)
	{
		try
		{
			// EnsureFile — только под FileGate: параллельное первое логирование из двух
			// потоков (outbox-воркер, передача сейва) иначе открывало два файла, хендл
			// осиротевшего StreamWriter течёт, KeyMainPath перезаписывается
			lock (FileGate)
			{
				EnsureFile();
				if (_fileWriter == null)
				{
					return;
				}
				string stamped = $"{DateTime.UtcNow:HH:mm:ss.fff}  {line}";
				// Шерить ли — решает TryLog по уровню (share), а не разбор строки здесь:
				// фильтр по префиксу «VERBOSE » еще и на Info-сообщении, случайно
				// начинающемся с него, молча выпадал из общего лога, а переименование
				// префикса в Dbg ломало фильтр в этом месте.
				if (share && ShareEnabled)
				{
					var queue = ShareQueue;
					if (queue.Count < 4000)
					{
						queue.Enqueue(RedactSharedText(stamped));
					}
				}
				// Позицию — на фактический EOF: файл может дописывать и другая копия сборки
				// своим хендлом, и у каждого хендла своя позиция. Общий гейт сериализует
				// вызовы, но позицию чужого хендла не двигает — без пересинхронизации
				// поздно открывшийся хендл писал бы по устаревшему offset, затирая чужие
				// строки. AutoFlush уже вылил буфер — Seek ничего не смешает.
				_fileWriter.BaseStream.Seek(0, SeekOrigin.End);
				_fileWriter.WriteLine(stamped);
				// байты UTF-8, а не символы: кириллица = 2 байта/символ, иначе файл
				// превышает лимит ротации до ~2x
				_fileBytes += Encoding.UTF8.GetByteCount(stamped) + 2;
				RotateFileIfNeeded();
			}
		}
		catch
		{
			// молча: сбой файлового лога не должен касаться игры
		}
	}

	// ── Общий лог ──
	private static readonly string KeyMainPath = "VTMP.Log.MainPath";

	private static readonly string KeyShareOn = "VTMP.Log.ShareOn";

	private static readonly string KeyShareQueue = "VTMP.Log.ShareQueue";

	private static readonly string KeySharedPath = "VTMP.Log.SharedPath";

	private static readonly object SharedGate = new();

	/// <summary>Копить ли строки Info/Error для отправки собеседнику (включает сетевой тик).</summary>
	public static bool ShareEnabled
	{
		get => SharedState.Get<bool>(KeyShareOn);
		set => SharedState.Set(KeyShareOn, value);
	}

	// W-03: отказ от согласия / выход из сессии должен немедленно погасить
	// отправку и выбросить накопленные строки, чтобы они не ушли после
	// следующего включения.
	public static void DisableShareAndClear()
	{
		ShareEnabled = false;
		var queue = ShareQueue;
		while (queue.TryDequeue(out _))
		{
		}
	}

	private static ConcurrentQueue<string> ShareQueue =>
		SharedState.GetOrCreate(KeyShareQueue, () => new ConcurrentQueue<string>());

	internal static string RedactSharedText(string text)
	{
		if (string.IsNullOrEmpty(text)) return text;
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"\\\\\?\\(?:[A-Za-z]:[\\/][^\s""']*|\\\\[^\s""']*)", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		// VT205-21: путь с пробелами в имени пользователя («C:\Users\First Last\…»)
		// и «%USERPROFILE%\…». Раньше сегмент после Users обрывался на первом пробеле и
		// хвост пути уходил в общий лог; здесь путь тянется до кавычки/конца строки.
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"[A-Za-z]:[\\/]Users[\\/][^\\/\r\n""']+(?:[\\/][^\r\n""']*)?", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"%USERPROFILE%[\\/][^\r\n""']*", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"(?:\\\\\?\\)?\\\\[^\\\s]+\\[^\s""']*", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"(?<![\w])[A-Za-z]:[\\/][^\s""']*", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"/home/[^/\s]+(?:/[^\s""']*)?", "<PATH>");
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"/(?:Users|home)/[^/\r\n""']+(?:/[^\r\n""']*)?", "<PATH>",
			System.Text.RegularExpressions.RegexOptions.IgnoreCase);
		// who=s<SteamID>/who=i<IP>: цифры идут вплотную к букве-префиксу, поэтому старые
		// \b-границы не срабатывали и INBOUND-DROP-строки уходили в общий лог как есть.
		text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![0-9])[0-9]{17,}(?![0-9])", "<ID>");
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"\[[0-9A-Fa-f:.]+\](?::\d{1,5})?", "<IP>");
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"\b(?:[0-9A-Fa-f]{1,4}:){2,}[0-9A-Fa-f]{1,4}\b", "<IP>");
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"(?<![0-9.])(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?(?![0-9])", "<IP>");
		// GUID: и 32 hex без дефисов, и каноническая 8-4-4-4-12 форма.
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}(?![0-9A-Fa-f])", "<GUID>");
		text = System.Text.RegularExpressions.Regex.Replace(text,
			@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{32}(?![0-9A-Fa-f])", "<GUID>");
		return text;
	}

	/// <summary>Накопленные строки одним текстом (не больше maxLines и maxChars), null — пусто.</summary>
	public static string TakeShareLines(int maxLines, int maxChars)
	{
		var queue = ShareQueue;
		if (queue.IsEmpty)
		{
			return null;
		}
		var sb = new StringBuilder();
		int lines = 0;
		// Влезание проверяем по голове ДО снятия: снятую строку вернуть в голову
		// ConcurrentQueue нельзя, а проверка «после» позволяла куску превысить maxChars
		// на длину одной строки — и переваливший за приёмный лимит кусок получатель
		// выбрасывал целиком (ModEntry.Handlers.Social.cs). Первая строка берётся
		// всегда: строка длиннее maxChars иначе застревала бы в голове и стопорила
		// очередь. Peek→Dequeue безопасен: очередь снимает только один (главный) поток.
		while (lines < maxLines && queue.TryPeek(out string line)
			&& (sb.Length == 0 || sb.Length + line.Length + 1 <= maxChars))
		{
			queue.TryDequeue(out _);
			sb.Append(line).Append('\n');
			lines++;
		}
		return sb.Length == 0 ? null : sb.ToString();
	}

	/// <summary>Дописать строки в общий файл сессии shared-*.log (один на процесс), каждая — с меткой источника.</summary>
	public static void AppendShared(string source, string text)
	{
		try
		{
			if (!ShareEnabled || string.IsNullOrEmpty(text))
			{
				return;
			}
			text = RedactSharedText(text);
			lock (SharedGate)
			{
				string path = SharedState.Raw(KeySharedPath) as string;
				if (string.IsNullOrEmpty(path))
				{
					string directory = LogDirectory();
					Directory.CreateDirectory(directory);
					path = Path.Combine(directory, $"shared-{DateTime.UtcNow:yyyyMMdd-HHmmss}.log");
					SharedState.Set(KeySharedPath, path);
					TrimOldShared(directory);
					File.AppendAllText(path, $"=== shared log {DateTime.UtcNow:o} mod={ModVersion} proto={Version} build={BuildId} ==={Environment.NewLine}");
				}
				var sb = new StringBuilder(text.Length + 64);
				string tag = $"[{CleanSource(source)}] ";
				foreach (string rawLine in text.Split('\n'))
				{
					string line = rawLine.TrimEnd('\r');
					if (line.Length == 0)
					{
						continue;
					}
					sb.Append(tag).Append(line).Append(Environment.NewLine);
				}
				File.AppendAllText(path, sb.ToString());
			}
		}
		catch
		{
			// молча: общий лог — удобство, ничего не должен ломать
		}
	}

	// Метка ставится перед КАЖДОЙ строкой файла, а сам источник приходит из сети
	// без какой-либо санитизации на пути сюда (msg.LogFrom — чистое поле NetMessage,
	// ModEntry.Handlers.Social.cs): перенос строки в метке позволял бы вписать в
	// чужой shared-*.log строки вообще без метки или с подменённой. Управляющие
	// символы и юникод-разделители строк (U+2028/U+2029 — IsControl их не видит)
	// заменяем пробелом, метку укорачиваем: легитимные метки короткие («host»,
	// «guest <имя>»), а неукороченная сетевая метка дописывалась бы к каждой из
	// десятков тысяч строк куска, умножая лимит 80 КБ из HandleCase_LogShare.
	private static string CleanSource(string source)
	{
		if (string.IsNullOrEmpty(source))
		{
			return string.Empty;
		}
		int limit = Math.Min(source.Length, 64);
		var sb = new StringBuilder(limit);
		for (int i = 0; i < limit; i++)
		{
			char c = source[i];
			sb.Append(char.IsControl(c) || c == '\u2028' || c == '\u2029' ? ' ' : c);
		}
		return sb.ToString();
	}

	private static void TrimOldShared(string directory)
	{
		try
		{
			var files = new DirectoryInfo(directory).GetFiles("shared-*.log");
			Array.Sort(files, (a, b) => string.CompareOrdinal(a.Name, b.Name));
			for (int i = 0; i < files.Length - 5; i++)
			{
				files[i].Delete();
			}
		}
		catch
		{
			// молча: лишние старые файлы не мешают
		}
	}

	private static string ComputeBuildId()
	{
		// префикс = ModVersion (раньше префикс был зашит строкой, устаревал и вводил в заблуждение):
		// обе стороны считают BuildId одной формулой из своей сборки, сравнение на
		// Hello от префикса не зависит
		try
		{
			return $"{ModVersion}+{Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8)}";
		}
		catch
		{
			return ModVersion + "+unknown";
		}
	}

	public static void Info(string message)
	{
		TryLog(message, fatal: false);
	}

	public static void Dbg(string message)
	{
		// В файл — всегда, с маркером «VERBOSE » (уровень виден в самом логе; тест ФС1
		// проверяет запись именно с маркером). Маркер — только метка в тексте: консоль
		// регулирует verbose (TryLog), а из отсылки строка исключена флагом dbg, а не
		// разбором префикса в WriteFile.
		TryLog($"VERBOSE {message}", fatal: false, dbg: true);
	}

	public static void Error(string message)
	{
		TryLog(message, fatal: true);
		try
		{
			MpDiagnostics.NoteError(message);
		}
		catch
		{
			// молча: логгер не логирует собственные сбои (рекурсия -> stack overflow, поймано protocoltest)
		}
	}

	private static readonly ConcurrentDictionary<string, int> _swallowedCounts =
		new();

	/// <summary>Исключение, которое код сознательно глотает (запасной путь есть, продолжать можно).
	/// В лог попадают первый случай на каждое место и дальше 10-й, 100-й, 1000-й… — видно, разовый
	/// это сбой или постоянный, а место, падающее каждый кадр, лог не заливает. Счётчики — в
	/// <see cref="SwallowedSummary"/>.</summary>
	public static void Swallowed(string where, Exception ex)
	{
		NoteSwallowed(where, ex, worldFault: false);
	}

	/// <summary>Проглоченное исключение, после которого миры хоста и гостя могли разойтись: изменение
	/// не применено, не отправлено или не откатилось. Продолжаем так же, как после
	/// <see cref="Swallowed"/>, но пишем ERROR: строка видна в консоли, в «Скопировать сведения» и в
	/// общем логе обеих сторон. Повторы прорежены так же; стек первого случая — в файле лога.</summary>
	public static void WorldFault(string where, Exception ex)
	{
		NoteSwallowed(where, ex, worldFault: true);
	}

	private static void NoteSwallowed(string where, Exception ex, bool worldFault)
	{
		try
		{
			int seen = _swallowedCounts.AddOrUpdate(where, 1, (_, count) => count + 1);
			if (!IsReportedRepeat(seen))
			{
				return;
			}
			if (!worldFault)
			{
				Dbg(FaultLine("SWALLOWED", where, ex, seen));
				return;
			}
			Error(FaultLine("WORLD-FAULT", where, ex, seen));
			if (seen == 1 && ex?.StackTrace != null)
			{
				Dbg($"WORLD-FAULT stack {where}: {ex.StackTrace}");
			}
		}
		catch
		{
			// молча: учёт проглоченных исключений сам не должен ничего ронять
		}
	}

	private static string FaultLine(string tag, string where, Exception ex, int seen)
	{
		string what = ex != null ? $"{ex.GetType().Name}: {ex.Message}" : "?";
		return seen == 1 ? $"{tag} {where}: {what}" : $"{tag} {where}: {what} (уже {seen} раз)";
	}

	// 1, 10, 100, 1000…
	internal static bool IsReportedRepeat(int seen)
	{
		while (seen >= 10 && seen % 10 == 0)
		{
			seen /= 10;
		}
		return seen == 1;
	}

	/// <summary>Места, где исключения глотались больше одного раза: "место xN; …" (для диагностики).</summary>
	public static string SwallowedSummary()
	{
		var summary = new StringBuilder();
		foreach (var pair in _swallowedCounts)
		{
			if (pair.Value > 1)
			{
				summary.Append(pair.Key).Append(" x").Append(pair.Value).Append("; ");
			}
		}
		return summary.ToString();
	}

	// VT205-28: одна запись лога — ОДНА строка не длиннее потолка. Сетевые строки
	// (Hello/Reason/LogText/имена) раньше писались как есть: CR/LF/ESC подделывали
	// записи терминала/Player.log, а многомегабайтные значения заливали файл и
	// очередь общего лога. Чистим централизованно, до файла/консоли/шара.
	private const int MaxLogMessageChars = 4096;

	private static string SanitizeLogMessage(string message)
	{
		if (string.IsNullOrEmpty(message))
		{
			return message ?? "";
		}
		int length = Math.Min(message.Length, MaxLogMessageChars);
		var sb = new StringBuilder(length + 16);
		for (int i = 0; i < length; i++)
		{
			char c = message[i];
			if (c == '\r' || c == '\n' || c == '\t')
			{
				sb.Append(' ');
			}
			else if (char.IsControl(c) || c == '\u2028' || c == '\u2029')
			{
				sb.Append(' ');
			}
			else
			{
				sb.Append(c);
			}
		}
		if (message.Length > MaxLogMessageChars)
		{
			sb.Append("…[truncated]");
		}
		return sb.ToString();
	}

	private static void TryLog(string message, bool fatal, bool dbg = false)
	{
		message = SanitizeLogMessage(message);
		// share = !dbg: собеседнику уходят Info/Error, трассировки Dbg — нет
		WriteFile((fatal ? "ERROR " : "") + message, share: !dbg);
		// Файл — всегда (полные логи сессии). Консоль Unity: Info/Error — всегда,
		// Dbg — только при verbose: иначе VERBOSE-трассировки позиций/конвейеров
		// заливают Player.log и топят в нём настоящее — поведение приведено
		// к тому, что документируют комментарии Dbg и файлового стока.
		if (dbg && !Verbose)
		{
			return;
		}
		try
		{
			if (fatal)
			{
				Debug.LogError(Prefix + message);
			}
			else
			{
				Debug.Log(Prefix + message);
			}
		}
		catch
		{
			// молча: логгер не логирует собственные сбои (рекурсия -> stack overflow, поймано protocoltest)
		}
	}
}

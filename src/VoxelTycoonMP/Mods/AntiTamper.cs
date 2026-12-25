using System;
using System.IO;
using System.Security.Cryptography;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Anti-tamper (план защиты, см. docs/RELEASE.md): обфускация прячет код, но не мешает
// найти байтами и ВЫРЕЗАТЬ конкретную проверку (вайтлист, срок действия, водяной знак) прямым патчем IL.
// Проверка сверяет SHA-256 собственного файла с ожидаемым, зашитым при релизе.
//  - fail-closed: если хэш зашит (релизная сборка), любой сбой проверки = «изменён» (не пропускаем);
//    dev-сборка (слот пуст) проверки не делает вовсе — но только в той сборке, где нет символа
//    VTMP_RELEASE: его ставит лишь конвейер релиза (tools/release/release.ps1), и в выданной копии
//    пустой слот означает вырезанную проверку (обнуление 32 байт за магией выключало защиту целиком);
//  - без кэша: каждый вызов читает файл заново (вторая независимая оценка, а не один закэшированный bool);
//  - по сети: клиент шлёт свой хэш в Hello, хост допускает только совпадающий со своим зашитым хэшем.
internal static class AntiTamper
{
	private static readonly string AssemblyFileName = "VoxelTycoonMP.dll";

	// L-222: вынесена из ToHex — const-литералы оседают в строковом пуле метаданных
	private static readonly string Digits = "0123456789abcdef";

	// 8 байт магии "VTMPTAM1" + 32 байта под SHA-256 всего файла (с этим же слотом обнулённым на момент
	// подсчёта). Всё нули = проверка выключена (dev-сборка). Это НЕ строка — HideStrings и переименование
	// не трогают; правит tools/release/stamp_antitamper.ps1, сверяет verify_antitamper.ps1.
	// ВАЖНО: это должен быть ПОСЛЕДНИЙ побайтовый патч релизного конвейера.
	private static readonly byte[] _blob = new byte[40]
	{
		0x56, 0x54, 0x4D, 0x50, 0x54, 0x41, 0x4D, 0x31, // "VTMPTAM1"
		0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
		0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
	};

#if VTMP_RELEASE
	// Строка попадает только в релизную сборку: конвейер релиза проверяет её в DLL до обфускации —
	// сборка без символа не выдаётся как релиз
	internal const string BuildFlavor = "VTMP release build";

	// const: в релизной DLL путь «слот пуст = рабочая сборка» не попадает в код вовсе
	internal const bool ReleaseBuild = true;
#else
	internal const bool ReleaseBuild = false;
#endif

	private const int MagicLength = 8;

	private const int HashLength = 32;

	// null = dev-сборка без стемпинга
	private static string ExpectedHashHex
	{
		get
		{
			try
			{
				var expected = new byte[HashLength];
				Array.Copy(_blob, MagicLength, expected, 0, HashLength);
				foreach (byte b in expected)
				{
					if (b != 0)
					{
						return ToHex(expected);
					}
				}
				return null;
			}
			catch (Exception ex)
			{
				// здесь сбой = «зашитого хэша нет», сверка не выполняется (dev-путь); риска тут нет
				MpLog.Swallowed("AntiTamper.ExpectedHashHex", ex);
				return null;
			}
		}
	}

	// Хэш собственного файла прямо сейчас (null, если файл не найден или в нём нет нашего слота).
	private static string OwnHashHex()
	{
		string path = FindAssemblyFile();
		if (path == null)
		{
			return null;
		}
		byte[] fileBytes = File.ReadAllBytes(path);
		int offset = IndexOf(fileBytes, _blob, 0, MagicLength);
		if (offset < 0)
		{
			return null;
		}
		offset += MagicLength;
		// слот обнуляем прямо в fileBytes: буфер локален и после хэширования не читается,
		// так что клон размером в DLL не нужен (минус одна LOH-аллокация на вызов)
		for (int i = 0; i < HashLength; i++)
		{
			fileBytes[offset + i] = 0;
		}
		using (var sha = SHA256.Create())
		{
			return ToHex(sha.ComputeHash(fileBytes));
		}
	}

	// Для отправки в Hello: сбой чтения не должен ломать вход (хост сам откажет по пустому хэшу, если нужно)
	internal static string OwnHashHexForHello()
	{
		try
		{
			return OwnHashHex();
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("AntiTamper.OwnHashHexForHello", ex);
			return null;
		}
	}

	// true = файл изменён ИЛИ проверку нельзя выполнить при зашитом хэше (fail-closed)
	internal static bool IsTampered
	{
		get
		{
			string expected = ExpectedHashHex;
			if (expected == null)
			{
				// рабочая сборка — слот пуст; в релизной сборке пустой слот = изменённый файл
				return ReleaseBuild;
			}
			try
			{
				string actual = OwnHashHex();
				// файл не нашли / слот вырезан / исключение — для релизной сборки это изменение
				return actual == null || !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception ex)
			{
				MpLog.Error($"AntiTamper: проверка не выполнилась при зашитом хэше, отказ (fail-closed): {ex.Message}");
				return true;
			}
		}
	}

	// Хост: допускать ли клиента по его хэшу из Hello. Dev-хост (свой хэш не зашит) — не проверяет.
	// Релизный хост — только клиентов с тем же файлом (Workshop: один файл на всех подписчиков).
	internal static bool AcceptClientHash(string clientHash)
	{
		string expected = ExpectedHashHex;
		if (expected == null)
		{
			// рабочая сборка не проверяет; релизная с пустым слотом никого не допускает (до сюда
			// не доходит: хостинг такой сборки уже запрещён)
			return !ReleaseBuild;
		}
		return !string.IsNullOrEmpty(clientHash) && string.Equals(clientHash, expected, StringComparison.OrdinalIgnoreCase);
	}

	// Ищет свою DLL на диске через паки игры (как ActivePackResolver): работает и для локальной папки
	// Content\multiplayer_poc, и для скачанной копии из Steam Мастерской — путь разный на каждой машине.
	private static string FindAssemblyFile()
	{
		// Universal loader прячет реализации в .bin и загружает выбранную через Assembly.Load(byte[]).
		// Она сообщает реальный путь выбранного файла; обычная сборка ключ не ставит и ищет себя
		// старым способом по паку (Content или Workshop).
		if (AppDomain.CurrentDomain.GetData("VTMP.Universal.ImplPath") is string universalPath
			&& !string.IsNullOrEmpty(universalPath) && File.Exists(universalPath))
		{
			return universalPath;
		}
		var assembly = typeof(AntiTamper).Assembly;
		string fallback = null;
		foreach (var pack in LazyManager<PackManager>.Current.GetPacks(0))
		{
			if (pack?.Directory == null)
			{
				continue;
			}
			string candidate = Path.Combine(pack.Directory.FullName, AssemblyFileName);
			if (!File.Exists(candidate))
			{
				continue;
			}
			if (fallback == null)
			{
				fallback = candidate;
			}
			// как в ActivePackResolver.Resolve: сбой менеджера модов по одному паку не должен
			// ронять весь поиск — пак пропускается, перебор продолжается (fallback уже запомнен)
			ImmutableList<MainMenuMod> mods = default;
			bool modsLoaded = false;
			try
			{
				mods = LazyManager<MainMenuModManager>.Current.GetModsForPack(pack.Id);
				modsLoaded = true;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"AntiTamper.FindAssemblyFile: GetModsForPack failed: {ex.Message}");
			}
			if (!modsLoaded)
			{
				continue;
			}
			for (int i = 0; i < mods.Count; i++)
			{
				if (mods[i] != null && (object)mods[i].GetType().Assembly == assembly)
				{
					return candidate;
				}
			}
		}
		return fallback;
	}

	private static string ToHex(byte[] bytes)
	{
		var chars = new char[bytes.Length * 2];
		for (int i = 0; i < bytes.Length; i++)
		{
			chars[i * 2] = Digits[bytes[i] >> 4];
			chars[i * 2 + 1] = Digits[bytes[i] & 0xF];
		}
		return new string(chars);
	}

	private static int IndexOf(byte[] haystack, byte[] needle, int needleOffset, int needleLength)
	{
		for (int i = 0; i <= haystack.Length - needleLength; i++)
		{
			bool match = true;
			for (int j = 0; j < needleLength; j++)
			{
				if (haystack[i + j] != needle[needleOffset + j])
				{
					match = false;
					break;
				}
			}
			if (match)
			{
				return i;
			}
		}
		return -1;
	}
}

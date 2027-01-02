using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Живой прогон без рук. Обе копии сборки (меню и мир) читают одну командную строку процесса
// (--mp-livetest — последний аргумент, за ним пары «ключ=значение»):
//   role=host|guest run=<папка прогона> save=<файл сейва> join=<адрес хоста>
//   speed=<скорость мира> duration=<сек> start=<сек до действия в меню> lag=<мс> jitter=<мс>
//   shot=<сек между скриншотами> fps=<потолок кадров> name=<имя игрока> identity=<guid>
//   follow=moving — камера держится за первой едущей машиной мира
//   life=N — какая это жизнь процесса (1 — первый запуск, 2 — после убийства и перезапуска;
//   шаги сценария с life=N исполняются только в ней). Каждый следующий запуск мира тем же
//   процессом (гость вернулся к перезапущенному хосту и грузит мир заново) — следующая жизнь
//   steam=0 — хост прогона принимает пиры без проверки Steam-билета (см. SteamAuth.Begin):
//   единственный способ прогнать трёх и больше на одной машине, где все процессы
//   под одним Steam-аккаунтом, и второй пир с тем же SteamId заменяет первого
//   script=<файл сценария действий> — действия «игрока» по игровым секундам (LiveTestScript)
// и действуют сами: хост грузит сейв с намерением хостить и ставит скорость мира, гость входит
// по адресу, обе стороны пишут сердцебиение и скриншоты в папку прогона и закрываются по таймеру.
// Настройки мода тестовый процесс не записывает: обе стороны читают один settings.json игрока.
public static class LiveTest
{
	private const string Prefix = "VTMP.LiveTest.";

	private const string Flag = "--mp-livetest";

	public static bool Active => Role != null;

	private const string RoleKey = Prefix + "role";

	// спрашивают по многу раз за кадр: имя слота готово заранее
	internal static string Role => SharedState.Raw(RoleKey) as string;

	internal static bool IsHost => Role == "host";

	internal static string RunDirectory => Text("run");

	internal static string Save => Text("switchedSave") ?? Text("save");

	internal static string JoinAddress => Text("join");

	internal static string PlayerName => Text("name");

	internal static string Identity => Text("identity");

	internal static float DurationSeconds => Number("duration");

	internal static int Speed => (int)Number("speed");

	internal static float StartDelaySeconds => Number("start");

	internal static float LagMilliseconds => Number("lag");

	internal static float LagJitterMilliseconds => Number("jitter");

	internal static int ScreenshotSeconds => (int)Number("shot");

	internal static bool LagActive => Active && LagMilliseconds > 0f;

	internal static int FrameRateCap => (int)Number("fps");

	internal static bool Follow => Text("follow") == "moving";

	// Файл сценария действий прогона (см. LiveTestScript): пустой — действий нет
	internal static string ScriptPath => Text("script");

	internal static bool NewGame => Text("newgame") == "1";

	internal static bool NoSteam => Text("steam") == "0";

	// Жизнь процесса: life= командной строки (1, если не задан) и каждая следующая — ещё один
	// запуск мира этим процессом: гость, переподключившийся к перезапущенному хосту, грузит мир
	// заново и обязан не повторять шаги первой жизни
	internal static int Life => ((int)Number("life") >= 1 ? (int)Number("life") : 1) + Math.Max(0, WorldStarts - 1);

	// отдельный ключ: меню заново разбирает командную строку и вернуло бы сейв прогона
	internal static void UseSave(string filename)
	{
		SharedState.Set(Prefix + "switchedSave", filename);
	}

	private const string WorldStartsKey = Prefix + "worldStarts";

	// Счётчик запусков мира живёт в общем слоте: у копии сборки нового мира свои static-поля
	private static int WorldStarts => SharedState.Get<int>(WorldStartsKey);

	// Вызывается при каждом запуске мира (LiveTestWorld.TickLiveTest)
	internal static void NoteWorldStart()
	{
		SharedState.Set(WorldStartsKey, WorldStarts + 1);
	}

	// Метка куска общего лога, которым хост стенда досылает вошедшему гостю историю своих действий
	internal const string HistoryLabel = "host-history";

	private static string LogDirectory => Path.Combine(RunDirectory, Role);

	public static void ParseCommandLine()
	{
		Parse(Environment.GetCommandLineArgs(), (key, value) => SharedState.Set(Prefix + key, value));
	}

	// Разбор: за флагом идут пары «ключ=значение» до первого токена без знака равенства.
	// Возвращает число прочитанных пар (покрыто patchtest)
	public static int Parse(string[] arguments, Action<string, string> accept)
	{
		int parsed = 0;
		for (int i = 0; i < arguments.Length; i++)
		{
			if (!string.Equals(arguments[i], Flag, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			for (int j = i + 1; j < arguments.Length; j++)
			{
				int equals = arguments[j].IndexOf('=');
				if (equals <= 0)
				{
					break;
				}
				accept(arguments[j].Substring(0, equals), arguments[j].Substring(equals + 1));
				parsed++;
			}
			break;
		}
		return parsed;
	}

	// Первая копия сборки (меню), до любой другой работы. Окно тестового процесса не на рабочем
	// столе игрока и без фокуса — игра обязана считать кадры в фоне; небольшое окно и потолок
	// кадров держат нагрузку на машину; лог этого процесса — в папку прогона
	internal static void ApplyProcessSettings()
	{
		Application.runInBackground = true;
		Screen.SetResolution(960, 540, false);
		if (FrameRateCap > 0)
		{
			Application.targetFrameRate = FrameRateCap;
			QualitySettings.vSyncCount = 0;
		}
		Directory.CreateDirectory(LogDirectory);
		Directory.CreateDirectory(Path.Combine(RunDirectory, "shots"));
		MpLog.LogDirectoryOverride = LogDirectory;
	}

	// Сейв прогона грузится так же, как его грузит откат миграции: паки сейва плюс пак мода.
	// Игра грузит в мир только паки, с которыми сейв сохранён, — в мире из сейва, сделанного
	// без мода, мода нет вовсе, и прогону в нём нечем действовать. False — мир не загрузится:
	// сейва нет, пак мода не разрешён либо сейву нужны моды, которых нет на машине (на окно
	// игры о недостающих модах на невидимом столе некому ответить)
	internal static bool RestoreBackupNext
	{
		get => SharedState.Get<bool>(Prefix + "restoreBackup");
		set => SharedState.Set(Prefix + "restoreBackup", value);
	}

	private static bool RestoreBackup()
	{
		NetworkHomeWindow.Open();
		var presses = new System.Threading.Thread(() =>
		{
			System.Threading.Thread.Sleep(2000);
			MultiplayerState.RunOnMainThread(() => ScreenCapture.CaptureScreenshot(Path.Combine(RunDirectory, "shots", "host-home.png")));
			System.Threading.Thread.Sleep(1000);
			MultiplayerState.RunOnMainThread(() => PartyBackupsWindow.Open());
			System.Threading.Thread.Sleep(2000);
			MultiplayerState.RunOnMainThread(() => ScreenCapture.CaptureScreenshot(Path.Combine(RunDirectory, "shots", "host-backups.png")));
			System.Threading.Thread.Sleep(1000);
			MultiplayerState.RunOnMainThread(() =>
			{
				LiveTestScript.PressButton("mp_backups_restore");
				ScreenCapture.CaptureScreenshot(Path.Combine(RunDirectory, "shots", "host-backup-confirm.png"));
			});
			System.Threading.Thread.Sleep(2000);
			MultiplayerState.RunOnMainThread(() => LiveTestScript.PressButton("mp_backups_confirm_btn"));
		})
		{
			IsBackground = true
		};
		presses.Start();
		return true;
	}

	internal static bool LoadTestSave()
	{
		if (RestoreBackupNext)
		{
			RestoreBackupNext = false;
			return RestoreBackup();
		}
		// кнопка отчёта есть и в меню: сценарий с шагом report жмёт её и здесь, до загрузки мира
		if (!string.IsNullOrEmpty(ScriptPath) && File.ReadAllText(ScriptPath).Contains("kind=report"))
		{
			bool pressed = LiveTestScript.PressReportButton(out string reason);
			MpLog.Info($"LIVETEST: menu report button pressed={(pressed ? 1 : 0)} reason={reason}");
		}
		var menu = UnityEngine.Object.FindFirstObjectByType<VoxelTycoon.MainMenu.UI.MainMenuFrame>();
		if (menu != null)
		{
			LiveTestScript.LogMenuItems("main", menu);
			ScreenCapture.CaptureScreenshot(Path.Combine(RunDirectory, "shots", "host-mainmenu.png"));
		}
		string wanted = Path.GetFileName(Save);
		List<ExtendedSaveMetadata> saves = SaveManager.GetAllMetadata<ExtendedSaveMetadata>();
		ExtendedSaveMetadata found = null;
		for (int i = 0; i < saves.Count; i++)
		{
			if (string.Equals(Path.GetFileName(saves[i].Filename), wanted, StringComparison.OrdinalIgnoreCase))
			{
				found = saves[i];
				break;
			}
		}
		if (found == null)
		{
			MpLog.Error($"LIVETEST: save '{Save}' not found — the test host cannot load a world");
			return false;
		}
		EditSaveMetadataWindow.GetPacksForSave(found, out var packs, out var missingPacks);
		if (!ActivePackResolver.ApplyToSave(packs, missingPacks))
		{
			MpLog.Error($"LIVETEST: the multiplayer pack is not resolved — the test host cannot load a world");
			return false;
		}
		if (missingPacks.Count > 0)
		{
			MpLog.Error($"LIVETEST: save '{Save}' needs mods that are not installed ({DescribePacks(missingPacks)}) — the test host cannot load a world");
			return false;
		}
		LoadGameHelper.Load(found, packs);
		return true;
	}

	// Загрузка сейва по имени из папки сохранений тем же путём, что «Загрузить игру»:
	// null — удалось, иначе причина отказа. Нужна и сценарию, и тестовой ловушке сироты.
	internal static string LoadWorldByName(string filename)
	{
		string wanted = Path.GetFileName(filename ?? "");
		if (string.IsNullOrEmpty(wanted))
		{
			return "save_missing";
		}
		List<ExtendedSaveMetadata> saves = SaveManager.GetAllMetadata<ExtendedSaveMetadata>();
		ExtendedSaveMetadata found = null;
		for (int i = 0; i < saves.Count; i++)
		{
			if (string.Equals(Path.GetFileName(saves[i].Filename), wanted, StringComparison.OrdinalIgnoreCase))
			{
				found = saves[i];
				break;
			}
		}
		if (found == null)
		{
			return "save_not_found";
		}
		EditSaveMetadataWindow.GetPacksForSave(found, out var packs, out var missingPacks);
		if (missingPacks.Count > 0)
		{
			return "missing_packs";
		}
		LoadGameHelper.Load(found, packs);
		return null;
	}

	private static string DescribePacks(List<ExtendedSaveMetadata.SaveMetadataPack> packs)
	{
		var parts = new List<string>();
		for (int i = 0; i < packs.Count; i++)
		{
			parts.Add(packs[i] != null ? $"{packs[i].Title} [{packs[i].Id}]" : "?");
		}
		return string.Join(", ", parts);
	}

	private static string Text(string key)
	{
		return SharedState.Raw(Prefix + key) as string;
	}

	private static float Number(string key)
	{
		return float.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f;
	}
}

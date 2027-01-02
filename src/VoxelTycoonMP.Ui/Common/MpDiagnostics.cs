using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Сводка для кнопки «сведения»: роль, соединение, пинг, статистика потоков, последние ошибки.
public static class MpDiagnostics
{
	private const int MaxErrors = 5;

	private static readonly object _gate = new();

	private static readonly List<string> _errors = new();

	public static void NoteError(string message)
	{
		try
		{
			lock (_gate)
			{
				_errors.Add($"{DateTime.Now:HH:mm:ss}  {message}");
				while (_errors.Count > MaxErrors)
				{
					_errors.RemoveAt(0);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpDiagnostics.NoteError failed: {ex.Message}");
		}
	}

	public static string Report()
	{
		var report = new StringBuilder();
		try
		{
			var net = ResolveNetSession();
			bool joinInMenu = SessionController.Role == SessionRole.Client;
			report.AppendLine("=== Мультиплеер: сведения ===");
			AppendVerdict(report, net);
			report.AppendLine($"Протокол: v{MpLog.Version} ({MpLog.ModVersion}), сборка {MpLog.BuildId}");
			report.AppendLine($"Игра: {Application.version} (Unity {Application.unityVersion})");
			report.AppendLine($"ОС: {SystemInfo.operatingSystem}");
			if (net == null || !net.IsActive)
			{
				if (joinInMenu)
				{
					// вход идёт прямо сейчас, обычно из главного меню: сессию может держать
					// другая копия сборки, а до установления соединения IsActive ещё false —
					// показываем вход, а не «мультиплеер не активен»
					report.AppendLine($"Состояние: вход в игру ({SessionController.State})");
					string joinStage = MultiplayerState.StatusText;
					if (!string.IsNullOrEmpty(joinStage))
					{
						report.AppendLine($"Этап: {joinStage}");
					}
				}
				else
				{
					report.AppendLine("Состояние: мультиплеер не активен");
				}
			}
			else
			{
				report.AppendLine($"Роль: {(net.IsHost ? "хост" : "клиент")}");
				report.AppendLine(
					$"Соединение: {(net.IsHost ? $"{net.PeerCount} подключений" : JoinConnectionState(net))}");
				report.AppendLine($"Мой PlayerId: {MultiplayerState.MyPlayerId}");
				report.AppendLine($"Пинг до хоста: {(PingSync.RttMs > 0 ? $"{PingSync.RttMs} мс" : "—")}");
				report.AppendLine($"Участников в списке: {PlayerRegistry.Players.Count}");
				report.AppendLine(
					$"Последнее сохранение: {(string.IsNullOrEmpty(MpMeta.SavedAtLocalShort()) ? "не было" : MpMeta.SavedAtLocalShort())}");
				report.AppendLine(
					$"Автосейв: {(MpMeta.Current.AutosaveMinutes > 0 ? $"{MpMeta.Current.AutosaveMinutes} мин" : "выключен")}");
			}
			report.AppendLine(
				$"Права: здания={Permissions.Buildings}, пути={Permissions.Tracks}, снос={Permissions.Demolish}, "
					+ $"транспорт={Permissions.Vehicles}, рельеф={Permissions.Terrain}, электрификация={Permissions.Electrification}");
			report.AppendLine("--- моды ---");
			report.Append(ModCompatibility.Describe());
			report.AppendLine("--- состояние модов с кодом ---");
			report.Append(ModStateSync.Describe());
			report.AppendLine("--- поля модов с кодом ---");
			report.Append(ModFieldSync.Describe());
			AppendPositionStats(report, net);
			AppendStatsSyncStats(report);
			report.AppendLine("--- последние ошибки ---");
			lock (_gate)
			{
				if (_errors.Count == 0)
				{
					report.AppendLine("(нет)");
				}
				else
				{
					foreach (string error in _errors)
					{
						report.AppendLine(error);
					}
				}
			}
		}
		catch (Exception ex)
		{
			report.AppendLine($"(сбор сведений прерван: {ex.Message})");
		}
		return report.ToString();
	}

	// Какую сессию показывать в отчёте. В мире это ModEntry.Net; в меню — сессия входа
	// (MainMenuEntry.Net) копии меню, причём Steam-входы создают её в статике ПОСЛЕДНЕЙ
	// загруженной копии, а это окно всегда живёт в первой — статик бывает null прямо во
	// время идущего входа. Состояние сессии целиком лежит в AppDomain-слотах, поэтому
	// читаем его свежей обёрткой: иначе отчёт в меню во время входа врал «мультиплеер
	// не активен». Обёртка без побочных эффектов — у NetSession нет конструктора с
	// логикой, всё состояние в общих слотах. Соглашение ничем не enforced, поэтому
	// создание обёртки подстраховано: если конструктор NetSession когда-нибудь получит
	// логику и бросит — не роняем отчёт (null ниже даёт ветку «вход в игру»): первый
	// случай идёт SWALLOWED-строкой в лог, повторы — в Swallowed-учёт самого отчёта.
	private static NetSession ResolveNetSession()
	{
		var net = ModEntry.Net ?? MainMenuEntry.Net;
		if (net == null && SessionController.Role == SessionRole.Client)
		{
			try
			{
				return new NetSession();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("MpDiagnostics.ResolveNetSession", swallowed);
				return null;
			}
		}
		return net;
	}

	// «есть»/«устанавливается»/«потеряно»: клиент в фазе Connecting ещё не имел связи —
	// «потеряно» для него ложь
	private static string JoinConnectionState(NetSession net)
	{
		if (net.IsConnected)
		{
			return "есть";
		}
		return SessionController.State == SessionState.Connecting ? "устанавливается" : "потеряно";
	}

	// Итог одной строкой и главные показатели: по ним сразу видно, всё ли хорошо.
	private static void AppendVerdict(StringBuilder sb, NetSession net)
	{
		try
		{
			var problems = new List<string>();
			bool active = net != null && net.IsActive;
			if (active && !net.IsHost && !net.IsConnected && SessionController.State != SessionState.Connecting)
			{
				problems.Add("связь с хостом потеряна");
			}
			if (active && !net.IsHost)
			{
				if (WorldSyncStats.Current.Stuck)
				{
					problems.Add($"мир расходится с хостом ({WorldSyncStats.Current.DifferingZones} зон) и не чинится");
				}
				else if (WorldSyncStats.Current.Diverged)
				{
					problems.Add($"мир сверяется с хостом (зон: {WorldSyncStats.Current.DifferingZones})");
				}
				if (StateHeal.MismatchLasts)
				{
					problems.Add($"состояние мода расходится: {StateHeal.LastCheckText}");
				}
				if (LinkCheckGuest.DifferingKinds > 0)
				{
					problems.Add($"расходятся с хостом: {LinkCheckGuest.Describe()}");
				}
				if (TerrainTrim.LastVerifySummary != null && TerrainTrim.LastVerifySummary.StartsWith("НЕ СОВПАЛ", StringComparison.Ordinal))
				{
					problems.Add($"рельеф {TerrainTrim.LastVerifySummary}");
				}
			}
			lock (_gate)
			{
				if (_errors.Count > 0)
				{
					problems.Add($"есть недавние ошибки ({_errors.Count})");
				}
			}
			sb.AppendLine(problems.Count == 0
				? "ИТОГ: всё в порядке"
				: $"ИТОГ: внимание — {string.Join("; ", problems)}");
			sb.AppendLine("--- главное ---");
			if (active && !net.IsHost)
			{
				sb.AppendLine($"Мир: {WorldSyncStats.StatusText()}; сверок получено={WorldSyncStats.Current.BeatsReceived}, "
					+ $"расхождений={WorldSyncStats.Current.Mismatches}, полных пересылок={WorldSyncStats.Current.FullFallbacks}, "
					+ $"исправлено={WorldSyncStats.Current.Recoveries}");
				sb.AppendLine($"Pump: parkOverflow={NetSession.ParkOverflowCount}, "
					+ $"parkBudgetDropped={NetSession.ParkBudgetDropCount}, parkHandoff={NetSession.ParkHandoffCount}");
				string stateText = StateHeal.LastCheckText;
				sb.AppendLine($"Состояние мода: {(stateText == null ? "ещё не сверялось" : (stateText.Length == 0 ? "совпадает с хостом" : stateText))}");
				sb.AppendLine($"Светофоры, провода, владельцы, маршруты: проверок={LinkCheckGuest.Checks}, "
					+ $"расхождений={LinkCheckGuest.Mismatches}, починено={LinkCheckGuest.Repairs}");
				sb.AppendLine($"Рельеф (сверка при входе): {TerrainTrim.LastVerifySummary ?? "не сверялся"}");
			}
			if (active && net.IsHost)
			{
				sb.AppendLine($"Рельеф (урезание сейва для входа): {TerrainTrim.LastTrimSummary ?? "ещё не было входов"}"
					+ (TerrainTrim.DisabledForSession ? "; ОТКЛЮЧЕНО до конца сессии (клиент сообщил о расхождении)" : ""));
			}
			int activeContracts = 0;
			foreach (var contract in ContractRegistry.Snapshot())
			{
				if (contract.Active)
				{
					activeContracts++;
				}
			}
			sb.AppendLine($"Контракты: активных {activeContracts}");
			sb.AppendLine($"Отправлено за сессию: {NetSession.TotalsSummary()}");
			sb.AppendLine($"Сжатие JSON: {FrameCompression.TotalsSummary()}");
			MpMetrics.Describe(sb);
		}
		catch (Exception ex)
		{
			sb.AppendLine($"(итог не собран: {ex.Message})");
		}
	}

	// «сначала измерить»: радиус/порог для interest management пока
	// не из чего выводить без этих чисел на реальной сессии — раньше их не было видно нигде
	private static void AppendPositionStats(StringBuilder sb, NetSession net)
	{
		try
		{
			sb.AppendLine("--- позиции транспорта ---");
			int count = VehicleSync.AllVehicles().Count;
			sb.AppendLine($"Машин в мире: {count}");
			var vehiclePositions = ModEntry.VehiclePositions;
			if (vehiclePositions == null || net == null || !net.IsActive)
			{
				sb.AppendLine("(поток позиций не активен)");
				return;
			}
			if (net.IsHost)
			{
				sb.AppendLine(
					$"Хост: снимков отправлено={vehiclePositions.HostSnapshotsQueued}, байт всего={vehiclePositions.HostBytesQueued}, "
						+ $"последний снимок: {vehiclePositions.HostLastPacketVehicleCount} машин × "
						+ $"{vehiclePositions.HostLastPacketPeerCount} пиров, кодирование={vehiclePositions.HostLastEncodeMs:0.00} мс");
			}
			sb.AppendLine(
				$"Клиент: пакетов принято={vehiclePositions.ClientPacketsReceived}, устаревших "
					+ $"отброшено={vehiclePositions.ClientStaleDiscarded}, чужой мир "
					+ $"отброшено={vehiclePositions.ClientForeignWorldDiscarded}");
			sb.AppendLine(
				$"Клиент: интерполировано={vehiclePositions.ClientInterpolated}, экстраполировано={vehiclePositions.ClientExtrapolated}, "
					+ $"жёстких коррекций={vehiclePositions.ClientHardCorrections}, цепочка не "
					+ $"найдена={vehiclePositions.ClientChainFallbacks}");
			sb.AppendLine(
				$"Клиент: задержка рендера={vehiclePositions.ClientRenderDelayMs:0} мс, смещение "
					+ $"часов={vehiclePositions.ClientClockOffsetMs:0} мс, обработка "
					+ $"пакета={vehiclePositions.ClientLastProcessingMs:0.00} мс");
			sb.AppendLine($"Транспорт: снимков отброшено очередью (устарели) — legacy={NetSession.PositionSnapshotsDropped}");
		}
		catch (Exception ex)
		{
			sb.AppendLine($"(сбор статистики позиций прерван: {ex.Message})");
		}
	}

	// фактический размер строки StatsSyncDto отдельно от полного конверта NetMessage
	// (двойная сериализация) — обещаниям об объёме нужна опора на замер
	private static void AppendStatsSyncStats(StringBuilder sb)
	{
		try
		{
			sb.AppendLine("--- StatsSync ---");
			sb.AppendLine(
				$"Последняя рассылка: DTO={StatsSync.LastBroadcastJsonBytes} байт, конверт "
					+ $"NetMessage={StatsSync.LastBroadcastEnvelopeBytes} байт (разница — двойная сериализация), "
					+ $"кодирование={StatsSync.LastEncodeMs:0.00} мс");
			// места, где исключение глоталось повторно (первый случай каждого — в логе, SWALLOWED)
			string swallowed = MpLog.SwallowedSummary();
			sb.AppendLine($"Проглоченные исключения (повторы): {(string.IsNullOrEmpty(swallowed) ? "нет" : swallowed)}");
		}
		catch (Exception ex)
		{
			sb.AppendLine($"(сбор статистики StatsSync прерван: {ex.Message})");
		}
	}

	/// <summary>Собрать архив со сведениями и логами и показать его в проводнике. done — на главном
	/// потоке, при любом исходе.</summary>
	public static void BuildReport(Action done)
	{
		// сведения и пути берутся на главном потоке: Unity из фонового не отвечает
		string summary = Report();
		string folder = LogFolder();
		string playerLog = Application.consoleLogPath;
		System.Threading.ThreadPool.QueueUserWorkItem(_ =>
		{
			string path = null;
			string error = null;
			try
			{
				path = MpReportFile.Build(folder, summary, playerLog);
			}
			catch (Exception ex)
			{
				error = ex.Message;
				MpLog.Error($"REPORT: build failed: {ex}");
			}
			MultiplayerState.RunOnMainThread(() =>
			{
				ModEntry.ShowNotification(error == null
					? MpStrings.Get("mp_report_ready", System.IO.Path.GetFileName(path))
					: MpStrings.Get("mp_report_failed", error));
				if (LiveTest.Active)
				{
					// стенд жмёт настоящую кнопку, но окна Проводника на компьютере открывать не должен: проверяет сам архив
					MpLog.Info($"LIVETEST-REPORT entries={(error == null ? ReadableEntries(path) : 0)} file={System.IO.Path.GetFileName(path ?? "-")}");
				}
				else if (error == null)
				{
					OpenFolder(folder);
				}
				done?.Invoke();
			});
		});
	}

	// Сколько файлов архива читается до конца; 0 — архив испорчен или пуст
	private static int ReadableEntries(string path)
	{
		try
		{
			using var zip = new System.IO.Compression.ZipArchive(File.OpenRead(path), System.IO.Compression.ZipArchiveMode.Read);
			foreach (var entry in zip.Entries)
			{
				using var content = entry.Open();
				content.CopyTo(Stream.Null);
			}
			return zip.Entries.Count;
		}
		catch (Exception ex)
		{
			MpLog.Error($"REPORT: the archive can not be read: {ex.Message}");
			return 0;
		}
	}

	public static void OpenLogFolder()
	{
		try
		{
			string folder = LogFolder();
			if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_logs_not_found", folder));
			}
			else
			{
				OpenFolder(folder);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OpenLogFolder failed: {ex.Message}");
		}
	}

	private static void OpenFolder(string folder)
	{
		try
		{
			if (Application.platform == RuntimePlatform.WindowsPlayer
				|| Application.platform == RuntimePlatform.WindowsEditor)
			{
				// Application.OpenURL("file:///...") в Windows-плеере не открывает проводник:
				// вызываем explorer.exe напрямую.
				System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
				{
					FileName = "explorer.exe",
					Arguments = "\"" + folder + "\"",
					UseShellExecute = true
				});
				MpLog.Info($"OpenLogFolder: explorer started for {folder}");
				return;
			}
			Application.OpenURL(new Uri(folder).AbsoluteUri);
		}
		catch (Exception ex)
		{
			MpLog.Error($"OpenLogFolder shell failed: {ex.Message}");
			Application.OpenURL($"file:///{folder.Replace('\\', '/')}");
		}
	}

	private static string LogFolder()
	{
		try
		{
			// путь спрашиваем у самого логгера (MpLog.LogDirectory): мод пишет логи в
			// <корень игры>/mp_logs, а не в окрестности persistentDataPath (AppData/LocalLow),
			// и источник пути один — кнопка не разойдётся с реальной папкой
			return MpLog.LogDirectory();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MpDiagnostics.LogFolder", swallowed);
			return "";
		}
	}
}

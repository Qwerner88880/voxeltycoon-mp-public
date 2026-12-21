using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Личные настройки игрока в settings.json: имя, цвет, недавние хосты, отображение курсоров и карты.
public static class MpSettings
{
	public sealed class RecentHost
	{
		public string Address;

		public string HostName;

		public string LastAt;

		public string LastSort;
	}

	public sealed class TrustedPlayer
	{
		public ulong SteamId;

		public string Name = "";
	}

	public sealed class SettingsData
	{
		public int Schema = CurrentSchema;

		// Допуск по Steam-аккаунту: общий список доверенных игроков (действует во всех мирах хоста) и
		// требование «входят только доверенные». Включено по умолчанию: копия мода у постороннего не
		// даёт ему входа в вашу игру. Новый игрок при первом входе получает у хоста запрос «разрешить?».
		public bool RequireTrustedPlayers = true;

		public List<TrustedPlayer> TrustedPlayers = new();

		public bool DependencyWakeups = true;

		public string PlayerName = "";

		public string PlayerGuid = "";

		public string PlayerColor = "";

		public List<RecentHost> RecentHosts = new();

		public bool ShowCursors = true;

		// сейв для входа клиента без рельефа, который клиент достроит из seed (TerrainTrim)
		public bool TrimTerrainOnTransfer;

		// репликация полей модов с кодом от хоста к гостю (ModFieldSync)
		public bool SyncModFields;

			public string ResumeSlot = "";

			public bool ShowPreviews = true;

		public bool ShowChat = true;

		// общий лог: строки Info/Error обеих сторон пересылаются друг другу и пишутся в shared-*.log
		// T-12/T-19: opt-in, по умолчанию не отправляем строки в общий канал.
		// Старое сохранённое true могло быть прежним дефолтом — схема 5 сбрасывает его.
		public bool ShareLogs = false;

		public bool FleetOnlyMine = true;

		// курсоры других игроков: локальные настройки отображения
		public float CursorSize = 1f;

		public bool ShowCursorNames = true;

		public float CursorOpacity = 1f;

		public float UiScale = 1f;

		// карта: показ мини-виджета (полная карта всегда доступна по Alt+M)
		// и слои по умолчанию — переживают перезапуск, при отсутствии полей = дефолты
		public bool ShowMiniMap = true;

		public bool MapLayerCities = true;

		public bool MapLayerStations = true;

		public bool MapLayerBuildings = true;

		public bool MapLayerPlayers = true;

		public bool MapLayerVehicles = true;

		public bool MapLayerOwnership = true;

		// слой маршрутов на полной карте (прото 30-эра, roadmap)
		public bool MapLayerRoutes = true;

		// карта v2: мини-карта вращается за камерой (круг инвариантен к повороту)
		public bool MapMiniRotate = true;

		// Схематичная карта (текстура мира по данным) вместо снимка служебной камерой.
		// По умолчанию false — то есть карта как в игре: реальный мир сверху, ортокамера.
		// Схема (true) даёт чёткий обзор всей разрешённой области на дальнем зуме, но
		// выглядит нарисованной; решение по MINIMAP_PLAN §15.3 было обратным.
		public bool MapSchematic = false;

		// (хост) интерес-менеджмент потока позиций по зоне камеры клиента;
		// false = полный поток всем (откат)
		public bool HostInterestMgmt = true;

		// упорядоченная полоса World (подтверждения — одной очередью,
		// квота справедливости для снимков). Выкл = старые приоритеты по типу
		public bool OrderedLanes = true;

		// снимки флита не трогают сущности, подтверждённые новее снимка
		public bool SnapshotSeqFilter = true;

		// (хост) анти-флуд путей: лимит скорости постройки рельс/дорог от клиентов
		public bool HostTrackFloodGuard = true;

		// (хост) сколько игроков в мире всего, вместе с хостом. Бета проверена на двух; по умолчанию 4.
		public int MaxPlayers = DefaultMaxPlayers;
	}

	private const int DefaultMaxPlayers = 4;

	private const int MinMaxPlayers = 2;

	private const int MaxMaxPlayers = 8;

	/// <summary>Лимит игроков (с хостом), приведённый к допустимому диапазону 2–8.</summary>
	public static int MaxPlayers
	{
		get
		{
			int value = Data?.MaxPlayers ?? DefaultMaxPlayers;
			return value < MinMaxPlayers ? MinMaxPlayers : (value > MaxMaxPlayers ? MaxMaxPlayers : value);
		}
	}

	private const int CurrentSchema = 5;

	// volatile — безопасная публикация объекта в быстром пути геттера Data (чтение без лока)
	private static volatile SettingsData _data;

	private static string _directory;

	private static string SettingsPath => $"{Directory}/settings.json";

	public static string Directory
	{
		get
		{
			if (_directory == null)
			{
				try
				{
					_directory = $"{Application.persistentDataPath}/multiplayer_mp";
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("MpSettings.Directory", swallowed);
					_directory = ".";
				}
			}
			return _directory;
		}
	}

	public static SettingsData Data
	{
		get
		{
			// инициализация под тем же _saveGate: при одновременном первом обращении из UI
			// и join-потока Load() выполнялся бы дважды, а позднее присваивание _data
			// затирало правки, сделанные между двумя Load. Лок реентерабелен — вложенный
			// Save() миграций Load тот же замок не deadlock'ит. Проверка null вне лока —
			// чтения после инициализации остаются без лока
			if (_data == null)
			{
				lock (_saveGate)
				{
					_data ??= Load() ?? new SettingsData();
				}
			}
			return _data;
		}
	}

	public static string IdentityGuid
	{
		get
		{
			// живой прогон: личность тестового процесса задаётся командной строкой
			if (LiveTest.Identity != null)
			{
				return LiveTest.Identity;
			}
			// мутация + сохранение под тем же локом, что и Save: геттер зовётся
			// из фоновых join-потоков при пустом PlayerGuid
			lock (_saveGate)
			{
				if (string.IsNullOrEmpty(Data.PlayerGuid))
				{
					Data.PlayerGuid = Guid.NewGuid().ToString("N");
					Save();
				}
				return Data.PlayerGuid;
			}
		}
	}

	public static string DisplayName
	{
		get
		{
			// живой прогон: имя тестового процесса задаётся командной строкой
			if (LiveTest.PlayerName != null)
			{
				return LiveTest.PlayerName;
			}
			string playerName = Data.PlayerName;
			if (!string.IsNullOrWhiteSpace(playerName))
			{
				return playerName.Trim();
			}
			return PlayerNameHelper.GetDisplayName();
		}
	}

	public static Color PlayerColorOrAuto
	{
		get
		{
			string playerColor = Data.PlayerColor;
			if (!string.IsNullOrEmpty(playerColor))
			{
				try
				{
					if (ColorUtility.TryParseHtmlString(playerColor, out var color))
					{
						return color;
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"MpSettings.PlayerColorOrAuto failed: {ex.Message}");
				}
			}
			return ColorForName(DisplayName);
		}
	}

	private static SettingsData Load()
	{
		try
		{
			if (!File.Exists(SettingsPath))
			{
				return null;
			}
			var loaded = MpJson.Deserialize<SettingsData>(File.ReadAllText(SettingsPath));
			if (loaded == null)
			{
				BackupCorrupt();
				return null;
			}
			loaded.RecentHosts ??= new List<RecentHost>();
			loaded.TrustedPlayers ??= new List<TrustedPlayer>();
			loaded.UiScale = Mathf.Clamp(loaded.UiScale, 0.8f, 1.3f);
			if (loaded.Schema < 1)
			{
				loaded.Schema = 1;
				_data = loaded;
				Save();
			}
			if (loaded.Schema < 2)
			{
				// схема 2: урезание рельефа и репликация полей модов стали выключенными по умолчанию
				// (на живом входе клиент долго достраивал рельеф из генератора); включаются вручную
				loaded.TrimTerrainOnTransfer = false;
				loaded.SyncModFields = false;
				loaded.Schema = 2;
				_data = loaded;
				Save();
			}
			if (loaded.Schema < 3)
			{
				// схема 3: мини-карта по схеме мира (текстура по данным) вместо второго рендера мира камерой.
				// Рендер камерой давал рывок 12–19 мс дважды в секунду; схема плавно следует за камерой.
				loaded.MapSchematic = true;
				loaded.Schema = 3;
				_data = loaded;
				Save();
			}
			if (loaded.Schema < 4)
			{
				// схема 4: схема мира по умолчанию выключена (миникарта как раньше, с поворотом); у кого схема включена с прошлой миграции — один раз сбрасываем, дальше — переключатель в настройках
				loaded.MapSchematic = false;
				loaded.Schema = 4;
				_data = loaded;
				Save();
			}
			if (loaded.Schema < 5)
			{
				// T-12/T-19: старый ShareLogs=true был дефолтом и не доказывает opt-in;
				// при privacy-миграции сбрасываем всем, пользователь включает заново осознанно.
				loaded.ShareLogs = false;
				loaded.Schema = 5;
				_data = loaded;
				Save();
			}
			return loaded;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpSettings: повреждённый settings.json — {ex.Message} (использую дефолты)");
			BackupCorrupt();
			return null;
		}
	}

	private static void BackupCorrupt()
	{
		try
		{
			if (File.Exists(SettingsPath))
			{
				File.Copy(SettingsPath, $"{SettingsPath}.bad", overwrite: true);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSettings.BackupCorrupt failed: {ex.Message}");
		}
	}

	// сериализация сохранений: Save зовётся и с главного потока, и из фоновых join-потоков
	// (IdentityGuid при первом входе), а .tmp-путь общий — без лока наложившиеся
	// сохранения могли оставить недописанный settings.json (BackupCorrupt + дефолты)
	private static readonly object _saveGate = new();

	public static void Save()
	{
		// живой прогон: настройки игрока тестовый процесс не записывает — обе стороны
		// прогона читают один файл
		if (LiveTest.Active)
		{
			return;
		}
		lock (_saveGate)
		{
			try
			{
				System.IO.Directory.CreateDirectory(Directory);
				string contents = JsonConvert.SerializeObject(Data, Formatting.Indented);
				string tempPath = $"{SettingsPath}.tmp";
				File.WriteAllText(tempPath, contents);
				if (File.Exists(SettingsPath))
				{
					File.Replace(tempPath, SettingsPath, null);
				}
				else
				{
					File.Move(tempPath, SettingsPath);
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"MpSettings: сохранить не удалось — {ex.Message}");
			}
		}
	}

	public static void SetPlayerName(string name)
	{
		Data.PlayerName = (name ?? "").Trim();
		Save();
	}

	public static void SetPlayerColor(Color c)
	{
		Data.PlayerColor = $"#{ColorUtility.ToHtmlStringRGB(c)}";
		Save();
	}

	public static void RememberHost(string address, string hostName)
	{
		try
		{
			// мутация списка и Save — под одним _saveGate: фоновый join-поток этой же
			// копии сборки в это время может сериализовать Data (IdentityGuid → Save при
			// первом входе), и Find/Add/Sort/RemoveRange параллельно перечислению списка
			// сериализатором рвали сохранение настроек целиком. Лок реентерабелен —
			// вложенный Save() тот же замок не deadlock'ит
			lock (_saveGate)
			{
				var recentHosts = Data.RecentHosts;
				var known = recentHosts.Find(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase));
				if (known == null)
				{
					known = new RecentHost();
					recentHosts.Add(known);
				}
				known.Address = address;
				known.HostName = hostName ?? "";
				known.LastAt = DateTime.Now.ToString("dd.MM HH:mm");
				// ключ сортировки с годом: «dd.MM HH:mm» сравнивается строкой и ломается
				// через Новый год («31.12» > «01.01» следующего года).
				known.LastSort = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
				// записи без LastSort (legacy) сортируем последними: их LastAt «dd.MM HH:mm»
				// несравнима с ключом «yyyy-MM-dd …» — «31.12» всплывала выше свежих хостов
				recentHosts.Sort((a, b) => string.CompareOrdinal(b.LastSort ?? "", a.LastSort ?? ""));
				if (recentHosts.Count > 8)
				{
					recentHosts.RemoveRange(8, recentHosts.Count - 8);
				}
				Save();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpSettings.RememberHost failed: {ex.Message}");
		}
	}

	public static void ForgetHost(string address)
	{
		try
		{
			// тот же класс гонки, что RememberHost: RemoveAll по списку, который
			// фоновая Save может перечислять сериализатором
			lock (_saveGate)
			{
				Data.RecentHosts.RemoveAll(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase));
				Save();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSettings.ForgetHost failed: {ex.Message}");
		}
	}

	/// <summary>Запомнить игрока в общем списке доверенных (действует во всех мирах этого хоста):
	/// добавить запись или обновить имя у существующей.</summary>
	public static void TrustPlayer(ulong steamId, string name)
	{
		try
		{
			// тот же класс гонки, что RememberHost: Add/правка имени по списку TrustedPlayers,
			// который фоновая Save может перечислять сериализатором. Зовётся из SessionWhitelist
			// под его Gate — порядок локов всегда Gate → _saveGate, лок реентерабелен,
			// вложенный Save() тот же замок не deadlock'ит
			lock (_saveGate)
			{
				var trusted = Data.TrustedPlayers;
				if (trusted == null)
				{
					return;
				}
				for (int i = 0; i < trusted.Count; i++)
				{
					if (trusted[i].SteamId == steamId)
					{
						if (!string.IsNullOrEmpty(name))
						{
							trusted[i].Name = name;
						}
						Save();
						return;
					}
				}
				trusted.Add(new TrustedPlayer { SteamId = steamId, Name = name ?? "" });
				Save();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpSettings.TrustPlayer failed: {ex.Message}");
		}
	}

	public static void ForgetTrustedPlayer(ulong steamId)
	{
		try
		{
			// тот же класс гонки, что ForgetHost: RemoveAll по списку, который
			// фоновая Save может перечислять сериализатором
			lock (_saveGate)
			{
				Data.TrustedPlayers?.RemoveAll(t => t.SteamId == steamId);
				Save();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSettings.ForgetTrustedPlayer failed: {ex.Message}");
		}
	}

	public static Color ColorForName(string name)
	{
		return MpPalette.ForName(name);
	}
}

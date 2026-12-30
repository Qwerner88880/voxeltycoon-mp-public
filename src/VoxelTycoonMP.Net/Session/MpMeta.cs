using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Net;

// Файл рядом с сейвом: правила партии, права гостей по умолчанию, белый список, авторство построек, время последнего сохранения.
public static class MpMeta
{
	public sealed class Rules
	{
		public bool DefaultBuildings = true;

		public bool DefaultTracks = true;

		public bool DefaultDemolish = true;

		public bool DefaultVehicles = true;

		// раньше делили право строить/сносить рельеф и провода/электрификацию
		// вместе с Buildings/Tracks — миграция старых правил в LoadOrCreate (Schema<2)
		public bool DefaultTerrain = true;

		public bool DefaultElectrification = true;

		public bool DefaultResearch = true;

		public bool DefaultRegionLicense = true;

		public bool DefaultFinance = true;

		public int AutosaveMinutes = 10;

		public bool AcceptSaveRequests;

		public string Mode = "coop";

		// «только своя компания» (усиление OwnershipPolicy для coop) и
		// «лично мои постройки» (реестр авторства; off по умолчанию, требует записей)
		public bool OwnCompanyOnly;

		public bool PersonalAuthorshipOnly;
	}

	public sealed class WhitelistEntry
	{
		public ulong SteamId;

		public string Name = "";
	}

	public sealed class AuthorshipEntry
	{
		public string ObjectKey;

		public string AuthorGuid;

		public long AtUtcTicks;
	}

	public sealed class AuthorshipData
	{
		public List<AuthorshipEntry> Entries = new();
	}

	public sealed class WhitelistData
	{
		public bool Enabled = true;

		// Новый формат: допуск хранится только в мете этого мира, без слияния с общим списком.
		// У старых сейвов поля нет — при загрузке один раз переносим прежнее поведение.
		public bool PerWorldScoped = true;

		public List<WhitelistEntry> Entries = new();
	}

	/// <summary>Подтверждённая привязка steamId→guid, переживающая рестарт хоста.
	/// Без неё BySteamId после перезапуска пуст, и первый входящий успевал заявить
	/// GUID жертвы как свой (см. SteamIdentityRegistry.ResolveGuidLocked).</summary>
	public sealed class IdentityEntry
	{
		public string Guid = "";

		// 0 = non-Steam; такие записи не пишутся (неотличимы от заявителя)
		public ulong SteamId;

		public string Name = "";
	}

	public sealed class IdentitiesData
	{
		public List<IdentityEntry> Entries = new();
	}

	public sealed class MetaData
	{
		public int Schema = 1;

		public string SessionId = "";

		public string SavedAtUtc = "";

		public Rules Rules = new();

		// с миром, а не в PartyRules/ToMessage(): список не рассылается всем участникам
		public WhitelistData Whitelist = new();

		// реестр авторства объектов — тоже с миром
		public AuthorshipData Authorship = new();

		// персистентные привязки личностей (схема 3) — только хост, на провод не уходят
		public IdentitiesData Identities = new();

		// хвост летописи (roadmap: переживает перезапуск хоста) и per-company
		// политика автозамены (json) — обе с миром, не в Rules (не рассылаются всем)
		public List<string> ChronicleEvents = new();

		public string ReplacementPoliciesJson = "";
	}

	private static MetaData _cache;

	private static string _cacheFile;

	public static Rules Current { get; private set; } = new Rules();

	public static WhitelistData CurrentWhitelist { get; private set; } = new WhitelistData();

	public static AuthorshipData CurrentAuthorship { get; private set; } = new AuthorshipData();

	// персистентные привязки steamId→guid (схема 3); пусто в старых метах — легитимно
	public static IdentitiesData CurrentIdentities { get; private set; } = new IdentitiesData();

	// roadmap-персистентность: хвост летописи + per-company автозамена
	public static List<string> CurrentChronicleEvents { get; private set; } = new List<string>();

	public static string CurrentReplacementPoliciesJson { get; private set; } = "";

	public static string SavedAtUtc { get; private set; } = "";

	private static string PathFor(string saveFilename)
	{
		try
		{
			string fileName = Path.GetFileName(saveFilename);
			if (string.IsNullOrEmpty(fileName))
			{
				return null;
			}
			return Path.Combine(SaveManager.SavesDirectory, $"{fileName}.mpmeta.json");
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpMeta.PathFor failed: {ex.Message}");
			return null;
		}
	}

	public static MetaData LoadOrCreate(string saveFilename)
	{
		string path = PathFor(saveFilename);
		if (path == null)
		{
			return new MetaData();
		}
		MetaData meta = null;
		bool fileExisted = false;
		bool existedButCorrupt = false;
		try
		{
			fileExisted = File.Exists(path);
			if (fileExisted)
			{
				meta = JsonConvert.DeserializeObject<MetaData>(File.ReadAllText(path));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpMeta: повреждённый {Path.GetFileName(path)} — {ex.Message} (беру дефолты)");
			BackupCorrupt(path);
			meta = null;
			// файл СУЩЕСТВОВАЛ (значит хост уже настраивал права/вайтлист), но не читается —
			// не путать с первым запуском нового мира: там default WhitelistData.Enabled = true
			// с пустым списком (хост допускается, гостям нужна запись в whitelist) — ожидаемо,
			// здесь молчаливый откат настроенного вайтлиста к дефолту был бы решением ЗА хоста
			existedButCorrupt = true;
		}
		if (meta == null)
		{
			if (fileExisted && !existedButCorrupt)
			{
				// null-парс: файл существует, но DeserializeObject вернул null БЕЗ исключения
				// (пустой файл или содержимое «null») — настройки ТАМ БЫЛИ, это не первый
				// запуск нового мира; без этой ветки закрытый вайтлист молча откатывался
				// в открытый (existedButCorrupt оставался false)
				BackupCorrupt(path);
				existedButCorrupt = true;
				MpLog.Error($"MpMeta: {Path.GetFileName(path)} пуст или распарсен как null — настройки повреждены");
			}
			meta = new MetaData
			{
				SessionId = MultiplayerState.SessionId,
				SavedAtUtc = DateTime.UtcNow.ToString("o")
			};
			if (existedButCorrupt)
			{
				// fail-closed: вход только хосту, пока тот явно не перенастроит вайтлист —
				// вместо тихого открытия сессии, которая была закрыта до повреждения файла
				meta.Whitelist.Enabled = true;
				MpLog.Error("MpMeta: настройки повреждены — вайтлист принудительно ВКЛЮЧЁН (пусто, только хост) до решения хоста");
			}
			Save(saveFilename, meta);
		}
		if (meta.Rules == null)
		{
			// явный «Rules»: null в существовавшем файле, который распарсился без исключения
			// (свежая MetaData сюда не попадает — её поле инициализировано): файл был ⇒ права
			// были настроены (Save пишет блок всегда) ⇒ тот же инвариант «не открывать молча»,
			// что и у веток повреждения выше: тихо возвращать отозванные права на стройку/снос
			// нельзя — fail-closed по всем правам до явного решения хоста
			BackupCorrupt(path);
			MpLog.Error($"MpMeta: {Path.GetFileName(path)} прочитан с Rules=null — все права гостей принудительно ОТКЛЮЧЕНЫ до решения хоста");
			meta.Rules = new Rules
			{
				DefaultBuildings = false,
				DefaultTracks = false,
				DefaultDemolish = false,
				DefaultVehicles = false,
				DefaultTerrain = false,
				DefaultElectrification = false,
				DefaultResearch = false,
				DefaultRegionLicense = false,
				DefaultFinance = false
			};
		}
		// «Authorship»: null бывает лишь в частично повреждённом файле — чиним безусловно,
		// не привязывая к ветке Whitelist=null, иначе null переживал бы каждый Save
		meta.Authorship ??= new AuthorshipData();
		if (meta.Whitelist == null)
		{
			// явный «Whitelist»: null в существовавшем файле, который распарсился без исключения
			// (свежая MetaData сюда не попадает — её поле инициализировано): файл был ⇒ вайтлист
			// был настроен (Save пишет блок всегда) ⇒ тот же инвариант «не открывать молча»,
			// что и в ветках повреждения выше; уцелевшие блоки не трогаем, этот — fail-closed
			BackupCorrupt(path);
			MpLog.Error($"MpMeta: {Path.GetFileName(path)} прочитан с Whitelist=null — вайтлист принудительно ВКЛЮЧЁН (пусто, только хост) до решения хоста");
			meta.Whitelist = new WhitelistData
			{
				Enabled = true
			};
		}
		meta.Whitelist.Entries ??= new List<WhitelistEntry>();
		if (!meta.Whitelist.PerWorldScoped)
		{
			meta.Whitelist.PerWorldScoped = true;
			meta.Whitelist.Enabled = true;
		}
		// Identities нет в старых файлах (схема <3) — инициализатор класса даёт пустой
		// список, миграция не нужна: «привязок не известно» и есть корректное состояние
		meta.Identities ??= new IdentitiesData();
		meta.Identities.Entries ??= new List<IdentityEntry>();
		if (meta.Schema < 1)
		{
			meta.Schema = 1;
			Save(saveFilename, meta);
		}
		if (meta.Schema < 2)
		{
			// старые правила не различали Terrain/Electrification — наследуем от
			// Buildings/Tracks один раз, дальше это уже независимые переключатели
			meta.Rules.DefaultTerrain = meta.Rules.DefaultBuildings;
			meta.Rules.DefaultElectrification = meta.Rules.DefaultTracks;
			meta.Schema = 2;
			Save(saveFilename, meta);
		}
		if (meta.Schema < 3)
		{
			// схема 3 добавляет Identities; данных для миграции нет (привязки берутся из
			// live-реестра при первом сохранении), немедленная запись файла не нужна
			meta.Schema = 3;
		}
		_cache = meta;
		_cacheFile = saveFilename;
		Current = meta.Rules;
		CurrentWhitelist = meta.Whitelist;
		CurrentAuthorship = meta.Authorship ?? new AuthorshipData();
		CurrentIdentities = meta.Identities;
		CurrentChronicleEvents = meta.ChronicleEvents ?? new List<string>();
		CurrentReplacementPoliciesJson = meta.ReplacementPoliciesJson ?? "";
		SavedAtUtc = meta.SavedAtUtc ?? "";
		return meta;
	}

	/// <summary>Мир без файла меты не наследует НИЧЕГО от прошлого/resume-мира: не только
	/// Rules, но и Whitelist (VT205-13: иначе новый мир открывался с Enabled=false или
	/// чужими entries A), реестр авторства, привязки личностей, летопись и политики
	/// автозамены. Сброс также отвязывает _cache, чтобы первый MarkSaved нового мира
	/// не взял объекты меты предыдущего.</summary>
	public static void ResetRulesToDefaults()
	{
		Current = new Rules();
		CurrentWhitelist = new WhitelistData();
		CurrentAuthorship = new AuthorshipData();
		CurrentIdentities = new IdentitiesData();
		CurrentChronicleEvents = new List<string>();
		CurrentReplacementPoliciesJson = "";
		SavedAtUtc = "";
		_cache = null;
		_cacheFile = null;
	}

	public static bool Save(string saveFilename, MetaData data)
	{
		string path = PathFor(saveFilename);
		if (path == null || data == null)
		{
			return false;
		}
		try
		{
			string contents = JsonConvert.SerializeObject(data, Formatting.Indented);
			string tempPath = $"{path}.tmp";
			File.WriteAllText(tempPath, contents);
			if (File.Exists(path))
			{
				File.Replace(tempPath, path, null);
			}
			else
			{
				File.Move(tempPath, path);
			}
			_cache = data;
			_cacheFile = saveFilename;
			Current = data.Rules ?? new Rules();
			CurrentWhitelist = data.Whitelist ?? new WhitelistData();
			CurrentAuthorship = data.Authorship ?? new AuthorshipData();
			CurrentIdentities = data.Identities ?? new IdentitiesData();
			CurrentChronicleEvents = data.ChronicleEvents ?? new List<string>();
			CurrentReplacementPoliciesJson = data.ReplacementPoliciesJson ?? "";
			SavedAtUtc = data.SavedAtUtc ?? "";
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpMeta.Save failed: {ex.Message}");
			return false;
		}
	}

	// вызывается только хостом после правки правил партии (окно настроек, PersistToMeta,
	// смена режима); false = UI обязан показать ошибку сохранения, а не тихо считать
	// правила сохранёнными
	public static bool SaveCurrentRules(string saveFilename)
	{
		if (string.IsNullOrEmpty(saveFilename))
		{
			return false;
		}
		// ссылку берём ДО возможного LoadOrCreate: при промахе кэша (имя файла ≠ _cacheFile,
		// например после автосейва в другой слот) он затирает Current данными файла, и без
		// захвата meta.Rules получил бы уже затёртое — правки UI молча терялись бы
		Rules current = Current;
		var meta = (_cache != null && _cacheFile == saveFilename) ? _cache : LoadOrCreate(saveFilename);
		meta.Rules = current;
		return Save(saveFilename, meta);
	}

	// CurrentWhitelist инициализирован статически и восстанавливается в LoadOrCreate — реально
	// никогда не null, но SessionWhitelist (внешний класс, сеттер приватный) не может сам
	// подстраховаться присваиванием нового инстанса, поэтому даёт это сделать через MpMeta
	public static void EnsureWhitelist()
	{
		CurrentWhitelist ??= new WhitelistData();
		if (CurrentWhitelist.Entries == null)
		{
			CurrentWhitelist.Entries = new List<WhitelistEntry>();
		}
	}

	// вызывается только хостом после Add/Remove/SetEnabled в SessionWhitelist; false = UI обязан
	// показать ошибку сохранения, а не тихо считать список сохранённым
	public static bool SaveCurrentWhitelist(string saveFilename)
	{
		if (string.IsNullOrEmpty(saveFilename))
		{
			// новый мир ещё ни разу не сохранён, писать некуда: список живёт в памяти, и первый же
			// сейв кладёт его в мету (MarkSaved) — как правила партии в Permissions.PersistToMeta.
			// Раньше это считалось сбоем записи, и «Разрешить» в новом мире никогда не впускал гостя
			return true;
		}
		// тот же захват ДО LoadOrCreate, что и в SaveCurrentRules: иначе при промахе кэша
		// сохраняли бы уже затёртый файлом список, и правки Add/Remove/SetEnabled молча пропадали
		WhitelistData whitelist = CurrentWhitelist;
		var meta = (_cache != null && _cacheFile == saveFilename) ? _cache : LoadOrCreate(saveFilename);
		meta.Whitelist = whitelist;
		return Save(saveFilename, meta);
	}

	public static void MarkSaved(string saveFilename)
	{
		try
		{
			// при попадании в кэш meta.Rules/meta.Whitelist — те же объекты, что Current/
			// CurrentWhitelist: живые правила и список уходят в мету сами. При промахе
			// (автосейв пишет в другой слот) LoadOrCreate затёр бы Current* данными того
			// файла — берём ссылки ДО и кладём явно, как это делает попадание в кэш
			Rules current = Current;
			WhitelistData whitelist = CurrentWhitelist;
			var meta = (_cache != null && _cacheFile == saveFilename) ? _cache : LoadOrCreate(saveFilename);
			meta.Rules = current;
			meta.Whitelist = whitelist;
			meta.SavedAtUtc = DateTime.UtcNow.ToString("o");
			meta.SessionId = MultiplayerState.SessionId;
			// реестр авторства раньше только ЗАГРУЖАЛСЯ (LoadHostPartyRules) — снимок сюда
			// никто не писал, поэтому все записи, накопленные Record()/SetAuthor() за сессию,
			// терялись при следующем рестарте хоста (личный режим стал бы бесполезен после
			// первого перезапуска)
			meta.Authorship = AuthorshipSnapshotToData();
			// привязки личностей: live-подтверждённые обновляют/дополняют ранее сохранённые
			// (не вошедшие в сессию записи сохраняем — привязка переживает и тех игроков)
			meta.Identities = IdentitySnapshotToData(meta.Identities);
			// roadmap-персистентность: хвост летописи (перезапуск хоста не стирает
			// историю) и per-company политика автозамены
			try
			{
				meta.ChronicleEvents = Chronicle.TailJson(120);
			}
			catch (Exception exChron)
			{
				MpLog.Dbg($"MpMeta.MarkSaved chronicle: {exChron.Message}");
			}
			meta.ReplacementPoliciesJson = ReplacementPolicy.SnapshotJson();
			Save(saveFilename, meta);
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpMeta.MarkSaved failed: {ex.Message}");
		}
	}

	private static AuthorshipData AuthorshipSnapshotToData()
	{
		var data = new AuthorshipData();
		try
		{
			var records = AuthorshipRegistry.Snapshot();
			for (int i = 0; i < records.Count; i++)
			{
				data.Entries.Add(new AuthorshipEntry
				{
					ObjectKey = records[i].ObjectKey,
					AuthorGuid = records[i].AuthorGuid,
					AtUtcTicks = records[i].AtUtcTicks
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpMeta.AuthorshipSnapshotToData: {ex.Message}");
		}
		return data;
	}

	/// <summary>Снимок привязок для меты: подтверждённые live-записи обновляют прежние
	/// (по SteamId и по Guid), записи игроков, не входивших в сессию, сохраняются как есть.</summary>
	private static IdentitiesData IdentitySnapshotToData(IdentitiesData previous)
	{
		var data = new IdentitiesData();
		try
		{
			var live = SteamIdentityRegistry.PersistedSnapshot();
			var bySteamId = new Dictionary<ulong, IdentityEntry>();
			var byGuid = new Dictionary<string, IdentityEntry>(StringComparer.Ordinal);
			if (previous?.Entries != null)
			{
				foreach (var entry in previous.Entries)
				{
					if (entry == null || entry.SteamId == 0 || string.IsNullOrEmpty(entry.Guid))
					{
						continue;
					}
					bySteamId[entry.SteamId] = entry;
					byGuid[entry.Guid] = entry;
					data.Entries.Add(entry);
				}
			}
			foreach (var entry in live)
			{
				// перенос GUID на другой аккаунт или GUID, уже записанный за другим
				// SteamId, — конфликт: live-подтверждённое выигрывает у обоих
				if (bySteamId.TryGetValue(entry.SteamId, out var byId))
				{
					if (string.Equals(byId.Guid, entry.Guid, StringComparison.Ordinal))
					{
						continue;
					}
					byGuid.Remove(byId.Guid);
					data.Entries.Remove(byId);
				}
				if (byGuid.TryGetValue(entry.Guid, out var byGuidEntry))
				{
					bySteamId.Remove(byGuidEntry.SteamId);
					data.Entries.Remove(byGuidEntry);
				}
				data.Entries.Add(entry);
				bySteamId[entry.SteamId] = entry;
				byGuid[entry.Guid] = entry;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpMeta.IdentitySnapshotToData: {ex.Message}");
		}
		return data;
	}

	public static string SavedAtLocalShort()
	{
		try
		{
			if (string.IsNullOrEmpty(SavedAtUtc))
			{
				return "";
			}
			return DateTime.Parse(SavedAtUtc, null, DateTimeStyles.RoundtripKind).ToLocalTime().ToString("HH:mm");
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MpMeta.SavedAtLocalShort", swallowed);
			return "";
		}
	}

	public static NetMessage ToMessage()
	{
		var rules = Current ?? new Rules();
		return new NetMessage
		{
			Type = MsgType.PartyRules,
			PermBuildings = rules.DefaultBuildings,
			PermTracks = rules.DefaultTracks,
			PermDemolish = rules.DefaultDemolish,
			PermVehicles = rules.DefaultVehicles,
			PermTerrain = rules.DefaultTerrain,
			PermElectrification = rules.DefaultElectrification,
			PermResearch = rules.DefaultResearch,
			PermRegionLicense = rules.DefaultRegionLicense,
			PermFinance = rules.DefaultFinance,
			PermOwnCompanyOnly = rules.OwnCompanyOnly,
			PermPersonalAuthorship = rules.PersonalAuthorshipOnly,
			AutosaveMinutes = rules.AutosaveMinutes,
			AcceptSaveRequests = rules.AcceptSaveRequests,
			Mode = rules.Mode,
			SavedAtUtc = SavedAtUtc ?? ""
		};
	}

	public static void ApplyOnClient(NetMessage msg)
	{
		if (msg != null)
		{
			Current = new Rules
			{
				DefaultBuildings = msg.PermBuildings,
				DefaultTracks = msg.PermTracks,
				DefaultDemolish = msg.PermDemolish,
				DefaultVehicles = msg.PermVehicles,
				DefaultTerrain = msg.PermTerrain,
				DefaultElectrification = msg.PermElectrification,
				// наука/лицензии терялись: у клиента всегда показывались «да»
				DefaultResearch = msg.PermResearch,
				DefaultRegionLicense = msg.PermRegionLicense,
				DefaultFinance = msg.PermFinance,
				OwnCompanyOnly = msg.PermOwnCompanyOnly,
				PersonalAuthorshipOnly = msg.PermPersonalAuthorship,
				AutosaveMinutes = msg.AutosaveMinutes,
				AcceptSaveRequests = msg.AcceptSaveRequests,
				Mode = msg.Mode
			};
			SavedAtUtc = msg.SavedAtUtc ?? "";
		}
	}

	private static void BackupCorrupt(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				File.Copy(path, $"{path}.bad", overwrite: true);
			}
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"MpMeta.BackupCorrupt failed: {exNet.Message}");
		}
	}
}

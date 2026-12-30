using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Buildings;
using VoxelTycoon.Modding;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Универсальная репликация полей модов с кодом: хост — источник правды. Раз в 2 с хост
/// снимает через отражение поля каждого мода (экземпляры и статические поля его сборки), шлёт
/// только изменившиеся записи, гость применяет их к своим объектам (`ModFieldCodec`). Знать код мода
/// не нужно: передаются простые значения, коллекции и ссылки на машины, здания, предметы.
/// Пак, на котором применение дало сбой, отключается до конца сессии; выключатель —
/// настройка SyncModFields.</summary>
internal static class ModFieldSync
{
	private const float IntervalSeconds = 2f;

	private const int ChunkEntries = 1500;

	// Лимит ОДНОЙ записи (путь и значение, в символах: Length дешёв, а худшая инфляция
	// UTF-8 + JSON-экранирования ×6 с запасом укладывает запись в кадр транспорта).
	// Без лимита единственное строковое поле мода на десятки МБ раздувало JSON за
	// MaxFrameSize = 32 МБ, и приёмник рвал соединение (TcpPeerConnection.ReadLoop),
	// а сжатый кадр отбрасывал FrameCompression — репликация пака молча вставала (F8).
	// Симметрия по смыслу с MaxBytesPerPack соседнего ModStateSync
	private const int MaxEntryChars = 512 * 1024;

	// Лимит чанка в символах путей и значений (прокси размера JSON): 1500 длинных
	// строк иначе дают мегабайтные bulk-кадры (F8)
	private const int MaxChunkChars = 2 * 1024 * 1024;

	private static readonly GameRefs Refs = new();

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		// пак -> последний базлайн диффа: что хост разослал ВСЕМ пирам (путь -> значение).
		// Продвигается только broadcast-рассылкой TickHost; SendFull одному пиру его не трогает
		internal readonly Dictionary<string, Dictionary<string, string>> Sent = new();

		internal readonly HashSet<string> Failed = new();

		// паки, в снимке которых встречались записи сверх MaxEntryChars: Error печатается
		// один раз за сессию (как _snapshotFailures, F7), дальше статус виден в Describe
		internal readonly HashSet<string> OversizedKeys = new();

		// пак -> сколько раз съёмка полей не удалась (сбои TickHost/SendFull). Error пишется
		// только первый раз за сессию: постоянно падающий пак (например, мод мутирует
		// коллекцию из своего фонового потока — InvalidOperationException перечисления в
		// Snapshot) иначе печатал бы MpLog.Error каждые IntervalSeconds до конца сессии —
		// файл-журнал, консоль Unity и собеседник при ShareLogs, у Error троттлинга нет
		// (F7). Каденс повторов при этом не трогаем (M-72). Накопленные повторы видны
		// счётчиком в Describe
		internal readonly Dictionary<string, int> SnapshotFailures = new();

		internal float LastTickAt;

		internal readonly double[] Diag = new double[7];
	}

	private static readonly SessionData<State> Session = new();

	// Диагностика съёмки (MODFIELD-DIAG раз в 30 с): скан полей рефлексией был
	// единственным периодическим обходом без замера — его цена растёт с числом
	// модов и их полей. Окно печатается в TickHost и обнуляется там же; сессию
	// чистит Reset. Записи идут только в лог, поведение репликации не меняется.
	// Состояние окна — одним массивом с индексами-константами (паттерн очередей
	// NetSession): семь отдельных полей вывели бы класс за порог аудита
	// «8+ изменяемых статиков», а вложенный класс с public/internal-полями —
	// растил счётчик доступности. Счётчики целы в double с запасом.
	private const int DiagStartedAt = 0;
	private const int DiagScans = 1;
	private const int DiagPacks = 2;
	private const int DiagSnapshotSumMs = 3;
	private const int DiagSnapshotMaxMs = 4;
	private const int DiagEntries = 5;
	private const int DiagChanged = 6;

	private static readonly Dictionary<Assembly, Type[]> _staticTypes = new();

	private sealed class GameRefs : IEntityRefs
	{
		// Индекс декодирования «@B»: (ассет, x, y, z, поворот) -> здание — те же пять полей,
		// что сверяет BuildCapture.Matches, поэтому попадание равносильно первому проходу
		// FindByRef (первое совпадение в порядке GetAll). Живёт только внутри одного Apply
		// (BeginDecodeBatch..EndDecodeBatch): между сообщениями мир гостя меняется
		// (постройки приходят другими каналами), и протухший индекс возвращал бы снесённое
		private Dictionary<(int AssetId, int X, int Y, int Z, int Rotation), Building> _buildingIndex;

		public bool IsEntityType(Type type)
		{
			return typeof(Vehicle).IsAssignableFrom(type) || typeof(Building).IsAssignableFrom(type) || typeof(Item).IsAssignableFrom(type);
		}

		public bool TryEncode(object value, out string text)
		{
			text = null;
			if (value is Vehicle vehicle)
			{
				text = "@V" + vehicle.Id;
				return true;
			}
			if (value is Building building)
			{
				// RefOf безусловно собирает DTO из полей здания — null (и отказ) невозможен
				var reference = BuildCapture.RefOf(building);
				text = $"@B{reference.AssetId}:{reference.X}:{reference.Y}:{reference.Z}:{reference.Rotation}";
				return true;
			}
			if (value is Item item)
			{
				text = "@I" + item.AssetId;
				return true;
			}
			return false;
		}

		public bool TryDecode(Type type, string text, out object value)
		{
			value = null;
			if (string.IsNullOrEmpty(text) || text.Length < 3 || text[0] != '@')
			{
				return false;
			}
			try
			{
				switch (text[1])
				{
					case 'V':
						value = VehicleSync.FindByIdSafe(int.Parse(text.Substring(2)));
						break;
					case 'B':
					{
						string[] parts = text.Substring(2).Split(':');
						value = DecodeBuilding(new BuildingRefDto
						{
							AssetId = int.Parse(parts[0]),
							X = int.Parse(parts[1]),
							Y = int.Parse(parts[2]),
							Z = int.Parse(parts[3]),
							Rotation = int.Parse(parts[4])
						});
						break;
					}
					case 'I':
						value = Manager<AssetLibrary>.Current.TryGet<Item>(int.Parse(text.Substring(2)));
						break;
				}
			}
			catch (Exception)
			{
				return false;
			}
			return value != null && type.IsInstanceOfType(value);
		}

		/// <summary>Гость: открыть окно пакетного декодирования одного сообщения — индекс
		/// зданий строится лениво (при первом «@B») и живёт до EndDecodeBatch. Без окна
		/// каждая ссылка снимка линейно сканировала бы все здания мира — O(ссылок×здания)
		/// в одном кадре (F6).</summary>
		public void BeginDecodeBatch()
		{
			_buildingIndex = null;
		}

		public void EndDecodeBatch()
		{
			_buildingIndex = null;
		}

		private Building DecodeBuilding(BuildingRefDto buildingRef)
		{
			if (_buildingIndex == null)
			{
				// GetAll на каждый вызов копирует список — при ленивой постройке копия одна
				// на сообщение вместо по одной на каждую ссылку
				var buildings = LazyManager<BuildingManager>.Current.GetAll();
				_buildingIndex = new Dictionary<(int AssetId, int X, int Y, int Z, int Rotation), Building>(buildings.Count);
				for (int i = 0; i < buildings.Count; i++)
				{
					var candidate = buildings[i];
					if (candidate == null)
					{
						continue;
					}
					var key = (candidate.AssetId, candidate.Position.X, candidate.Position.Y, candidate.Position.Z, (int)candidate.Rotation);
					// первое вхождение побеждает — тот же выбор, что у первого прохода FindByRef
					if (!_buildingIndex.ContainsKey(key))
					{
						_buildingIndex[key] = candidate;
					}
				}
			}
			if (_buildingIndex.TryGetValue((buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z, buildingRef.Rotation), out Building building))
			{
				return building;
			}
			// промах: редкий fallback FindByRef (перевёрнутый поворот трека — индексом
			// не выражается) либо здания у гостя ещё нет — точно как до индекса
			return BuildCapture.FindByRef(buildingRef);
		}
	}

	private static bool Enabled => MpSettings.Data.SyncModFields;

	/// <summary>Код-моды мира, пригодные для репликации: ключ пака и список его Mod.</summary>
	private static IEnumerable<(string Key, string Title, List<Mod> Mods)> CodePacks()
	{
		foreach (var pack in LazyManager<PackManager>.Current.GetPacks())
		{
			if (pack is BasePack || pack.Directory == null || ActivePackResolver.IsMultiplayerPack(pack))
			{
				continue;
			}
			var immutable = LazyManager<ModManager>.Current.GetModsForPack(pack.Id);
			if (immutable == null || immutable.Count == 0)
			{
				continue;
			}
			var mods = new List<Mod>(immutable.Count);
			for (int i = 0; i < immutable.Count; i++)
			{
				mods.Add(immutable[i]);
			}
			yield return (ActivePackResolver.SlotKeyOf(pack.Id), string.IsNullOrEmpty(pack.Title) ? pack.Name : pack.Title, mods);
		}
	}

	private static Type[] StaticTypesOf(Assembly assembly)
	{
		if (_staticTypes.TryGetValue(assembly, out var cached))
		{
			return cached;
		}
		var result = new List<Type>();
		try
		{
			foreach (var type in assembly.GetTypes())
			{
				if (type.IsGenericTypeDefinition || type.IsEnum || type.IsInterface || type.Name.Contains('<')
					|| typeof(Delegate).IsAssignableFrom(type) || type.FullName == null)
				{
					continue;
				}
				// классы патчей Harmony держат служебные поля, а не состояние мода
				bool patch = type.CustomAttributes.Any(a => a.AttributeType.Name.StartsWith("HarmonyPatch", StringComparison.Ordinal));
				if (!patch)
				{
					result.Add(type);
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModFieldSync.StaticTypesOf", swallowed);
		}
		var array = result.ToArray();
		_staticTypes[assembly] = array;
		return array;
	}

	private static Dictionary<string, string> Snapshot((string Key, string Title, List<Mod> Mods) pack)
	{
		var all = new Dictionary<string, string>(StringComparer.Ordinal);
		var assemblies = new HashSet<Assembly>();
		for (int i = 0; i < pack.Mods.Count; i++)
		{
			foreach (var pair in ModFieldCodec.Capture(pack.Mods[i], $"M{i}", Refs))
			{
				AddBounded(all, pack, pair.Key, pair.Value);
			}
			assemblies.Add(pack.Mods[i].GetType().Assembly);
		}
		foreach (var assembly in assemblies)
		{
			foreach (var pair in ModFieldCodec.CaptureStatics(StaticTypesOf(assembly), Refs))
			{
				AddBounded(all, pack, pair.Key, pair.Value);
			}
		}
		return all;
	}

	/// <summary>Записать пару в снимок под лимитом кадра (F8): слишком длинное ЗНАЧЕНИЕ
	/// превращается в запись-нуль «~» — гостю нужен явный null, а не вечно старое значение
	/// (та же семантика, что у некодируемых значений кодека, M-74); слишком длинный ПУТЬ
	/// (текст элемента коллекции сидит в ключе) не реплицируется вовсе — гость этот элемент
	/// просто не получает. Снимок остаётся согласованным базлайном диффа: «~» на следующих
	/// тиках не меняется, а никогда не отправленный ключ не мелькает исчезнувшим (переход
	/// значения за лимит доезживает обычным диффом «~» против старого значения).</summary>
	private static void AddBounded(Dictionary<string, string> all, (string Key, string Title, List<Mod> Mods) pack, string path, string value)
	{
		if (path.Length > MaxEntryChars)
		{
			NoteOversized(pack, path, "путь длиннее лимита, элемент не реплицируется");
			return;
		}
		if (value != null && value.Length > MaxEntryChars)
		{
			NoteOversized(pack, path, "значение длиннее лимита, идёт как null");
			all[path] = ModFieldCodec.Null;
			return;
		}
		all[path] = value;
	}

	// лог — раз на пак за сессию: повтор каждые IntervalSeconds заливал бы журнал и
	// консоль (F7). Путь в сообщение идёт усечённым — сам он может быть размером в лимит
	private static void NoteOversized((string Key, string Title, List<Mod> Mods) pack, string path, string what)
	{
		if (Session.Current.OversizedKeys.Add(pack.Key))
		{
			string brief = path.Length <= 64 ? path : path.Substring(0, 64) + "...";
			MpLog.Error($"MOD-FIELDS: запись {brief} пака {pack.Title} слишком велика ({what}; лимит {MaxEntryChars} символов, дальше тихо)");
		}
	}

	// Элемент коллекции в пути («path{ключ}» словаря, «path<элемент>» множества,
	// «path[i]» списка). Esc кодека экранирует эти символы в именах полей и текстах
	// элементов, поэтому в готовом пути они бывают только коллекционным синтаксисом
	private static bool IsCollectionElement(string key)
	{
		return key.IndexOf('{') >= 0 || key.IndexOf('<') >= 0 || key.IndexOf('[') >= 0;
	}

	/// <summary>Хост: раз в IntervalSeconds разослать изменившиеся поля модов.</summary>
	public static void TickHost()
	{
		var net = ModEntry.Net;
		if (!Enabled || net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		float now = UnityEngine.Time.unscaledTime;
		var state = Session.Current;
		if (now - state.LastTickAt < IntervalSeconds)
		{
			return;
		}
		state.LastTickAt = now;
		try
		{
			foreach (var pack in CodePacks())
			{
				if (state.Failed.Contains(pack.Key))
				{
					continue;
				}
				try
				{
					var snapshotWatch = Stopwatch.StartNew();
					var snapshot = Snapshot(pack);
					snapshotWatch.Stop();
					double snapshotMs = snapshotWatch.Elapsed.TotalMilliseconds;
					state.Diag[DiagSnapshotSumMs] += snapshotMs;
					if (snapshotMs > state.Diag[DiagSnapshotMaxMs])
					{
						state.Diag[DiagSnapshotMaxMs] = snapshotMs;
					}
					state.Diag[DiagPacks]++;
					if (state.Diag[DiagPacks] == 1)
					{
						state.Diag[DiagStartedAt] = now;
					}
					state.Diag[DiagEntries] += snapshot.Count;
					if (!state.Sent.TryGetValue(pack.Key, out var previous))
					{
						previous = new Dictionary<string, string>(StringComparer.Ordinal);
						state.Sent[pack.Key] = previous;
					}
					var changed = new List<KeyValuePair<string, string>>();
					bool collectionResized = false;
					foreach (var pair in snapshot)
					{
						if (!previous.TryGetValue(pair.Key, out string old) || old != pair.Value)
						{
							changed.Add(pair);
							// «path#n» меняется при добавлении/удалении элементов: дельта тут
							// бессильна (гость перестроил бы коллекцию только из изменённых
							// записей, потеряв неизменённые, а удалённый ключ в дельту вообще
							// не попадает) — шлём полный снимок пака
							if (pair.Key.EndsWith("#n", StringComparison.Ordinal))
							{
								collectionResized = true;
							}
						}
					}
					// ключи, исчезнувшие из снимка (поле перестало кодироваться, значение
					// ушло за лимит записей): дифф выше идёт только по ключам снимка, и без
					// сверки с previous гость навсегда оставался со старым значением. ПОЛЯМ
					// шлём запись-нуль и забываем ключ, чтобы не повторять её каждый тик (M-74);
					// маркеры «#n» и ЭЛЕМЕНТЫ коллекций записи-нули не получают — им нужен
					// полный снимок (ветки ниже)
					var vanished = new List<string>();
					foreach (var sent in previous)
					{
						if (!snapshot.ContainsKey(sent.Key))
						{
							vanished.Add(sent.Key);
						}
					}
					var vanishedFields = new List<string>();
					foreach (string key in vanished)
					{
						previous.Remove(key);
						if (key.EndsWith("#n", StringComparison.Ordinal))
						{
							// исчезнувший маркер размера (коллекция перестала быть полностью
							// представимой): запись-нуль гость использовать не может — неразборчивый
							// count в ApplySlot выходит ДО merge-ветки и отбросил бы leaf-записи
							// ТОГО ЖЕ сообщения, которые уже не переслать (_sent ниже обновляется
							// снимком). Поэтому маркер не шлём вовсе: collectionResized ниже шлёт
							// полный снимок без «#n» — гость уходит в merge без Clear
							collectionResized = true;
							continue;
						}
						if (IsCollectionElement(key))
						{
							// исчез элемент коллекции (ключ словаря удалён, элемент множества
							// убран, список укорочен): у кодека нет семантики удаления элемента
							// по записи-нули — ApplySet перечитывает элементы из ключей и
							// пере-добавил бы удалённый, ApplyDictionary лишь перезаписал бы
							// значение, оставив ключ-фантом навсегда. Удаление выражает только
							// полный снимок с живым маркером «#n» (Clear + перестройка у гостя)
							collectionResized = true;
							continue;
						}
						vanishedFields.Add(key);
					}
					foreach (string field in vanishedFields)
					{
						changed.Add(new KeyValuePair<string, string>(field, ModFieldCodec.Null));
					}
					// collectionResized может быть выставлен одними исчезнувшими ключами
					// (changed пуст) — полный снимок всё равно нужен, гард не должен его глотать
					if (changed.Count == 0 && !collectionResized)
					{
						continue;
					}
					if (collectionResized)
					{
						state.Sent[pack.Key] = new Dictionary<string, string>(snapshot, StringComparer.Ordinal);
						// полный снимок не знает об исчезнувших ПОЛЯХ — дописываем записи-нули,
						// иначе гость остался бы со старым значением и после полной пересылки (M-74);
						// маркеры «#n» и элементы коллекций — исключение (см. выше): в полном
						// снимке их нет, и отсутствие элемента при живом «#n» как раз означает
						// удаление — запись-нуль вернула бы фантом сразу после Clear
						var full = snapshot.ToList();
						foreach (string field in vanishedFields)
						{
							full.Add(new KeyValuePair<string, string>(field, ModFieldCodec.Null));
						}
						state.Diag[DiagChanged] += full.Count;
						Send(pack.Key, full, peerKey: -1);
						continue;
					}
					foreach (var pair in changed)
					{
						previous[pair.Key] = pair.Value;
					}
					state.Diag[DiagChanged] += changed.Count;
					Send(pack.Key, changed, peerKey: -1);
				}
				catch (Exception packError)
				{
					// изоляция пака (M-72) — только лог, без _failed: transient-сбой
					// (например, при инициализации мода) не должен отключать репликацию
					// пака навсегда — съёмка повторится через IntervalSeconds, как до изоляции.
					// Сам лог — раз на пак за сессию (F7): повтор каждые 2 с заливал бы
					// журнал/консоль/ShareLogs; повторы считает Describe
					NoteSnapshotFailure(pack.Key, pack.Title, packError);
				}
			}
			// Окно диагностики: печатаем раз в 30 с только если в нём была
			// хоть одна съёмка — на сервере без модов с кодом строка не нужна.
			if (state.Diag[DiagPacks] > 0)
			{
				state.Diag[DiagScans]++;
				if (now - state.Diag[DiagStartedAt] >= 30f)
				{
					MpLog.Info($"MODFIELD-DIAG: scans={state.Diag[DiagScans]:0} packs={state.Diag[DiagPacks]:0} snapshotAvg={state.Diag[DiagSnapshotSumMs] / state.Diag[DiagPacks]:0.0}ms snapshotMax={state.Diag[DiagSnapshotMaxMs]:0.0}ms entries={state.Diag[DiagEntries]:0} changed={state.Diag[DiagChanged]:0}");
					Array.Clear(state.Diag, 0, state.Diag.Length);
					state.Diag[DiagStartedAt] = now;
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModFieldSync.TickHost", swallowed);
		}
	}

	/// <summary>Хост: вошедшему клиенту — полный текущий снимок. Базлайн диффа
	/// (_sent) не продвигает: он движется только broadcast-рассылкой TickHost.</summary>
	public static void SendFull(int peerKey)
	{
		if (!Enabled)
		{
			return;
		}
		try
		{
			foreach (var pack in CodePacks())
			{
				if (Session.Current.Failed.Contains(pack.Key))
				{
					continue;
				}
				try
				{
					var snapshot = Snapshot(pack);
					// базлайн _sent НЕ двигаем: снимок ушёл одному вошедшему пиру, а продвинув
					// им общий базлайн, мы «съели» бы изменения с момента последней рассылки —
					// старые пиры не получили бы их до следующего изменения тех же полей (и
					// записи-нули исчезнувших ключей тоже). Ближайший TickHost задиффит против
					// непродвинутого базлайна и разошлёт хвост всем; новому пиру он ляжет
					// поверх полного снимка идемпотентно (записи хвоста новее или равны ему)
					Send(pack.Key, snapshot.ToList(), peerKey);
				}
				catch (Exception packError)
				{
					// как и в TickHost: сбой съёмки не отключает пак — без этого
					// transient-исключение навечно исключало пак из SendFull;
					// лог — через общий с TickHost лимитер на пак (F7)
					NoteSnapshotFailure(pack.Key, pack.Title, packError);
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModFieldSync.SendFull", swallowed);
		}
	}

	private static void Send(string key, List<KeyValuePair<string, string>> entries, int peerKey)
	{
		// позиции маркеров «path#n» этого снимка: чанк-продолжение разрезанного списка
		// повторяет маркер (см. ниже), поэтому позиции индексируются заранее
		var markerAt = new Dictionary<string, int>(StringComparer.Ordinal);
		for (int i = 0; i < entries.Count; i++)
		{
			if (entries[i].Key.EndsWith("#n", StringComparison.Ordinal))
			{
				markerAt[entries[i].Key] = i;
			}
		}
		int offset = 0;
		while (offset < entries.Count)
		{
			int take = TakeChunkEntries(entries, offset);
			// размерный разрез режет и элементы ОДНОГО списка (например, 40 строк по
			// 100 КБ = 4 М символов при лимите чанка 2 М): маркер «path#n» уезжает ранним
			// чанком, хвостовые «path[i]» — следующим. Без маркера гость применял бы хвост
			// merge-веткой ApplyListMerge, а её тип элемента — из runtime-значения слота:
			// после resize по маркеру хвостовые слоты null, и элементы молча пропадали
			// (нарушение F033 «маркер ⇒ гость получает все элементы»; до размерной нарезки
			// списки из ≤1499 записей ехали одним чанком и применялись целиком). Поэтому
			// маркер разрезанного списка/массива повторяется в голове каждого
			// чанка-продолжения: гость применяет хвост той же веткой полной перестройки
			// ApplyList — тип элемента у неё из generic-аргументов (ArrayList — object,
			// тип восстанавливается по тегу записи), null-слоты не мешают, а индексы без
			// записей в этом чанке не трогаются (ApplySlot без записи выходит молча).
			// Маркеры словарей «{» и множеств «<» НЕ повторяются: их merge-ветки берут
			// типы из generic-аргументов и доезжают сами, а повтор означал бы у гостя
			// Clear() и потерю ключей раннего чанка. Повторные маркеры лишь чуть
			// превышают лимит чанка — как и одиночная тяжёлая запись выше
			var repeats = CollectMarkerRepeats(entries, offset, take, markerAt);
			var paths = new string[repeats.Count + take];
			var values = new string[repeats.Count + take];
			for (int i = 0; i < repeats.Count; i++)
			{
				// повтор — в голове чанка, раньше своих элементов, как и в снимке
				paths[i] = entries[repeats[i]].Key;
				values[i] = entries[repeats[i]].Value;
			}
			for (int i = 0; i < take; i++)
			{
				paths[repeats.Count + i] = entries[offset + i].Key;
				values[repeats.Count + i] = entries[offset + i].Value;
			}
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ModFieldSync,
				ModFieldPack = key,
				ModFieldPaths = paths,
				ModFieldValues = values
			});
			if (peerKey >= 0)
			{
				NetSession.SendToPeerKey(peerKey, json);
			}
			else
			{
				ModEntry.Net.Broadcast(json);
			}
			offset += take;
		}
	}

	// Чанк режется и по числу записей, и по суммарной длине путей и значений
	// (прокси размера JSON): 1500 длинных строк иначе дают мегабайтный bulk-кадр.
	// Порядок сохраняется — «#n» раньше своих элементов. Одиночная запись тяжелее
	// лимита всё равно уходит своим чанком (take > 0 гарантирует прогресс), а сверх
	// MaxEntryChars записей здесь уже не бывает — Snapshot их ограничила
	private static int TakeChunkEntries(List<KeyValuePair<string, string>> entries, int offset)
	{
		int chars = 0;
		int take = 0;
		while (take < ChunkEntries && offset + take < entries.Count)
		{
			var entry = entries[offset + take];
			int weight = entry.Key.Length + (entry.Value?.Length ?? 0);
			if (take > 0 && chars + weight > MaxChunkChars)
			{
				break;
			}
			chars += weight;
			take++;
		}
		return take;
	}

	// Позиции маркеров «path#n», чьи элементы попали в этот чанк, а сам маркер
	// уехал ранним чанком (позиция < offset); отсортированы по позиции в снимке
	private static List<int> CollectMarkerRepeats(List<KeyValuePair<string, string>> entries, int offset, int take, Dictionary<string, int> markerAt)
	{
		var repeats = new List<int>();
		for (int i = offset; i < offset + take; i++)
		{
			// стемы записей «path[i]…» этого чанка: «[» в готовом пути бывает только
			// синтаксисом элементов (Esc экранирует его в именах полей и текстах)
			string path = entries[i].Key;
			for (int p = 0; p < path.Length; p++)
			{
				if (path[p] != '[')
				{
					continue;
				}
				// маркер внутри самого чанка повторять не нужно
				if (markerAt.TryGetValue(path.Substring(0, p) + "#n", out int markerOffset)
					&& markerOffset < offset && !repeats.Contains(markerOffset))
				{
					repeats.Add(markerOffset);
				}
			}
		}
		repeats.Sort();
		return repeats;
	}

	/// <summary>Гость: применить поля модов хоста к своим объектам.</summary>
	public static void Apply(NetMessage msg)
	{
		if (!Enabled || msg?.ModFieldPaths == null || msg.ModFieldValues == null || string.IsNullOrEmpty(msg.ModFieldPack))
		{
			return;
		}
		if (Session.Current.Failed.Contains(msg.ModFieldPack))
		{
			return;
		}
		try
		{
			// окно пакетного декодирования: индекс «@B» живёт только внутри этого вызова
			// (сообщение применяет синхронно, мир за время Apply не меняется)
			Refs.BeginDecodeBatch();
			foreach (var pack in CodePacks())
			{
				if (pack.Key != msg.ModFieldPack)
				{
					continue;
				}
				int count = Math.Min(msg.ModFieldPaths.Length, msg.ModFieldValues.Length);
				var entries = new Dictionary<string, string>(count, StringComparer.Ordinal);
				for (int i = 0; i < count; i++)
				{
					entries[msg.ModFieldPaths[i]] = msg.ModFieldValues[i];
				}
				var assemblies = new HashSet<Assembly>();
				for (int i = 0; i < pack.Mods.Count; i++)
				{
					ModFieldCodec.Apply(pack.Mods[i], $"M{i}", entries, Refs);
					assemblies.Add(pack.Mods[i].GetType().Assembly);
				}
				foreach (var assembly in assemblies)
				{
					ModFieldCodec.ApplyStatics(assembly, entries, Refs);
				}
				return;
			}
		}
		catch (Exception ex)
		{
			Session.Current.Failed.Add(msg.ModFieldPack);
			MpLog.Error($"MOD-FIELDS: применение полей мода не удалось, синхронизация пака отключена: {ex.Message}");
		}
		finally
		{
			// индекс держит Building (MonoBehaviour) — отпускаем сразу по концу сообщения
			Refs.EndDecodeBatch();
		}
	}

	/// <summary>Сбой съёмки пака: счётчик растёт всегда, а Error в лог идёт только
	/// первый раз за сессию — повтор каждые IntervalSeconds не должен заливать
	/// журнал/консоль/ShareLogs (F7). Формулировка «дальше тихо» — как у
	/// CounterSyncHelper.LogReadFailureOnce.</summary>
	private static void NoteSnapshotFailure(string key, string title, Exception error)
	{
		Session.Current.SnapshotFailures.TryGetValue(key, out int count);
		Session.Current.SnapshotFailures[key] = count + 1;
		if (count == 0)
		{
			MpLog.Error($"MOD-FIELDS: съёмка полей пака {title} не удалась, будет повторена (дальше тихо): {error.Message}");
		}
	}

	private static string SnapshotFailureNote(string key)
	{
		return Session.Current.SnapshotFailures.TryGetValue(key, out int count) ? $", сбоев съёмки: {count}" : "";
	}

	private static string OversizedNote(string key)
	{
		return Session.Current.OversizedKeys.Contains(key) ? ", есть записи сверх лимита (идут как null/пропускаются)" : "";
	}

	/// <summary>Для отчёта сведений.</summary>
	public static string Describe()
	{
		var text = new StringBuilder();
		text.AppendLine($"  репликация полей: {(Enabled ? "включена" : "выключена в настройках")}");
		var state = Session.Current;
		foreach (var pair in state.Sent)
		{
			text.AppendLine($"  {pair.Key}: {pair.Value.Count} полей{(state.Failed.Contains(pair.Key) ? ", ОТКЛЮЧЕНО после сбоя" : "")}{OversizedNote(pair.Key)}{SnapshotFailureNote(pair.Key)}");
		}
		foreach (string key in state.Failed)
		{
			if (!state.Sent.ContainsKey(key))
			{
				text.AppendLine($"  {key}: ОТКЛЮЧЕНО после сбоя{SnapshotFailureNote(key)}");
			}
		}
		// пак, чья съёмка ни разу не удалась: в _sent он не попадает (базлайн создаётся
		// после успешного Snapshot), и без этого цикла тихие повторы были бы вовсе
		// не видны — Error по ним печатается один раз за сессию (NoteSnapshotFailure)
		foreach (string key in state.SnapshotFailures.Keys)
		{
			if (!state.Sent.ContainsKey(key) && !state.Failed.Contains(key))
			{
				text.AppendLine($"  {key}: сбоев съёмки: {state.SnapshotFailures[key]}");
			}
		}
		if (state.Diag[DiagPacks] > 0)
		{
			text.AppendLine($"  съёмка полей модов (текущее окно MODFIELD-DIAG): снимков={state.Diag[DiagPacks]:0} avg={state.Diag[DiagSnapshotSumMs] / state.Diag[DiagPacks]:0.0}ms max={state.Diag[DiagSnapshotMaxMs]:0.0}ms");
		}
		return text.ToString();
	}
}

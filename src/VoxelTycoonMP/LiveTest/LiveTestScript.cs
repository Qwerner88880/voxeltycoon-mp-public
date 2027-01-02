using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Notifications;
using VoxelTycoon.Researches;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoon.Tools.Builder;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Драйвер сценария живого прогона: читает файл действий (LiveTest.ScriptPath) и исполняет их по
// игровым секундам через те же публичные пути игры, которыми пользуется UI. Прямой записи полей
// нет: иначе не проверяются хармони-патчи мода и конвейер интентов (хост-подтверждение постройки,
// захват сноса событием BuildingRemoved, рассылка маршрута).
// Экземпляр владеет ModEntry (нестатическое поле partial-класса): состояние драйвера не должно
// переживать смену мира и не попадает в храповик статического состояния.
public sealed partial class LiveTestScript
{
	// Строка сценария в объектной форме: ScriptAction в конце файла. int.MinValue / Xyz.MinValue
	// означают «в строке не указано» — драйвер тогда выбирает сам
	private readonly List<ScriptAction> _actions = new();

	private double _gameAtSeconds;

	private int _nextIndex;

	// Мир по ходу сценария переключён (выход в меню или загрузка другого сейва):
	// остальные шаги этой жизни не выполняем, новый мир получит новый экземпляр драйвера.
	private bool _worldSwitchRequested;

	// Локальная компания для гостя: в separate-режиме у гостя своей компании нет вовсе
	// (покупка и постройка от имени Company.Current тогда невозможны), а права прогона ему выданы.
	// Создаём её один раз — так же, как это делает игра при основании компании игроком.
	private Company _guestCompany;
	// Ключ «<assetId>@x,y,z» последнего здания, которое гость построил по сценарию: шаг сноса без
	// позиции сносит ровно его (своя постройка — снос не упирается в авторство владельца)
	private string _lastGuestBuildKey;

	// Цель выполненного действия: building=<id>@x,y,z, vehicle=<id> или route=<id> — по ней пишется
	// target= в маркере действия; её записывает тот метод, который действие выполнил
	private string _actionTarget;

	// Цель постройки (построенное здание) — снос по умолчанию берёт её, если в строке нет x/y/z
	private Building _lastBuiltBuilding;

	// Машина последней покупки и цель маршрута: «назначить маршрут» не должен выбирать машину мира
	private Vehicle _lastPurchasedVehicle;

	// Депо, построенное драйвером: покупку машины драйвер делает в своём депо, а не в первом попавшемся
	// депо мира — иначе «построить депо → купить машину» проверяло бы доставку депо только в мире
	// без чужих депо
	private VehicleDepot _lastDepotBuilding;

	// Окно бюджета драйвера (виды действий loan/repay): создаётся один раз фабрикой игры
	// BudgetSummaryWindow.Create(); кнопка находится по её имени в содержимом окна —
	// имена кнопок устойчивы, поэтому драйвер адресуется по имени, а не по положению
	private BudgetSummaryWindow _budgetWindow;

	// Наблюдатель доставки (сторона гостя): id действий хоста из LogShare-строк, уже видимых драйвером,
	// и очередь снимков-подтверждений (через 1, 3 и 8 секунд после строки хоста)
	private readonly HashSet<int> _seenHostActionIds = new();
	// строки LIVETEST-ACTION хоста в порядке записи: вошедшему гостю ModEntry досылает их историей
	private readonly List<string> _ownActionLines = new();

	// Память роли о действиях хоста (run/<role>/actions.txt): перезапущенный после падения хост —
	// новый процесс, без неё он не знает ни целей своих прежних построек (пробы жизни 2), ни
	// истории, которую обязан дослать переподключившемуся гостю
	private static string MemoryPath => Path.Combine(LiveTest.RunDirectory, LiveTest.Role, "actions.txt");

	private readonly List<(int Id, double DueAt, string Target)> _deliverySnapshots = new();

	// Последний цель-таргет каждого вида действия хоста из LogShare-строк (сторона гостя):
	// действие гостя выбирает объект, который построил хост — например переименование берёт
	// депо, построенное драйвером в сценарии, а не первое попавшееся здание мира
	private readonly Dictionary<string, string> _lastActionTargets = new();

	// kind действий хоста по их id: снимки доставки знают, что цель — линия пути, и снимают
	// клетки линии (диагностика LIVETEST-CELLS)
	private readonly Dictionary<int, string> _hostActionKinds = new();

	// Цель действия хоста по его номеру — для проб «probe step=N»; заполняется теми же местами,
	// что и словарь видов: действием хоста, строкой хоста у гостя и памятью перезапущенного хоста
	private readonly Dictionary<int, string> _actionTargetsById = new();

	// самописцы переездов, берега и электрификации работают только в сценариях, где есть их шаги
	private readonly bool _watchesCrossings;

	private readonly bool _watchesShore;

	private readonly bool _watchesWires;

	public LiveTestScript(string path)
	{
		Load(path);
		_watchesCrossings = ScenarioHas("build_crossing");
		_watchesShore = ScenarioHas("water_dig");
		_watchesWires = ScenarioHas("build_wired_rail");
		MpLog.Info($"LIVETEST-SCRIPT: file={Path.GetFileName(path)} actions={_actions.Count} role={LiveTest.Role}"
		+ (LiveTest.PlayerName != null ? $" name={LiveTest.PlayerName}" : "") + $" life={LiveTest.Life}");
		RestoreActionMemory();
		LogWorldCensus();
	}

	// Сводка мира в момент старта драйвера: есть ли штаб, сколько депо, сколько регионов разблокировано.
	// Без этих чисел отказ «нет свободной площадки» или «нет депо» неотличим от поломки синхронизации:
	// в сейве без штаба и с занятым городом это свойство мира, а не мода
	private void LogWorldCensus()
	{
		try
		{
			int depots = 0;
			var allDepots = LazyManager<BuildingManager>.Current.GetAll<VehicleDepot>();
			for (int i = 0; i < allDepots.Count; i++)
			{
				if (allDepots[i] != null && allDepots[i].IsBuilt)
				{
					depots++;
				}
			}
			int regions = 0;
			int unlockedRegions = 0;
			var regionManager = Manager<RegionManager>.Current;
			if (regionManager != null)
			{
				var all = regionManager.Regions;
				for (int i = 0; i < all.Count; i++)
				{
					if (all[i] == null)
					{
						continue;
					}
					regions++;
					if (all[i].State == RegionState.Unlocked)
					{
						unlockedRegions++;
					}
				}
			}
			var company = Company.Current;
			MpLog.Info($"LIVETEST-CENSUS: headquarters={(company?.Headquarters != null ? 1 : 0)} depots={depots} regions={regions} regionsUnlocked={unlockedRegions} infiniteMoney={(company != null && company.HasInfiniteMoney ? 1 : 0)} "
			+ $"cursorNames={(VoxelTycoonMP.Ui.MpSettings.Data.ShowCursorNames ? 1 : 0)}");
		MpLog.Info($"LIVETEST-CENSUS: recipes={DescribeRecipes()}");
		MpLog.Info($"LIVETEST-CENSUS: vehicles={DescribeVehicles()}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-CENSUS: failed: {ex.Message}");
		}
	}

	// Перепись зданий по классам — по тому же признаку, каким мод отбирает здания в сверку мира
	// (WorldZones.IsTracked): подконтрольные моду, городские, природные. Число зданий снимка
	// состояния одно на всё: после возврата убитого хоста оно у гостя держалось на девять выше
	// хостского (прогон 20261203-021508), а чьи это здания — не видно. Пути — с разбивкой по типу
	// и числом клеток, где стоит больше одного куска: города перекладывают дороги, и кусок,
	// построенный поверх стоящего, мог оставить в клетке два
	public void LogBuildingCensus(float elapsed)
	{
		try
		{
			var all = LazyManager<BuildingManager>.Current.GetAll();
			int tracked = 0;
			int city = 0;
			int nature = 0;
			int other = 0;
			var roads = new SortedDictionary<int, int>();
			var rails = new SortedDictionary<int, int>();
			var trackCells = new Dictionary<Xyz, int>(all.Count);
			for (int i = 0; i < all.Count; i++)
			{
				var building = all[i];
				if (building == null || !building.IsBuilt)
				{
					continue;
				}
				if (WorldZones.IsTracked(building))
				{
					tracked++;
				}
				else if (building is Plant || building is Decoration)
				{
					nature++;
				}
				else if (building.City != null)
				{
					city++;
				}
				else
				{
					other++;
				}
				if (building is Road road)
				{
					CountType(roads, (int)road.Type);
				}
				else if (building is Rail rail)
				{
					CountType(rails, (int)rail.Type);
				}
				if (building is Track)
				{
					trackCells[building.Position] = trackCells.TryGetValue(building.Position, out int pieces) ? pieces + 1 : 1;
				}
			}
			int shared = 0;
			foreach (int pieces in trackCells.Values)
			{
				if (pieces > 1)
				{
					shared++;
				}
			}
			MpLog.Info($"LIVETEST-CENSUS: t={elapsed:0} buildings={tracked + city + nature + other} tracked={tracked} city={city} nature={nature} other={other} "
				+ $"roads={DescribeTypeCounts(roads)} rails={DescribeTypeCounts(rails)} trackCells={trackCells.Count} sharedTrackCells={shared}");
			DumpOpenedRegions();
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-CENSUS t={elapsed:0} failed: {ex.Message}");
		}
	}

	private static void CountType(SortedDictionary<int, int> counts, int type)
	{
		counts[type] = counts.TryGetValue(type, out int count) ? count + 1 : 1;
	}

	// «1:2307,7:44,9:118» — тип пути и число кусков, по возрастанию типа
	private static string DescribeTypeCounts(SortedDictionary<int, int> counts)
	{
		var parts = new List<string>();
		foreach (var pair in counts)
		{
			parts.Add($"{pair.Key}:{pair.Value}");
		}
		return parts.Count == 0 ? "-" : string.Join(",", parts);
	}

	// Какие типы зданий вообще можно построить в этом мире: разблокированные и не скрытые
	// рецепты, по типу здания — «Тип:число», по алфавиту. Без этой строки отказ «нужного здания
	// в мире нет» неотличим от поломки: в большом мире первым «обычным» рецептом оказался
	// не завод, а украшение, и окна у него нет (прогон 20261202-232006)
	private static string DescribeRecipes()
	{
		var counts = new SortedDictionary<string, int>();
		var all = LazyManager<BuildingRecipeManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var building = all[i] != null ? all[i].Building : null;
			if (building == null || all[i].Hidden || !all[i].IsUnlocked)
			{
				continue;
			}
			string typeName = building.GetType().Name;
			counts[typeName] = counts.TryGetValue(typeName, out int seen) ? seen + 1 : 1;
		}
		var text = new System.Text.StringBuilder();
		foreach (var pair in counts)
		{
			if (text.Length > 0)
			{
				text.Append(',');
			}
			text.Append(pair.Key).Append(':').Append(pair.Value);
		}
		return text.ToString();
	}

	// Часовая шкала сценария: секунды реального времени прогона на этой стороне (тот же `t`, что в
	// сердцебиении прогона). Игровое время мира для этого не годится: оно масштабировано скоростью и
	// на сторонах стартует в разные моменты, поэтому «t=30» на хосте и «t=30» у гостя были бы разными
	// моментами. Строки STATE/ACTION пишут тот же t, поэтому вердикт сверяет порядок, а не часы сторон.
	public void Tick(float elapsed)
	{
		try
		{
			if (elapsed < _gameAtSeconds)
			{
				// рестарт мира: часы прогона откатились — действия прогона уже не имеют смысла в новом мире
				_nextIndex = 0;
				_lastBuiltBuilding = null;
				_lastPurchasedVehicle = null;
				_lastActionTargets.Clear();
				_hostActionKinds.Clear();
				_actionTargetsById.Clear();
				_uiReads.Clear();
			}
			_gameAtSeconds = elapsed;
			while (_nextIndex < _actions.Count && _actions[_nextIndex].AtSeconds <= elapsed)
			{
				ScriptAction action = _actions[_nextIndex];
				if (action.Kind == "demolish_crossing" && RunsHere(action) && CrossingBusy())
				{
					break;
				}
				if (action.Kind == "guest_removal_confirm" && RunsHere(action) && TrainAtAskedStation())
				{
					break;
				}
				if (action.Kind == "rollback_case" && RunsHere(action) && CaseMustWait(action.Name))
				{
					break;
				}
				_nextIndex++;
				// шаг другой жизни процесса (до или после перезапуска) не исполняется и не повторяется
				if (action.Life != LiveTest.Life)
				{
					continue;
				}
				Run(action, elapsed);
				if (_worldSwitchRequested)
				{
					break;
				}
			}
			if (_worldSwitchRequested)
			{
				// мир уже сменён: снимки/сторожа этой жизни писать некуда
				return;
			}
			FlushDeliverySnapshots(elapsed);
			FlushUiReads(elapsed);
			TickRollbackCases();
			if (ScenarioHas("tool_state"))
			{
				WatchVehiclesAndCities();
			}
			if (_watchesCrossings)
			{
				TickCrossings(elapsed);
			}
			if (ScenarioHas("crash"))
			{
				TickWrecks(elapsed);
			}
			if (ScenarioHas("look_here") || ScenarioHas("preview"))
			{
				TickPresence();
			}
			if (_watchesShore)
			{
				TickShore(elapsed);
			}
			if (_watchesWires)
			{
				TickWiredRails(elapsed);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: tick failed: {ex.Message}");
		}
	}

	// Сколько зданий в снимке: тотал и трекаемое множество (WorldZones.IsTracked).
	// Тотал включает город/природу, растущие асимметрично (после возврата убитого
	// хоста гость держался выше хоста — цензус прогона 20261203-021508); оракул
	// в (б) строго судит trackedBuildings, тотал держит справочно.
	private static (int Buildings, int TrackedBuildings) CountBuildings()
	{
		int buildings = 0;
		int trackedBuildings = 0;
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] != null && all[i].IsBuilt)
			{
				buildings++;
				if (WorldZones.IsTracked(all[i]))
				{
					trackedBuildings++;
				}
			}
		}
		return (buildings, trackedBuildings);
	}

	public void Snapshot(float elapsed, string trigger, string probeTarget = null)
	{
		try
		{
			var (buildings, trackedBuildings) = CountBuildings();
			int vehicles = 0;
			int withRoute = 0;
			var allVehicles = LazyManager<VehicleManager>.Current.GetAll();
			for (int i = 0; i < allVehicles.Count; i++)
			{
				var vehicle = allVehicles[i];
				if (vehicle == null)
				{
					continue;
				}
				vehicles++;
				if (vehicle.Route != null)
				{
					withRoute++;
				}
			}
			int companies = 0;
			int loans = 0;
			double money = 0.0;
			var allCompanies = Manager<CompanyManager>.Current.GetAll();
			for (int i = 0; i < allCompanies.Count; i++)
			{
				if (allCompanies[i] == null)
				{
					continue;
				}
				companies++;
				loans += allCompanies[i].LoanCount;
				money += allCompanies[i].Money;
			}
			int warehouseItems = 0;
			// Что именно считается: сумма содержимого складов всех зданий-хранителей
			// (депо, склады, станции). Это не «виртуальный склад игры», а то, что видно обеим сторонам
			var storages = LazyManager<BuildingManager>.Current.GetAll<StorageNetworkBuilding>();
			for (int i = 0; i < storages.Count; i++)
			{
				var storage = storages[i];
				if (storage == null || !storage.IsBuilt || storage.Storage == null)
				{
					continue;
				}
				warehouseItems += storage.Storage.Count;
			}
			int routes = LazyManager<VehicleRouteManager>.Current.Routes.Count;
			// Деньги пишутся инвариантной культурой и числом: в сейве с «бесконечными деньгами»
			// баланс — PositiveInfinity, и формат игры выдал бы слово «бесконечность», которое оракул
			// не смог бы сравнить с другой стороной. INF — договорённое значение этого случая.
			string moneyField = double.IsNaN(money) ? "NaN"
				: double.IsPositiveInfinity(money) ? "INF"
				: money.ToString("0.00", CultureInfo.InvariantCulture);
			// Probe цели: счётчики в живом мире двигаются сами (город строит и сносит), поэтому
			// надёжнее спросить саму цель действия — тот ли объект привёз конвейер мода
			string probe = ProbeTarget(probeTarget);
			string lineProbes = LineTailProbes(trigger, probeTarget);
			// trackedBuildings — синхронизируемое множество: его оракул судит строго (см. CountBuildings).
			MpLog.Info($"LIVETEST-STATE t={elapsed:0} trigger={trigger} buildings={buildings} trackedBuildings={trackedBuildings} routes={routes} "
				+ $"vehicles={vehicles} vehiclesWithRoute={withRoute} companies={companies} moneyTotal={moneyField} "
				+ $"warehouseItems={warehouseItems} loans={loans}"
				+ (probe != null ? $" probe={probe}" : "")
				+ (lineProbes != null ? $" {lineProbes}" : ""));
			LogCompanies(elapsed, trigger);
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-STATE t={elapsed:0} trigger={trigger} failed: {ex.Message}");
		}
	}

	// «building:<assetId>@<x>,<y>,<z>» / «vehicle:<id>» / «route:<id>» → «<цель> found=0|1 [детали]»,
	// null — цели нет или формат неизвестен (в строке снимка тогда нет probe= вообще)
	private string ProbeTarget(string target)
	{
		if (string.IsNullOrEmpty(target) || target == "?")
		{
			return null;
		}
		if (target.StartsWith(CommandPrefix, StringComparison.Ordinal))
		{
			return ProbeCommand(target);
		}
		if (target.StartsWith(EnabledPrefix, StringComparison.Ordinal))
		{
			return ProbeEnabled(target);
		}
		if (target.StartsWith(RecipePrefix, StringComparison.Ordinal))
		{
			return ProbeRecipe(target);
		}
		if (target.StartsWith(StoragePrefix, StringComparison.Ordinal))
		{
			return ProbeStorage(target);
		}
		if (target.StartsWith(ModePrefix, StringComparison.Ordinal))
		{
			return ProbeMode(target);
		}
		if (target.StartsWith(ResearchPrefix, StringComparison.Ordinal))
		{
			return ProbeResearch(target);
		}
		if (target.StartsWith(SignalPrefix, StringComparison.Ordinal))
		{
			return ProbeSignal(target);
		}
		if (target.StartsWith("building:", StringComparison.Ordinal))
		{
			return ProbeBuilding(target.Substring("building:".Length));
		}
		if (target.StartsWith("vehicle:", StringComparison.Ordinal))
		{
			return ProbeVehicle(target.Substring("vehicle:".Length));
		}
		if (target.StartsWith("route:", StringComparison.Ordinal))
		{
			return ProbeRoute(target.Substring("route:".Length));
		}
		return ProbeContractTarget(target);
	}

	private static string ProbeBuilding(string key)
	{
		var building = FindBuiltBuilding(key);
		if (building == null)
		{
			return $"building:{key} found=0";
		}
		// name= для суждения о переименовании: пробелы заменены подчёркиванием — проба это один
		// токен строки снимка, вердикт сверяет имя со сценарным дословно
		string name = ProbeName(building);
		return $"building:{key} found=1 company={building.Company?.Id ?? byte.MinValue}"
			+ (name != null ? $" name={name}" : "");
	}

	// Здание по ключу пробы «<assetId>@x,y,z»: общий поиск пробы и действия гостя (переименование
	// переименовывает ровно тот объект, который хост построил по сценарию)
	private static Building FindBuiltBuilding(string key)
	{
		int at = key.IndexOf('@');
		if (at <= 0 || !int.TryParse(key.Substring(0, at), out int assetId))
		{
			return null;
		}
		string[] coords = key.Substring(at + 1).Split(',');
		if (coords.Length != 3 || !int.TryParse(coords[0], out int x) || !int.TryParse(coords[1], out int y) || !int.TryParse(coords[2], out int z))
		{
			return null;
		}
		Xyz wanted = new Xyz(x, y, z);
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var building = all[i];
			if (building != null && building.IsBuilt && building.AssetId == assetId && building.Position == wanted)
			{
				return building;
			}
		}
		return null;
	}

	private static string ProbeName(Building building)
	{
		string name = (building as VehicleStation)?.Location?.Name
			?? (building as VehicleDepot)?.Location?.Name
			?? (building as Lab)?.Name;
		return string.IsNullOrEmpty(name) ? null : name.Replace(' ', '_');
	}

	// Идентификатор машины общий обеим сторонам (VehicleLifecycle переносит id хоста),
	// поэтому probe гостя ищет ровно тот id, который назвал хост
	private static string ProbeVehicle(string key)
	{
		if (!int.TryParse(key, out int vehicleId))
		{
			return null;
		}
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle != null && vehicle.Id == vehicleId)
			{
				// tasks= — длина расписания машины: проба цели add_train_stops судит не только
				// «машина доставлена», но и «расписание доставлено» (счёт одинаков у обеих сторон)
				return $"vehicle:{key} found=1 units={vehicle.Units.Count} tasks={(vehicle.Schedule?.GetTasks().Count ?? 0)}";
			}
		}
		return $"vehicle:{key} found=0";
	}

	private static string ProbeRoute(string key)
	{
		if (!int.TryParse(key, out int routeId))
		{
			return null;
		}
		var routes = LazyManager<VehicleRouteManager>.Current.Routes;
		for (int i = 0; i < routes.Count; i++)
		{
			var route = routes[i];
			if (route != null && !route.IsDead && route.Id == routeId)
			{
				return $"route:{key} found=1 vehicles={route.Vehicles.Count}";
			}
		}
		return $"route:{key} found=0";
	}

	// Наблюдатель доставки (сторона гостя): ModEntry.HandleCase_LogShare передаёт сюда куски строк хоста.
	// Увидев строку LIVETEST-ACTION хоста с ok=1, драйвер назначает у гостя снимки состояния через 1, 3 и 8
	// секунд: саму мутацию мира драйвер не считает — её должен доставить собственный конвейер мода, а снимок
	// показывает, чем реально стал мир гостя. Вердикт выбирает из этих снимков trigger=<id> тот, где
	// счётчики сошлись. До Ready гостя куски буферизует ModEntry — действие хоста может прийти раньше,
	// чем у гостя загрузится мир.
	// history=true: кусок пришёл по готовности гостя и несёт то, что было до его входа
	public void OnSharedChunk(string chunk, bool history = false)
	{
		try
		{
			if (LiveTest.IsHost || string.IsNullOrEmpty(chunk))
			{
				return;
			}
			int watchesBefore = _deliverySnapshots.Count;
			foreach (string line in chunk.Split('\n'))
			{
				NoteHostAction(line, history);
			}
			if (history)
			{
				MpLog.Info($"LIVETEST-SCRIPT: history from host at t={_gameAtSeconds:0}: lines={chunk.Split('\n').Length} new watches={_deliverySnapshots.Count - watchesBefore}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: shared-chunk scan failed: {ex.Message}");
		}
	}

	private void NoteHostAction(string line, bool history)
	{
		int at = line.IndexOf("LIVETEST-ACTION", StringComparison.Ordinal);
		if (at < 0)
		{
			return;
		}
		if (!TryActionIdAndOk(line.Substring(at), out int id, out bool okHost, out string hostTarget, out string hostKind) || !okHost)
		{
			return;
		}
		// в истории увиденное вживую не пересматривает цели: живая строка новее
		if (history && _seenHostActionIds.Contains(id))
		{
			return;
		}
		// Таргеты kinds запоминаются и для уже виденных id: действие гостя берёт цель из
		// последнего снимка строк хоста, а порядок строк в буфере это не меняет. Цель шага
		// интерфейса запоминается тоже — хост сам запоминает её для своих шагов, и гостевой
		// city_window from=city_window берёт город оттуда (стадия 2в); но шаг интерфейса мир
		// не меняет: снимков доставки для него не ставим
		if (!string.IsNullOrEmpty(hostKind) && !string.IsNullOrEmpty(hostTarget) && hostKind != "probe")
		{
			_lastActionTargets[hostKind] = hostTarget;
			_hostActionKinds[id] = hostKind;
			_actionTargetsById[id] = hostTarget;
		}
		if (IsUiKind(hostKind) || hostKind == "probe")
		{
			return;
		}
		if (!_seenHostActionIds.Add(id))
		{
			return;
		}
		// Три снимка с разными задержками: самый ранний может застать мутацию ещё в пути, самый поздний
		// покрывает очередь доставки — вердикт судит по тому, на котором цель действия нашлась
		_deliverySnapshots.Add((id, _gameAtSeconds + 1f, hostTarget));
		_deliverySnapshots.Add((id, _gameAtSeconds + 3f, hostTarget));
		_deliverySnapshots.Add((id, _gameAtSeconds + 8f, hostTarget));
		// склад экономика пополняет за секунды: нулевой/единичный count после установки
		// живёт меньше секунды, и первый снимок «через 1 с» его уже не застаёт
		if (hostKind == "storage_set")
		{
			_deliverySnapshots.Add((id, _gameAtSeconds + 0.5f, hostTarget));
		}
		// состояния зданий вне зоны камеры гостя хост досылает полным срезом раз в 20 с
		if (IsFarStateTarget(hostTarget))
		{
			_deliverySnapshots.Add((id, _gameAtSeconds + 25f, hostTarget));
		}
		MpLog.Info($"LIVETEST-SCRIPT: delivery-watch id={id} t={_gameAtSeconds:0}");
	}

	private static bool TryActionIdAndOk(string tail, out int id, out bool okHost, out string target, out string kind)
	{
		id = 0;
		okHost = false;
		target = null;
		kind = null;
		foreach (string part in tail.Split(' ', '\t'))
		{
			if (part.StartsWith("id=", StringComparison.Ordinal) && int.TryParse(part.Substring(3), out int parsed))
			{
				id = parsed;
			}
			else if (part.StartsWith("kind=", StringComparison.Ordinal))
			{
				kind = part.Substring("kind=".Length);
			}
			else if (part.StartsWith("ok=", StringComparison.Ordinal))
			{
				okHost = part.Substring(3) == "1";
			}
			else if (part.StartsWith("target=", StringComparison.Ordinal))
			{
				target = part.Substring("target=".Length);
			}
		}
		return id != 0;
	}

	// История собственных действий хоста одним куском: GuestCatchUp.SendLiveTestHistory посылает её
	// гостю в момент его готовности. Общий лог уходит только тем, кто слушал в тот момент, и поздно
	// вошедший гость иначе не знает ни целей ранних построек хоста (его шаг open_window from= читал
	// неизвестную цель), ни того, что мир приехал к нему уже с ними. Строки с ok=0 гость пропускает.
	internal string OwnActionHistory()
	{
		return _ownActionLines.Count == 0 ? null : string.Join("\n", _ownActionLines);
	}

	// Перезапущенный хост помнит действия первой жизни: их строки — история для гостя, вошедшего
	// (файл роли пишут обе стороны; гость, перезагрузивший мир для переподключения, помнит по нему
	// цели СВОИХ шагов — по номеру, без «последней цели вида», та у гостя принадлежит хосту)
	// после падения (снимки «при входе» ставятся по ним), а цели по номерам — для проб жизни 2
	private void RestoreActionMemory()
	{
		if (!File.Exists(MemoryPath))
		{
			return;
		}
		int lines = 0;
		int targets = 0;
		foreach (string line in File.ReadAllLines(MemoryPath))
		{
			int at = line.IndexOf("LIVETEST-ACTION", StringComparison.Ordinal);
			if (at < 0 || !TryActionIdAndOk(line.Substring(at), out int id, out bool okHost, out string target, out string kind) || !okHost)
			{
				continue;
			}
			if (LiveTest.IsHost)
				{
					_ownActionLines.Add(line);
				}
			lines++;
			// как у гостя в NoteHostAction: шаг интерфейса и проба мира не меняют, цели у них нет
			if (IsUiKind(kind) || kind == "probe" || string.IsNullOrEmpty(target))
			{
				continue;
			}
			if (LiveTest.IsHost)
				{
					// последняя цель вида — только у хоста: у гостя этот словарь хранит цели ХОСТА (from=)
					_lastActionTargets[kind] = target;
				}
			_hostActionKinds[id] = kind;
			_actionTargetsById[id] = target;
			targets++;
		}
		MpLog.Info($"LIVETEST-SCRIPT: actions of the earlier life remembered: lines={lines} targets={targets}");
	}

	private void FlushDeliverySnapshots(float elapsed)
	{
		for (int i = 0; i < _deliverySnapshots.Count; i++)
		{
			if (_deliverySnapshots[i].DueAt > elapsed)
			{
				continue;
			}
			int id = _deliverySnapshots[i].Id;
			string target = _deliverySnapshots[i].Target;
			_deliverySnapshots.RemoveAt(i);
			if (_hostActionKinds.TryGetValue(id, out string hostKind) && IsTrackLineKind(hostKind)
				&& TryTargetPosition(target, out _, out Xyz lineStart))
			{
				DumpLineCells("guest", "id=" + id + " " + hostKind, lineStart, MaxTrackWidth);
			}
			Snapshot(elapsed, id.ToString(), target);
			i--;
		}
	}

	// Формат строки: ключ=значение через пробел или табуляцию, «#» — комментарий. Строка без kind=
	// не считается действием и попадает в лог числом строки, а не молчанием.
	private void Load(string path)
	{
		string[] lines;
		try
		{
			lines = File.ReadAllLines(path);
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: file '{path}' unreadable: {ex.Message}");
			return;
		}
		for (int i = 0; i < lines.Length; i++)
		{
			string line = lines[i].Trim();
			if (line.Length == 0 || line[0] == '#')
			{
				continue;
			}
			var action = ParseAction(line);
			if (action == null)
			{
				MpLog.Error($"LIVETEST-SCRIPT: line {i + 1} malformed: '{line}'");
				continue;
			}
			action.Index = _actions.Count + 1;
			_actions.Add(action);
		}
		// Порядок исполнения — по часам (сортировка по t), но номер действия остаётся
		// порядковым номером строки файла: он обязан совпадать в хостовом и гостевом логах
		// и в ожиданиях вердикта, даже если строка role=guest стоит между хостовыми
		// строками с меньшим t (урок прогона 20261202-210616: гостевое t=100 сдвинуло
		// хостовые id на +1 и вердикт объявил каскад из семи ПРОВАЛов при чистых судах)
		_actions.Sort((a, b) => a.AtSeconds.CompareTo(b.AtSeconds));
	}

	private static ScriptAction ParseAction(string line)
	{
		var action = new ScriptAction();
		var parts = line.Split(' ', '\t');
		for (int p = 0; p < parts.Length; p++)
		{
			string token = parts[p];
			if (token.Length == 0)
			{
				continue;
			}
			int equals = token.IndexOf('=');
			if (equals <= 0)
			{
				return null;
			}
			string key = token.Substring(0, equals);
			string value = token.Substring(equals + 1);
			if (key == "save")
			{
				action.SaveName = value;
				continue;
			}
			if (key == "auto")
			{
				// сейв, который после создания сироты загрузит сопрограмма следующего мира
				action.AutoSave = value;
				continue;
			}
			if (!Assign(action, key, value))
			{
				return null;
			}
		}
		return action.Kind == null ? null : action;
	}

	// Один ключ строки в одно поле. Неизвестный ключ — отказ: опечатка в сценарии не должна
	// превращаться в «действие без позиции» или в молча проигнорированное требование
	private static bool Assign(ScriptAction action, string key, string value)
	{
		switch (key)
		{
			case "t":
				action.AtSeconds = ParseFloat(value);
				return true;
			case "kind":
				action.Kind = value;
				return true;
			case "role":
				// гость — процесс с именем guest, guest2 и т.д.: шаг исполняет только названный
				action.Guest = value.StartsWith("guest", StringComparison.Ordinal);
				action.Role = value;
				return true;
			case "asset":
				action.AssetId = ParseInt(value);
				return true;
			case "x":
				var atX = action.Position;
				atX.X = ParseInt(value);
				action.Position = atX;
				return true;
			case "y":
				var atY = action.Position;
				atY.Y = ParseInt(value);
				action.Position = atY;
				return true;
			case "z":
				var atZ = action.Position;
				atZ.Z = ParseInt(value);
				action.Position = atZ;
				return true;
			case "rot":
				action.Rotation = (BuildingRotation)ParseInt(value);
				return true;
			case "depotx":
				action.DepotX = ParseInt(value);
				return true;
			case "depoty":
				action.DepotY = ParseInt(value);
				return true;
			case "depotz":
				action.DepotZ = ParseInt(value);
				return true;
			case "recipe":
				action.RecipeId = ParseInt(value);
				return true;
			case "name":
				action.Name = value;
				return true;
			case "from":
				action.From = value;
				return true;
			case "life":
				action.Life = ParseInt(value);
				return true;
			case "expect":
				// ноль — только литералом expect=0; всё прочее читается как «цель есть»
				action.Expect = value == "0" ? 0 : 1;
				return true;
			case "step":
				action.Step = ParseInt(value);
				return true;
			case "expect_refusal":
				// шаг гостя обязан окончиться видимым отказом с этой причиной (право отобрано)
				action.ExpectRefusal = value;
				return true;
		}
		// <право>=on|off — для вида rights (buildings, tracks, demolish, vehicles, …)
		return AssignRight(action, key, value);
	}

	// Ключ права в сценарии («buildings=off»): только известное право и только on|off, прочее —
	// отказ (опечатка в сценарии не должна превращаться в молча проигнорированное требование)
	private static bool AssignRight(ScriptAction action, string key, string value)
	{
		if (RightLabel(key) == null || (value != "on" && value != "off"))
		{
			return false;
		}
		action.Right = key;
		action.RightOn = value == "on";
		return true;
	}

	// Шаг исполняется в этом процессе: хостовые — хостом, гостевые — только тем гостем, что назван
	// в role= (guest, guest2, ...). Сценарий один и тот же читают все процессы прогона
	// Проба цели без действия: «этот объект есть в моём мире» (цель — последняя шага from=).
	// Так судится, что мир гостя после перезапуска процесса вернулся целиком: снимок состояния
	// с пробой пишется той же Snapshot, что и у настоящих действий. expect=0 — цели в мире
	// стороны быть не должно (проданная машина, снесённое здание после повтора журнала хоста)
	private void RunProbe(ScriptAction action, float elapsed)
	{
		// шаг step=N точнее from=<вид>: та же клетка могла быть застроена заново, машина — продана
		string stepTarget = null;
		bool byStep = action.Step != 0 && _actionTargetsById.TryGetValue(action.Step, out stepTarget);
		_actionTarget = byStep ? stepTarget
			: action.From != null && _lastActionTargets.TryGetValue(action.From, out var remembered) ? remembered : null;
		bool ok = !string.IsNullOrEmpty(_actionTarget);
		// род цели (линия пути или постройка) — по виду того действия хоста, чью цель читаем
		string hostKind = byStep ? (_hostActionKinds.TryGetValue(action.Step, out string stepKind) ? stepKind : null) : action.From;
		// цель — кусок линии: снимок несёт и второй/третий кусок (probe2=, probe3=), как снимок самой постройки
		if (ok && IsTrackLineKind(hostKind))
		{
			_hostActionKinds[action.Index] = hostKind;
		}
		MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=probe role={(action.Guest ? "guest" : "host")} "
			+ $"target={(_actionTarget ?? "?")} expect={action.Expect} ok={(ok ? 1 : 0)} reason={(ok ? "ok" : "probe_target_unknown")}");
		Snapshot(elapsed, action.Index.ToString(), _actionTarget);
	}

	private static bool RunsHere(ScriptAction action)
	{
		return action.Guest ? action.Role == LiveTest.Role : LiveTest.IsHost;
	}

	// Переключение мира по ходу прогона: выход в меню (там копия меню стенда снова входит/хостит)
	// или загрузка другого сейва прямо из мира (тем же путём, что «Загрузить игру» в меню паузы).
	// Строка LIVETEST-ACTION остаётся в журнале стороны, вердикт судит её как шаг переключения.
	private void RunWorldAction(ScriptAction action, float elapsed)
	{
		string role = action.Guest ? action.Role : "host";
		if (action.Kind == "orphan_manager")
		{
			bool armed = OrphanManagerProbe.Arm(action.AutoSave);
			MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=orphan_manager role={role} "
				+ $"target={action.AutoSave ?? "-"} ok={(armed ? 1 : 0)} reason={(armed ? "ok" : "arm_failed")}");
			return;
		}
		if (action.Kind == "to_menu")
		{
			Snapshot(elapsed, action.Index.ToString());
			MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=to_menu role={role} target=menu ok=1 reason=ok");
			_worldSwitchRequested = true;
			// save= — какой мир копия меню захостит дальше (без него — снова мир прогона)
			if (action.SaveName != null)
			{
				LiveTest.UseSave(action.SaveName);
			}
			// name=backup — дальше мир откроют из запасной копии, кнопками её окна
			LiveTest.RestoreBackupNext = action.Name == "backup";
			Helper.GoToMainMenu();
			return;
		}
		bool found = false;
		ExtendedSaveMetadata metadata = null;
		var saves = SaveManager.GetAllMetadata<ExtendedSaveMetadata>();
		for (int i = 0; i < saves.Count; i++)
		{
			if (string.Equals(Path.GetFileName(saves[i].Filename), action.SaveName, StringComparison.OrdinalIgnoreCase))
			{
				metadata = saves[i];
				found = true;
				break;
			}
		}
		if (!found || metadata == null)
		{
			MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=load_save role={role} target={action.SaveName ?? "?"} ok=0 reason=save_not_found");
			return;
		}
		EditSaveMetadataWindow.GetPacksForSave(metadata, out var packs, out var missingPacks);
		if (missingPacks.Count > 0)
		{
			MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=load_save role={role} target={action.SaveName} ok=0 reason=missing_packs");
			return;
		}
		Snapshot(elapsed, action.Index.ToString());
		MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=load_save role={role} target={action.SaveName} ok=1 reason=ok");
		_worldSwitchRequested = true;
		LoadGameHelper.Load(metadata, packs);
	}

	private void Run(ScriptAction action, float elapsed)
	{
		if (action.Kind == "to_menu" || action.Kind == "load_save" || action.Kind == "orphan_manager")
		{
			if (RunsHere(action))
			{
				RunWorldAction(action, elapsed);
			}
			return;
		}
		if (action.Kind == "terrain_probe")
		{
			if (RunsHere(action))
			{
				RunTerrainProbeMirror(action, elapsed);
			}
			return;
		}
		if (action.Kind == "probe")
		{
			if (RunsHere(action))
			{
				RunProbe(action, elapsed);
			}
			return;
		}
		if (IsUiKind(action.Kind))
		{
			// шаг интерфейса исполняет только та сторона, которой он назначен (role=); компания ему не нужна.
			// Хост не исполняет шаги гостя, гость — шаги хоста
			if (RunsHere(action))
			{
				RunUiAction(action, elapsed);
			}
			return;
		}
		if (action.Guest)
		{
			// Шаг гостя принадлежит стороне гостя: хост его не исполняет вовсе (молча — вердикт
			// читает строки гостя). На госте действие идёт через канал намерений, а не местной
			// мутацией: гость, меняющий мир сам, нарушил бы инвариант «хост — источник правды»
			if (RunsHere(action))
			{
				RunGuestAction(action, elapsed);
			}
			return;
		}
		if (!RunsHere(action))
		{
			return;
		}
		Company actor = ActorCompany();
		if (actor == null)
		{
			MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind={action.Kind} role={(action.Guest ? "guest" : "host")} target=? ok=0 reason=no_company");
			Snapshot(elapsed, action.Index.ToString());
			return;
		}
		string reason = "ok";
		bool ok = false;
		_actionTarget = null;
		switch (action.Kind)
		{
			case "build_factory":
				ok = Build(action, actor, out reason);
				break;
			case "build_depot":
				ok = BuildDepot(action, actor, out reason);
				break;
			case "build_road":
				ok = BuildTrack(action, actor, TrackKind.Road, out reason);
				break;
			case "build_rail":
				ok = BuildTrack(action, actor, TrackKind.Rail, out reason);
				break;
			case "buy_vehicle":
				ok = BuyVehicle(action, actor, null, out reason);
				break;
			case "arm_vehicle_throw_once":
				ok = ArmVehicleFault(taint: false, out reason);
				break;
			case "arm_vehicle_taint_once":
				ok = ArmVehicleFault(taint: true, out reason);
				break;
			case "buy_fleet":
				ok = BuyFleet(actor, out reason);
				break;
			case "buy_train":
				ok = BuyVehicle(action, actor, VehicleType.Train, out reason);
				break;
			case "assign_route":
				ok = AssignRoute(action, out reason);
				break;
			case "add_train_stops":
				ok = AddTrainStops(out reason);
				break;
			case "demolish":
				ok = Demolish(action, out reason);
				break;
			case "loan":
				ok = ClickBudgetButton(actor, "BorrowButton", out reason);
				break;
			case "repay":
				ok = ClickBudgetButton(actor, "RepayButton", out reason);
				break;
			case "sell_vehicle":
				ok = SellVehicleAction(action, out reason);
				break;
			case "rollback_case":
				ok = RunRollbackCase(action.Name, out reason);
				break;
			default:
				ok = RunStateAction(action, actor, false, out reason);
				break;
		}
		if (ok && !string.IsNullOrEmpty(_actionTarget))
		{
			// Цели хостовых шагов запоминаются так же, как гость запоминает их из строк хоста
			// (NoteHostAction): шаг sell_vehicle role=host берёт машину из from=buy_train
			_lastActionTargets[action.Kind] = _actionTarget;
			_hostActionKinds[action.Index] = action.Kind;
			_actionTargetsById[action.Index] = _actionTarget;
		}
		string actionLine = $"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind={action.Kind} role=host "
			+ $"target={(_actionTarget ?? (action.AssetId != 0 ? action.AssetId.ToString() : "?"))} ok={(ok ? 1 : 0)} reason={reason}";
		MpLog.Info(actionLine);
		_ownActionLines.Add(actionLine);
		// та же строка уходит и в память роли: её прочитает только перезапущенный процесс
		File.AppendAllText(MemoryPath, actionLine + Environment.NewLine);
		Snapshot(elapsed, action.Index.ToString(), _actionTarget);
	}

	// Исполнение шага гостя. Разрешённый вид действия уходит хосту намерением (RenameSync.SendIntent —
	// тот же путь, которым пользуется окно переименования игры), а не местной мутацией; не подключённый
	// вид остаётся видимым отказом (ok=0), а не молчанием
	private void RunGuestAction(ScriptAction action, float elapsed)
	{
		string reason = "ok";
		bool ok = false;
		_actionTarget = null;
		// уведомления игры до действия: отказ по правам обязан добавить новое
		int notesBefore = NotificationCount();
		switch (action.Kind)
		{
			case "rename":
				ok = RenameAsGuest(action, out reason);
				break;
			case "loan":
				ok = ClickBudgetButton(ActorCompany(), "BorrowButton", out reason);
				break;
			case "repay":
				ok = ClickBudgetButton(ActorCompany(), "RepayButton", out reason);
				break;
			case "sell_vehicle":
				ok = SellVehicleAsGuest(action, out reason);
				break;
			case "buy_vehicle":
				ok = BuyVehicleAsGuest(action, ActorCompany(), out reason);
				break;
			case "build_factory":
				ok = PlaceBuildingAsGuest(action, ActorCompany(), out reason);
				break;
			case "build_depot":
				ok = PlaceBuildingAsGuest(action, ActorCompany(), out reason);
				break;
			case "build_road":
				ok = BuildTrackAsGuest(action, TrackKind.Road, out reason);
				break;
			case "build_rail":
				ok = BuildTrackAsGuest(action, TrackKind.Rail, out reason);
				break;
			case "demolish":
				ok = DemolishAsGuest(action, out reason);
				break;
			default:
				ok = RunStateAction(action, ActorCompany(), true, out reason);
				break;
		}
		string actionLine = $"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind={action.Kind} role=guest "
			+ $"target={(_actionTarget ?? "?")} ok={(ok ? 1 : 0)} reason={reason}";
		MpLog.Info(actionLine);
		Snapshot(elapsed, action.Index.ToString(), _actionTarget);
		if (action.ExpectRefusal != null)
		{
			// показанный игроку текст отказа читается сразу: уведомление игра пишет синхронно
			DescribeRefusal(action.Index, notesBefore, elapsed);
		}
		if (ok && !string.IsNullOrEmpty(_actionTarget))
		{
			// цель своего шага — по номеру действия: проба step=N второй жизни (возврат хоста)
			// читает её ровно по номеру шага гостя. Строка уходит и в файл роли: гость
			// перезагружает мир для переподключения, и новая жизнь драйвера помнит только файл
			_actionTargetsById[action.Index] = _actionTarget;
			_hostActionKinds[action.Index] = action.Kind;
			File.AppendAllText(MemoryPath, actionLine + Environment.NewLine);
		}
		// отказ по правам наблюдают теми же снимками: цель обязана не появиться
		if (ok || action.ExpectRefusal != null)
		{
			// Собственный наблюдатель доставки: имя обязано вернуться подтверждением хоста —
			// снимки через 1, 3 и 8 секунд, вердикт судит по тому, где имя совпало
			_deliverySnapshots.Add((action.Index, _gameAtSeconds + 1f, _actionTarget));
			_deliverySnapshots.Add((action.Index, _gameAtSeconds + 3f, _actionTarget));
			_deliverySnapshots.Add((action.Index, _gameAtSeconds + 8f, _actionTarget));
			if (action.Kind == "region_license")
			{
				// ответ приходит после потока нового города (~2500 сообщений, ~20 с)
				_deliverySnapshots.Add((action.Index, _gameAtSeconds + 30f, _actionTarget));
			}
		}
	}

	// Переименование гостем: цель — здание, построенное хостом по сценарию (from=<вид действия>),
	// имя гость себе не присваивает: его пришлёт подтверждение хоста, поэтому совпавшее имя в пробе
	// доказывает полный оборот (намерение дошло, хост применил, подтверждение вернулось)
	private bool RenameAsGuest(ScriptAction action, out string reason)
	{
		if (string.IsNullOrEmpty(action.Name))
		{
			reason = "rename_name_missing";
			return false;
		}
		string target = action.From != null && _lastActionTargets.TryGetValue(action.From, out var remembered) ? remembered : null;
		if (string.IsNullOrEmpty(target) || !target.StartsWith("building:", StringComparison.Ordinal))
		{
			reason = "rename_target_unknown";
			return false;
		}
		var building = FindBuiltBuilding(target.Substring("building:".Length));
		if (building == null)
		{
			reason = "rename_target_not_found";
			return false;
		}
		if (!SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		if (!Permissions.Check(Permissions.Buildings, "mp_act_rename"))
		{
			reason = "guest_permission_off";
			return false;
		}
		// false = сеттер игры пропущен, имя доставит подтверждение; true = здание не переименовуемо
		if (RenameSync.SendIntent(building, action.Name))
		{
			reason = "rename_target_not_renameable";
			return false;
		}
		_actionTarget = target;
		reason = "intent_sent";
		return true;
	}

	// Заём и погашение через UI игры: окно бюджета (фабрика игры Create() — тот же путь, каким
	// игра сама открывает бюджет) и клик по кнопке «по её имени в содержимом окна»:
	// BorrowButton / RepayButton. Драйвер не трогает поля компании напрямую: onClick.Invoke
	// вызывает обработчик самой кнопки, а там Company.Current.Borrow/Repay — действие проходит
	// через патчи Company_Borrow/Company_Repay и конвейер интентов (гость: просьба хосту,
	// хост: применение и обратный MoneySync с LoanCount). Предпосылка проверяется игрой же —
	// CanBorrow/LoanCount: отказ называется ключом, а не молчанием
	private bool ClickBudgetButton(Company actor, string buttonName, out string reason)
	{
		if (actor == null)
		{
			reason = "no_company";
			return false;
		}
		if (_budgetWindow == null)
		{
			_budgetWindow = BudgetSummaryWindow.Create();
		}
		if (_budgetWindow == null)
		{
			reason = "budget_window_missing";
			return false;
		}
		Button button = FindNamedButton(_budgetWindow, buttonName);
		if (button == null)
		{
			reason = "budget_button_not_found";
			return false;
		}
		if (buttonName == "BorrowButton" && !actor.CanBorrow(1))
		{
			reason = "borrow_no_capacity";
			return false;
		}
		if (buttonName == "RepayButton" && actor.LoanCount < 1)
		{
			reason = "repay_no_loan";
			return false;
		}
		button.onClick.Invoke();
		reason = "clicked";
		return true;
	}

	// Кнопка содержимого окна по имени: содержимое инстанцируется самим окном и его иерархия
	// не является договором драйвера, поэтому поиск — по имени среди всех кнопок окна
	private static Button FindNamedButton(BudgetSummaryWindow window, string buttonName)
	{
		var buttons = window.GetComponentsInChildren<Button>(true);
		for (int i = 0; i < buttons.Length; i++)
		{
			if (buttons[i] != null && buttons[i].name == buttonName)
			{
				return buttons[i];
			}
		}
		return null;
	}

	// Постройка через игру: Building.Build — тот же вызов, что делает BuilderTool.BuildGhost
	// (Ghost.Company = Company.Current; Ghost.Build(Ghost.Position)). Событие BuildingBuilt поднимает
	// Build сам BuildingManager, поэтому постройка захватывается подписками мода и уходит гостю.
	private bool Build(ScriptAction action, Company actor, out string reason)
	{
		if (!ResolveRecipe(action, out var recipe))
		{
			reason = "asset_unknown";
			return false;
		}
		if (!PlaceBuilding(action, actor, recipe, out var built, out reason))
		{
			return false;
		}
		_lastBuiltBuilding = built;
		return true;
	}

	// Рецепт для постройки гостя: у депо — среди депо, у остальных видов — как у хоста
	private static bool ResolveGuestRecipe(ScriptAction action, out BuildingRecipe recipe, out string reason)
	{
		reason = "ok";
		if (action.Kind == "build_depot")
		{
			if (!ResolveDepotRecipe(action, out recipe))
			{
				reason = "depot_recipe_unknown";
				return false;
			}
			return true;
		}
		if (!ResolveRecipe(action, out recipe))
		{
			reason = "asset_unknown";
			return false;
		}
		return true;
	}

	// Призрак на клетку. У депо — с соединениями спавна: это обвязка производного инструмента
	// (VehicleDepotBuilderTool.BuildGhost ставит соединения до base.BuildGhost, локацию — после;
	// сам base вызывается в Submit). Полностью настоящий производный инструмент драйвер не ведёт:
	// его TracksToBuild заполняет мышь в OnUpdate, поэтому соединения собраны тем же кодом,
	// что у постройки хоста. step — имя шага для причины отказа
	private static bool PlaceGuestGhost(Building ghost, BuildingRecipe recipe, Xyz position, out string step, out string reason)
	{
		reason = "ok";
		step = "place";
		if (ghost is VehicleDepot depotGhost)
		{
			step = "depot place";
			return PrepareDepotGhost(depotGhost, recipe, position, out reason);
		}
		ghost.Place(position);
		return true;
	}

	// Постройка гостем — без мыши, но настоящим инструментом стройки. Призрак выбирается и ставится
	// на клетку тем же путём, что у хоста, затем подаётся в BuilderTool.BuildGhost (GuestBuilderTool):
	// на этом методе стоит патч мода, и у клиента BuilderTool_BuildGhost_Patch собирает BuildIntent
	// (актив, клетка, поворот, цена, доп. данные), а локально не строит. Отправляет намерение
	// FinishPendingBuildMessage — тот же код, что бежит после клика игрока в конце кадра инструмента.
	// Только свободная ровная клетка: снос препятствий и выравнивание реальный клик захватывает
	// в RemoveObstacles и Flatten, здесь их нет. Цель гостю известна сразу — клетку выбрал он сам;
	// в его мире она появится только после оборота «намерение → хост → подтверждение», поэтому
	// судят её снимки доставки гостя.
	private bool PlaceBuildingAsGuest(ScriptAction action, Company actor, out string reason)
	{
		reason = "ok";
		if (actor == null)
		{
			reason = "no_company";
			return false;
		}
		if (!ResolveGuestRecipe(action, out var recipe, out reason))
		{
			return false;
		}
		Building ghost = null;
		string step = "instantiate";
		try
		{
			ghost = recipe.Instantiate();
			step = "rotation";
			ghost.SetRotation(action.Rotation);
			SetGhostOwner(ghost, actor);
			step = "position";
			Xyz position = action.Position.X != int.MinValue ? action.Position : ResolvePosition(ghost);
			if (position.X == int.MinValue)
			{
				reason = "no_free_position";
				return false;
			}
			int assetId = ghost.AssetId;
			// цель известна до отправки: отказ по правам наблюдается по ней же (цель не появится)
			_actionTarget = $"building:{assetId}@{position.X},{position.Y},{position.Z}";
			if (!PlaceGuestGhost(ghost, recipe, position, out step, out reason))
			{
				return false;
			}
			step = "submit";
			new GuestBuilderTool(recipe).Submit(ghost);
			if (ghost is VehicleDepot depotLocated)
			{
				step = "depot location";
				CreateDepotLocation(depotLocated);
			}
			// Патч мог не собрать намерение (нет права стройки): слать нечего — видимый отказ,
			// а не ok=1 с пустым отправлением
			if (BuildCapture.PendingMsg == null)
			{
				BuilderTool_OnUpdate_Patch.FinishPendingBuildMessage();
				reason = "intent_not_created";
				return false;
			}
			BuilderTool_OnUpdate_Patch.FinishPendingBuildMessage();
			_actionTarget = $"building:{assetId}@{position.X},{position.Y},{position.Z}";
			_lastGuestBuildKey = $"{assetId}@{position.X},{position.Y},{position.Z}";
			return true;
		}
		catch (Exception ex)
		{
			bool rollbackFailed = false;
			try
			{
				if (ghost != null && !ghost.IsDestroyed)
				{
					ghost.Remove(true);
				}
			}
			catch (Exception rollbackError)
			{
				rollbackFailed = true;
				MpLog.Swallowed("LiveTestScript.PlaceBuildingAsGuest: rollback", rollbackError);
			}
			reason = rollbackFailed ? $"build_failed:{step}:rollback" : $"build_failed:{step}";
			MpLog.Error($"LIVETEST-SCRIPT: guest build failed at {step}: {ex.Message}");
			return false;
		}
	}

	// Снос гостем: Building.Remove — тот же публичный путь, что обработчик сноса игры. Дальше
	// ведёт мод. В coop (стенд играет в нём) клиент сносит оптимистично: подписка DemolitionSync
	// на BuildingRemoved шлёт хосту DemolishConfirmed, тот проверяет последствия, сносит у себя
	// и рассылает; при отказе хоста здание вернётся к гостю ресинком. В раздельном режиме
	// локальный снос блокируется (RemovalFlow): здание встаёт в очередь, запрос анализа уходит
	// хосту, и сносит сам хост. В обоих случаях ok=1 значит «запрос ушёл хосту», а цель
	// остаётся исчезнувшей у гостя, только если хост подтвердил, — судит последний снимок
	// доставки гостя
	private bool DemolishAsGuest(ScriptAction action, out string reason)
	{
		reason = "ok";
		Building target = null;
		if (action.Position.X != int.MinValue)
		{
			target = FindBuiltBuildingAt(action.Position);
		}
		else if (!string.IsNullOrEmpty(_lastGuestBuildKey))
		{
			target = FindBuiltBuilding(_lastGuestBuildKey);
		}
		if (target == null)
		{
			reason = "target_not_found";
			return false;
		}
		if (!SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		if (!Permissions.Check(Permissions.Demolish, "mp_act_demolish"))
		{
			reason = "perm_demolish_denied";
			return false;
		}
		try
		{
			_actionTarget = $"building:{target.AssetId}@{target.Position.X},{target.Position.Y},{target.Position.Z}";
			target.Remove(true);
			// осталось стоять — раздельный режим: локальный снос заблокирован, запрос уйдёт хосту сам
			reason = target.IsBuilt ? "queued_to_host" : "sent";
			_lastGuestBuildKey = null;
			return true;
		}
		catch (Exception ex)
		{
			reason = "demolish_failed";
			MpLog.Error($"LIVETEST-SCRIPT: guest demolish failed: {ex.Message}");
			return false;
		}
	}

	// Здание на клетке: поиск для шага сноса гостя с явной позицией (assetId в сценарии не обязателен)
	private static Building FindBuiltBuildingAt(Xyz position)
	{
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var building = all[i];
			if (building != null && building.IsBuilt && building.Position == position)
			{
				return building;
			}
		}
		return null;
	}

	// Дорога и рельс гостем: та же сборка кусков, что у хоста (TrackManager.Take → Place →
	// Company → Build), а отчёт мода ReportPlayerBuild на клиенте шлёт хосту TrackBuildConfirmed —
	// та же отправка, что Finish после настоящего инструмента путей, только куски собраны
	// драйвером: у игры BuildGhosts приватный и читает список, который заполняет мышь в OnUpdate.
	// Хост применяет батч и рассылает; судят три куска (probe=, probe2=, probe3=) в последнем
	// снимке доставки гостя и строку применения у хоста
	private bool BuildTrackAsGuest(ScriptAction action, TrackKind kind, out string reason)
	{
		reason = "ok";
		if (!SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		if (!Permissions.Check(Permissions.Tracks, "mp_act_build_tracks"))
		{
			reason = "perm_tracks_denied";
			return false;
		}
		if (!BuildTrack(action, ActorCompany(), kind, out reason))
		{
			return false;
		}
		// род цели — линия: снимки доставки гостя понесут probe2= и probe3=
		_hostActionKinds[action.Index] = action.Kind;
		return true;
	}

	// Постройка депо — тот же публичный путь, что у фабрики (recipe.Instantiate → ghost.Build), но рецепт
	// выбирается среди депо: без депо в сейве покупка машины невозможна в принципе (отказ прошлого прогона
	// reason=depot_not_found), поэтому сценарий строит депо сам. Депо не подменяет собой цель сноса по
	// умолчанию: снос по умолчанию берёт последнюю обычную постройку, а инфраструктура машин остаётся.
	private bool BuildDepot(ScriptAction action, Company actor, out string reason)
	{
		if (!ResolveDepotRecipe(action, out var recipe))
		{
			reason = "depot_recipe_unknown";
			return false;
		}
		if (!PlaceBuilding(action, actor, recipe, out var built, out reason))
		{
			return false;
		}
		_lastDepotBuilding = built as VehicleDepot;
		return true;
	}

	// Рельсы и дороги рецепта — дети призрака: инструмент игры ставит владельца и им
	private static void SetGhostOwner(Building ghost, Company actor)
	{
		ghost.Company = actor;
		for (int i = 0; i < ghost.ChildrenCount; i++)
		{
			ghost.GetChild(i).Company = actor;
		}
	}

	// Бесконечный баланс компании (настройка «бесконечные деньги» в сейве) не повод отказывать
	// действию: сам факт постройки и его доставку гостю оракул судит по счётчикам. Но списание
	// при таком балансе бессмысленно, поэтому деньги не тратим, а LIVETEST-STATE пишет
	// moneyTotal=INF — оракул объявляет проверку списания невыполненной, а не проходит её молча.
	private bool PlaceBuilding(ScriptAction action, Company actor, BuildingRecipe recipe, out Building built, out string reason)
	{
		reason = "ok";
		built = null;
		if (actor == null)
		{
			reason = "no_company";
			return false;
		}
		Building ghost = null;
		string step = "instantiate";
		try
		{
			ghost = recipe.Instantiate();
			step = "rotation";
			ghost.SetRotation(action.Rotation);
			SetGhostOwner(ghost, actor);
			step = "position";
			Xyz position = action.Position.X != int.MinValue ? action.Position : ResolvePosition(ghost);
			if (position.X == int.MinValue)
			{
				reason = "no_free_position";
				return false;
			}
			step = "price";
			double price = ghost.Price;
			if (!actor.HasEnoughMoney(price))
			{
				reason = "not_enough_money";
				return false;
			}
			if (ghost is VehicleDepot depotGhost)
			{
				step = "depot place";
				if (!PrepareDepotGhost(depotGhost, recipe, position, out reason))
				{
					return false;
				}
			}
			step = "build";
			ghost.Build(position, null);
			if (!ghost.IsBuilt)
			{
				reason = "not_built";
				return false;
			}
			if (!actor.HasInfiniteMoney)
			{
				actor.AddMoney(0.0 - price, BudgetItem.Buildings);
			}
			built = ghost;
			_actionTarget = $"building:{ghost.AssetId}@{ghost.Position.X},{ghost.Position.Y},{ghost.Position.Z}";
			if (ghost is VehicleDepot depotBuilt)
			{
				step = "depot location";
				CreateDepotLocation(depotBuilt);
			}
			BroadcastHostBuild(ghost, price);
			return true;
		}
		catch (Exception ex)
		{
			reason = $"build_failed:{step}";
			MpLog.Error($"LIVETEST-SCRIPT: build failed at {step}: {ex.Message}");
			try
			{
				if (ghost != null && !ghost.IsDestroyed)
				{
					ghost.Remove(true);
				}
			}
			catch (Exception rollbackError)
			{
				MpLog.Swallowed("LiveTestScript.PlaceBuilding: rollback", rollbackError);
			}
			return false;
		}
	}

	// Депо перед стройкой: призрак ставится на место стройки до захвата соединений —
	// VehicleDepotBuilderTool вызывает PlaceGhost раньше BuildGhost и берёт GetConnection у уже
	// стоящих детей. Захват у неперемещённого призрака уносил ссылки spawn/despawn на позицию, где
	// призрак стоял после Instantiate (прогон 02.12: ссылки @206,4,28x при депо @101,2,140 — гость
	// не разрешил соединения и отверг постройку депо целиком)
	private static bool PrepareDepotGhost(VehicleDepot depotGhost, BuildingRecipe recipe, Xyz position,
		out string reason)
	{
		reason = "ok";
		depotGhost.Place(position);
		if (!PrepareDepotConnections(depotGhost, recipe))
		{
			reason = "no_spawn_connection";
			return false;
		}
		return true;
	}

	// Локация депо создаётся до рассылки — как в VehicleDepotBuilderTool (CreateLocation внутри
	// BuildGhost, рассылка после него): Extra уносит LocationName хоста, гость берёт то же имя
	private static void CreateDepotLocation(VehicleDepot depot)
	{
		var locations = LazyManager<VehicleDestinationLocationManager>.Current;
		locations.CreateLocation(depot, locations.GetNextName(depot));
	}

	// Депо-призрак = recipe.Instantiate(): дороги/рельсы рецепта уже стали детьми призрака
	// (InstantiateChild добавляет их в конец списка детей в порядке рецепта). Индексы соединений
	// Spawn/Despawn беру из этих детей ровно так, как VehicleDepotBuilderTool собирает их через
	// Road/RailHandler перед BuildGhost — и тул всегда ставит призрак PlaceGhost раньше этого
	// захвата (PrepareDepotGhost). Без SpawnConnection игровой OnBuiltOrRestored разыменовывает
	// SpawnConnection.InnerConnection — депо, построенное минуя тул, умирало здесь NRE
	// (живые прогоны 02.12: build failed at build)
	private static bool PrepareDepotConnections(VehicleDepot depot, BuildingRecipe recipe)
	{
		var roads = recipe.Roads;
		var rails = recipe.Rails;
		int roadCount = roads?.Length ?? 0;
		int railCount = rails?.Length ?? 0;
		int otherCount = (recipe.Conveyors?.Length ?? 0) + (recipe.Pipes?.Length ?? 0);
		int childIndex = depot.ChildrenCount - roadCount - railCount - otherCount;
		if (childIndex < 0)
		{
			return false;
		}
		TrackConnection spawn = null;
		TrackConnection despawn = null;
		for (int i = 0; i < roadCount; i++, childIndex++)
		{
			if (roads[i] is not RoadDepotRecipe.RoadDepotRecipeRoad road)
			{
				continue;
			}
			AssignDepotConnection(depot.GetChild(childIndex), road.SpawnConnectionIndex, road.DespawnConnectionIndex, ref spawn, ref despawn);
		}
		for (int i = 0; i < railCount; i++, childIndex++)
		{
			if (rails[i] is not RailDepotRecipe.RailDepotRecipeRail rail)
			{
				continue;
			}
			AssignDepotConnection(depot.GetChild(childIndex), rail.SpawnConnectionIndex, rail.DespawnConnectionIndex, ref spawn, ref despawn);
		}
		if (spawn == null)
		{
			return false;
		}
		depot.SpawnConnection = spawn;
		depot.DespawnConnection = despawn;
		return true;
	}

	// индекс — номер соединения внутри ребёнка-пути; индексов в рецепте нет — игра сама возьмёт
	// despawn из SpawnConnection.InnerConnection (OnBuiltOrRestored)
	private static void AssignDepotConnection(Building child, int? spawnIndex, int? despawnIndex,
		ref TrackConnection spawn, ref TrackConnection despawn)
	{
		if (spawnIndex.HasValue && child is Track spawnTrack)
		{
			spawn = spawnTrack.GetConnection(spawnIndex.Value);
		}
		if (despawnIndex.HasValue && child is Track despawnTrack)
		{
			despawn = despawnTrack.GetConnection(despawnIndex.Value);
		}
	}

	// Постройка хоста уходит пиру тем же доводящим кодом, что и постройка инструментом: автор,
	// Extra со построенного здания, seq, журнал операций, широковещание. Драйвер строит свой
	// призрак сам (recipe.Instantiate → ghost.Build) и минуя тул не попадает ни в postfix
	// BuildGhost, ни в CityGrowthSync (тот рассылает только здания без компании) — без этого
	// вызова постройки сценария оставались бы в мире хоста, а наблюдатель доставки не с чем
	// было бы сверять мир гостя.
	private static void BroadcastHostBuild(Building ghost, double price)
	{
		try
		{
			BuilderTool_OnUpdate_Patch.FinishHostBuild(new NetMessage
			{
				Type = MsgType.BuildConfirmed,
				AssetId = ghost.AssetId,
				X = ghost.Position.X,
				Y = ghost.Position.Y,
				Z = ghost.Position.Z,
				Rotation = (int)ghost.Rotation,
				CompanyId = (byte)(ghost.Company != null ? ghost.Company.Id : 0),
				BuildPrice = price
			}, ghost, null);
		}
		catch (Exception ex)
		{
			// сбой рассылки не отменяет постройку: здание уже живёт в мире хоста и записано
			// в журнал операций; расхождение счётчиков наблюдатель доставки покажет в вердикте,
			// а откат уже зажурнализированной постройки рассинхронизировал бы краш-реплей
			MpLog.Error($"LIVETEST-SCRIPT: host build broadcast failed: {ex.Message}");
		}
	}

	// Длина линии пути сценария: три куска вдоль X от клетки цели
	private const int TrackLineLength = 3;

	// Самый широкий кусок пути (дорога с тротуарами — 3 клетки): ширина дампа клеток у гостя,
	// которому футпринт куска хоста не виден
	private const int MaxTrackWidth = 3;

	private static bool IsTrackLineKind(string kind)
	{
		return kind == "build_road" || kind == "build_rail";
	}

	// ── шаги интерфейса: окно строения и чат ────────────────────────────────────────────────────
	// Виды, которые мир не меняют, а читают показанное: open_window (окно строения — бейджи
	// «кто построил» и «чья компания»), chat (строка через ChatLog.Send) и read_chat (лента
	// открытого окна чата). Компания им не нужна, наблюдатель доставки гостя их не снимает —
	// судит их вердикт по строкам LIVETEST-UI той стороны, которой шаг назначен (role=)
	private static bool IsUiKind(string kind)
	{
		return kind == "open_window" || kind == "chat" || kind == "read_chat" || kind == "players_window"
			|| kind == "rights" || kind == "city_window" || kind == "history_demo" || kind == "history_show" || IsDebtKind(kind) || IsToolKind(kind);
	}

	// Чтение отложено: бейджи обновляются раз в секунду (Refresh презентеров), лента чата — по
	// ревизии в OnUpdate окна; чтение в кадр открытия видело бы только первый Refresh и не
	// заметило бы бейджа, который второй скрыл
	private const float UiReadDelaySeconds = 1.5f;

	// (id шага, момент чтения, окно, что читать, цель шага)
	private readonly List<(int Id, double DueAt, VoxelTycoon.UI.Windows.Window Window, string What, string Target)> _uiReads = new();

	private void RunUiAction(ScriptAction action, float elapsed)
	{
		string reason = "ok";
		bool ok = false;
		_actionTarget = null;
		switch (action.Kind)
		{
			case "open_window":
				ok = OpenWindow(action, out reason);
				break;
			case "chat":
				ok = SendChat(action, out reason);
				break;
			case "read_chat":
				ok = ReadChat(action, out reason);
				break;
			case "players_window":
				ok = ReadPlayersWindow(action, out reason);
				break;
			case "rights":
				ok = OpenRights(action, out reason);
				break;
			case "city_window":
				ok = ReadCityWindow(action, out reason);
				break;
			case "history_demo":
				ok = OpenHistoryWindow(action, false, out reason);
				break;
			case "history_show":
				ok = OpenHistoryWindow(action, true, out reason);
				break;
			default:
				ok = IsToolKind(action.Kind) ? RunToolAction(action, out reason) : RunDebt(action, out reason);
				break;
		}
		MpLog.Info($"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind={action.Kind} role={(action.Guest ? "guest" : "host")} "
			+ $"target={(_actionTarget ?? "?")} ok={(ok ? 1 : 0)} reason={reason}");
	}

	// Окно строения открывается той же фабрикой, которой его открывает игра (DepotWindow.ShowFor,
	// DeviceWindow / MineWindow / WarehouseWindow / LabWindow.ShowUnique). Цель — здание, построенное шагом from=: у хоста своя постройка,
	// у гостя цель из строк хоста. После чтения окно закрывается, как по крестику
	private bool OpenWindow(ScriptAction action, out string reason)
	{
		string target = action.From != null && _lastActionTargets.TryGetValue(action.From, out var remembered) ? remembered : null;
		if (string.IsNullOrEmpty(target) || !target.StartsWith("building:", StringComparison.Ordinal))
		{
			reason = "window_target_unknown";
			return false;
		}
		var building = FindBuiltBuilding(target.Substring("building:".Length));
		if (building == null)
		{
			reason = "window_target_not_found";
			return false;
		}
		var window = ShowBuildingWindow(building, out reason);
		if (window == null)
		{
			return false;
		}
		_actionTarget = target;
		_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "badges", target));
		reason = "opened";
		return true;
	}

	// Отказ называет тип здания, с которым драйвер не умеет: «не поддерживается» без имени
	// типа не отличить от «цель не того рода, что ждал сценарий»
	private static VoxelTycoon.UI.Windows.Window ShowBuildingWindow(Building building, out string reason)
	{
		switch (building)
		{
			case VehicleDepot depot:
				if (depot.Location == null)
				{
					reason = "depot_location_missing";
					return null;
				}
				reason = "ok";
				return DepotWindow.ShowFor(depot.Location);
			case Device device:
				reason = "ok";
				return DeviceWindow.ShowUnique(device);
			case Mine mine:
				reason = "ok";
				return MineWindow.ShowUnique(mine);
			case Warehouse warehouse:
				reason = "ok";
				return WarehouseWindow.ShowUnique(warehouse);
			case Lab lab:
				reason = "ok";
				return LabWindow.ShowUnique(lab);
		}
		reason = "window_unsupported:" + building.GetType().Name;
		return null;
	}

	// Отправка строки чата — через сам чат (ChatLog.Send): поле ввода окна слушает нажатие
	// Enter, которого драйвер не подделывает, а сеть и проверки те же (лимит частоты на хосте,
	// рассылка, ApplyIncoming). Своя строка появляется в ленте отправителя сразу (Append),
	// поэтому несменившаяся ревизия — сообщение молча уронено (нет соединения): видимый отказ
	private bool SendChat(ScriptAction action, out string reason)
	{
		if (string.IsNullOrEmpty(action.Name))
		{
			reason = "chat_text_missing";
			return false;
		}
		int revision = VoxelTycoonMP.Ui.ChatLog.Revision;
		VoxelTycoonMP.Ui.ChatLog.Send(action.Name);
		if (VoxelTycoonMP.Ui.ChatLog.Revision == revision)
		{
			reason = "chat_dropped";
			return false;
		}
		if (!ReadChat(action, out reason))
		{
			return false;
		}
		reason = "sent";
		return true;
	}

	// Лента чата: окно открыто (ChatWindow.Open — тот же вход, что по горячей клавише), строка
	// читается через UiReadDelaySeconds, затем окно закрывается
	private bool ReadChat(ScriptAction action, out string reason)
	{
		VoxelTycoonMP.Ui.ChatWindow.Open();
		var window = VoxelTycoon.UI.UIManager.Current.FindWindow<VoxelTycoonMP.Ui.ChatWindow>();
		if (window == null)
		{
			reason = "chat_window_missing";
			return false;
		}
		_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "chat", "?"));
		reason = "opened";
		return true;
	}

	// Право гостя переключает хост тумблером закладки «Права» окна «Игроки» (INGAME 10.x). Окно
	// открывается той же кнопкой HUD, что и у игрока; нажатие отложено, как остальные чтения
	// интерфейса, и сделано в ClickRight — onClick самой кнопки. Обработчик кнопки сам меняет
	// право, рассылает набор (PermissionSync) и подписывает правила партии; драйвер ничего из
	// этого не делает — только жмёт и читает итог
	private bool OpenRights(ScriptAction action, out string reason)
	{
		reason = "ok";
		if (string.IsNullOrEmpty(action.Right))
		{
			reason = "right_missing";
			return false;
		}
		CloseXmasIntroIfOpen();
		VoxelTycoonMP.Ui.PlayersWindow.Open();
		var window = VoxelTycoon.UI.UIManager.Current.FindWindow<VoxelTycoonMP.Ui.PlayersWindow>();
		if (window == null)
		{
			reason = "players_window_missing";
			return false;
		}
		_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "rights",
			action.Right + "=" + (action.RightOn ? "on" : "off")));
		reason = "opened";
		return true;
	}

	// Нажатие тумблера права: кнопка RichView находится по подписи («ЗДАНИЯ: …» — та же подпись,
	// что печатает PlayersWindow.AddPermissionToggle, вид показывает её в верхнем регистре).
	// После onClick читается само право: строка LIVETEST-UI с новым значением — свидетельство
	// для вердикта; нажатие, не изменившее право, видно как value ≠ want
	private void ClickRight(int id, VoxelTycoon.UI.Windows.Window window, string want, float elapsed)
	{
		int equals = want.IndexOf('=');
		string right = want.Substring(0, equals);
		bool on = want.Substring(equals + 1) == "on";
		string caption = VoxelTycoonMP.Ui.MpStrings.Get(RightLabel(right)).ToUpperInvariant() + ":";
		var views = window.GetComponentsInChildren<VoxelTycoon.UI.Controls.Views.RichViewButtonView>(true);
		Button button = null;
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		for (int i = 0; i < transforms.Length && button == null; i++)
		{
			if (transforms[i].name == "PermissionItem_" + right)
			{
				button = transforms[i].GetComponent<Button>();
			}
		}
		for (int i = 0; i < views.Length && button == null; i++)
		{
			Text label = views[i] != null ? views[i].transform.Find("Text")?.GetComponent<Text>() : null;
			if (label != null && label.text.StartsWith(caption, StringComparison.Ordinal))
			{
				button = views[i].GetComponent<Button>();
			}
		}
		int clicked = 0;
		if (button != null)
		{
			button.onClick.Invoke();
			clicked = 1;
		}
		bool? value = ReadRight(right);
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=PlayersWindow rights={right} "
			+ $"value={(value == true ? 1 : 0)} want={(on ? 1 : 0)} clicked={clicked}");
	}

	// Ключ права в сценарии → строка подписи тумблера (MpStrings); null — такого права нет
	private static string RightLabel(string right)
	{
		switch (right)
		{
			case "buildings":
				return "mp_perm_buildings";
			case "tracks":
				return "mp_perm_tracks";
			case "demolish":
				return "mp_perm_demolish";
			case "vehicles":
				return "mp_perm_vehicles";
			case "terrain":
				return "mp_perm_terrain";
			case "electrification":
				return "mp_perm_electrification";
			case "research":
				return "mp_perm_research";
			case "region_license":
				return "mp_perm_region_license";
			case "finance":
				return "mp_perm_finance";
		}
		return null;
	}

	// Текущее право хоста — истина набора, который уходит гостям; null — неизвестный ключ
	private static bool? ReadRight(string right)
	{
		switch (right)
		{
			case "buildings":
				return Permissions.Buildings;
			case "tracks":
				return Permissions.Tracks;
			case "demolish":
				return Permissions.Demolish;
			case "vehicles":
				return Permissions.Vehicles;
			case "terrain":
				return Permissions.Terrain;
			case "electrification":
				return Permissions.Electrification;
			case "research":
				return Permissions.Research;
			case "region_license":
				return Permissions.RegionLicense;
			case "finance":
				return Permissions.Finance;
		}
		return null;
	}

	// Уведомления игры до действия: отказ по правам обязан добавить новое — иначе игрок
	// отказа не видел
	private static int NotificationCount()
	{
		var manager = Manager<NotificationManager>.Current;
		return manager != null ? manager.GetAll().Count : 0;
	}

	// Показанный игроку текст отказа: уведомление игры, появившееся при действии и несущее
	// заголовок тостов мода (ModEntry.Notify показывает отказы под ним), пишется строкой
	// LIVETEST-UI — вердикт сверяет, что текст дошёл и в нём не осталось буквального {0}.
	// before — число уведомлений до действия: новых нет или все чужие — прочерк (note=-),
	// непрочитанное — unreadable
	private static void DescribeRefusal(int id, int before, float elapsed)
	{
		string note = "-";
		string title = "-";
		try
		{
			// ImmutableList<T> игры — структура: «?.» дал бы Nullable<T>, поэтому менеджер проверен явно
			var manager = Manager<NotificationManager>.Current;
			if (manager != null)
			{
				var all = manager.GetAll();
				string ownTitle = VoxelTycoonMP.Ui.MpStrings.Get("mp_notification_title");
				for (int i = all.Count - 1; i >= before; i--)
				{
					if (all[i].Title != ownTitle)
					{
						continue;
					}
					note = UiToken(all[i].Message);
					title = UiToken(all[i].Title);
					break;
				}
			}
		}
		catch (Exception ex)
		{
			// непрочитанное уведомление — тоже результат чтения: вердикт увидит note=unreadable
			MpLog.Error($"LIVETEST-SCRIPT: refusal note unreadable: {ex.Message}");
			note = "unreadable";
		}
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=Notification note={note} title={title}");
	}

	// Окно города (CityWindow.ShowUnique — тот же вход, что клик по городу; INGAME 5.2). Хост
	// выбирает город сам — первый с ратушей; гость берёт цель из строки хоста (from=city_window):
	// в копии мира номера городов те же. Открытие как у игрока, чтение отложено, как у остальных окон
	private bool ReadCityWindow(ScriptAction action, out string reason)
	{
		reason = "ok";
		City city = null;
		if (action.Guest)
		{
			city = FindCityFromHost(action, out reason);
			if (city == null)
			{
				return false;
			}
		}
		else
		{
			var cities = Manager<CityManager>.Current.Cities;
			for (int i = 0; i < cities.Count && city == null; i++)
			{
				if (cities[i] != null && cities[i].CityHall != null)
				{
					city = cities[i];
				}
			}
		}
		if (city == null)
		{
			reason = "city_not_found";
			return false;
		}
		var window = VoxelTycoon.Game.UI.CityWindow.ShowUnique(city);
		_actionTarget = "city:" + city.Id;
		_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "city", _actionTarget));
		reason = "opened";
		return true;
	}

	// Город гостя — по цели хоста «city:<id>» из строки его шага: своего выбора у гостя нет,
	// иначе стороны открыли бы разные города
	private City FindCityFromHost(ScriptAction action, out string reason)
	{
		reason = "ok";
		string target = action.From != null && _lastActionTargets.TryGetValue(action.From, out var remembered) ? remembered : null;
		if (string.IsNullOrEmpty(target) || !target.StartsWith("city:", StringComparison.Ordinal)
			|| !int.TryParse(target.Substring("city:".Length), out int cityId))
		{
			reason = "city_target_unknown";
			return null;
		}
		City city = Manager<CityManager>.Current.FindById(cityId);
		if (city == null)
		{
			reason = "city_not_found";
		}
		return city;
	}

	// Что видно в окне города, читается деревом объектов: население — строка «Population» в карточке
	// роста (её подпись — то же S.Population.ToUpper(), что игра пишет в узел Label; первая пара
	// «подпись → значение» в дереве — статус посёлка в заголовке вкладки, не население);
	// спрос — карточки вкладки спроса в порядке списка спроса города. Вместе с текстами в строку идут
	// сами величины мира: вердикт сравнивает числа, тексты доказывают, что игрок их видит
	private void DescribeCity(int id, VoxelTycoon.UI.Windows.Window window, string target, float elapsed)
	{
		City city = (window as VoxelTycoon.Game.UI.CityWindow)?.City;
		if (city == null)
		{
			MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=CityWindow target={target} name=- pop=-:- popModel=- demands=-");
			return;
		}
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		var demands = new List<string>();
		for (int i = 0; i < city.Demands.Count; i++)
		{
			var demand = city.Demands[i];
			DiagCityRead(city, demand);
			demands.Add(DescribeDemand(demand, FindCard(transforms, i)));
		}
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=CityWindow target={target} name={UiToken(city.Name)} "
			+ $"pop={PopulationText(transforms)} popModel={city.Population} demands={string.Join("|", demands)}");
	}

	private static void DiagCityRead(City city, CityDemand demand)
	{
		if (LiveTest.Active && demand?.Item != null)
		{
			MpLog.Info($"STATS-CITY-READ: city={city.Id} item={demand.Item.AssetId} Count={demand.Count} Supply={demand.Supply} utc={DateTime.UtcNow:HH:mm:ss.fff}");
		}
	}

	// i-я карточка спроса — родитель i-го «HeaderWrapper» в порядке иерархии: карточки создаются
	// по списку спроса города, тем же порядком
	private static UnityEngine.Transform FindCard(UnityEngine.Transform[] transforms, int index)
	{
		int seen = 0;
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name == "HeaderWrapper" && seen++ == index)
			{
				return transforms[i].parent;
			}
		}
		return null;
	}

	// Строка населения: «Value», у которого подпись (Label) совпадает с подписью населения игры
	// (S.Population.ToUpper() — узел Label игра заполняет именно этим текстом). Раньше здесь
	// Парсилась первая пара «Value рядом с Label» — а до карточки роста в дереве стоит заголовок
	// вкладки с парой Status/Label+Status/Value (статус посёлка, CityWindowOverviewTabHeader), и
	// в лог уходило pop=STATUS:CITY. Такой пары нет — прочерк
	private static string PopulationText(UnityEngine.Transform[] transforms)
	{
		string wantLabel = S.Population.ToUpper();
		for (int i = 0; i < transforms.Length; i++)
		{
			UnityEngine.Transform row = transforms[i].parent;
			if (transforms[i].name != "Value" || row == null || row.Find("Label") == null)
			{
				continue;
			}
			var label = row.Find("Label").GetComponent<Text>();
			var value = transforms[i].GetComponent<Text>();
			if (label != null && value != null && string.Equals(label.text, wantLabel, StringComparison.Ordinal))
			{
				return UiToken(label.text) + ":" + UiToken(value.text);
			}
		}
		return "-:-";
	}

	// Текст из дерева под root: узел с именем leaf, чей родитель назван parent (пути внутри карточки
	// игры меняются, имена узлов — устойчивее); без rich-text-тегов и пробелов; нет — прочерк
	private static string TreeText(UnityEngine.Transform root, string leaf, string parent)
	{
		if (root == null)
		{
			return "-";
		}
		var transforms = root.GetComponentsInChildren<UnityEngine.Transform>(true);
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name != leaf || transforms[i].parent == null || transforms[i].parent.name != parent)
			{
				continue;
			}
			var text = transforms[i].GetComponent<Text>();
			if (text != null)
			{
				return UiToken(Regex.Replace(text.text ?? "", "<[^>]*>", ""));
			}
		}
		return "-";
	}

	// Спрос одного товара в строку: величины мира (актив, уровень, цена, поставка, спрос, число —
	// инвариантной культурой) и то, что видно в карточке: название, цена, знак уровня (бейдж оценки
	// Grade/Text — числа уровня в карточке нет), потреблено, на складе
	private static string DescribeDemand(CityDemand demand, UnityEngine.Transform card)
	{
		if (demand == null || demand.Item == null)
		{
			return "-";
		}
		return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2:R}:{3}:{4}:{5}:{6}:{7}:{8}:{9}:{10}",
			demand.Item.AssetId, demand.Level, demand.Price, demand.Supply, demand.Demand, demand.Count,
			TreeText(card, "Name", "Mask"), TreeText(card, "Value", "Price"), TreeText(card, "Text", "Grade"),
			TreeText(card, "Value", "Consumed"), TreeText(card, "Value", "InStorage"));
	}

	// Окно игроков (PlayersWindow.Open — та же кнопка HUD): вкладка участников перечисляет
	// строки PlayerRow; читаются имена всех строк — по ним вердикт судит, что каждая сторона
	// видит в списке обоих (INGAME 2.1)
	// Сезонное окно Voxel Tycoon (XmasIntroWindow) модальное и перекрывает окно «Игроки»
	// в живых UI-прогонах на старых сейвах; закрываем его перед чтением интерфейса.
	private static void CloseXmasIntroIfOpen()
	{
		var windows = UnityEngine.Object.FindObjectsOfType<VoxelTycoon.UI.Windows.Window>();
		for (int i = 0; i < windows.Length; i++)
		{
			if (windows[i] != null && windows[i].GetType().Name == "XmasIntroWindow")
			{
				windows[i].Close();
			}
		}
	}

	// Подготовка живой проверки вкладки «История»: несколько игроков, 5 действий
	// в одной сессии вчера и +2 more. Добавляет события только в тестовый прогон.
	private static void SeedHistoryDemo()
	{
		try
		{
			var existing = Chronicle.Snapshot();
			for (int i = 0; i < existing.Count; i++)
			{
				if (existing[i].SessionId == "ui-demo")
				{
					return;
				}
			}
			int jumpX = 0;
			int jumpZ = 0;
			bool found = false;
			for (int i = existing.Count - 1; i >= 0; i--)
			{
				if (existing[i].X != int.MinValue && existing[i].Z != int.MinValue)
				{
					jumpX = existing[i].X;
					jumpZ = existing[i].Z;
					found = true;
					break;
				}
			}
			if (!found && UnityEngine.Camera.main != null)
			{
				var camera = UnityEngine.Camera.main.transform.position;
				jumpX = (int)camera.x;
				jumpZ = (int)camera.z;
			}
			DateTime yesterday = DateTime.Today.AddDays(-1);
			var demo = new (int ActorId, string Actor, Chronicle.Verb Action, string What, int Count, DateTime At)[]
			{
				(1, "SalamandraYT", Chronicle.Verb.Built, "Дом", 1, yesterday.AddHours(22).AddMinutes(10)),
				(1, "SalamandraYT", Chronicle.Verb.Electrified, "Дом", 2, yesterday.AddHours(22).AddMinutes(8)),
				(1, "SalamandraYT", Chronicle.Verb.Removed, "Дерево", 3, yesterday.AddHours(22).AddMinutes(7)),
				(1, "SalamandraYT", Chronicle.Verb.Terrain, "terrain", 1, yesterday.AddHours(22).AddMinutes(6)),
				(1, "SalamandraYT", Chronicle.Verb.Built, "Дорога", 3, yesterday.AddHours(22).AddMinutes(5)),
				(2, "x3 кто", Chronicle.Verb.Electrified, "Лампа", 2, DateTime.Today.AddHours(14).AddMinutes(39)),
			};
			const string session = "ui-demo";
			for (int i = 0; i < demo.Length; i++)
			{
				var d = demo[i];
				var ev = new Chronicle.Event
				{
					SessionId = session,
					EventId = i + 1,
					ActorPlayerId = d.ActorId,
					ActorName = d.Actor,
					ActorCompany = "Company " + d.Actor,
					ActorCompanyGuid = "",
					HostTimeUtcTicks = DateTime.SpecifyKind(d.At, DateTimeKind.Local).ToUniversalTime().Ticks,
					Action = d.Action,
					What = d.What,
					Count = d.Count,
					X = jumpX,
					Z = jumpZ,
					OpSeq = 9_000_000 + i,
					Partial = false,
				};
				Chronicle.Apply(MpJson.Serialize(ev));
			}
			MpLog.Info("LIVETEST-HISTORY demo seeded events=6");
		}
		catch (Exception ex)
		{
			MpLog.Error($"LiveTestScript.SeedHistoryDemo: {ex.Message}");
		}
	}

	private static UnityEngine.Vector3 HistoryCameraPosition()
	{
		return UnityEngine.Camera.main != null ? UnityEngine.Camera.main.transform.position : UnityEngine.Vector3.zero;
	}

	private static string HistoryVector(UnityEngine.Vector3 value)
	{
		return string.Format(CultureInfo.InvariantCulture, "{0:R},{1:R},{2:R}", value.x, value.y, value.z);
	}

	private bool OpenHistoryWindow(ScriptAction action, bool scheduleShow, out string reason)
	{
		CloseXmasIntroIfOpen();
		SeedHistoryDemo();
		VoxelTycoonMP.Ui.PlayersWindow.Open();
		var window = VoxelTycoon.UI.UIManager.Current.FindWindow<VoxelTycoonMP.Ui.PlayersWindow>();
		if (window == null)
		{
			reason = "players_window_missing";
			return false;
		}
		window.SelectedTab = CompanyRegistry.IsSeparate ? 5 : 3;
		if (scheduleShow)
		{
			_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "history_show", "?"));
		}
		reason = "opened";
		return true;
	}

	private void ClickHistoryShow(int id, VoxelTycoon.UI.Windows.Window window, float elapsed)
	{
		var before = HistoryCameraPosition();
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		int rows = 0;
		int buttons = 0;
		Button showButton = null;
		string firstRow = "-";
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name != "ChronicleEventRow")
			{
				continue;
			}
			rows++;
			var button = transforms[i].GetComponent<Button>();
			if (button == null)
			{
				continue;
			}
			buttons++;
			if (showButton == null)
			{
				showButton = button;
				var texts = transforms[i].GetComponentsInChildren<Text>(true);
				if (texts.Length > 0)
				{
					firstRow = UiToken(texts[0].text);
				}
			}
		}
		int clicked = 0;
		if (showButton != null)
		{
			showButton.onClick.Invoke();
			clicked = 1;
		}
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=PlayersWindow history_show rows={rows} "
			+ $"buttons={buttons} clicked={clicked} firstRow={firstRow} cameraBefore={HistoryVector(before)}");
		if (clicked > 0)
		{
			_uiReads.Add((id, elapsed + 1.5f, window, "history_after", HistoryVector(before)));
		}
		else if (window != null)
		{
			window.Close();
		}
	}

	private void LogHistoryAfter(int id, VoxelTycoon.UI.Windows.Window window, string beforeText, float elapsed)
	{
		var after = HistoryCameraPosition();
		var before = UnityEngine.Vector3.zero;
		var parts = beforeText.Split(',');
		if (parts.Length == 3
			&& float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float bx)
			&& float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float by)
			&& float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float bz))
		{
			before = new UnityEngine.Vector3(bx, by, bz);
		}
		bool moved = UnityEngine.Vector3.Distance(before, after) > 0.5f;
		bool open = window != null && window.IsVisible;
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=PlayersWindow history_show_after clicked=1 "
			+ $"windowOpen={(open ? 1 : 0)} cameraMoved={(moved ? 1 : 0)} cameraBefore={beforeText} cameraAfter={HistoryVector(after)}");
	}

	private bool ReadPlayersWindow(ScriptAction action, out string reason)
	{
		CloseXmasIntroIfOpen();
		VoxelTycoonMP.Ui.PlayersWindow.Open();
		var window = VoxelTycoon.UI.UIManager.Current.FindWindow<VoxelTycoonMP.Ui.PlayersWindow>();
		if (window == null)
		{
			reason = "players_window_missing";
			return false;
		}
		_uiReads.Add((action.Index, _gameAtSeconds + UiReadDelaySeconds, window, "players", "?"));
		reason = "opened";
		return true;
	}

	private void DescribePlayers(int id, VoxelTycoon.UI.Windows.Window window, float elapsed)
	{
		var names = new List<string>();
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name == "PlayerRow")
			{
				// строка участника: имя — первый её текст (за ним статус и пинг), кроме буквы на месте
				// аватара: без картинки Steam она стоит раньше имени («L» вместо «LT-Host»)
				var texts = transforms[i].GetComponentsInChildren<Text>();
				var name = Array.Find(texts, text => text.transform.parent.name != "Avatar");
				if (name != null)
				{
					names.Add(UiToken(name.text));
				}
			}
		}
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=PlayersWindow players={string.Join("|", names)}");
	}

	private void FlushUiReads(float elapsed)
	{
		for (int i = 0; i < _uiReads.Count; i++)
		{
			if (_uiReads[i].DueAt > elapsed)
			{
				continue;
			}
			var read = _uiReads[i];
			_uiReads.RemoveAt(i);
			// чтение до закрытия: исключение уходит в Tick (строки LIVETEST-UI не будет — вердикт
			// назовёт это отказом шага), окно в любом случае не висит до конца прогона
			try
			{
				if (read.What == "badges")
				{
					DescribeBadges(read.Id, read.Window, read.Target, elapsed);
				}
				else if (read.What == "players")
				{
					DescribePlayers(read.Id, read.Window, elapsed);
				}
				else if (read.What == "rights")
				{
					ClickRight(read.Id, read.Window, read.Target, elapsed);
				}
				else if (read.What == "city")
				{
					DescribeCity(read.Id, read.Window, read.Target, elapsed);
				}
				else if (read.What == "history_show")
				{
					ClickHistoryShow(read.Id, read.Window, elapsed);
				}
				else if (read.What == "history_after")
				{
					LogHistoryAfter(read.Id, read.Window, read.Target, elapsed);
				}
				else
				{
					DescribeChat(read.Id, read.Window, elapsed);
				}
			}
			finally
			{
				if (read.What != "history_show")
				{
					if (read.Window != null)
					{
						read.Window.Close();
					}
				}
			}
			i--;
		}
	}

	// Что видит игрок в шапке окна: бейджи мода — GameObject с именем VTMP_AuthorBadge /
	// VTMP_OwnerBadge и текстом Label; скрытие — CanvasGroup.alpha=0 и LayoutElement.ignoreLayout
	// (BadgeCommon.SetBadgeVisible). В строку идут текст без rich-text-тегов и признак видимости
	private void DescribeBadges(int id, VoxelTycoon.UI.Windows.Window window, string target, float elapsed)
	{
		string author = DescribeBadge(window, "VTMP_AuthorBadge", out int authorVisible);
		string owner = DescribeBadge(window, "VTMP_OwnerBadge", out int ownerVisible);
		string title = (window as VoxelTycoon.UI.Windows.RichWindow)?.Title;
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window={window.GetType().Name} target={target} "
			+ $"author={author} authorVisible={authorVisible} owner={owner} ownerVisible={ownerVisible} title={UiToken(title)}");
	}

	// Бейдж окна по имени его GameObject: текст Label без тегов, видимость — в out. none —
	// бейджа в окне нет вовсе (сеть была неактивна, когда окно создалось), no_label — объект
	// есть, текста под ним нет
	private static string DescribeBadge(VoxelTycoon.UI.Windows.Window window, string badgeName, out int visible)
	{
		visible = 0;
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name != badgeName)
			{
				continue;
			}
			var label = transforms[i].Find("Label");
			var text = label != null ? label.GetComponent<Text>() : null;
			if (text == null)
			{
				return "no_label";
			}
			var group = transforms[i].GetComponent<UnityEngine.CanvasGroup>();
			var layout = transforms[i].GetComponent<LayoutElement>();
			bool hiddenByLayout = layout != null && layout.ignoreLayout;
			bool hiddenByGroup = group == null || group.alpha < 0.99f;
			visible = text.isActiveAndEnabled && text.gameObject.activeInHierarchy && !hiddenByLayout && !hiddenByGroup ? 1 : 0;
			return UiToken(Regex.Replace(text.text ?? "", "<[^>]*>", ""));
		}
		return "none";
	}

	// Лента чата так, как она отрисована: под ChatLogScroll.content лежат ChatLine с текстами
	// «время, автор:, текст» (системная строка — один текст). Время у каждой стороны своё (момент
	// появления строки), поэтому в токен идут автор и текст: «автор:текст|…»
	private void DescribeChat(int id, VoxelTycoon.UI.Windows.Window window, float elapsed)
	{
		var root = FindNamedChild(window, "ChatLogScroll");
		var scroll = root != null ? root.GetComponent<ScrollRect>() : null;
		var content = scroll != null ? scroll.content : (root ?? FindNamedChild(window, "ChatLog"));
		var parts = new List<string>();
		if (content != null)
		{
			for (int i = 0; i < content.childCount; i++)
			{
				parts.Add(DescribeChatLine(content.GetChild(i)));
			}
		}
		MpLog.Info($"LIVETEST-UI t={elapsed:0} trigger={id} window=ChatWindow lines={parts.Count} chat={string.Join("|", parts)}");
	}

	private static UnityEngine.Transform FindNamedChild(VoxelTycoon.UI.Windows.Window window, string childName)
	{
		var transforms = window.GetComponentsInChildren<UnityEngine.Transform>(true);
		for (int i = 0; i < transforms.Length; i++)
		{
			if (transforms[i].name == childName)
			{
				return transforms[i];
			}
		}
		return null;
	}

	// Автор — текст «ник:» (с двоеточием), текст — следующий за ним; четвёртый текст — пометка
	// «слишком часто» у отклонённой строки — в токен не входит
	private static string DescribeChatLine(UnityEngine.Transform line)
	{
		var texts = line.GetComponentsInChildren<Text>();
		if (texts.Length >= 3)
		{
			return UiToken(texts[1].text + texts[2].text);
		}
		if (texts.Length == 1)
		{
			return "sys:" + UiToken(texts[0].text);
		}
		return "-";
	}

	// Токен строки журнала: значение без пробелов (пробел — разделитель полей); пустое — прочерк
	private static string UiToken(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "-";
		}
		return Regex.Replace(text, @"\s", "_");
	}


	// Актив и клетка начала линии из цели действия «building:<assetId>@x,y,z»
	private static bool TryTargetPosition(string target, out int assetId, out Xyz position)
	{
		assetId = 0;
		position = default;
		if (string.IsNullOrEmpty(target) || !target.StartsWith("building:", StringComparison.Ordinal))
		{
			return false;
		}
		string key = target.Substring("building:".Length);
		int at = key.IndexOf('@');
		string[] coords = at > 0 ? key.Substring(at + 1).Split(',') : Array.Empty<string>();
		if (coords.Length != 3 || !int.TryParse(key.Substring(0, at), out assetId)
			|| !int.TryParse(coords[0], out int x) || !int.TryParse(coords[1], out int y)
			|| !int.TryParse(coords[2], out int z))
		{
			return false;
		}
		position = new Xyz(x, y, z);
		return true;
	}

	// Пробы второго и третьего куска линии пути (probe2=, probe3=): цель действия — первый кусок,
	// а «батч дошёл целиком» доказывают все три. Линия всегда вдоль X, куски через клетку —
	// гость считает ключи из цели хоста тем же правилом, что хост из своих позиций.
	// null — действие не линия
	private string LineTailProbes(string trigger, string target)
	{
		if (!int.TryParse(trigger, out int actionId) || !_hostActionKinds.TryGetValue(actionId, out string kind)
			|| !IsTrackLineKind(kind) || !TryTargetPosition(target, out int assetId, out Xyz first))
		{
			return null;
		}
		return "probe2=" + ProbeBuilding($"{assetId}@{first.X + 1},{first.Y},{first.Z}")
			+ " probe3=" + ProbeBuilding($"{assetId}@{first.X + 2},{first.Y},{first.Z}");
	}

	// Диагностический снимок клеток линии: что зарегистрировано в каждой клетке коридора
	// по словарю мира — тот же источник, по которому клиент ищет куски под сегментом хоста
	// (FindStackedTracks), а не опорные клетки BuildingManager. Пишутся только занятые клетки:
	// коридор x0-1..x0+length, z0-1..z0+ширина куска, три высоты. По строкам видно, что стояло в клетках
	// линии до постройки хоста, что осталось после и что видит гость в снимках доставки
	private static void DumpLineCells(string side, string reason, Xyz first, int width)
	{
		for (int x = first.X - 1; x <= first.X + TrackLineLength; x++)
		{
			for (int z = first.Z - 1; z <= first.Z + width; z++)
			{
				for (int y = first.Y - 1; y <= first.Y + 1; y++)
				{
					string described = DescribeCellBuildings(new Xyz(x, y, z));
					if (described != null)
					{
						MpLog.Info($"LIVETEST-CELLS {side} {reason} @{x},{y},{z}: {described}");
					}
				}
			}
		}
	}

	// Содержимое клетки по словарю мира: здание либо список; null — клетка пуста
	private static string DescribeCellBuildings(Xyz cell)
	{
		object atCell = Manager<WorldManager>.Current.GetBuildings(cell);
		if (atCell == null)
		{
			return null;
		}
		var parts = new List<string>();
		if (atCell is Building single)
		{
			parts.Add(DescribeCellBuilding(single));
		}
		else if (atCell is List<Building> list)
		{
			for (int i = 0; i < list.Count; i++)
			{
				parts.Add(DescribeCellBuilding(list[i]));
			}
		}
		return parts.Count == 0 ? null : string.Join(" || ", parts);
	}

	// Одно здание клетки: тип, актив, id, опорная клетка, размер, поворот, встроенность, родитель
	private static string DescribeCellBuilding(Building building)
	{
		if (building == null)
		{
			return "null";
		}
		Xyz position = building.Position;
		Xyz size = building.GetSize(building.Rotation);
		string trackType = building is Road road ? road.Type.ToString()
			: building is Rail rail ? rail.Type.ToString() : "";
		Building parent = building.Parent;
		return $"{building.GetType().Name}#{building.AssetId} id={building.Id} pos={position.X},{position.Y},{position.Z}"
			+ $" size={size.X},{size.Y},{size.Z} rot={(int)building.Rotation} {trackType}"
			+ $" built={building.IsBuilt} destroyed={building.IsDestroyed}"
			+ (parent != null ? $" parent={parent.GetType().Name}#{parent.AssetId}" : " parent=none");
	}

	// Постройка пути сценарием (build_road/build_rail): те же публичные пути игры, что и у постройки
	// здания (TrackManager.Take → Place → Company → Build), прямой записи полей нет. Порядок повторяет
	// тул путей: сначала призраки и цена, только потом настоящие постройки. Подтверждение — тот же кадр,
	// что Finish после настоящего инструмента (ReportPlayerBuild: автор, журнал, летопись, рассылка).
	// Минимальная линия — 3 куска: одиночный кусок не отличал бы «доставлен весь батч» от «доставлен
	// один кусок», а батч — штатная форма TrackBuildConfirmed
	private bool BuildTrack(ScriptAction action, Company actor, TrackKind kind, out string reason)
	{
		reason = "ok";
		if (!ResolveTrackAsset(action, kind, out int assetId, out BuildingRotation rotation, out Xyz pieceSize))
		{
			reason = "track_asset_unknown";
			return false;
		}
		if (!ResolveTrackLine(action, pieceSize, out List<Xyz> positions))
		{
			reason = "no_free_line";
			return false;
		}
		DumpLineCells("host", "before " + action.Kind, positions[0], pieceSize.Z);
		var ghosts = new List<Track>(positions.Count);
		string step = "take";
		double price = 0.0;
		try
		{
			string failure = null;
			for (int i = 0; i < positions.Count; i++)
			{
				step = "take";
				var ghost = TakeTrackSegment(kind, assetId, rotation);
				if (ghost == null)
				{
					reason = "track_asset_unknown";
					failure = "take";
					break;
				}
				step = "place";
				ghost.Place(positions[i], true);
				ghost.Company = actor;
				price += ghost.Price;
				ghosts.Add(ghost);
			}
			if (failure == null && !actor.HasEnoughMoney(price))
			{
				reason = "not_enough_money";
				failure = "money";
			}
			if (failure == null)
			{
				step = "build";
				foreach (var ghost in ghosts)
				{
					ghost.Build(ghost.Position, null);
					if (!ghost.IsBuilt)
					{
						reason = "not_built";
						failure = "build";
						break;
					}
				}
			}
			if (failure != null)
			{
				// ни один кусок не дошёл до журнала и рассылки — местная сборка обязана уйти
				// целиком: полу built кусок хоста без журнала рассинхронизировал бы стороны
				RemoveTrackGhosts(ghosts);
				return false;
			}
			if (!actor.HasInfiniteMoney)
			{
				actor.AddMoney(0.0 - price, BudgetItem.Buildings);
			}
			var first = ghosts[0];
			_actionTarget = $"building:{first.AssetId}@{first.Position.X},{first.Position.Y},{first.Position.Z}";
			TrackBuildSync.ReportPlayerBuild(kind, ghosts);
			DumpLineCells("host", "after " + action.Kind, positions[0], pieceSize.Z);
			return true;
		}
		catch (Exception ex)
		{
			reason = $"track_build_failed:{step}";
			MpLog.Error($"LIVETEST-SCRIPT: track build failed at {step}: {ex.Message}");
			RemoveTrackGhosts(ghosts);
			return false;
		}
	}

	// Местный откат неподтверждённых кусков: ни один не записан в журнал и не разослан, поэтому всё
	// созданное уходит обратно тем же путём, что появилось (Remove не built куска кладёт его в пул,
	// built — сносит). Снос идёт под SuppressSend, как откат в MutationJournal: снесённый кусок
	// другой стороне неизвестен, и эхо-снос был бы удалением несуществующего
	private static void RemoveTrackGhosts(List<Track> ghosts)
	{
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		int failed = 0;
		try
		{
			for (int i = 0; i < ghosts.Count; i++)
			{
				try
				{
					if (!ghosts[i].IsDestroyed)
					{
						ghosts[i].Remove(true);
					}
				}
				catch (Exception rollbackError)
				{
					// провал откатки — не молчаливый лог: кусок остался в мире хоста без журнала,
					// считаем его и сообщаем полным итогом после цикла
					failed++;
					MpLog.Error($"LiveTestScript.BuildTrack: rollback of piece {ghosts[i].Position} failed: {rollbackError.Message}");
				}
			}
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
		if (failed > 0)
		{
			MpLog.Error($"LIVETEST-SCRIPT: track rollback incomplete — {failed}/{ghosts.Count} piece(s) left in the host world");
		}
	}
	private static Track TakeTrackSegment(TrackKind kind, int assetId, BuildingRotation rotation)
	{
		return kind == TrackKind.Road
			? LazyManager<RoadManager>.Current.Take(assetId, rotation, RoadType.Straight, false)
			: LazyManager<RailManager>.Current.Take(assetId, rotation, RailType.Straight, false);
	}

	private bool ArmVehicleFault(bool taint, out string reason)
	{
		reason = "ok";
		ModEntry.AfterVehicleCreated = () =>
		{
			ModEntry.AfterVehicleCreated = null;
			if (taint)
			{
				MutationJournal.NoteUncovered("test-injected");
			}
			throw new InvalidOperationException(
				taint ? "livetest: injected incomplete rollback" : "livetest: injected after CreateVehicle");
		};
		MpLog.Info($"LIVETEST-FAULT: armed after-vehicle hook taint={taint}");
		return true;
	}

	// Гость покупает через реальный VehiclePurchaseIntent (draft → CaptureVehicle → хост
	// TryPurchaseVehicleForClient); черновик живёт только на клиенте и снимается в finally.
	private bool BuyVehicleAsGuest(ScriptAction action, Company actor, out string reason)
	{
		reason = "ok";
		if (actor == null)
		{
			reason = "no_company";
			return false;
		}
		// в раздельном режиме первое депо мира — чужое: хост обязан отказать, покупка идёт в своём
		VehicleDepot depot = CompanyRegistry.IsSeparate ? FirstOwned<VehicleDepot>(actor, null) : ServingDepot(action, null);
		if (depot == null)
		{
			reason = "depot_not_found";
			return false;
		}
		var recipe = PickRecipe(depot, action.RecipeId);
		if (recipe == null)
		{
			reason = "no_recipe_for_depot";
			return false;
		}
		Vehicle draft = null;
		try
		{
			draft = depot.CreateVehicle();
			draft.Company = actor;
			string livery = LazyManager<VehicleRecipeLiveryManager>.Current.GetSelectedLiveryName(recipe);
			if (string.IsNullOrEmpty(livery)) livery = "default";
			var item = draft.Consist.Add(recipe, livery, null);
			if (recipe.Sections != null) FillRecipeUnits(item, recipe, livery);
			if (draft.Units.Count == 0)
			{
				reason = "consist_empty";
				return false;
			}
			var dto = VehicleSync.CaptureVehicle(draft);
			if (dto == null)
			{
				reason = "capture_failed";
				return false;
			}
			var intent = new NetMessage
			{
				Type = MsgType.VehiclePurchaseIntent,
				DepotRef = BuildCapture.RefOf(depot),
				Vehicle = dto
			};
			if (!SessionController.CanSubmitCommands)
			{
				reason = "cannot_submit";
				return false;
			}
			ModEntry.Net.SendToHost(MpJson.Serialize(intent));
			_actionTarget = "vehicle:intent";
			return true;
		}
		catch (Exception ex)
		{
			reason = "buy_failed";
			MpLog.Error($"LIVETEST-SCRIPT: guest buy failed: {ex.Message}");
			return false;
		}
		finally
		{
			try
			{
				draft?.Remove();
			}
			catch (Exception rollbackError)
			{
				MpLog.Error($"LiveTestScript.BuyVehicleAsGuest draft cleanup failed: {rollbackError.Message}");
			}
		}
	}

	// Покупка машины через игру: VehicleDepot.CreateVehicle + состав из рецепта игры + AddVehicle,
	// затем списание как в BuyVehicleWindow.DoPrimaryAction. Игра не даёт публичного «купить без UI»:
	// окно покупки делает ровно эти три шага и закрытие окна (Cleanup удаляет машину без покупки).
	// wantType задан видом действия: buy_train → Train (депо подбирается по типу обслуживаемых
	// машин и поезд попадает на ЖД-депо), buy_vehicle → null (историческая семантика: что депо
	// обслуживает, то и покупается; в мире imkizygiv45 построенных дорожных депо нет вовсе —
	// прогон 02.12 показал depot_not_found на строгой привязке к Car)
	private bool BuyVehicle(ScriptAction action, Company actor, VehicleType? wantType, out string reason)
	{
		reason = "ok";
		if (actor == null)
		{
			reason = "no_company";
			return false;
		}
		VehicleDepot depot = ServingDepot(action, wantType);
		if (depot == null)
		{
			reason = "depot_not_found";
			return false;
		}
		var recipe = PickRecipe(depot, action.RecipeId);
		if (recipe == null)
		{
			reason = "no_recipe_for_depot";
			return false;
		}
		Vehicle vehicle = null;
		try
		{
			vehicle = depot.CreateVehicle();
			vehicle.Company = actor;
			// Consist.Add создаёт только пустой инстанс рецепта — юниты игра наполняет секциями
			// следом (VehicleEditorWindow.AddUnitsToVehicle). Прежде драйвер останавливался на
			// пустом инстансе («consist_empty») и оставлял безюнитную машину в мире хоста
			string livery = LazyManager<VehicleRecipeLiveryManager>.Current.GetSelectedLiveryName(recipe);
			if (string.IsNullOrEmpty(livery))
			{
				livery = "default";
			}
			var consistItem = vehicle.Consist.Add(recipe, livery, null);
			if (recipe.Sections != null)
			{
				FillRecipeUnits(consistItem, recipe, livery);
			}
			if (vehicle.Units.Count == 0)
			{
				vehicle.Remove();
				reason = "consist_empty";
				return false;
			}
			double price = vehicle.GetPrice(false);
			if (!actor.HasEnoughMoney(price))
			{
				reason = "not_enough_money";
				return false;
			}
			depot.AddVehicle(vehicle, false, false);
			// Bought-событие поднимает мод (VehicleSync): у игры оно internal и из сборки мода
			// недоступно, а без него захват покупки машины (OnVehicleListChanged → Bought) не сработает
			VehicleSync.RaiseBoughtEvent(vehicle);
			if (price != 0.0 && !actor.HasInfiniteMoney)
			{
				actor.AddMoney(0.0 - price, BudgetItem.Vehicles);
			}
			_lastPurchasedVehicle = vehicle;
			_actionTarget = $"vehicle:{vehicle.Id}";
			return true;
		}
		catch (Exception ex)
		{
			reason = "buy_failed";
			MpLog.Error($"LIVETEST-SCRIPT: buy failed: {ex.Message}");
			try
			{
				if (vehicle != null)
				{
					vehicle.Remove();
				}
			}
			catch (Exception rollbackError)
			{
				MpLog.Swallowed("LiveTestScript.BuyVehicle: rollback", rollbackError);
			}
			return false;
		}
	}

	// Продажа машины хостом: тот же путь, что кнопка «Продать» в окне депо — depot.SellVehicle
	// (патч VehicleDepot_SellVehicle_Patch на хосте пропускает игру и держит ScopedCompany
	// владельца машины). Игра делает всё сама: RemoveVehicle (патч рассылает вывод из депо),
	// AddMoney владельцу, vehicle.Remove (VehicleSync разносит удаление). Продаём машину
	// последней покупки (from=buy_train), не задействованную в маршруте: снос не задевает
	// проверенную цепочку assign_route/add_train_stops
	private bool SellVehicleAction(ScriptAction action, out string reason)
	{
		reason = "ok";
		if (!TrySellTarget(action, out Vehicle vehicle, out VehicleDepot depot, out reason))
		{
			return false;
		}
		_actionTarget = $"vehicle:{vehicle.Id}";
		try
		{
			depot.SellVehicle(vehicle);
		}
		catch (Exception ex)
		{
			reason = "sell_failed";
			MpLog.Error($"LIVETEST-SCRIPT: host sell failed: {ex.Message}");
			return false;
		}
		if (DepotOwning(vehicle) == null)
		{
			// игра вывела машину из депо и утилизировала её: RemoveVehicle известил о выводе,
			// vehicle.Remove разносит удаление
			MpLog.Info($"LIVETEST-SCRIPT: sold vehicle={vehicle.Id} at depot={depot.Position}");
			return true;
		}
		reason = "sell_not_applied";
		return false;
	}

	// Продажа машины гостем — отдельная проверка запрета, а не попытка действия: sell-интента
	// в протоколе нет, а локальная продажа убрала бы машину только из мира гостя (деньги
	// перезатёр бы MoneySync, машину — ничто). Патч VehicleDepot_SellVehicle_Patch обязан
	// блокировать путь игры на клиенте. Драйвер честно зовёт depot.SellVehicle и смотрит,
	// что стало с машиной: осталась в депо — видимый отказ blocked_host_only (так и должно
	// быть); исчезла — запрет сломан и миры разошлись (ok=1, вердикт это ловит)
	private bool SellVehicleAsGuest(ScriptAction action, out string reason)
	{
		reason = "ok";
		if (!TrySellTarget(action, out Vehicle vehicle, out VehicleDepot depot, out reason))
		{
			return false;
		}
		// Цель ставится до вызова продажи: при отказе снимок trigger=<id> обязан нести пробу
		// машины — по found=1 вердикт доказывает, что блокировка не изменила мир гостя
		_actionTarget = $"vehicle:{vehicle.Id}";
		try
		{
			depot.SellVehicle(vehicle);
		}
		catch (Exception ex)
		{
			reason = "sell_failed";
			MpLog.Error($"LIVETEST-SCRIPT: guest sell call failed: {ex.Message}");
			return false;
		}
		if (DepotOwning(vehicle) != null)
		{
			// вызов клиента блокирован патчем, машина стоит в депо — как и требует запрет:
			// sell-интента в протоколе нет, мир гостя не изменён
			reason = "blocked_host_only";
			return false;
		}
		// запрет сломался и гость реально продал машину — вердикт назовёт это отдельно
		return true;
	}

	// Общий предлог продажи: цель-машина и депо, где она стоит; ненайденное называется
	// ключом причины, а не молчанием
	private bool TrySellTarget(ScriptAction action, out Vehicle vehicle, out VehicleDepot depot, out string reason)
	{
		vehicle = SellTargetVehicle(action, out reason);
		if (vehicle == null)
		{
			depot = null;
			return false;
		}
		depot = DepotOwning(vehicle);
		if (depot == null)
		{
			reason = "sell_vehicle_not_in_depot";
			return false;
		}
		return true;
	}

	// Цель продажи: машина последнего действия-покупки	// Цель продажи: машина последнего действия-покупки нужного вида (from=buy_train /
	// from=buy_vehicle). На госте этот словарь уже наполнен строками хоста (NoteHostAction),
	// на хосте — его собственными подтверждёнными шагами
	private Vehicle SellTargetVehicle(ScriptAction action, out string reason)
	{
		reason = "ok";
		string target = action.From != null && _lastActionTargets.TryGetValue(action.From, out var remembered) ? remembered : null;
		if (string.IsNullOrEmpty(target) || !target.StartsWith("vehicle:", StringComparison.Ordinal))
		{
			reason = "sell_target_unknown";
			return null;
		}
		if (!int.TryParse(target.Substring("vehicle:".Length), out int vehicleId))
		{
			reason = "sell_target_unparsable";
			return null;
		}
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] != null && all[i].Id == vehicleId)
			{
				return all[i];
			}
		}
		reason = "sell_vehicle_not_found";
		return null;
	}

	// Депо, в котором машина стоит сейчас: перебор построенных депо по их списку машин
	private static VehicleDepot DepotOwning(Vehicle vehicle)
	{
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] is VehicleDepot depot && depot.IsBuilt && !depot.IsDestroyed
				&& depot.GetAllVehicles().Contains(vehicle))
			{
				return depot;
			}
		}
		return null;
	}

	// Депо для покупки: сначала то, которое построил сам драйвер, если оно обслуживает нужный тип
	// машин (постройка депо в сценарии — проверенная доставка, и покупка с него продолжает её цепочку),
	// иначе первое построенное депо мира этого типа. buy_train так попадает на ЖД-депо: поезд физически
	// живёт только у RailDepot, поэтому в мире с действующими поездами такое депо есть
	private VehicleDepot ServingDepot(ScriptAction action, VehicleType? wantType)
	{
		if (_lastDepotBuilding != null && _lastDepotBuilding.IsBuilt && !_lastDepotBuilding.IsDestroyed
			&& (wantType == null || _lastDepotBuilding.VehicleType == wantType))
		{
			return _lastDepotBuilding;
		}
		return FindDepot(action, wantType);
	}

	// Наполнение состава юнитами по образцу игры (VehicleEditorWindow.AddUnitsToVehicle): секция
	// добавляется один раз, её юниты клонируются section.Count раз, затем склад по умолчанию.
	// Отдельным методом: в BuyVehicle этот блок лёг бы слишком глубоко
	private static void FillRecipeUnits(VehicleRecipeInstance instance, VehicleRecipe recipe, string livery)
	{
		var sections = recipe.Sections;
		for (int s = 0; s < sections.Length; s++)
		{
			var section = sections[s];
			var sectionInstance = instance.Add(section);
			for (int j = 0; j < section.Count; j++)
			{
				var sectionUnits = section.Units;
				if (sectionUnits == null)
				{
					continue;
				}
				for (int u = 0; u < sectionUnits.Length; u++)
				{
					var unit = sectionInstance.Add(sectionUnits[u].Unit, VehicleUnit.CloneOptions.Storage);
					unit.Flipped = sectionUnits[u].Flipped;
					unit.TrySetLivery(livery);
					if (!unit.HasStorages())
					{
						continue;
					}
					try
					{
						// авто-склад по умолчанию — как в ApplyConsist у мода; Applying
						// гасит повторную рассылку склада, покупку захватит Bought-событие
						StorageHelper_Set_Patch.Applying = true;
						StorageHelper.Set(unit, true, null);
					}
					catch (Exception storageEx)
					{
						MpLog.Swallowed("LiveTestScript.FillRecipeUnits: unit storage", storageEx);
					}
					finally
					{
						StorageHelper_Set_Patch.Applying = false;
					}
				}
			}
		}
	}

	// Назначение маршрута через игру: VehicleRouteManager.Create поднимает RouteCreated (мод рассылает
	// маршрут гостю) и привязывает машину к маршруту тем же способом, что редактор расписания игры.
	private bool AssignRoute(ScriptAction action, out string reason)
	{
		reason = "ok";
		var vehicle = _lastPurchasedVehicle;
		if (vehicle == null)
		{
			reason = "no_vehicle";
			return false;
		}
		try
		{
			var manager = LazyManager<VehicleRouteManager>.Current;
			var route = manager.Create(manager.GetSuggestedName(vehicle), vehicle);
			if (route == null)
			{
				reason = "route_not_created";
				return false;
			}
			_actionTarget = $"route:{route.Id}";
			return true;
		}
		catch (Exception ex)
		{
			reason = "route_failed";
			MpLog.Error($"LIVETEST-SCRIPT: route failed: {ex.Message}");
			return false;
		}
	}

	// Маршрут с остановками — путь игры из VehicleWindowScheduleTabAddStopUI: VehicleStationTask +
	// SetDestination(станция.Location, все платформы) + подзадачи Unload/Load (дефолт UI для грузовой
	// станции) + Schedule.AddTask. Игра правит задачи без события RouteChanged, поэтому хост-рассылку
	// делает сам мод тем же маршрутом, что и при добавлении остановки из UI (RouteEditSync.MarkDirty →
	// полный кадр маршрута). Цель-проба — машина: счёт tasks= в пробе показывает, применился ли
	// гостю непустой список задач (открытый баг «расписание поезда заканчивается пустым
	// расписанием» становится виден вердикту числом).
	private bool AddTrainStops(out string reason)
	{
		reason = "ok";
		var vehicle = PickRoutedTrain();
		if (vehicle == null)
		{
			reason = "no_routed_train";
			return false;
		}
		if (!TryStationPair(vehicle, out var first, out var second))
		{
			reason = "no_station_pair";
			return false;
		}
		try
		{
			AddStationTask(vehicle, first);
			AddStationTask(vehicle, second);
			RouteEditSync.MarkDirty(vehicle);
			_actionTarget = $"vehicle:{vehicle.Id}";
			return true;
		}
		catch (Exception ex)
		{
			reason = "station_route_failed";
			MpLog.Error($"LIVETEST-SCRIPT: station route failed: {ex.Message}");
			return false;
		}
	}

	// Детерминированный выбор машины с маршрутом (наименьший id среди поездов): сценарий обязан
	// вести себя одинаково от прогона к прогону, иначе дельты оракула несопоставимы
	private static Vehicle PickRoutedTrain()
	{
		Vehicle best = null;
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle == null || vehicle.Type != VehicleType.Train || vehicle.Route == null || vehicle.Schedule == null)
			{
				continue;
			}
			if (best == null || vehicle.Id < best.Id)
			{
				best = vehicle;
			}
		}
		return best;
	}

	// Две построенные станции типа машины: VehicleStation.Location публична, конструктор
	// VehicleStationDestination(location, null) — тот же, что поднимает игровой пикер (null = все платформы)
	private static bool TryStationPair(Vehicle vehicle, out VehicleStation first, out VehicleStation second)
	{
		first = null;
		second = null;
		var stations = LazyManager<BuildingManager>.Current.GetAll<VehicleStation>();
		for (int i = 0; i < stations.Count; i++)
		{
			var station = stations[i];
			if (station == null || !station.IsBuilt || station.VehicleType != vehicle.Type || station.Location == null)
			{
				continue;
			}
			if (first == null)
			{
				first = station;
			}
			else
			{
				second = station;
				return true;
			}
		}
		first = null;
		second = null;
		return false;
	}

	// Задача остановки: new VehicleStationTask → SetDestination(location) → для грузовой станции
	// Unload+Load как в UI (пассажирская — без подзадач) → Schedule.AddTask
	private static void AddStationTask(Vehicle vehicle, VehicleStation station)
	{
		var task = new VehicleStationTask(vehicle);
		task.SetDestination(new VehicleStationDestination(station.Location, null), notifyRoute: false);
		if (!station.IsSupportedRoutedItems)
		{
			task.AddSubTask(new UnloadTask(task), null);
			task.AddSubTask(new LoadTask(task), null);
		}
		vehicle.Schedule.AddTask(task, null);
	}

	// Снос через игру: Building.Remove — тот же публичный путь, что обработчик сноса игры
	// (BuildingRemoverHandler). Событие BuildingRemoved поднимает сам BuildingManager, поэтому снос
	// захватывается DemolitionSync.OnBuildingRemoved и рассылается гостю.
	private bool Demolish(ScriptAction action, out string reason)
	{
		reason = "ok";
		bool byPosition = action.Position.X != int.MinValue || action.DepotX != int.MinValue;
		Building target = null;
		if (byPosition)
		{
			Xyz wanted = action.Position.X != int.MinValue ? action.Position : new Xyz(action.DepotX, action.DepotY, action.DepotZ);
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building != null && building.IsBuilt && building.Position == wanted)
				{
					target = building;
					break;
				}
			}
			if (target == null)
			{
				reason = "target_not_found";
				return false;
			}
		}
		else
		{
			target = _lastBuiltBuilding;
			if (target == null || target.IsDestroyed || !target.IsBuilt)
			{
				reason = "no_last_built";
				return false;
			}
		}
		try
		{
			_actionTarget = $"building:{target.AssetId}@{target.Position.X},{target.Position.Y},{target.Position.Z}";
			target.Remove(true);
			if (target.IsBuilt)
			{
				reason = "still_built";
				return false;
			}
			_lastBuiltBuilding = null;
			return true;
		}
		catch (Exception ex)
		{
			reason = "demolish_failed";
			MpLog.Error($"LIVETEST-SCRIPT: demolish failed: {ex.Message}");
			return false;
		}
	}

	// Компания, от имени которой драйвер действует: у хоста — текущая компания мира; гость в
	// separate-режиме своей компании не имеет, поэтому заводит её сам один раз (деньги — стартовые,
	// как у новой компании игры) и делает текущей: иначе покупка машины невозможна вовсе.
	private Company ActorCompany()
	{
		var current = Company.Current;
		if (current != null)
		{
			return current;
		}
		if (_guestCompany != null)
		{
			return _guestCompany;
		}
		try
		{
			var manager = Manager<CompanyManager>.Current;
			var company = new Company { Id = manager.GenerateId() };
			manager.Register(company);
			manager.SetCurrentCompany(company);
			company.AddMoney(500000.0, BudgetItem.Buildings);
			_guestCompany = company;
			return company;
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: guest company creation failed: {ex.Message}");
			return null;
		}
	}

	// Рецепт постройки: указанный в строке, иначе настоящий завод — «обычное» здание (без требований
	// дорог, путей, труб и конвейеров, не депо/станция/штаб), чьё здание — Device: у него есть окно
	// (DeviceWindow) и бейдж автора; без завода — склад или лаборатория (окна тех же патчей
	// бейджа). Первым «обычным» рецептом большого мира оказалось украшение
	// (Decoration) — окна у него нет, и проверка «кто построил» по нему невозможна (прогон
	// 20261202-232006). Завода без требований в мире нет — берётся любое «обычное», как раньше
	private static bool ResolveRecipe(ScriptAction action, out BuildingRecipe recipe)
	{
		recipe = null;
		var manager = LazyManager<BuildingRecipeManager>.Current;
		if (action.AssetId != 0)
		{
			return manager.TryGet(action.AssetId, out recipe);
		}
		var all = manager.GetAll();
		BuildingRecipe anyOrdinary = null;
		for (int i = 0; i < all.Count; i++)
		{
			var candidate = all[i];
			if (!IsOrdinaryRecipe(candidate))
			{
				continue;
			}
			if (candidate.Building is Device || candidate.Building is Warehouse || candidate.Building is Lab)
			{
				recipe = candidate;
				return true;
			}
			anyOrdinary ??= candidate;
		}
		recipe = anyOrdinary;
		return recipe != null;
	}

	// «Обычный» рецепт: не скрытый, разблокирован, без требований дорог, путей, труб и конвейеров
	// и не депо/станция/штаб — такое здание можно поставить на свободной клетке
	private static bool IsOrdinaryRecipe(BuildingRecipe candidate)
	{
		if (candidate == null || candidate.Hidden || !candidate.IsUnlocked || candidate.Building == null)
		{
			return false;
		}
		if (candidate.Roads.Length != 0 || candidate.Rails.Length != 0 || candidate.Pipes.Length != 0
			|| candidate.Conveyors.Length != 0)
		{
			return false;
		}
		return !(candidate.Building is VehicleDepot || candidate.Building is VehicleStation || candidate.Building is Headquarters);
	}

	// Рецепт депо: указанный в строке (recipe=), иначе первый доступный рецепт, чьё здание — депо.
	// Скрытые и незаблокированные рецепты не берутся: мир с незакрытым исследованием не обязан
	// позволять постройку депо, и оракул увидит честный отказ depot_recipe_unknown
	private static bool ResolveDepotRecipe(ScriptAction action, out BuildingRecipe recipe)
	{
		recipe = null;
		var manager = LazyManager<BuildingRecipeManager>.Current;
		if (action.RecipeId != 0 && manager.TryGet(action.RecipeId, out var wanted) && wanted.Building is VehicleDepot)
		{
			recipe = wanted;
			return true;
		}
		var all = manager.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var candidate = all[i];
			if (candidate == null || candidate.Hidden || !candidate.IsUnlocked || !(candidate.Building is VehicleDepot)
				|| action.Name == "car" && candidate.Building is not VoxelTycoon.Tracks.Roads.RoadDepot)
			{
				continue;
			}
			recipe = candidate;
			return true;
		}
		return false;
	}

	// Asset пути для сценарной постройки: сначала уже построенный в мире прямой кусок того же
	// вида — его assetId гарантированно зарегистрирован в таблице активов менеджера, раз такой
	// кусок стоит. Иначе — первый разблокированный рецепт, чьё здание дорога или рельс. Поворот
	// в обоих случаях берётся вдоль X (TakeableAlongX), а не у найденного куска: тот может идти
	// вдоль Z. Проверка через GetAsset: Take незарегистрированного варианта инстанцирует null,
	// и постройка умирает на этом. pieceSize — футпринт куска в этом повороте
	private static bool ResolveTrackAsset(ScriptAction action, TrackKind kind, out int assetId,
		out BuildingRotation rotation, out Xyz pieceSize)
	{
		assetId = 0;
		rotation = BuildingRotation.Rotate0;
		pieceSize = default;
		if (action.AssetId != 0)
		{
			assetId = action.AssetId;
			return TakeableAlongX(kind, assetId, action.Rotation, out rotation, out pieceSize);
		}
		var all = LazyManager<BuildingManager>.Current.GetAll();
		bool found = false;
		int bestAsset = int.MaxValue;
		BuildingRotation bestRotation = BuildingRotation.Rotate0;
		for (int i = 0; i < all.Count; i++)
		{
			if (!(all[i] is Track track) || !track.IsBuilt || !IsStraightOfKind(track, kind))
			{
				continue;
			}
			if (!found || track.AssetId < bestAsset)
			{
				found = true;
				bestAsset = track.AssetId;
				bestRotation = track.Rotation;
			}
		}
		if (found && TakeableAlongX(kind, bestAsset, bestRotation, out rotation, out pieceSize))
		{
			assetId = bestAsset;
			return true;
		}
		var recipes = LazyManager<BuildingRecipeManager>.Current.GetAll();
		for (int i = 0; i < recipes.Count; i++)
		{
			var recipe = recipes[i];
			if (recipe == null || recipe.Hidden || !recipe.IsUnlocked || recipe.Building == null)
			{
				continue;
			}
			if ((kind == TrackKind.Road ? recipe.Building is Road : recipe.Building is Rail)
				&& TakeableAlongX(kind, recipe.Building.AssetId, action.Rotation, out rotation, out pieceSize))
			{
				assetId = recipe.Building.AssetId;
				return true;
			}
		}
		return false;
	}

	// Берёмость актива означает GetAsset != null. Поворот берётся тот, которым прямой кусок
	// идёт вдоль X — ось линии сценария: у прямого куска она та, где футпринт уже (одна клетка
	// вдоль движения, ширина поперёк: у дороги 3 — проезжая часть с тротуарами, у рельса 2).
	// Прогон 02.12 (20261202-215707): у дороги скопировался поворот 2 куска, идущего вдоль Z
	// (футпринт 3x1), и три куска «вдоль X» через клетку легли друг на друга — мир, который
	// инструмент не строит; гость сносил соседний кусок линии как stacked и собирал его заново
	// по кругу до конца прогона. rot= из строки — предпочтение, не приказ: сначала оно, затем
	// остальные повороты; честный отказ track_asset_unknown — после всех попыток. size —
	// футпринт куска в выбранном повороте
	private static bool TakeableAlongX(TrackKind kind, int assetId, BuildingRotation preferred,
		out BuildingRotation resolvedRotation, out Xyz size)
	{
		resolvedRotation = preferred;
		size = default;
		if (RunsAlongX(kind, assetId, preferred, out size))
		{
			return true;
		}
		for (int r = 0; r < 4; r++)
		{
			var candidate = (BuildingRotation)r;
			if (RunsAlongX(kind, assetId, candidate, out size))
			{
				resolvedRotation = candidate;
				return true;
			}
		}
		return false;
	}

	// Зарегистрированный поворот, у которого футпринт уже по X, чем по Z. Размер — тот же, каким
	// Take заведует экземпляр этого поворота: GetSize поворачивает размер актива
	private static bool RunsAlongX(TrackKind kind, int assetId, BuildingRotation rotation, out Xyz size)
	{
		size = default;
		if (!AssetAvailable(kind, assetId, rotation))
		{
			return false;
		}
		Building asset = kind == TrackKind.Road
			? LazyManager<RoadManager>.Current.GetAsset(assetId, rotation, RoadType.Straight, false)
			: LazyManager<RailManager>.Current.GetAsset(assetId, rotation, RailType.Straight, false);
		size = asset.GetSize(rotation);
		return size.X < size.Z;
	}

	private static bool AssetAvailable(TrackKind kind, int assetId, BuildingRotation rotation)
	{
		bool available = false;
		try
		{
			available = kind == TrackKind.Road
				? LazyManager<RoadManager>.Current.GetAsset(assetId, rotation, RoadType.Straight, false) != null
				: LazyManager<RailManager>.Current.GetAsset(assetId, rotation, RailType.Straight, false) != null;
		}
		catch (Exception ex)
		{
			// фабрика активов бросает на неизвестном assetId — обрабатываем как «не зарегистрирован»:
			// исход закрепляем «нет» и пишем причину — TakeableAsset переберёт остальные варианты
			available = false;
			MpLog.Swallowed($"LiveTestScript.AssetAvailable asset={assetId}: {ex.GetType().Name}", ex);
		}
		return available;
	}
	private static bool IsStraightOfKind(Track track, TrackKind kind)
	{
		return kind == TrackKind.Road
			? track is Road road && road.Type == RoadType.Straight
			: track is Rail rail && rail.Type == RailType.Straight;
	}

	// Прямая линия из трёх свободных клеток вдоль X: тот же кольцевой поиск, что у зданий, но
	// проверка всей линии — все клетки разблокированы, грунт на линии одной высоты, и
	// CanBuildHelper разрешает постройку в каждой. Если начало задано строкой сценария (x=, z=),
	// поиск не запускается: клетки только проверяются.
	// Линия обязана стоять вдали от уже построенных путей: инструмент игры (CanBuild(ghost) →
	// CanBuildOver) запрещает класть путь поверх пути и меняет торцевые куски на соединители (Cap), когда кусок
	// примыкает к чужому пути торцом. Хост без проверки инструмента построил линию поверх
	// городской дороги — гость чинил стеки по-своему (removing stacked Road, freeEnds=4), и
	// счётчики зданий сторон разъехались (найдено стендом late13): стенд строит только то,
	// что разрешил бы настоящий инструмент
	private static bool ResolveTrackLine(ScriptAction action, Xyz pieceSize, out List<Xyz> positions)
	{
		positions = null;
		var regionManager = Manager<RegionManager>.Current;
		var world = Manager<WorldManager>.Current;
		if (regionManager == null || world == null)
		{
			return false;
		}
		var trackCells = OccupiedTrackCells();
		const int length = TrackLineLength;
		if (action.Position.X != int.MinValue)
		{
			return TrackLineIfFree(regionManager, world, action.Position, length, pieceSize, trackCells, out positions);
		}
		Xz origin = FindSearchOrigin(regionManager);
		const int radius = 140;
		int examined = 0;
		for (int ring = 1; ring <= radius; ring++)
		{
			for (int dx = -ring; dx <= ring; dx++)
			{
				for (int dz = -ring; dz <= ring; dz++)
				{
					if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring)
					{
						continue;
					}
					int x = origin.X + dx;
					int z = origin.Z + dz;
					if (!regionManager.IsUnlocked(new Xz(x, z)) || !regionManager.IsUnlocked(new Xz(x + length - 1, z)))
					{
						continue;
					}
					examined++;
					int ground = world.GetHeight(new Xz(x, z));
					if (world.GetHeight(new Xz(x + 1, z)) != ground || world.GetHeight(new Xz(x + 2, z)) != ground)
					{
						continue;
					}
					if (TrackLineIfFree(regionManager, world, new Xyz(x, ground + 1, z), length, pieceSize, trackCells, out positions))
					{
						MpLog.Info($"LIVETEST-SCRIPT: track-line origin={origin.X},{origin.Z} radius={radius} examined={examined} found={x},{ground + 1},{z}");
						return true;
					}
				}
			}
		}
		MpLog.Info($"LIVETEST-SCRIPT: track-line origin={origin.X},{origin.Z} radius={radius} examined={examined} found=none");
		return false;
	}

	// Клетки с уже стоящим построенным путём: Xz — наземная линия не лезет под путь любой
	// высоты, потому что под ней насыпь/опоры и перестройщик всё равно возьмётся за стык
	private static HashSet<Xz> OccupiedTrackCells()
	{
		var cells = new HashSet<Xz>();
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] is Track track && track.IsBuilt && !track.IsDestroyed)
			{
				cells.Add(new Xz(track.Position.X, track.Position.Z));
			}
		}
		return cells;
	}

	// Проверка линии целиком и сборка клеток: высота начала либо задана (y= в строке), либо
	// берётся из грунта под каждой клеткой. Для заданного начала ровность не требуется — линия
	// на склоне останется набором прямых кусков на разных высотах, и применение на другой стороне
	// берёт высоты из DTO, то есть повторяет хоста. size — футпринт куска в его повороте
	// (Position — ближний угол футпринта: дорога 1x3, рельс 1x2), CanBuild и коридор
	// x0-1..x0+length, z0-1..z0+size.Z считаются по нему. Коридор обязан быть свободен от путей —
	// иначе vanilla перестройщик заменит торцевые куски линии
	// кусками-соединителями (Cap), и проба перестанет находить тот актив, который хост подтвердил
	private static bool TrackLineIfFree(RegionManager regionManager, WorldManager world, Xyz start,
		int length, Xyz size, HashSet<Xz> trackCells, out List<Xyz> positions)
	{
		positions = null;
		for (int x = start.X - 1; x <= start.X + length; x++)
		{
			for (int z = start.Z - 1; z <= start.Z + size.Z; z++)
			{
				if (trackCells.Contains(new Xz(x, z)))
				{
					return false;
				}
			}
		}
		for (int i = 0; i < length; i++)
		{
			int ground = world.GetHeight(new Xz(start.X + i, start.Z));
			int y = start.Y != int.MinValue ? start.Y : ground + 1;
			var cell = new Xyz(start.X + i, y, start.Z);
			if (!regionManager.IsUnlocked(new Xz(cell.X, cell.Z)) || !CanBuildHelper.CanBuild(cell, size))
			{
				return false;
			}
			positions ??= new List<Xyz>(length);
			positions.Add(cell);
		}
		return true;
	}
	// Позиция постройки, если строка сценария её не задала: поиск по правилам самой игры.
	// CanBuildHelper.CanBuild — та же проверка, что у инструмента постройки: разблокированный регион,
	// грунт ровно на высоте основания пятна, отсутствие воды и чужих построек внутри пятна.
	// Кольцевой поиск вокруг штаба не работал по двум причинам: в сейве без штаба он не имел опоры
	// вовсе, а высота бралась у опорного здания, поэтому рельеф и города он не учитывал и отказывал
	// там, где свободные клетки в мире есть.
	// Опора — штаб, иначе первое депо, иначе центр домашнего региона; обход — кольцами от опоры,
	// чтобы постройка попадала в играбельную область, а не на край карты. Радиус ограничен: дальний
	// поиск поднимал бы чанки рельефа по всему миру и для теста смысла не имел бы.
	private static Xyz ResolvePosition(Building ghost)
	{
		var invalid = new Xyz(int.MinValue, int.MinValue, int.MinValue);
		var regionManager = Manager<RegionManager>.Current;
		var world = Manager<WorldManager>.Current;
		if (regionManager == null || world == null)
		{
			return invalid;
		}
		Xz origin = FindSearchOrigin(regionManager);
		Xyz size = ghost.GetSize(ghost.Rotation);
		const int radius = 140;
		int examined = 0;
		int locked = 0;
		for (int ring = 1; ring <= radius; ring++)
		{
			for (int dx = -ring; dx <= ring; dx++)
			{
				for (int dz = -ring; dz <= ring; dz++)
				{
					if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring)
					{
						continue;
					}
					var xz = new Xz(origin.X + dx, origin.Z + dz);
					examined++;
					if (!regionManager.IsUnlocked(xz))
					{
						// вне разблокированных регионов игра строить не даёт: проверка бесплатная,
						// полный перебор пятна на этих клетках не нужен
						locked++;
						continue;
					}
					int ground = world.GetHeight(xz);
					if (!IsFlatFootprint(world, xz, size, ground))
					{
						continue;
					}
					var position = new Xyz(xz.X, ground + 1, xz.Z);
					if (CanBuildHelper.CanBuild(position, size))
					{
						MpLog.Info($"LIVETEST-SCRIPT: position-search origin={origin.X},{origin.Z} radius={radius} examined={examined} locked={locked} found={position.X},{position.Y},{position.Z}");
						return position;
					}
				}
			}
		}
		MpLog.Info($"LIVETEST-SCRIPT: position-search origin={origin.X},{origin.Z} radius={radius} examined={examined} locked={locked} found=none");
		return invalid;
	}

	// Быстрая прикидка ровности пятна по углам: полную проверку делает CanBuildHelper.CanBuild,
	// этот фильтр нужен, чтобы не вызывать её на каждом косом клочке рельефа
	private static bool IsFlatFootprint(WorldManager world, Xz xz, Xyz size, int ground)
	{
		int maxX = xz.X + Math.Max(size.X - 1, 0);
		int maxZ = xz.Z + Math.Max(size.Z - 1, 0);
		return world.GetHeight(new Xz(maxX, xz.Z)) == ground
			&& world.GetHeight(new Xz(xz.X, maxZ)) == ground
			&& world.GetHeight(new Xz(maxX, maxZ)) == ground;
	}

	// Точка, от которой начинается поиск: штаб компании, иначе первое построенное депо, иначе центр
	// домашнего региона. Последний вариант есть в любом мире, поэтому поиск работает и в сейве без штаба
	private static Xz FindSearchOrigin(RegionManager regionManager)
	{
		Building anchor = Company.Current?.Headquarters;
		anchor ??= FindDepot(new ScriptAction());
		if (anchor != null)
		{
			return new Xz(anchor.Position.X, anchor.Position.Z);
		}
		var home = regionManager.HomeRegion;
		if (home != null)
		{
			return home.Center;
		}
		return new Xz(0, 0);
	}

	// Первое построенное депо (с фильтром по типу обслуживаемых машин, если он задан)
	private static VehicleDepot FindDepot(ScriptAction action, VehicleType? wantType = null)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (!(buildings[i] is VehicleDepot depot) || !depot.IsBuilt)
			{
				continue;
			}
			if (wantType != null && depot.VehicleType != wantType)
			{
				continue;
			}
			if (action.DepotX == int.MinValue || (depot.Position.X == action.DepotX && depot.Position.Y == action.DepotY
				&& depot.Position.Z == action.DepotZ))
			{
				return depot;
			}
		}
		return null;
	}

	// Рецепт машины: указанный в строке (если депо его обслуживает), иначе первый доступный для этого депо.
	private static VehicleRecipe PickRecipe(VehicleDepot depot, int recipeId)
	{
		var manager = LazyManager<VehicleRecipeManager>.Current;
		if (recipeId != 0 && manager.TryGet(recipeId, out var wanted) && depot.CanServeVehicleRecipe(wanted))
		{
			return wanted;
		}
		var recipes = manager.GetAll();
		for (int i = 0; i < recipes.Count; i++)
		{
			var recipe = recipes[i];
			if (recipe != null && !recipe.Hidden && recipe.IsUnlocked && depot.CanServeVehicleRecipe(recipe))
			{
				return recipe;
			}
		}
		return null;
	}

	private static float ParseFloat(string value)
	{
		return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ? parsed : 0f;
	}

	private static int ParseInt(string value)
	{
		return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : int.MinValue;
	}
}

// Строка сценария живого прогона в объектной форме: одно действие = один экземпляр.
// Тип отдельный (не вложенный) и поля internal: их читает LiveTestScript, поэтому проверка
// «публичное поле, которое никто не использует вне своего типа» на него не распространяется.
internal sealed class ScriptAction
{
	internal int Index;

	internal float AtSeconds;

	internal string Kind;

	internal bool Guest;

	// Имя роли строки (host, guest, guest2, ...): каким процессом исполняется шаг
	internal string Role;

	// Жизнь процесса, в которой шаг исполняется (life=N; 1 — первая): шаг первой жизни
	// не повторяется после перезапуска процесса, шаг второй не исполняется в первой
	internal int Life = 1;

	internal int AssetId;

	internal Xyz Position = Xyz.MinValue;

	internal BuildingRotation Rotation;

	internal int DepotX = int.MinValue;

	internal int DepotY = int.MinValue;

	internal int DepotZ = int.MinValue;

	internal int RecipeId;

	// Новое имя для переименования гостем (один токен: пробел разорвал бы строку сценария)
	internal string Name;

	// Вид действия хоста, чью цель берёт действие гостя (from=build_depot)
	internal string From;

	// Номер действия хоста, чью цель читает проба (probe step=N): «последняя по виду» (from=)
	// двусмысленна, когда ту же клетку застроили заново или машину продали. 0 — не задан
	internal int Step;

	// Ожидаемый ответ пробы цели (probe): 1 — объект в мире стороны есть, 0 — его нет (продан,
	// снесён — в том числе после повтора журнала перезапущенным хостом). Без expect= — 1
	internal int Expect = 1;

	// Имя сейва для шага load_save (без пути; ищется в папке сохранений игры)
	internal string SaveName;

	// Имя сейва для orphan_manager: его загрузит сопрограмма мира после сироты (сценарий Б)
	internal string AutoSave;
	// ожидаемый отказ шага гостя (expect_refusal=<причина>): право отобрано, действие обязано
	// окончиться ok=0 ровно с этой причиной, без применения у хоста и с видимым уведомлением
	internal string ExpectRefusal;
	// право и его новое значение для вида rights (<право>=on|off)
	internal string Right;
	internal bool RightOn;
}

// Инструмент стройки для действия гостя без мыши (LiveTestScript.PlaceBuildingAsGuest): призрак
// ставится на клетку снаружи и подаётся в настоящий BuilderTool.BuildGhost — на нём стоит патч
// мода (BuilderTool_BuildGhost_Patch). Собственной обвязки нет: производные инструменты игры
// (депо, станции) обрамляют base.BuildGhost() своими подписками, здесь они не нужны
internal sealed class GuestBuilderTool : BuilderTool
{
	public GuestBuilderTool(BuildingRecipe recipe) : base(recipe)
	{
	}

	public void Submit(Building ghost)
	{
		Ghost = ghost;
		BuildGhost();
		Ghost = null;
	}
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Modding;
using VoxelTycoon.Tools.Remover.Handlers;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Поломки из первых логов живых игроков (26.12.2026, v209, раздельные компании).
internal static partial class PlayerBugTests
{

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static
		| BindingFlags.Public | BindingFlags.NonPublic;

	public static int Run()
	{
		_failed = 0;
		Console.WriteLine("== PLAYER LOGS 2026-12-26 ==");
		CheckHostSilenceAfterLoad();
		CheckOwnEditsAreNotStale();
		CheckRemovalWaitsForHost();
		CheckScheduleEditsAreNoticed();
		CheckBrokenSaveOpens();
		CheckDraftNumbers();
		CheckLostStops();
		CheckNewRouteNumber();
		CheckOpenEditorDrafts();
		CheckReplayKeepsVehicleNumbers();
		CheckHostRestartIsNotDuplicate();
		CheckWagonCargoPairs();
		CheckToolRemovalKeepsNeighbours();
		CheckBeltRemovalWaitsForHost();
		CheckFrequentRemovalIsRetried();
		CheckForeignTargetIsSkipped();
		CheckModManagerRevival();
		CheckPreviousCopyIsDropped();
		CheckRetriesEndInRejection();
		CheckRegionOpening();
		CheckRegionDrafts();
		CheckBuildingIndex();
		CheckAllowInUnsavedWorld();
		CheckReconnectButtonDoesNotRepeatHello();
		CheckHeadquartersPerCompany();
		CheckMergeMovesEverything();
		CheckMergedRoutesAreShared();
		CheckHqLevelIsResent();
		CheckPriceBonusIsPersonal();
		CheckTemporarySaveIsNotRead();
		CheckLateNewsIsNotAnError();
		SeparateOwnershipTests.Run((name, ok) => Check(name, ok));
		Console.WriteLine(_failed == 0 ? "PLAYER-BUGS: ALL OK" : $"PLAYER-BUGS: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}

	private static T Raw<T>() where T : class
	{
		return (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
	}

	private static void Put(object target, Type type, string field, object value)
	{
		// не FieldInfo.SetValue: он будит статический конструктор Building, а тому нужен Unity
		EconRegionLabTests.SetInstanceField(type.GetField(field, Any)
			?? throw new MissingFieldException(type.Name, field), target, value);
	}

	private static Headquarters MakeHeadquarters(Company company, int level, int x)
	{
		var headquarters = Raw<Headquarters>();
		Put(headquarters, typeof(Building), "_company", company);
		Put(headquarters, typeof(Headquarters), "_level", level);
		Put(headquarters, typeof(Building), "<Position>k__BackingField", new Xyz(x, 0, 0));
		Put(headquarters, typeof(Building), "<IsBuilt>k__BackingField", true);
		return headquarters;
	}

	// Игра писала любую штаб-квартиру текущей компании: у гостя её не было, хост улучшал чужую
	private static void CheckHeadquartersPerCompany()
	{
		var host = new Company { Id = 1 };
		var guest = new Company { Id = 2 };
		var hostHq = MakeHeadquarters(host, 2, 10);
		var guestHq = MakeHeadquarters(guest, 5, 20);
		var all = new List<Headquarters> { hostHq, guestHq };
		Check("HQ: у каждой компании своя штаб-квартира",
			ReferenceEquals(HeadquartersOwnership.MainOf(host, all), hostHq)
			&& ReferenceEquals(HeadquartersOwnership.MainOf(guest, all), guestHq));
		Check("HQ: у компании без штаб-квартиры её нет",
			HeadquartersOwnership.MainOf(new Company { Id = 3 }, all) is null);
		Put(guestHq, typeof(Building), "_company", host);
		all.Reverse();
		Check("HQ: после слияния главная — старшая по уровню",
			ReferenceEquals(HeadquartersOwnership.MainOf(host, all), guestHq)
			&& HeadquartersOwnership.MainOf(guest, all) is null);
		Put(guestHq, typeof(Headquarters), "_level", 2);
		var first = HeadquartersOwnership.MainOf(host, all);
		all.Reverse();
		Check("HQ: равные уровни — выбор не зависит от порядка списка",
			ReferenceEquals(first, hostHq) && ReferenceEquals(HeadquartersOwnership.MainOf(host, all), hostHq));
	}

	// Смена владельца убирает элемент из живого списка: перебор по нему пропускал половину
	private static void CheckMergeMovesEverything()
	{
		var live = new UniqueList<int>();
		for (int i = 0; i < 10; i++)
		{
			live.Add(i);
		}
		var view = live.ToImmutableUniqueList();
		int moved = 0;
		for (int i = 0; i < view.Count; i++)
		{
			live.QuickRemove(view[i]);
			moved++;
		}
		Check("слияние: перебор живого списка игры теряет половину (почему нужен снимок)", moved == 5);
		string migration = Source("src/VoxelTycoonMP/Core/Session/ModeMigration.cs");
		Check("слияние: постройки и машины переносятся по снимку",
			migration.Contains("LazyManager<BuildingManager>.Current.GetAll(from).ToList();")
			&& migration.Contains("LazyManager<TrackUnitManager>.Current.GetAll(from).ToList();"));
	}

	// Мод сам сжимал временный сейв смены режима, и тот не удалялся: оставался в списке сохранений
	private static void CheckTemporarySaveIsNotRead()
	{
		Check("смена режима: временный сейв узнаётся по имени",
			ModeMigration.IsCheckpoint("vtmp-migration-checkpoint-0123abcd.sav")
			&& ModeMigration.IsCheckpoint(@"C:\Saves\vtmp-migration-checkpoint-0123abcd.sav")
			&& !ModeMigration.IsCheckpoint("mp_0123abcd.sav") && !ModeMigration.IsCheckpoint(null));
		string patch = Source("src/VoxelTycoonMP.Patches/Save/SaveManager_Save_Patch.cs");
		int method = patch.IndexOf("static void PrecompressAfterHostSave", StringComparison.Ordinal);
		int guard = patch.IndexOf("ModeMigration.IsCheckpoint(filename)", StringComparison.Ordinal);
		Check("смена режима: временный сейв не сжимается для гостей",
			guard > method && guard < patch.IndexOf("hostSaveSync.PrecompressSaveAsync", StringComparison.Ordinal));
	}

	// Контракт на миг отставал от сердцебиения хоста, и лог писал «расхождение» как ошибку
	private static void CheckLateNewsIsNotAnError()
	{
		var contracts = new List<string> { "ctr: host=1 local=2" };
		var authorship = new List<string> { "aut: host=1 local=2" };
		Check("сверка: свежее расхождение — не ошибка", StateHeal.IsCatchingUp(contracts, lasting: false));
		Check("сверка: расхождение, которое держится, — ошибка", !StateHeal.IsCatchingUp(contracts, lasting: true));
		Check("сверка: одно авторство лечится само", StateHeal.IsCatchingUp(authorship, lasting: true));
	}

	// После слияния маршрут гостя числился за исчезнувшей компанией, и править его никто не мог
	private static void CheckMergedRoutesAreShared()
	{
		try
		{
			CompanyRegistry.LoadFrom(new List<CompanyRecord>
			{
				new CompanyRecord { Guid = "main", CompanyId = 1, Name = "Main", IsMain = true }
			}, new List<PlayerBinding>(), "coop");
			RouteOwnership.LoadFrom(new List<KeyValuePair<int, string>>
			{
				new KeyValuePair<int, string>(7, "gone"),
				new KeyValuePair<int, string>(8, "main")
			});
			int inherited = RouteOwnership.InheritVanished();
			Check("слияние: маршруты исчезнувшей компании переходят главной",
				inherited == 1 && RouteOwnership.OwnerOf(7) == "main" && RouteOwnership.OwnerOf(8) == "main");
		}
		finally
		{
			RouteOwnership.Clear();
			CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
		}
	}

	private static void CheckPriceBonusIsPersonal()
	{
		var host = new Company { Id = 1 };
		var guest = new Company { Id = 2 };
		var hostHq = MakeHeadquarters(host, 1, 10);
		var guestHq = MakeHeadquarters(guest, 5, 20);
		var city = Raw<City>();
		Put(city, typeof(City), "_headquarters", hostHq);
		var demand = Raw<CityDemand>();
		Put(demand, typeof(CityDemand), "<City>k__BackingField", city);
		var buildings = new ImmutableList<Building>(new List<Building> { hostHq, guestHq });
		bool Near(double left, double right) => Math.Abs(left - right) < 0.0001;
		Check("HQ-бонус: у каждого по уровню своей, чужой без бонуса",
			Near(HeadquartersPriceBonus.BestBonus(host, buildings), 1.1)
			&& Near(HeadquartersPriceBonus.BestBonus(guest, buildings), 1.3)
			&& Near(HeadquartersPriceBonus.BestBonus(new Company { Id = 3 }, buildings), 1.0)
			&& Near(HeadquartersPriceBonus.BestBonus(null, buildings), 1.0));
		try
		{
			CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "separate");
			Check("HQ-бонус: раздельный режим вынимает общий бонус города и возвращает его",
				Near(HeadquartersPriceBonus.NeutralPrice(demand, 110.0), 100.0)
				&& Near(HeadquartersPriceBonus.StoredPrice(demand, 100.0), 110.0));
			CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
			Check("HQ-бонус: в общей игре цена не меняется",
				HeadquartersPriceBonus.PriceFor(guest, demand, 110.0) == 110.0
				&& HeadquartersPriceBonus.NeutralPrice(demand, 110.0) == 110.0);
			Put(city, typeof(City), "_headquarters", null);
			CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "separate");
			Check("HQ-бонус: в городе без штаб-квартиры цена не меняется",
				HeadquartersPriceBonus.PriceFor(guest, demand, 110.0) == 110.0);
		}
		finally
		{
			CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
		}
	}

	// Мир грузился 39 с, хост молчал законно — гость сам рвал связь сразу после загрузки
	private static void CheckHostSilenceAfterLoad()
	{
		var monitor = new PeerLivenessMonitor(timeoutSeconds: 30f);
		monitor.Clear();
		try
		{
			monitor.NoteConnected(0, 100f);
			Check("загрузка 39 с: без сброса хост считается пропавшим", monitor.DeadPeers(139f)?.Contains(0) ?? false);
			monitor.RestartSilence(0, 139f);
			Check("после загрузки отсчёт тишины хоста начинается заново", monitor.DeadPeers(140f) == null);
			Check("хост, молчащий и дальше, всё равно считается пропавшим", monitor.DeadPeers(170f)?.Contains(0) ?? false);
			monitor.NoteGone(0);
			monitor.RestartSilence(0, 171f);
			Check("сброс не оживляет уже закрытое соединение", monitor.TrackedCount == 0);
		}
		finally
		{
			monitor.Clear();
		}
		string ready = Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs");
		int announce = ready.IndexOf("private void AnnounceClientReady()", StringComparison.Ordinal);
		int restart = announce < 0 ? -1 : ready.IndexOf("NetSession.RestartHostSilence();", announce, StringComparison.Ordinal);
		int sent = announce < 0 ? -1 : ready.IndexOf("Type = MsgType.ClientReady", announce, StringComparison.Ordinal);
		Check("гость сбрасывает отсчёт, объявляя готовность", restart > announce && sent > restart);
	}

	// Хост в только что созданном мире жал «Разрешить» 5 раз подряд и получал whitelist_save_failed
	private static void CheckAllowInUnsavedWorld()
	{
		const ulong guest = 76561197960265729;
		MpMeta.ResetRulesToDefaults();
		try
		{
			Check("новый мир закрыт для незнакомых", SessionWhitelist.Enabled && !SessionWhitelist.Contains(guest));
			bool added = SessionWhitelist.Add(guest, "Гость", null, out string error);
			Check("«Разрешить» в ещё не сохранённом мире впускает гостя",
				added && error == null && SessionWhitelist.Contains(guest), error);
			Check("убрать гостя там же тоже можно",
				SessionWhitelist.Remove(guest, null, out _) && !SessionWhitelist.Contains(guest));
			Check("переключатель допуска там же не откатывается",
				SessionWhitelist.SetEnabled(false, null) && !SessionWhitelist.Enabled);
			Check("неверный Steam-ID по-прежнему отклоняется",
				!SessionWhitelist.Add(1, "x", null, out string bad) && bad == "whitelist_bad_id");
		}
		finally
		{
			MpMeta.ResetRulesToDefaults();
		}
		string marked = Source("src/VoxelTycoonMP.Net/Session/MpMeta.cs");
		marked = marked.Substring(marked.IndexOf("public static void MarkSaved(", StringComparison.Ordinal));
		int captured = marked.IndexOf("WhitelistData whitelist = CurrentWhitelist;", StringComparison.Ordinal);
		int loaded = marked.IndexOf("LoadOrCreate(saveFilename)", StringComparison.Ordinal);
		int stored = marked.IndexOf("meta.Whitelist = whitelist;", StringComparison.Ordinal);
		Check("первый сейв мира уносит список из памяти в файл", captured >= 0 && captured < loaded && loaded < stored);
	}

	// Кнопка «Переподключиться» через 5–7 с после Hello: второй оффер посреди скачивания, мир выброшен
	private static void CheckReconnectButtonDoesNotRepeatHello()
	{
		float now = 100f;
		var next = typeof(ReconnectDriver).GetField("_reconnectNextAttemptAt", Any);
		var driver = new ReconnectDriver { Clock = () => now };
		driver.NoteHelloSent();
		next.SetValue(driver, 115f);
		now = 107f;
		driver.RequestNow();
		Check("хост ещё готовит мир: кнопка не шлёт второй запрос входа", (float)next.GetValue(driver) == 115f);
		now = 116f;
		driver.RequestNow();
		Check("хост так и не ответил: кнопка начинает попытку сразу", (float)next.GetValue(driver) == 116f);
		driver.NoteHelloSent();
		next.SetValue(driver, 131f);
		now = 118f;
		driver.OnLinkLost(true, _ => { });
		driver.RequestNow();
		Check("связь оборвалась: кнопка начинает попытку сразу", (float)next.GetValue(driver) == 118f);
	}

	private static NetMessage Command(string nonce, long expected)
	{
		return new NetMessage
		{
			JoinNonce = nonce,
			ExpectedKeys = new[] { "Z:17,6" },
			ExpectedVersions = new[] { expected },
		};
	}

	// Дорога гостя через четыре помехи — пять команд с одной версией зоны; хост принимал по одной за круг
	private static void CheckOwnEditsAreNotStale()
	{
		var zone = new HashSet<string> { "Z:17,6" };
		ObjectVersions.Clear();
		try
		{
			for (int i = 0; i < 11; i++)
			{
				ObjectVersions.BumpAll(zone, "host");
			}
			int accepted = 0;
			for (int op = 0; op < 17; op++)
			{
				if (CommandPipeline.FindVersionMismatch(zone, Command("guest", 11)) == null)
				{
					accepted++;
					ObjectVersions.BumpAll(zone, "guest");
				}
			}
			Check("дорога через 16 помех: хост принимает все 17 команд с первого раза", accepted == 17, accepted.ToString());
			Check("чужая команда с той же старой версией — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("other", 11)) == "Z:17,6");
			Check("версия старее своей цепочки правок — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 10)) == "Z:17,6");
			Check("версия из будущего — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 99)) == "Z:17,6");
			ObjectVersions.BumpAll(zone, "other");
			Check("после чужой правки зоны прежняя версия гостя устарела",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 28)) == "Z:17,6");
			ObjectVersions.BumpAll(zone, "guest");
			Check("чужая правка внутри своей цепочки не теряется",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 28)) == "Z:17,6"
				&& CommandPipeline.FindVersionMismatch(zone, Command("guest", 29)) == null);
			ObjectVersions.BumpAll(zone);
			Check("правка без автора обрывает цепочку",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 29)) == "Z:17,6");
		}
		finally
		{
			ObjectVersions.Clear();
		}
		Check("обе точки применения называют автора правки",
			Source("src/VoxelTycoonMP/ModEntry/ModEntry.Update.cs").Contains("BumpAll(MpOpContext.ActualTouched, netMessage.JoinNonce)")
			&& Source("src/VoxelTycoonMP/Core/Deferred/ModEntry.Dependencies.cs").Contains("BumpAll(MpOpContext.ActualTouched, cmd.Msg.JoinNonce)"));
	}

	// Снос дороги гостем в раздельных компаниях: соседние куски перестраивал сам гость от чужого имени
	// Остановка на снесённой станции остаётся в маршруте: правка гостя не должна стирать её у всех
	private static void CheckLostStops()
	{
		Check("снесённая станция: ссылка без ассета узнаётся", LostStops.Is(new RouteTaskDto { Building = new BuildingRefDto { X = 5, Y = 2, Z = 7 } }));
		Check("снесённая станция: живая станция за неё не принимается", !LostStops.Is(new RouteTaskDto { Building = new BuildingRefDto { AssetId = -107301227 } }));
		Check("снесённая станция: задача без места за неё не принимается", !LostStops.Is(new RouteTaskDto()) && !LostStops.Is(null));
		string routes = Source("src/VoxelTycoonMP/Vehicles/Routes/RouteSync.cs");
		int add = routes.IndexOf("schedule.AddTask(replacement[i].Clone(vehicle), null)", StringComparison.Ordinal);
		int remove = routes.IndexOf("schedule.RemoveTask(task)", StringComparison.Ordinal);
		Check("замена расписания: новые задачи встают раньше, чем уходят старые", add > 0 && remove > add);
		string edits = Source("src/VoxelTycoonMP/Vehicles/Routes/RouteEditSync.cs");
		Check("снесённая станция: хост не принимает маршрут, из которого она выпала", edits.Contains("!ModEntry.HostApplySide && LostStops.Is(tasks[i])"));
	}

	// Хост продал последнюю машину маршрута, гость сохраняет свой новый: у хоста под тем же номером остался пустой
	private static void CheckNewRouteNumber()
	{
		VehicleRoute Route(params Vehicle[] vehicles)
		{
			var route = (VehicleRoute)RuntimeHelpers.GetUninitializedObject(typeof(VehicleRoute));
			EconRegionLabTests.SetInstanceField(typeof(VehicleRoute).GetField("_vehicles", BindingFlags.Instance | BindingFlags.NonPublic), route, new List<Vehicle>(vehicles));
			return route;
		}
		var train = (Train)RuntimeHelpers.GetUninitializedObject(typeof(Train));
		var created = new RouteDto { Id = 5, ClientCreated = true };
		Check("новый маршрут гостя: номер пустого маршрута хоста занят", RouteEditSync.IsNumberTaken(created, Route(), train));
		Check("новый маршрут гостя: свободный номер свободен", !RouteEditSync.IsNumberTaken(created, null, train));
		Check("новый маршрут гостя: повторная правка попадает в тот же маршрут", !RouteEditSync.IsNumberTaken(created, Route(train), train));
		Check("маршрут хоста: гость может посадить в пустой свою машину", !RouteEditSync.IsNumberTaken(new RouteDto { Id = 5 }, Route(), train));
	}

	// Машина в открытом окне гостя — черновик: груз ей меняют на месте, а сверка парка её не удаляет.
	// У черновика правки время покупки настоящее, поэтому узнаётся он только по номеру
	private static void CheckOpenEditorDrafts()
	{
		Check("черновик гостя: узнаётся по номеру", VehicleDrafts.IsGuestDraft(VehicleDrafts.GuestId(41)));
		Check("черновик гостя: машина хоста за него не принимается", !VehicleDrafts.IsGuestDraft(41) && !VehicleDrafts.IsGuestDraft(0));
		string client = Source("src/VoxelTycoonMP/Vehicles/VehicleSync/VehicleSync.Client.cs");
		string depot = Source("src/VoxelTycoonMP.Patches/Vehicles/VehicleDepot_AddVehicle_Patch.cs");
		Check("черновик гостя: сверка парка его пропускает", client.Contains("VehicleDrafts.IsGuestDraft(localVehicle.Id) || hostIdSet.Contains"));
		Check("журнал хоста: заезд купленной машины в депо не записан покупкой", depot.Contains("vehicle.Units.Count > 0 && !vehicle.IsBought"));
	}

	// Машину, купленную после сохранения, остальной журнал знает по номеру хоста. Гость присылает номер черновика,
	// а окна покупки занимают номера, которых в журнале нет, — при восстановлении маршруты доставались чужим машинам
	private static void CheckReplayKeepsVehicleNumbers()
	{
		var purchase = new NetMessage { Type = MsgType.VehiclePurchaseIntent, Vehicle = new VehicleDto { Id = VehicleDrafts.GuestId(7), Name = "Train" } };
		string received = MpJson.Serialize(purchase);
		purchase.Vehicle.Id = 36;
		var restored = MpJson.Deserialize<NetMessage>(OpJournal.TextOf(purchase, received));
		Check("журнал хоста: у покупки гостя записан номер, который дал хост", restored.Vehicle.Id == 36 && restored.Vehicle.Name == "Train");
		Check("журнал хоста: остальные команды записаны как пришли", OpJournal.TextOf(new NetMessage { Type = MsgType.VehicleEditIntent }, received) == received);
		Check("восстановление: машина получает записанный номер", Source("src/VoxelTycoonMP/ModEntry/ModEntry.Vehicles.cs")
			.Contains("? VehicleSync.CreateWithId(depot, msg.Vehicle.Id)"));
	}

	// Хост после вылета нумерует постройки и сносы с начала. Гость, вернувшийся сам, помнил номера прошлой партии
	// и молча пропускал первые операции хоста
	private static void CheckHostRestartIsNotDuplicate()
	{
		string lifecycle = Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs");
		string shutdown = lifecycle.Substring(lifecycle.IndexOf("private static void ShutdownStaticSubsystems", StringComparison.Ordinal));
		Check("возврат к поднятому хосту: номера построек и сносов забыты вместе с миром",
			shutdown.Contains("ShutdownStep(TrackSync.ResetSessionState);") && shutdown.Contains("ShutdownStep(DemolitionSync.ResetSessionState);"));
		object holder = typeof(TrackSync).GetField("Session", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
		object AppliedState() => holder.GetType().GetProperty("Current").GetValue(holder);
		HashSet<long> Applied() => (HashSet<long>)AppliedState().GetType()
			.GetField("AppliedTrackOps", BindingFlags.Instance | BindingFlags.Public).GetValue(AppliedState());
		Applied().Add(1);
		TrackSync.ResetSessionState();
		Check("возврат к поднятому хосту: первая постройка не считается повтором", !Applied().Contains(1));
	}

	// Гость в своей компании не мог снести ленту: игра снимала её с учёта раньше, чем мод останавливал снос
	private static void CheckBeltRemovalWaitsForHost()
	{
		var known = new[] { "Conveyor", "Road", "Track" };
		var own = typeof(Building).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(Building))
			&& type.GetMethod("Remove", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null) != null);
		string unknown = string.Join(",", own.Select(type => type.Name).Where(name => Array.IndexOf(known, name) < 0));
		Check($"снос: нет новых построек, которые что-то делают до общего сноса ({unknown})", unknown == "");
		Check("снос ленты ждёт хоста до снятия с учёта", Array.IndexOf(ModEntry.PatchClasses, typeof(Conveyor_Remove_Patch)) >= 0);
	}

	// Гость в своей компании перекладывал ленту: хост при попутном сносе сам менял соседей, и стык рвался
	private static void CheckToolRemovalKeepsNeighbours()
	{
		object PlanId(int player, long counter) => typeof(RemovalFlow).GetMethod("PlanOperationId", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { player, counter });
		Check("снос по плану хоста: соседей меняет хост", RemovalFlow.IsPlanOperation((long)PlanId(3, 1)) && RemovalFlow.IsPlanOperation((long)PlanId(1, uint.MaxValue)));
		Check("попутный снос инструмента стройки: соседей хост не трогает", !RemovalFlow.IsPlanOperation((3L << 40) | 1) && !RemovalFlow.IsPlanOperation((200L << 40) | 5000000));
		Check("номер сноса по плану принадлежит своему игроку", (long)PlanId(3, 7) >> 40 == 3);
		string apply = Source("src/VoxelTycoonMP/World/DemolitionSync.cs");
		Check("хост спрашивает, чей это снос, до замены соседей", apply.Contains("RemovalFlow.IsPlanOperation(msg.OperationId))"));
	}

	// Гость сменил груз пятому вагону на такой, какой уже везёт последний: хост менял груз не тому вагону
	private static void CheckWagonCargoPairs()
	{
		int[] Pairs(string was, string now) => ConsistPairs.InOrder(was.Length, now.Length, (j, i) => (was[j] == 'E') == (now[i] == 'E'), (j, i) => was[j] == now[i]);
		string Text(int[] pairs) => string.Join(",", pairs);
		Check("груз вагона: меняется у того вагона, который выбрал гость", Text(Pairs("EAAAAABAC", "EAAACABAC")) == "0,1,2,3,4,5,6,7,8");
		Check("груз вагона: после снятия среднего вагона остальные при своём грузе", Text(Pairs("EABC", "EAC")) == "0,1,3");
		Check("груз вагона: новый вагон встаёт на своё место", Text(Pairs("EAC", "EABC")) == "0,1,-1,2");
		Check("груз вагона: снятый и добавленный вагон не путает порядок", Text(Pairs("EAE", "AEA")) == "1,2,-1");
		Check("груз вагона: пустой и новый составы", Pairs("", "EA").All(p => p == -1) && Pairs("EA", "").Length == 0);
	}

	// Черновик машины в окне покупки гостя не должен занимать номер, который хост выдаст следующей покупке
	private static void CheckDraftNumbers()
	{
		var ids = Enumerable.Range(1, 5000).Select(VehicleDrafts.GuestId).ToList();
		Check("черновики гостя: номера не пересекаются с номерами хоста", ids.All(id => id > 1000000000));
		Check("черновики гостя: номера не повторяются", ids.Distinct().Count() == ids.Count);
		Check("черновики гостя: номер остаётся положительным и у самого большого счётчика", VehicleDrafts.GuestId(int.MaxValue) > 0);
	}

	private static void CheckRemovalWaitsForHost()
	{
		var pairs = new (Type Handler, Type Patch)[]
		{
			(typeof(RoadRemoverHandler), typeof(RoadRemoverHandler_TryRemoveImmediately_Patch)),
			(typeof(RailRemoverHandler), typeof(RailRemoverHandler_TryRemoveImmediately_Patch)),
			(typeof(ConveyorRemoverHandler), typeof(ConveyorRemoverHandler_TryRemoveImmediately_Patch)),
		};
		foreach (var (handler, patch) in pairs)
		{
			var target = handler.GetMethod("TryRemoveImmediately", Any | BindingFlags.DeclaredOnly);
			Check($"{handler.Name}: свой обычный метод сноса (не общий generic-код)",
				target != null && !target.IsGenericMethod && !handler.IsGenericType && !target.IsAbstract
				&& target.GetParameters().Single().Name == "targets");
			Check($"{handler.Name}: снос гостя передаётся хосту", Array.IndexOf(ModEntry.PatchClasses, patch) >= 0);
			object[] arguments = { null, true };
			bool runsOriginal = (bool)AccessTools.Method(patch, "Prefix").Invoke(null, arguments);
			Check($"{handler.Name}: вне сетевой игры снос идёт обычным путём", runsOriginal);
		}
	}

	// Два сноса быстрее 10 с: хост отказывал, а гость ждал план 150 с, и следующие сносы стояли
	private static void CheckFrequentRemovalIsRetried()
	{
		var ops = (System.Collections.IDictionary)typeof(RemovalFlow).GetField("PendingOps", Any).GetValue(null);
		var opType = typeof(RemovalFlow).GetNestedType("PendingOp", Any);
		var stateField = opType.GetField("State", Any);
		object Add(int requestId, string state, byte kind = RemovalPlanStore.KindDemolish)
		{
			object op = Activator.CreateInstance(opType, true);
			opType.GetField("Kind", Any).SetValue(op, kind);
			stateField.SetValue(op, Enum.Parse(stateField.FieldType, state));
			ops[requestId] = op;
			return op;
		}
		NetMessage Request(int requestId, MsgType type = MsgType.RemovalAnalysisRequest)
		{
			return new NetMessage { Type = type, RequestId = requestId };
		}
		ops.Clear();
		try
		{
			object op = Add(1, "AwaitingAnalysis");
			Check("частый снос: отказ хоста — повтор, а не тупик",
				RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") > 0 && stateField.GetValue(op).ToString() == "WaitingRetry");
			Check("частый снос: повторный отказ ждущего запроса ничего не меняет",
				RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") == 0 && ops.Contains(1));
			int retries = 1;
			while (ops.Contains(1) && retries < 50)
			{
				stateField.SetValue(op, Enum.Parse(stateField.FieldType, "AwaitingAnalysis"));
				if (RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") > 0) retries++;
			}
			Check("частый снос: повторы конечны, очередь освобождается",
				retries == RemovalFlow.MaxRequestRetries && !RemovalFlow.HasPendingOp);
			long interval = (long)typeof(RemovalFlow).GetField("RetryInterval", Any).GetValue(null);
			Check("частый снос: повторы перекрывают окно хоста в 10 с",
				interval * RemovalFlow.MaxRequestRetries > 10 * System.Diagnostics.Stopwatch.Frequency);

			Add(2, "AwaitingAnalysis");
			Check("другой отказ сразу освобождает очередь сноса",
				RemovalFlow.OnRequestRejected(Request(2), "no_rights_demolish") == 0 && !RemovalFlow.HasPendingOp);
			op = Add(3, "AwaitingOutcome");
			Check("частое подтверждение сноса тоже повторяется",
				RemovalFlow.OnRequestRejected(Request(3, MsgType.RemovalConfirm), "removal_rate_limited") > 0
				&& stateField.GetValue(op).ToString() == "WaitingRetry");
			op = Add(4, "AwaitingDecision");
			Check("открытое окно подтверждения поздний отказ не трогает",
				RemovalFlow.OnRequestRejected(Request(4), "removal_rate_limited") == 0
				&& stateField.GetValue(op).ToString() == "AwaitingDecision");
		}
		finally
		{
			ops.Clear();
		}

		// OnAck вне игры не исполнить (часы и строки Unity) — связь проверяется по исходнику
		string acks = Source("src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs");
		int onAck = acks.IndexOf("public static void OnAck(", StringComparison.Ordinal);
		int next = acks.IndexOf("public static void OnConfirmed(", StringComparison.Ordinal);
		string body = acks.Substring(onAck, next - onAck);
		Check("отказ хоста доходит до очереди сноса",
			body.Contains("if (IsRemovalRequest(pending.Kind))") && body.Contains("RejectRemovalRequest(removalJson, removalReasonId)")
			&& acks.Contains("RemovalFlow.OnRequestRejected(MpJson.Deserialize<NetMessage>(json), reasonId)"));
	}

	// Чужая лаборатория среди 17 выделенных объектов отменяла весь снос гостя
	private static void CheckForeignTargetIsSkipped()
	{
		static BuildingRefDto[] Refs(params int[] xs) => xs.Select(x => new BuildingRefDto { X = x }).ToArray();
		static string Xs(NetMessage payload) => string.Join(",", payload.Obstacles.Select(o => o.X));

		// null — объекта в мире уже нет: хост и раньше пропускал такие молча
		string[] found = { "own", "foreign", null, "own", "foreign" };
		var skipped = RemovalFlow.ForeignTargets(found, owner => owner == "own");
		Check("смешанный снос: пропускаются только чужие", skipped.SequenceEqual(new[] { 1, 4 }));
		var payload = new NetMessage { Type = MsgType.DemolishConfirmed, Obstacles = Refs(10, 11, 12, 13, 14) };
		RemovalFlow.DropTargets(payload, skipped);
		Check("смешанный снос: своё остаётся в запросе", Xs(payload) == "10,12,13", Xs(payload));
		Check("только чужое: пропускать нечего, хост отказывает как раньше",
			RemovalFlow.ForeignTargets(new[] { "foreign", null }, owner => owner == "own").Count == 0);
		Check("только своё: запрос не меняется", RemovalFlow.ForeignTargets(new[] { "own", "own" }, owner => owner == "own").Count == 0);

		var report = new OperationImpact.RemovalReport();
		report.SkippedTargets.AddRange(skipped);
		Check("номера пропущенных доходят до гостя",
			RemovalFlow.ParseReport(RemovalFlow.SerializeReport(report)).SkippedTargets.SequenceEqual(skipped));
		Check("ответ старого хоста без номеров читается", RemovalFlow.ParseReport("{\"IsForbidden\":false}").SkippedTargets.Count == 0);

		string host = Source("src/VoxelTycoonMP/World/RemovalFlow/RemovalFlow.Host.cs");
		int skip = host.IndexOf("var skipped = SkipForeignTargets(payload, actor);", StringComparison.Ordinal);
		int stored = host.IndexOf("string payloadJson = MpJson.Serialize(payload);", StringComparison.Ordinal);
		int validated = host.IndexOf("OperationImpact.ValidateRemoval(targets, actor)", StringComparison.Ordinal);
		Check("чужое убрано до записи плана, а остаток проверяется целиком", skip > 0 && stored > skip && validated > stored);
		Check("чужое определяет прежнее правило прав", host.Contains("target => OwnershipPolicy.CanModify(actor, target)"));
	}

	// Мир загружен при менеджере из прошлого мира: сейв читали два экземпляра мода, второй — мимо данных
	private static void CheckPreviousCopyIsDropped()
	{
		var manager = (ModManager)RuntimeHelpers.GetUninitializedObject(typeof(ModManager));
		PackId pack = new LocalPackId("test");
		var mods = new List<Mod>();
		var packs = new Dictionary<Mod, PackId>();
		var byPack = new LazyDictionary<PackId, List<Mod>>(_ => new List<Mod>());
		typeof(ModManager).GetField("_mods", Any).SetValue(manager, mods);
		typeof(ModManager).GetField("_modToPackId", Any).SetValue(manager, packs);
		typeof(ModManager).GetField("_packIdToMods", Any).SetValue(manager, byPack);
		var previous = (Mod)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
		var current = (Mod)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
		var other = (Mod)RuntimeHelpers.GetUninitializedObject(typeof(OtherMod));
		void Register(Mod mod)
		{
			mods.Add(mod);
			packs.Add(mod, pack);
			byPack[pack].Add(mod);
		}
		Register(previous);
		Register(other);

		var dropped = ModManagerGuard.DropPreviousCopies(manager, current);
		Register(current);
		Check("экземпляр мода из прошлого мира убран из всех списков игры", dropped.SequenceEqual(new[] { previous })
			&& mods.SequenceEqual(new[] { other, current }) && !packs.ContainsKey(previous)
			&& manager.GetModsForPack(pack).Count == 2);
		var shell = (Mod)RuntimeHelpers.GetUninitializedObject(typeof(VoxelTycoonMP.Loader.VersionedModEntry));
		Register(shell);
		Check("общий файл: оболочка из прошлого мира тоже убрана",
			ModManagerGuard.DropPreviousCopies(manager, current).SequenceEqual(new[] { shell }) && !mods.Contains(shell));
		string loader = Source("loader/VoxelTycoonMP.Loader/Loader.cs");
		Check("имя оболочки в проверке совпадает с загрузчиком", loader.Contains("namespace VoxelTycoonMP.Loader;")
			&& loader.Contains("public sealed class VersionedModEntry : Mod"));
		Check("обычная загрузка: убирать нечего", ModManagerGuard.DropPreviousCopies(manager, current).Count == 0 && mods.Count == 2);
		string lifecycle = Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs");
		Check("прошлый экземпляр убирается первым делом при загрузке мира",
			lifecycle.Contains("protected override void Initialize()\n\t{\n\t\tRetirePreviousCopies();"));
		string retire = lifecycle.Substring(lifecycle.IndexOf("private void RetirePreviousCopies()", StringComparison.Ordinal));
		retire = retire.Substring(0, retire.IndexOf("\n\t}\n", StringComparison.Ordinal));
		Check("вместе с ним сняты его патчи и обработчик выхода", retire.Contains("DropPreviousCopies(this)")
			&& retire.Contains("Application.wantsToQuit -= _instance.OnApplicationWantsToQuit")
			&& retire.Contains("UnpatchAll(HarmonyId)"));
	}

	private sealed class OtherMod : Mod
	{
	}

	// После повторной загрузки мира игра держала менеджер модов без живого объекта: OnUpdate не приходил
	private static void CheckModManagerRevival()
	{
		Check("поле объекта у менеджера модов найдено", ModManagerGuard.Bound);

		var manager = (ModManager)RuntimeHelpers.GetUninitializedObject(typeof(ModManager));
		var old = (UpdateBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(UpdateBehaviour));
		var fresh = (UpdateBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(UpdateBehaviour));
		int frames = 0;
		int destroyed = 0;
		old.OnUpdateAction = () => frames++;
		old.OnDestroyAction = () => destroyed++;
		var field = typeof(LazyManager<ModManager>).GetField("<Behaviour>k__BackingField", Any);
		field.SetValue(manager, old);
		bool revived = ModManagerGuard.Revive(manager, _ => fresh);
		fresh.OnUpdateAction?.Invoke();
		fresh.OnDestroyAction?.Invoke();
		Check("новый объект получает кадры и выгрузку менеджера", revived && frames == 1 && destroyed == 1);
		Check("прежний объект больше ничего не вызывает", old.OnUpdateAction == null && old.OnDestroyAction == null);
		Check("менеджер ссылается на новый объект", ReferenceEquals(field.GetValue(manager), fresh));

		int revivals = 0;
		var healthy = ModManagerGuard.Watch(() => true, () => revivals++);
		while (healthy.MoveNext())
		{
		}
		Check("кадры идут — менеджер не трогаем", revivals == 0);
		var silent = ModManagerGuard.Watch(() => false, () => revivals++);
		int waited = 0;
		while (silent.MoveNext())
		{
			waited++;
		}
		Check("кадров нет — оживляем один раз после ожидания", revivals == 1 && waited == ModManagerGuard.FramesToWait);
		Check("проверка запускается на каждой загрузке мира",
			Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs").Contains("ModManagerGuard.Watch(() => _updatesSeen, ModManagerGuard.ReviveCurrent)")
			&& Source("src/VoxelTycoonMP/ModEntry/ModEntry.Update.cs").Contains("_updatesSeen = true;"));
	}

	// Город при создании перестраивает сам себя: гостю нужны только оставшиеся постройки
	private static void CheckRegionDrafts()
	{
		var levelled = new HashSet<Xz>();
		RegionOpening.AddCells(levelled, new Xyz(10, 3, 10), new Xyz(3, 1, 1));
		Check("черновик на месте оставшейся дороги не отправляется",
			RegionOpening.IsCovered(levelled, new Xyz(11, 4, 10), new Xyz(1, 1, 1))
			&& RegionOpening.IsCovered(levelled, new Xyz(10, 3, 10), new Xyz(3, 1, 1)));
		Check("черновик на пустом месте отправляется: под ним выровнена земля",
			!RegionOpening.IsCovered(levelled, new Xyz(12, 3, 10), new Xyz(2, 1, 1))
			&& !RegionOpening.IsCovered(levelled, new Xyz(10, 3, 9), new Xyz(1, 1, 2)));

		string growth = Source("src/VoxelTycoonMP/Economy/CityGrowthSync.cs");
		int collect = growth.IndexOf("RegionOpening.NoteBuilt(building)", StringComparison.Ordinal);
		Check("постройки региона собираются, а не рассылаются сразу",
			collect > 0 && collect < growth.IndexOf("net.Broadcast(", StringComparison.Ordinal));
		string patch = Source("src/VoxelTycoonMP.Patches/Economy/Regions/RegionManager_UnlockRegion_Patch.cs");
		int flush = patch.IndexOf("RegionOpening.Flush()", StringComparison.Ordinal);
		Check("итог региона уходит раньше сообщения о его открытии",
			flush > 0 && flush < patch.IndexOf("net.Broadcast(", StringComparison.Ordinal));
	}

	private static void CheckBuildingIndex()
	{
		var cells = new Dictionary<BuildRefKey, Building[]>();
		var first = MakePlaced(typeof(House), 7, new Xyz(1, 2, 3), BuildingRotation.Rotate0);
		var second = MakePlaced(typeof(House), 7, new Xyz(1, 2, 3), BuildingRotation.Rotate90);
		var other = MakePlaced(typeof(House), 8, new Xyz(1, 2, 3), BuildingRotation.Rotate0);
		bool added = BuildingIndex.AddTo(cells, first) && BuildingIndex.AddTo(cells, second) && BuildingIndex.AddTo(cells, other);
		var key = BuildRefKey.Of(first);
		Check("указатель построек: одна клетка, разные повороты и активы",
			added && !BuildingIndex.AddTo(cells, first) && cells.Count == 2 && cells[key].Length == 2);
		bool removed = BuildingIndex.RemoveFrom(cells, first);
		Check("указатель построек: снос убирает только свою постройку",
			removed && !BuildingIndex.RemoveFrom(cells, first) && cells[key].Length == 1 && ReferenceEquals(cells[key][0], second));
		BuildingIndex.RemoveFrom(cells, second);
		Check("указатель построек: пустая клетка не остаётся", !cells.ContainsKey(key) && cells.Count == 1);

		var matches = typeof(BuildCapture).GetMethod("Matches", Any);
		var turned = new BuildingRefDto { AssetId = 7, X = 1, Y = 2, Z = 3, Rotation = 2 };
		bool Same(Building building) => (bool)matches.Invoke(null, new object[] { building, turned });
		Check("дерево узнаётся при любом повороте, дом — только при своём",
			Same(MakePlaced(typeof(Plant), 7, new Xyz(1, 2, 3), BuildingRotation.Rotate0)) && !Same(first));
	}

	private static Building MakePlaced(Type type, int assetId, Xyz position, BuildingRotation rotation)
	{
		var building = (Building)RuntimeHelpers.GetUninitializedObject(type);
		var shared = (BuildingSharedData)RuntimeHelpers.GetUninitializedObject(typeof(PlantSharedData));
		Put(shared, typeof(BuildingSharedData), "<AssetId>k__BackingField", assetId);
		Put(building, typeof(Building), "_sharedData", shared);
		Put(building, typeof(Building), "<Position>k__BackingField", position);
		Put(building, typeof(Building), "_rotation", rotation);
		return building;
	}

	// Гость покупает регион: города приходят раньше, чем он узнаёт их номера; игра гостя сама расчищает месторождения
	private static void CheckRegionOpening()
	{
		string map = Source("src/VoxelTycoonMP/Economy/CityIdMap.cs");
		Check("поиск неизвестного города не бросает исключений", !map.Contains("manager.FindById("));

		object growth = typeof(CityGrowthSync).GetField("Session", Any).GetValue(null);
		Dictionary<int, List<(VoxelTycoon.Buildings.Building, float)>> Pending()
		{
			object state = growth.GetType().GetProperty("Current").GetValue(growth);
			return (Dictionary<int, List<(VoxelTycoon.Buildings.Building, float)>>)state.GetType()
				.GetField("PendingCityBindings", Any).GetValue(state);
		}
		Pending()[37] = new List<(VoxelTycoon.Buildings.Building, float)>();
		CityGrowthSync.Reset();
		Check("ждущие города сгруппированы по номеру и забываются со сменой мира", Pending().Count == 0);

		bool before = RegionOpening.Active;
		RegionOpening.Enter();
		RegionOpening.Enter();
		RegionOpening.Exit();
		bool nested = RegionOpening.Active;
		RegionOpening.Exit();
		bool after = RegionOpening.Active;
		RegionOpening.Exit();
		RegionOpening.Enter();
		Check("открытие региона: вложенность и лишний выход", !before && nested && !after && RegionOpening.Active);
		WorldData.StartNewWorld();
		Check("новый мир не считает регион открываемым", !RegionOpening.Active);

		string removal = Source("src/VoxelTycoonMP/World/RemovalFlow/RemovalFlow.Client.cs");
		int gate = removal.IndexOf("if (RegionOpening.Active)", StringComparison.Ordinal);
		Check("расчистка при открытии региона не уходит хосту сносом",
			gate > 0 && gate < removal.IndexOf("PendingRemovals.Add(building)", StringComparison.Ordinal));
		Check("создание города не пишется в летопись",
			Source("src/VoxelTycoonMP/World/DemolitionSync.cs").Contains("if (!RegionOpening.Active)"));
		string patch = Source("src/VoxelTycoonMP.Patches/Economy/Regions/RegionManager_UnlockRegion_Patch.cs");
		Check("признак снимается и при сбое игры", patch.Contains("RegionOpening.Enter();") && patch.Contains("void Finalizer()"));
	}

	// Команда с кончившимися повторами оставалась «исход неизвестен», гость спрашивал хоста каждые 5 с
	private static void CheckRetriesEndInRejection()
	{
		Check("повторы конечны: два ещё есть, после трёх — отказ",
			!PendingCommands.RefreshExhausted(2) && PendingCommands.RefreshExhausted(3));
		string pending = Source("src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs");
		// обрыв посреди команды: мир гость получит заново, а новый хост о ней не знает
		var world = typeof(PendingCommands).GetField("World", Any).GetValue(null);
		object journal = world.GetType().GetProperty("Current").GetValue(world);
		((Dictionary<long, PendingCommands.Entry>)journal.GetType().GetField("Pending").GetValue(journal))[12]
			= new PendingCommands.Entry { OpSeq = 12, State = PendingCommands.State.Unknown };
		bool known = PendingCommands.TryGetState(12, out _, out _);
		WorldData.StartNewWorld();
		Check("команда без ответа забывается вместе с миром", known && !PendingCommands.TryGetState(12, out _, out _));
		Check("кончившиеся повторы закрывают команду отказом с откатом",
			pending.Contains("resultCode == NetSession.OpResultCodes.NeedsRefresh && RefreshExhausted(pending.Retries)"));
	}
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Штаб-квартиры компаний и смена режима мира.
internal static class HeadquartersTests
{
	private static int _failed;

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static
		| BindingFlags.Public | BindingFlags.NonPublic;

	private static void Check(string name, bool ok, string detail = null)
	{
		Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
		if (!ok) _failed++;
	}

	private static string Source(string relative)
	{
		string dir = AppContext.BaseDirectory;
		while (dir != null && !File.Exists(Path.Combine(dir, "tools", "verify_all.cmd")))
		{
			dir = Directory.GetParent(dir)?.FullName;
		}
		return File.ReadAllText(Path.Combine(dir ?? ".", relative)).Replace("\r\n", "\n");
	}

	public static int Run()
	{
		_failed = 0;
		CheckHeadquartersPerCompany();
		CheckMergeMovesEverything();
		CheckMergedRoutesAreShared();
		CheckHqLevelIsResent();
		CheckPriceBonusIsPersonal();
		SeparateOwnershipTests.Run((name, ok) => Check(name, ok));
		Console.WriteLine(_failed == 0 ? "HEADQUARTERS: ALL OK" : $"HEADQUARTERS: {_failed} FAILED");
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

	private static void CheckHqLevelIsResent()
	{
		string state = Source("src/VoxelTycoonMP/World/WorldStateSync/WorldStateSync.cs");
		int add = state.IndexOf("dto.HqLevels.Add(headquarters.Level);", StringComparison.Ordinal);
		int dedupe = state.IndexOf("_lastHqLevel.TryGetValue(", StringComparison.Ordinal);
		Check("HQ: уровень уходит с каждой посылкой, до проверки «не изменился»", add > 0 && dedupe > add);
	}
}

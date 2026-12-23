using System;
using System.Globalization;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Контракты, лицензии регионов, конец исследования и маршрут гостя (раздельный режим).
// Поставка настоящая: build_warehouse ставит склад у чужой станции, где разгружаются грузовики,
// warehouse_item настраивает его на их груз — дальше возит сама игра. contract_seed — единственная
// подделка: записывает поставку гостя хосту, чтобы подписывал гость (своих перевозок у него нет).
// Цели: «stock:<склад>/<предмет>», «contract:<поставщик>/<заказчик>/<предмет>» (found=1 —
// действует), «license:<регион>/<компания>», «done:<компания>/<исследование>», «vroute:<машина>»
public sealed partial class LiveTestScript
{
	private const string StockPrefix = "stock:";

	private const string ContractPrefix = "contract:";

	private const string LicensePrefix = "license:";

	private const string DonePrefix = "done:";

	private const string VehicleRoutePrefix = "vroute:";

	// игра соединяет склад и станцию за 10 клеток; клетка — запас на округление
	private const int StationReach = 9;

	private bool RunContractAction(ScriptAction action, Company actor, bool guest, out string reason)
	{
		switch (action.Kind)
		{
			case "build_warehouse":
				return BuildWarehouse(action, actor, guest, out reason);
			case "warehouse_item":
				return SetWarehouseItem(actor, guest, out reason);
			case "contract_seed":
				return SeedDelivery(actor, guest, out reason);
			case "contract_sign":
				return SignContract(guest, out reason);
			case "contract_end":
				return EndContract(guest, out reason);
			case "contract_banned":
				return SignWhileBanned(guest, out reason);
			case "contract_lapsed":
				return CheckLapsed(out reason);
			case "region_license":
				return BuyLicense(actor, guest, out reason);
			case "research_finish":
				return FinishResearch(actor, guest, out reason);
			case "own_route":
				return AssignRouteAsGuest(actor, out reason);
			default:
				reason = guest ? "guest_intent_path_not_implemented" : "unknown_kind";
				return false;
		}
	}

	private bool BuildWarehouse(ScriptAction action, Company actor, bool guest, out string reason)
	{
		var recipe = WarehouseRecipe();
		if (recipe == null || !FindForeignSink(actor, out var station, out _))
		{
			reason = recipe == null ? "warehouse_recipe_unknown" : "foreign_sink_not_found";
			return false;
		}
		var place = NearStation(recipe, station, actor);
		if (place.X == int.MinValue)
		{
			reason = "no_free_position_near_station";
			return false;
		}
		var located = new ScriptAction { Index = action.Index, Kind = action.Kind, AssetId = recipe.Building.AssetId, Position = place };
		return guest ? PlaceBuildingAsGuest(located, actor, out reason) : Build(located, actor, out reason);
	}

	private bool SetWarehouseItem(Company actor, bool guest, out string reason)
	{
		var warehouse = FirstOwned<Warehouse>(actor, null);
		if (warehouse == null || !FindForeignSink(actor, out _, out var item)
			|| !LazyManager<StorageManager>.Current.TryGetStorage(warehouse.AssetId, item, out var storage))
		{
			reason = warehouse == null ? "own_warehouse_not_found" : "warehouse_item_not_found";
			return false;
		}
		_actionTarget = $"{StockPrefix}{KeyOfBuilding(warehouse)}/{item.AssetId}";
		return ChangeAndCheck(() => warehouse.Storage?.Item == item, () => StorageHelper.Set(warehouse, false, storage), guest, out reason);
	}

	// Поставщик — первая чужая компания (гость), заказчик — хост; предмет — любой уже возимый
	private bool SeedDelivery(Company actor, bool guest, out string reason)
	{
		var supplier = guest ? null : OtherCompany(actor);
		if (supplier == null || !FirstCarriedItem(out var item))
		{
			reason = guest ? "contract_seed_host_only" : "supplier_or_item_not_found";
			return false;
		}
		_actionTarget = $"{ContractPrefix}{supplier.Id}/{actor.Id}/{item.AssetId}";
		ContractRegistry.OnDelivery(DepositRules.GuidOf(supplier), DepositRules.GuidOf(actor), item.AssetId, 1.0);
		reason = "ok";
		return true;
	}

	private bool SignContract(bool guest, out string reason)
	{
		string mine = DepositRules.GuidOf(Company.Current);
		var pairs = ContractRegistry.SignableFor(mine);
		if (pairs.Count == 0)
		{
			reason = "nothing_signable";
			return false;
		}
		var (customer, itemId) = pairs[0];
		_actionTarget = ContractKey(mine, customer, itemId);
		return ChangeAndCheck(() => ContractRegistry.ActiveFor(customer, itemId)?.SupplierGuid == mine,
			() => ContractSync.Request(ContractSync.ActionSign, 0, itemId, customer), guest, out reason);
	}

	private bool EndContract(bool guest, out string reason)
	{
		var contract = LastContract(c => c.Active);
		if (contract == null)
		{
			reason = "active_contract_not_found";
			return false;
		}
		_actionTarget = ContractKey(contract.SupplierGuid, contract.CustomerGuid, contract.ItemId);
		return ChangeAndCheck(() => ContractRegistry.ActiveFor(contract.CustomerGuid, contract.ItemId) == null,
			() => ContractSync.Request(ContractSync.ActionTerminate, contract.Id, 0, null), guest, out reason);
	}

	// Сорванный контракт запрещает поставщику новый: просьба уходит хосту, отказать обязан он
	private bool SignWhileBanned(bool guest, out string reason)
	{
		string mine = DepositRules.GuidOf(Company.Current);
		var lost = LastContract(c => c.EndReason == "unsatisfied" && c.SupplierGuid == mine);
		if (!guest || lost == null)
		{
			reason = guest ? "lapsed_contract_not_found" : "contract_banned_guest_only";
			return false;
		}
		_actionTarget = ContractKey(lost.SupplierGuid, lost.CustomerGuid, lost.ItemId);
		ContractSync.Request(ContractSync.ActionSign, 0, lost.ItemId, lost.CustomerGuid);
		reason = "sent";
		return true;
	}

	private bool CheckLapsed(out string reason)
	{
		var lost = LastContract(c => c.EndReason == "unsatisfied");
		_actionTarget = lost == null ? null : ContractKey(lost.SupplierGuid, lost.CustomerGuid, lost.ItemId);
		reason = lost == null ? "contract_not_lapsed" : "ok";
		return lost != null;
	}

	// Самый дешёвый закрытый регион; деньги проверяет хост
	private bool BuyLicense(Company actor, bool guest, out string reason)
	{
		var regions = Manager<RegionManager>.Current.Regions;
		Region chosen = null;
		for (int i = 0; i < regions.Count; i++)
		{
			if (regions[i].State == RegionState.Visible && (chosen == null || regions[i].Price < chosen.Price))
			{
				chosen = regions[i];
			}
		}
		if (chosen == null || !guest)
		{
			reason = guest ? "visible_region_not_found" : "region_license_guest_only";
			return false;
		}
		string mine = DepositRules.GuidOf(actor);
		_actionTarget = $"{LicensePrefix}{chosen.Id}/{actor.Id}";
		// Недостающее берётся займом — тем же вызовом, что у кнопки окна бюджета
		int loans = Math.Max(0, (int)Math.Ceiling((chosen.Price - actor.Money) / actor.LoanStep) + 1);
		MpLog.Info($"LIVETEST-SCRIPT: license region={chosen.Id} price={chosen.Price:0} money={actor.Money:0} loans={loans}");
		if (loans > 0)
		{
			if (!actor.CanBorrow(loans))
			{
				reason = "license_unaffordable";
				return false;
			}
			actor.Borrow(loans);
		}
		return ChangeAndCheck(() => CompanyRegions.HasLicense(mine, chosen.Id), () => EconomyIntents.SendRegionUnlock(chosen), true, out reason);
	}

	// Дни идут тем же вызовом, каким их отмечает лаборатория гостя на хосте (Lab.InvalidateState):
	// владелец лаборатории — LastCompletingLabOwner и подменённая текущая компания
	private bool FinishResearch(Company actor, bool guest, out string reason)
	{
		var lab = guest ? null : FirstForeign<Lab>(actor, l => l.Research != null);
		if (lab == null)
		{
			reason = guest ? "research_finish_host_only" : "foreign_lab_with_research_not_found";
			return false;
		}
		var research = lab.Research;
		string owner = DepositRules.GuidOf(lab.Company);
		_actionTarget = $"{DonePrefix}{lab.Company.Id}/{research.AssetId}";
		int days = 0;
		for (; days <= research.Days && !CompanyResearch.IsCompleted(owner, research.AssetId); days++)
		{
			using (ScopedCompany.Push(lab.Company))
			{
				Lab_InvalidateState_Patch.LastCompletingLabOwner = lab.Company;
				LazyManager<ResearchManager>.Current.CompleteDay(research);
			}
		}
		MpLog.Info($"LIVETEST-SCRIPT: research {research.AssetId} days={days}/{research.Days}");
		reason = CompanyResearch.IsCompleted(owner, research.AssetId) ? "ok" : "not_completed";
		return reason == "ok";
	}

	// Маршрут создаётся у гостя сразу под его временным номером; дошёл — когда номер выдал хост
	private bool AssignRouteAsGuest(Company actor, out string reason)
	{
		Vehicle vehicle = null;
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] != null && all[i].Company == actor && all[i].Route == null && (vehicle == null || all[i].Id > vehicle.Id))
			{
				vehicle = all[i];
			}
		}
		if (vehicle == null)
		{
			reason = "own_vehicle_without_route_not_found";
			return false;
		}
		_actionTarget = VehicleRoutePrefix + vehicle.Id;
		var manager = LazyManager<VehicleRouteManager>.Current;
		reason = manager.Create(manager.GetSuggestedName(vehicle), vehicle) == null ? "route_not_created" : "sent";
		return reason == "sent";
	}

	private static BuildingRecipe WarehouseRecipe()
	{
		var all = LazyManager<BuildingRecipeManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (IsOrdinaryRecipe(all[i]) && all[i].Building is Warehouse)
			{
				return all[i];
			}
		}
		return null;
	}

	// Станция, где чужой грузовик сдаёт груз магазину города, и сам груз
	private static bool FindForeignSink(Company actor, out VehicleStation station, out Item item)
	{
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] == null || all[i].Company == actor || all[i].Schedule == null)
			{
				continue;
			}
			var tasks = all[i].Schedule.GetTasks();
			for (int t = 0; t < tasks.Count; t++)
			{
				if ((tasks[t] as VehicleStationTask)?.Destination?.Location is { } location
					&& location.TryGetVehicleStation(out station) && SoldAt(station, all[i], out item))
				{
					return true;
				}
			}
		}
		station = null;
		item = null;
		return false;
	}

	private static bool SoldAt(VehicleStation station, Vehicle vehicle, out Item item)
	{
		var targets = LazyManager<StorageNetworkManager>.Current.GetTargetNodes(station);
		for (int n = 0; n < targets.Count; n++)
		{
			item = (targets[n].Building as Store)?.Demand?.Item;
			for (int u = 0; item != null && u < vehicle.Units.Count; u++)
			{
				if (vehicle.Units[u].Storage?.Item == item)
				{
					return true;
				}
			}
		}
		item = null;
		return false;
	}

	private static bool FirstCarriedItem(out Item item)
	{
		item = null;
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count && item == null; i++)
		{
			item = all[i] == null || all[i].Units.Count == 0 ? null : all[i].Units[all[i].Units.Count - 1].Storage?.Item;
		}
		return item != null;
	}

	private static Xyz NearStation(BuildingRecipe recipe, VehicleStation station, Company actor)
	{
		var ghost = recipe.Instantiate();
		try
		{
			ghost.SetRotation(default);
			var size = ghost.GetSize(ghost.Rotation);
			var taken = station.GetSize(station.Rotation);
			var world = Manager<WorldManager>.Current;
			for (int x = station.Position.X - size.X - StationReach; x <= station.Position.X + taken.X + StationReach; x++)
			{
				for (int z = station.Position.Z - size.Z - StationReach; z <= station.Position.Z + taken.Z + StationReach; z++)
				{
					var xz = new Xz(x, z);
					int gapX = Gap(x, size.X, station.Position.X, taken.X);
					int gapZ = Gap(z, size.Z, station.Position.Z, taken.Z);
					if (gapX * gapX + gapZ * gapZ > StationReach * StationReach || !Manager<RegionManager>.Current.IsUnlocked(xz))
					{
						continue;
					}
					int ground = world.GetHeight(xz);
					var position = new Xyz(x, ground + 1, z);
					if (IsFlatFootprint(world, xz, size, ground) && CanBuildHelper.CanBuild(position, size)
						&& DepositRules.CheckBuilding(ghost, new[] { position }, actor) == null)
					{
						return position;
					}
				}
			}
			return new Xyz(int.MinValue, int.MinValue, int.MinValue);
		}
		finally
		{
			ghost.Remove(true);
		}
	}

	private static int Gap(int a, int aSize, int b, int bSize)
	{
		return Math.Max(0, Math.Max(b - (a + aSize), a - (b + bSize)));
	}

	private static Company OtherCompany(Company actor)
	{
		var all = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] != actor)
			{
				return all[i];
			}
		}
		return null;
	}

	private static ContractRecord LastContract(Func<ContractRecord, bool> fits)
	{
		ContractRecord last = null;
		foreach (var contract in ContractRegistry.Snapshot())
		{
			last = fits(contract) && (last == null || contract.Id > last.Id) ? contract : last;
		}
		return last;
	}

	private static string ContractKey(string supplier, string customer, int itemId)
	{
		return $"{ContractPrefix}{NumberOf(supplier)}/{NumberOf(customer)}/{itemId}";
	}

	private static int NumberOf(string companyGuid)
	{
		return CompanyRegistry.GameCompany(CompanyRegistry.ByGuid(companyGuid))?.Id ?? 0;
	}

	// null — цель не из этого файла
	private static string ProbeContractTarget(string target)
	{
		int colon = target.IndexOf(':');
		string[] parts = colon < 0 ? null : target.Substring(colon + 1).Split('/');
		switch (colon < 0 ? null : target.Substring(0, colon + 1))
		{
			case StockPrefix:
				var warehouse = FindBuiltBuilding(parts[0]) as Warehouse;
				return warehouse == null ? $"{target} missing"
					: $"{target} found={(warehouse.Storage?.Item?.AssetId.ToString() == parts[1] ? 1 : 0)} count={warehouse.Storage?.Count ?? 0}";
			case ContractPrefix:
				bool active = LastContract(c => c.Active && ContractKey(c.SupplierGuid, c.CustomerGuid, c.ItemId) == target) != null;
				return $"{target} found={(active ? 1 : 0)}";
			case LicensePrefix:
				return $"{target} found={(CompanyRegions.HasLicense(GuidOfNumber(parts[1]), int.Parse(parts[0])) ? 1 : 0)}";
			case DonePrefix:
				return ProbeDone(target, GuidOfNumber(parts[0]), int.Parse(parts[1]));
			case VehicleRoutePrefix:
				var route = VehicleSync.FindVehiclePublic(int.Parse(parts[0]))?.Route;
				return $"{target} found={(route != null && !RouteSync.ClientCreatedIds.Contains(route.Id) ? 1 : 0)} route={route?.Id ?? 0}";
			default:
				return null;
		}
	}

	// Завершено у владельца и только у него: чужая наука не должна открыться заодно
	private static string ProbeDone(string target, string owner, int research)
	{
		int others = 0;
		var companies = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			string guid = DepositRules.GuidOf(companies[i]);
			others += guid != owner && CompanyResearch.IsCompleted(guid, research) ? 1 : 0;
		}
		return $"{target} found={(CompanyResearch.IsCompleted(owner, research) && others == 0 ? 1 : 0)} others={others}";
	}

	private static string GuidOfNumber(string number)
	{
		return CompanyRegistry.ByGameId(byte.Parse(number))?.Guid;
	}

	// « ct<номер>=<поставщик>><заказчик>/<предмет>/<довольство>/<поставок>/<чем кончился>»
	private static void AppendContracts(StringBuilder line)
	{
		foreach (var contract in ContractRegistry.Snapshot())
		{
			line.Append($" ct{contract.Id}={NumberOf(contract.SupplierGuid)}>{NumberOf(contract.CustomerGuid)}/{contract.ItemId}/")
				.Append(contract.Satisfaction.ToString("0.0", CultureInfo.InvariantCulture))
				.Append($"/{contract.Delivered}/{(contract.Active ? "active" : contract.EndReason)}");
		}
	}
}

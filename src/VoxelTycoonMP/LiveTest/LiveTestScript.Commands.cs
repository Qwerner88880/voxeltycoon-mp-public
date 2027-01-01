using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.UI;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Команды гостя, до которых остальные сценарии не доходят. Каждый шаг зовёт тот же метод игры, что и окно
// или инструмент; «сделано» считается по миру гостя, который меняет только ответ хоста
public sealed partial class LiveTestScript
{
	private const string CommandPrefix = "command:";

	// цель шага → сделано ли то, о чём просили
	private readonly Dictionary<string, Func<bool>> _commandProbes = new();

	private bool RunCommandAction(ScriptAction action, Company actor, bool guest, out string reason)
	{
		if (!guest)
		{
			reason = "command_guest_only";
			return false;
		}
		var (done, change, missing) = action.Kind switch
		{
			"guest_refit" => Refit(),
			"guest_replace" => ReplacementRule(),
			"guest_swap" => SwapPorts(),
			"guest_unlink" => Unlink(),
			"guest_tow" => Tow(),
			"guest_edit" => EditConsist(),
			"guest_flip" => FlipConveyor(actor),
			"guest_deposit" => BuyDepositPlace(actor),
			"guest_electrify" => Electrify(actor),
			"guest_stop" => SwitchVehicle(false),
			"guest_start" => SwitchVehicle(true),
			"guest_filter" => ChangeFilter(actor),
			"guest_link_off" => SwitchStorageLink(false),
			"guest_link_on" => SwitchStorageLink(true),
			"guest_fund" => FundCity(actor),
			"guest_hq" => UpgradeHeadquarters(actor),
			"guest_removal_ask" => AskRemoval(),
			"guest_removal_cancel" => AnswerRemoval(confirm: false),
			"guest_removal_confirm" => AnswerRemoval(confirm: true),
			"guest_removal_status" => (() => !RemovalFlow.HasPendingOp, RemovalFlow.AskLastStatus, null),
			_ => (null, null, "unknown_kind")
		};
		if (missing != null)
		{
			reason = missing;
			return false;
		}
		_actionTarget = $"{CommandPrefix}{action.Kind}:{action.Index}";
		_commandProbes[_actionTarget] = done;
		if (action.Kind is "guest_removal_cancel" or "guest_removal_confirm" or "guest_removal_status")
		{
			// окно закрывается сразу, поэтому «до» и «после» сравнивать нечего: судят снимки и ответ хоста
			change();
			reason = "sent";
			return true;
		}
		return ChangeAndCheck(done, change, guest, out reason);
	}

	private string ProbeCommand(string target)
	{
		return _commandProbes.TryGetValue(target, out var done) ? $"{target} found={(done() ? 1 : 0)}" : null;
	}

	private static List<Vehicle> WorkingVehicles()
	{
		return LazyManager<VehicleManager>.Current.GetAll().ToList()
			.Where(v => v != null && v.IsAttached && !v.IsInDepot && v.Route != null).OrderBy(v => v.Id).ToList();
	}

	private static (Func<bool>, Action, string) Refit()
	{
		foreach (var vehicle in WorkingVehicles())
		{
			for (int i = 0; i < vehicle.Units.Count; i++)
			{
				var unit = vehicle.Units[i];
				var other = LazyManager<StorageManager>.Current.GetStorages(unit.AssetId).ToList()
					.FirstOrDefault(s => unit.Storage != null && s.Item != unit.Storage.Item);
				if (other != null)
				{
					int id = vehicle.Id, index = i;
					return (() => VehicleSync.FindByIdSafe(id)?.Units[index].Storage?.Item == other.Item,
						() => StorageHelper.Set(unit, false, other), null);
				}
			}
		}
		return (null, null, "vehicle_with_another_cargo_not_found");
	}

	private static (Func<bool>, Action, string) ReplacementRule()
	{
		var rules = LazyManager<VehicleReplacementManager>.Current;
		float wanted = rules.GetMoneyThreshold(VehicleType.Car) + 1f;
		return (() => Math.Abs(rules.GetMoneyThreshold(VehicleType.Car) - wanted) < 0.01f,
			() => rules.SetMoneyThreshold(VehicleType.Car, wanted), null);
	}

	private static (Func<bool>, Action, string) SwapPorts()
	{
		foreach (var device in LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<Device>().Where(d => d.IsBuilt))
		{
			var side = device.SpawnConnections.ToList().Where(port => port != null).GroupBy(port => port.IsStart).FirstOrDefault(group => group.Count() > 1);
			if (side == null)
			{
				continue;
			}
			var pair = side.Take(2).ToArray();
			int wanted = device.GetConnectionIndex(pair[1]);
			return (() => device.GetConnectionIndex(pair[0]) == wanted, () => device.SwapConnections(pair[0], pair[1]), null);
		}
		return (null, null, "device_with_two_ports_not_found");
	}

	private static (Func<bool>, Action, string) Unlink()
	{
		var vehicle = WorkingVehicles().LastOrDefault();
		return vehicle == null ? (null, null, "vehicle_on_route_not_found") : (() => vehicle.Route == null, () => EconomyIntents.SendUnlink(vehicle), null);
	}

	// тот же инструмент буксировки, только депо выбрано без мыши
	private sealed class TowTool : TowToDepotTool
	{
		public TowTool(Vehicle vehicle)
			: base(new List<Vehicle> { vehicle })
		{
		}

		public void Pick(Vehicle vehicle, VehicleDepot depot)
		{
			OnPicked(vehicle, depot);
		}
	}

	private static (Func<bool>, Action, string) Tow()
	{
		var depots = LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<VehicleDepot>().Where(d => d.IsBuilt).ToList();
		foreach (var vehicle in WorkingVehicles())
		{
			var depot = depots.FirstOrDefault(d => d.VehicleType == vehicle.Type);
			if (depot != null)
			{
				var tool = new TowTool(vehicle);
				return (() => vehicle.IsInDepot, () => tool.Pick(vehicle, depot), null);
			}
		}
		return (null, null, "vehicle_and_depot_not_found");
	}

	// Машина в депо: последняя часть состава меняется на другую модель. Окно настоящее, нажата его кнопка
	private static (Func<bool>, Action, string) EditConsist()
	{
		foreach (var vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList().Where(v => v.IsInDepot && v.Consist.Items.Count > 0).OrderBy(v => v.Id))
		{
			var depot = vehicle.Depot;
			var old = vehicle.Consist.Items.ToList().Last().Original;
			var other = LazyManager<VehicleRecipeManager>.Current.GetAll().ToList()
				.FirstOrDefault(r => r != old && r.VehicleType == old.VehicleType && !r.Hidden && depot.CanServeVehicleRecipe(r));
			if (other == null)
			{
				continue;
			}
			int id = vehicle.Id;
			return (() => VehicleSync.FindByIdSafe(id)?.Consist.Items.ToList().Last().Original == other, () =>
			{
				// то же, что кнопка правки в окне депо
				var draft = depot.CreateVehicle();
				draft.Name = vehicle.Name;
				draft.CopyConsistFrom(vehicle.Consist, VehicleUnit.CloneOptions.Cargo | VehicleUnit.CloneOptions.Stats, false);
				EditVehicleWindow.ShowFor(vehicle, draft, depot);
				var window = UIManager.Current.FindWindow<EditVehicleWindow>();
				var last = draft.Consist.Items.ToList().Last();
				draft.Consist.Remove(last);
				draft.Consist.Add(other, last.LiveryName);
				AccessTools.Method(typeof(EditVehicleWindow), "DoPrimaryAction").Invoke(window, null);
				window.Close();
			}, null);
		}
		return (null, null, "vehicle_in_depot_not_found");
	}

	// Инструмент разворота без мыши: лента выбрана вызовом, дальше он сам находит всю цепочку
	private static (Func<bool>, Action, string) FlipConveyor(Company actor)
	{
		var tool = new ConveyorFlipperTool();
		var conveyor = FirstOwned<Conveyor>(actor, c => c.PathCount > 0 && !ConveyorHelper.IsImmutable(c));
		if (conveyor == null)
		{
			return (null, null, "conveyor_not_found");
		}
		var path = conveyor.GetPath(0);
		bool wanted = !path.IsFlipped;
		return (() => path.IsFlipped == wanted, () =>
		{
			AccessTools.Method(typeof(ConveyorFlipperTool), "CaptureAll").Invoke(tool, new object[] { path });
			AccessTools.Method(typeof(ConveyorFlipperTool), "FlipAll").Invoke(tool, null);
			tool.Deactivate(false);
		}, null);
	}

	// Инструмент копит рельсы и шлёт их раз в кадр; без мыши последний шаг делаем за него
	private static (Func<bool>, Action, string) Electrify(Company actor)
	{
		var rail = FirstOwned<Rail>(actor, r => !r.Electrified);
		return rail == null ? (null, null, "plain_rail_not_found") : (() => rail.Electrified, () =>
		{
			rail.ElectrificationMode = RailElectrificationMode.Right;
			Patches.Rail_SetElectrificationMode_Patch.FlushPending();
		}, null);
	}

	private static (Func<bool>, Action, string) SwitchVehicle(bool on)
	{
		var vehicle = WorkingVehicles().FirstOrDefault(v => v.IsEnabled != on);
		return vehicle == null ? (null, null, "vehicle_to_switch_not_found") : (() => vehicle.IsEnabled == on, () => vehicle.SetIsEnabled(on), null);
	}

	private static (Func<bool>, Action, string) ChangeFilter(Company actor)
	{
		var item = Manager<AssetLibrary>.Current.GetAll<Item>().ToList().First();
		var filter = FirstOwned<ConveyorFilter>(actor, f => f.Filter != item);
		if (filter != null)
		{
			return (() => filter.Filter == item, () => filter.Filter = item, null);
		}
		var connector = FirstOwned<ConveyorConnector>(actor, c => c.Filter != item);
		return connector == null ? (null, null, "filter_not_found") : (() => connector.Filter == item, () => connector.Filter = item, null);
	}

	private static (Func<bool>, Action, string) SwitchStorageLink(bool on)
	{
		var network = LazyManager<StorageNetworkManager>.Current;
		foreach (var source in LazyManager<BuildingManager>.Current.GetAll().ToList().Where(b => b.IsBuilt).OfType<IStorageNetworkNode>())
		{
			var target = network.GetTargetNodes(source).ToList().FirstOrDefault(t => network.GetIsEnabled(source, t) != on);
			if (target != null)
			{
				return (() => network.GetIsEnabled(source, target) == on, () => network.SetIsEnabled(source, target, on), null);
			}
		}
		return (null, null, "storage_link_not_found");
	}

	private static (Func<bool>, Action, string) FundCity(Company actor)
	{
		var city = Manager<CityManager>.Current.Cities.ToList().FirstOrDefault(c => c.AcceptsFunding && actor.HasEnoughMoney(c.FundPrice));
		return city == null ? (null, null, "city_to_fund_not_found")
			: (() => !city.AcceptsFunding, () => Patches.CityFundIntentSender.SendCityFund(city, 0), null);
	}

	private static (Func<bool>, Action, string) UpgradeHeadquarters(Company actor)
	{
		var office = actor.Headquarters;
		if (office == null || !office.CanUpgrade())
		{
			return (null, null, office == null ? "no_headquarters" : $"worth_{actor.Value:0}_of_{office.GetCompanyValue(office.Level + 1):0}");
		}
		int before = office.Level;
		return (() => office.Level > before, () => Patches.HqUpgradeIntentSender.Send((byte)actor.Id), null);
	}

	private static (Func<bool>, Action, string) BuyDepositPlace(Company actor)
	{
		string mine = DepositRules.GuidOf(actor);
		var deposit = Manager<DepositManager>.Current.GetAll().ToList().Where(d => d != null && DepositClaims.CanPurchase(d.Id, mine)).OrderBy(d => d.Id).FirstOrDefault();
		if (deposit == null)
		{
			return (null, null, "deposit_not_found");
		}
		int before = DepositClaims.PurchasesOf(deposit.Id, mine);
		int loans = Math.Max(0, (int)Math.Ceiling((DepositClaims.NextPrice(deposit.Id, mine) - actor.Money) / actor.LoanStep) + 1);
		if (loans > 0 && !actor.CanBorrow(loans))
		{
			return (null, null, "deposit_unaffordable");
		}
		return (() => DepositClaims.PurchasesOf(deposit.Id, mine) > before, () =>
		{
			if (loans > 0)
			{
				actor.Borrow(loans);
			}
			EconomyIntents.PurchaseDepositSlot(deposit.Id);
		}, null);
	}

	// Станция на чужом маршруте: хост обязан не сносить её сразу, а спросить. В общем режиме бульдозер сносит без
	// вопроса, поэтому просьба ставится в ту же очередь, что и в раздельном (RemovalFlow.ShouldBlockLocalRemoval)
	private (Func<bool>, Action, string) AskRemoval()
	{
		var locations = LazyManager<VehicleDestinationLocationManager>.Current;
		_askedRemoval = Stations(false).OrderBy(station => station.Location == null ? 0 : locations.GetServicedVehicles(station.Location).Count).FirstOrDefault(station =>
		{
			var report = OperationImpact.ValidateRemoval(new List<Building> { station }, null);
			return !report.IsForbidden && report.HasConsequences;
		});
		return _askedRemoval == null
			? (null, null, "station_on_route_not_found")
			: (() => RemovalConfirmDialog.Window != null, () => RemovalFlow.PendingRemovals.Add(_askedRemoval), null);
	}

	private VehicleStation _askedRemoval;

	// Станцию с поездом на путях хост снести не даст, и будет прав: согласие ждёт, пока поезд уедет
	private bool TrainAtAskedStation()
	{
		return _askedRemoval != null && Stations(true).Contains(_askedRemoval);
	}

	private (Func<bool>, Action, string) AnswerRemoval(bool confirm)
	{
		var window = RemovalConfirmDialog.Window;
		if (window == null)
		{
			return (null, null, "removal_dialog_not_open");
		}
		if (confirm && !RemovalFlow.HasPendingOp)
		{
			// в окне запрета кнопки согласия нет
			return (null, null, "removal_forbidden_by_host");
		}
		var station = _askedRemoval;
		return (() => RemovalConfirmDialog.Window == null && !RemovalFlow.HasPendingOp && confirm == (station == null || !station.IsBuilt), () =>
		{
			if (confirm)
			{
				window.OnConfirm();
			}
			else
			{
				window.OnCancel();
			}
		}, null);
	}
}

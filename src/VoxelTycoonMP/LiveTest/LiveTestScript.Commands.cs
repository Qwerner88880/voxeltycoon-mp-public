using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Deposits;
using VoxelTycoon.Electricity;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Команды гостя, до которых остальные сценарии не доходят. Каждый шаг зовёт тот же метод игры, что и окно
// или инструмент; «сделано» считается по миру гостя, который меняет только ответ хоста
public sealed partial class LiveTestScript
{
	private const string CommandPrefix = "command:";

	private const string PlacedPole = "base/wooden.pole";

	// цель шага → сделано ли то, о чём просили
	private readonly Dictionary<string, Func<bool>> _commandProbes = new();

	private bool RunCommandAction(ScriptAction action, Company actor, bool guest, out string reason)
	{
		if (action.Kind == "place_poles")
		{
			var poles = PlacePoles(2);
			_actionTarget = "building:" + KeyOfBuilding(poles[1]);
			reason = "ok";
			return true;
		}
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
			"guest_wire" => ConnectPoles(),
			"guest_unlink" => Unlink(),
			"guest_tow" => Tow(),
			"guest_deposit" => BuyDepositPlace(actor),
			"guest_removal_ask" => AskRemoval(),
			"guest_removal_cancel" => AnswerRemoval(confirm: false),
			"guest_removal_confirm" => AnswerRemoval(confirm: true),
			_ => (null, null, "unknown_kind")
		};
		if (missing != null)
		{
			reason = missing;
			return false;
		}
		_actionTarget = $"{CommandPrefix}{action.Kind}:{action.Index}";
		_commandProbes[_actionTarget] = done;
		if (action.Kind is "guest_removal_cancel" or "guest_removal_confirm")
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

	private static (Func<bool>, Action, string) ConnectPoles()
	{
		var poles = LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<Pole>()
			.Where(pole => pole.IsBuilt && pole._wires.Count == 0 && pole.AssetId == AssetIdOf(PlacedPole)).ToList();
		if (poles.Count < 2)
		{
			return (null, null, "free_poles_not_found");
		}
		return (() => WireSync.Joined(poles[0], poles[1]), () => poles[0].ConnectTo(poles[1]).Apply(), null);
	}

	private static int AssetIdOf(string uri) => Manager<AssetLibrary>.Current.Get<Pole>(uri).AssetId;

	private static (Func<bool>, Action, string) Unlink()
	{
		var vehicle = WorkingVehicles().FirstOrDefault(v => v.Route.Vehicles.Count > 1);
		return vehicle == null ? (null, null, "shared_route_not_found") : (() => vehicle.Route == null, () => EconomyIntents.SendUnlink(vehicle), null);
	}

	private static (Func<bool>, Action, string) Tow()
	{
		var depots = LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<VehicleDepot>().Where(d => d.IsBuilt).ToList();
		foreach (var vehicle in WorkingVehicles())
		{
			var depot = depots.FirstOrDefault(d => d.VehicleType == vehicle.Type);
			if (depot != null)
			{
				var tool = new TowToDepotTool(new List<Vehicle> { vehicle });
				return (() => vehicle.IsInDepot, () => AccessTools.Method(typeof(TowToDepotTool), "OnPicked").Invoke(tool, new object[] { vehicle, depot }), null);
			}
		}
		return (null, null, "vehicle_and_depot_not_found");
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
		_askedRemoval = Stations(false).FirstOrDefault(station =>
		{
			var report = OperationImpact.ValidateRemoval(new List<Building> { station }, null);
			return !report.IsForbidden && report.HasConsequences;
		});
		return _askedRemoval == null
			? (null, null, "station_on_route_not_found")
			: (() => RemovalConfirmDialog.Window != null, () => RemovalFlow.PendingRemovals.Add(_askedRemoval), null);
	}

	private Building _askedRemoval;

	private (Func<bool>, Action, string) AnswerRemoval(bool confirm)
	{
		var window = RemovalConfirmDialog.Window;
		if (window == null)
		{
			return (null, null, "removal_dialog_not_open");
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

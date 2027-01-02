using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Recipes;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP;

// Шахты и устройства в сценарии: вкл/выкл (mine_off/on, device_off/on) и рецепт устройства
// (recipe_clear/set). Те же сеттеры, что у окна здания, поэтому работают патчи мода. Цель —
// «enabled:<актив>@x,y,z» (found=1 — включено) или «recipe:<актив>@x,y,z/<рецепт>» (found=1 —
// у устройства ровно этот рецепт, 0 — без рецепта). Здание обе стороны выбирают одинаково:
// первое по координатам в компании
public sealed partial class LiveTestScript
{
	private const string EnabledPrefix = "enabled:";

	private const string RecipePrefix = "recipe:";

	// сигналы, шахты, устройства и рецепты — одна таблица для хоста и гостя
	private bool RunStateAction(ScriptAction action, Company actor, bool guest, out string reason)
	{
		switch (action.Kind)
		{
			case "build_signal":
				return BuildSignal(action, actor, guest, out reason);
			case "remove_signal":
				return RemoveSignal(action, guest, out reason);
			case "mine_off":
			case "mine_on":
				return SwitchMine(actor, action.Kind == "mine_on", guest, out reason);
			case "device_off":
			case "device_on":
				return SwitchDevice(actor, action.Kind == "device_on", guest, out reason);
			case "recipe_clear":
			case "recipe_set":
				return ChangeRecipe(actor, action.Kind == "recipe_clear", guest, out reason);
			case "storage_set":
				return SetStorage(actor, guest, out reason);
			case "switch_mode":
				return SwitchMode(action, guest, out reason);
			case "research_set":
				return SetResearch(actor, guest, out reason);
			case "foreign_research":
				return SetForeignResearch(actor, guest, out reason);
			case "foreign_demolish":
				return DemolishForeign(actor, guest, out reason);
			case "terraform":
				return RunWalkTerraform(actor, guest, out reason);
			case "tnt":
				return RunTnt(action, actor, guest, out reason);
			case "build_crossing":
				return BuildCrossing(actor, guest, out reason);
			case "build_hq":
				var office = LazyManager<BuildingRecipeManager>.Current.GetAll().ToList().Find(recipe => recipe?.Building is Headquarters);
				return PlaceBuilding(action, actor, office, out _, out reason);
			case "crash":
				return Crash(action.Name, guest, out reason);
			case "remove_wreck":
				return RemoveWreck(guest, out reason);
			case "stale_flip":
				return KeepTrainsFlipping(out reason);
			case "demolish_crossing":
				return DemolishCrossing(guest, out reason);
			case "build_wired_rail":
				return BuildWiredRail(action, actor, guest, out reason);
			case "cut_wired_rail":
			case "demolish_wired_rail":
				return RemoveWiredRail(action.Kind == "cut_wired_rail", guest, out reason);
			case "water_dig":
				return DigWater(actor, guest, out reason);
			case var command when command.StartsWith("guest_", StringComparison.Ordinal):
				return RunCommandAction(action, actor, guest, out reason);
			default:
				return RunContractAction(action, actor, guest, out reason);
		}
	}

	// Дальние цели состояния: вкл/выкл, рецепт и содержимое склада — здания вне зоны
	// камеры гостя доходят полным срезом раз в 20 с, пробный снимок ставится и через 25 с
	private static bool IsFarStateTarget(string target)
	{
		return target != null && (target.StartsWith(EnabledPrefix, StringComparison.Ordinal)
			|| target.StartsWith(RecipePrefix, StringComparison.Ordinal)
			|| target.StartsWith(StoragePrefix, StringComparison.Ordinal));
	}

	private bool SwitchMine(Company actor, bool on, bool guest, out string reason)
	{
		var mine = FirstOwned<Mine>(actor, null);
		if (mine == null)
		{
			reason = "mine_not_found";
			return false;
		}
		_actionTarget = EnabledPrefix + KeyOfBuilding(mine);
		return ChangeAndCheck(() => mine.IsEnabled == on, () => mine.IsEnabled = on, guest, out reason);
	}

	private bool SwitchDevice(Company actor, bool on, bool guest, out string reason)
	{
		var device = FirstOwned<Device>(actor, null);
		if (device == null)
		{
			reason = "device_not_found";
			return false;
		}
		_actionTarget = EnabledPrefix + KeyOfBuilding(device);
		return ChangeAndCheck(() => device.IsEnabled == on, () => device.IsEnabled = on, guest, out reason);
	}

	private bool ChangeRecipe(Company actor, bool clear, bool guest, out string reason)
	{
		var device = FirstOwned<Device>(actor, d => RecipeFor(d) != null);
		if (device == null)
		{
			reason = "recipe_device_not_found";
			return false;
		}
		var wanted = clear ? null : RecipeFor(device);
		_actionTarget = $"{RecipePrefix}{KeyOfBuilding(device)}/{RecipeFor(device).AssetId}";
		return ChangeAndCheck(() => device.Recipe == wanted, () => device.Recipe = wanted, guest, out reason);
	}

	// Гость сам не меняет: значение приходит от хоста. Уже стоящее значение ничего бы не проверило
	private static bool ChangeAndCheck(Func<bool> done, Action change, bool guest, out string reason)
	{
		if (done())
		{
			reason = "already_in_state";
			return false;
		}
		change();
		if (done() == guest)
		{
			reason = guest ? "guest_changed_locally" : "not_changed";
			return false;
		}
		reason = guest ? "sent" : "ok";
		return true;
	}

	private static string KeyOfBuilding(Building building)
	{
		return $"{building.AssetId}@{building.Position.X},{building.Position.Y},{building.Position.Z}";
	}

	private static T FirstOwned<T>(Company company, Func<T, bool> fits) where T : Building
	{
		var all = LazyManager<BuildingManager>.Current.GetAll();
		T chosen = null;
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] is not T building || !building.IsBuilt || building.Company != company
				|| (fits != null && !fits(building)))
			{
				continue;
			}
			if (chosen == null || Before(building.Position, chosen.Position))
			{
				chosen = building;
			}
		}
		return chosen;
	}

	private static bool Before(Xyz a, Xyz b)
	{
		if (a.X != b.X)
		{
			return a.X < b.X;
		}
		return a.Z != b.Z ? a.Z < b.Z : a.Y < b.Y;
	}

	// открытый рецепт устройства с наименьшим номером; null — выбирать не из чего
	private static Recipe RecipeFor(Device device)
	{
		var recipes = Manager<RecipeManager>.Current.GetRecipes();
		Recipe chosen = null;
		for (int i = 0; i < recipes.Count; i++)
		{
			var recipe = recipes[i];
			if (recipe.Target == device.SharedData.RecipeTarget && recipe.IsCompatible(device)
				&& ResearchHelper.IsUnlocked(recipe.Research)
				&& (chosen == null || recipe.AssetId < chosen.AssetId))
			{
				chosen = recipe;
			}
		}
		return chosen;
	}

	private static string ProbeEnabled(string target)
	{
		var building = FindBuiltBuilding(target.Substring(EnabledPrefix.Length));
		bool on = building is Mine mine ? mine.IsEnabled : building is Device device && device.IsEnabled;
		// пропавшее здание — не «выключено»: проба тогда без found, судить её нечем
		return building == null ? $"{target} missing" : $"{target} found={(on ? 1 : 0)}";
	}

	private static string ProbeRecipe(string target)
	{
		int slash = target.LastIndexOf('/');
		var device = FindBuiltBuilding(target.Substring(RecipePrefix.Length, slash - RecipePrefix.Length)) as Device;
		if (device == null)
		{
			return $"{target} missing";
		}
		int recipe = device.Recipe?.AssetId ?? 0;
		return recipe == 0 ? $"{target} found=0"
			: recipe.ToString() == target.Substring(slash + 1) ? $"{target} found=1" : $"{target} other={recipe}";
	}
}

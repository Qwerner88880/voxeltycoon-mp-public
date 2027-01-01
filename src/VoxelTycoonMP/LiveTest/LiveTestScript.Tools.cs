using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoon.MainMenu.UI;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Инструмент взрыва целиком (цена, списание, снос дорог переезда), пункты меню и вкладка настроек,
// самописец машин и городов. Шаги исполняет только названная сторона, судит их читающий журнал:
//   tnt_tool  name=<радиус>|crossing|refuse  взрыв тем же путём, что щелчок игрока
//   tool_state    деньги компаний, рельеф и число построек вокруг точки поиска
//   game_menu     name=show|hide  меню паузы и его пункты
//   host_pause  name=on|off — пауза хоста при играющем госте
//   mods_window — окно отказа из-за модов: названия спрашиваются у Steam, подписка не нажимается
//   host_save  хост сохраняет мир
//   grant  хост добавляет денег компании гостя
//   report  нажать «Собрать отчёт» в окне настроек мода; архив ложится в папку логов стороны
//   look_here  метка «посмотри сюда»; preview  name=show|hide  призрак стройки (LiveTestScript.Presence.cs)
//   settings_tab  name=show|hide  последняя вкладка окна настроек
public sealed partial class LiveTestScript
{
	private const int ToolDigestRadius = 150;

	private const float WatchInterval = 5f;

	private long _watchSlot;

	private static bool IsToolKind(string kind)
	{
		return kind == "tnt_tool" || kind == "tool_state" || kind == "game_menu" || kind == "settings_tab" || kind == "report" || kind == "grant"
			|| kind == "look_here" || kind == "preview" || kind == "host_pause" || kind == "host_save" || kind == "mods_window";
	}

	private bool RunToolAction(ScriptAction action, out string reason)
	{
		_actionTarget = action.Name;
		reason = "ok";
		switch (action.Kind)
		{
			case "tnt_tool":
				return UseTntTool(action.Name, out reason);
			case "look_here":
				return ShareLook(out reason);
			case "preview":
				return HoldPreview(action.Name == "show", out reason);
			case "game_menu":
				return ShowGameMenu(action.Name == "show", out reason);
			case "settings_tab":
				return ShowSettingsTab(action.Name == "show", out reason);
			case "host_pause":
				return PauseGame(action.Name == "on", out reason);
			case "host_save":
				reason = MpWorldSave.Save("Multiplayer") == null ? "save_failed" : "ok";
				return reason == "ok";
			case "grant":
				return GrantToGuest(out reason);
			case "mods_window":
				ShowModsWindow();
				return true;
			case "report":
				return PressReportButton(out reason);
		}
		LogToolState(action.Index);
		return true;
	}

	// Мод из Workshop со слов хоста (настоящее название придёт от Steam), несуществующий номер и локальный мод
	private static void ShowModsWindow()
	{
		var report = new ModCompatibility.Report();
		report.Add("3821840070", "name from the host", missing: true);
		report.Add("99999", "no such item", missing: true);
		report.Add("my_local_mod", "Local mod of the host", missing: true);
		ModCompatibility.ShowProblem(report);
	}

	private bool UseTntTool(string mode, out string reason)
	{
		Xyz center;
		int radius = 1;
		if (mode == "crossing")
		{
			if (_crossingCells.Count < 2)
			{
				reason = "no_crossing_built_here";
				return false;
			}
			// воронка задевает только крайний кусок дороги, рельсы — нет
			Xyz end = _crossingCells[0];
			Xyz edge = end + (end - _crossingCells[1]);
			center = new Xyz(edge.X, Manager<WorldManager>.Current.GetGroundHeight(new Xz(edge.X, edge.Z)), edge.Z);
		}
		else
		{
			radius = mode == "refuse" ? 3 : int.Parse(mode);
			if (!TryFindEmptyGround(Math.Min(radius, 48), out center))
			{
				reason = "empty_ground_not_found";
				return false;
			}
		}
		var tool = new TNTTool();
		tool.Activate();
		try
		{
			return ClickTnt(tool, center, radius, mode == "refuse", out reason);
		}
		finally
		{
			tool.Deactivate(true);
		}
	}

	// Место, где воронка не задевает ни одной постройки: занятую землю игра взрывать не даёт
	private static bool TryFindEmptyGround(int radius, out Xyz center)
	{
		var world = Manager<WorldManager>.Current;
		var regions = Manager<RegionManager>.Current;
		var home = regions.HomeRegion.Center;
		var taken = new List<Building>(LazyManager<BuildingManager>.Current.GetAll().ToList());
		taken.RemoveAll(building => building is Plant);
		for (int step = 0; step < 3600; step++)
		{
			// сетка 60x60 с шагом 6 вокруг домашнего региона
			var cell = new Xz(home.X + (step % 60 - 30) * 6, home.Z + (step / 60 - 30) * 6);
			bool open = regions.IsUnlocked(cell) && regions.IsUnlocked(new Xz(cell.X - radius, cell.Z - radius))
				&& regions.IsUnlocked(new Xz(cell.X + radius, cell.Z + radius));
			if (open)
			{
				int ground = world.GetGroundHeight(cell);
				center = new Xyz(cell.X, ground, cell.Z);
				int reach = radius + 2;
				if (ground > 0 && !world.GetVoxel(center).IsLiquid && !taken.Exists(building => building != null
					&& building.Position.X + building.Size.X > cell.X - reach && building.Position.X < cell.X + reach
					&& building.Position.Z + building.Size.Z > cell.Z - reach && building.Position.Z < cell.Z + reach))
				{
					return true;
				}
			}
		}
		center = default;
		return false;
	}

	private bool ClickTnt(TNTTool tool, Xyz center, int radius, bool wrongPrice, out string reason)
	{
		tool.Radius = radius;
		CallTool(tool, "UpdateSelection", center, Color.white);
		var priceField = ToolField(typeof(TNTTool), "_price");
		double price = (double)priceField.GetValue(tool);
		var roads = (List<Road>)ToolField(typeof(TNTTool), "_additionalCrossingRoads").GetValue(tool);
		var check = new object[] { false, null };
		bool allowed = (bool)CallTool(tool, "CanRemoveBuildings", check);
		if (wrongPrice)
		{
			price += 777.0;
			priceField.SetValue(tool, price);
		}
		var company = Company.Current;
		double before = company.Money;
		int extra = roads.Count;
		bool paid = ToolHelper.Execute(allowed, price, BudgetItem.Buildings, center + Vector3.up, null, null);
		double charged = company.Money;
		if (paid)
		{
			CallTool(tool, "Detonate", center);
		}
		MpLog.Info($"LIVETEST-TNTTOOL t={_gameAtSeconds:0} role={LiveTest.Role} at={center.X},{center.Y},{center.Z} asked={radius} radius={tool.Radius} "
			+ $"price={Invariant(price)} extraRoads={extra} allowed={allowed} why={check[1] ?? "-"} paid={paid} before={Invariant(before)} "
			+ $"charged={Invariant(charged)} after={Invariant(company.Money)} ground={Manager<WorldManager>.Current.GetGroundHeight(new Xz(center.X, center.Z))}");
		reason = paid ? "ok" : allowed ? "no_money" : "not_allowed";
		return paid;
	}

	private static FieldInfo ToolField(Type owner, string name)
	{
		return owner.GetField(name, AnyMember);
	}

	private static object CallTool(object tool, string method, params object[] arguments)
	{
		return tool.GetType().GetMethod(method, AnyMember).Invoke(tool, arguments);
	}

	private static void LogToolState(int id)
	{
		var world = Manager<WorldManager>.Current;
		Xz center = Manager<RegionManager>.Current.HomeRegion.Center;
		uint ground = 2166136261u;
		uint color = 2166136261u;
		var heights = new System.Text.StringBuilder();
		for (int x = center.X - ToolDigestRadius; x <= center.X + ToolDigestRadius; x++)
		{
			for (int z = center.Z - ToolDigestRadius; z <= center.Z + ToolDigestRadius; z++)
			{
				int height = world.GetGroundHeight(new Xz(x, z));
				Color32 shade = world.GetVoxel(new Xyz(x, height, z)).Color;
				ground = Mix(ground, height);
				heights.Append($"{x} {z} {height} {world.GetHeight(new Xz(x, z))} {shade.r:x2}{shade.g:x2}{shade.b:x2}\n");
				color = Mix(color, shade.r | shade.g << 8 | shade.b << 16);
			}
		}
		File.WriteAllText(Path.Combine(LiveTest.RunDirectory, LiveTest.Role, $"heights-{id}.txt"), heights.ToString());
		int roads = 0;
		int others = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is Road)
			{
				roads++;
			}
			else
			{
				others++;
			}
		}
		string money = "";
		var companies = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			money += $" c{companies[i].Id}={Invariant(companies[i].Money)}";
		}
		MpLog.Info($"LIVETEST-TOOLSTATE id={id} role={LiveTest.Role} center={center.X},{center.Z} ground={ground:x8} color={color:x8} "
			+ $"roads={roads} others={others} crossings={LevelCrossings.Sections().Count}{money}");
	}

	private static bool ShowGameMenu(bool show, out string reason)
	{
#if GAME_089
		// окно меню 0.89 создаётся заново при каждом открытии, своего поля у него нет
		reason = "unsupported_game";
		return false;
#else
		var menu = ToolField(typeof(VoxelTycoon.Game.GameUI), "_inGameMenu")?.GetValue(VoxelTycoon.Game.GameUI.Current) as InGameMenuFrame;
		reason = menu != null ? "ok" : "menu_missing";
		if (menu == null)
		{
			return false;
		}
		if (!show)
		{
			menu.Hide();
			return true;
		}
		menu.Show();
		LogMenuItems("pause", menu);
		return true;
#endif
	}

	// Пункты меню сверху вниз: подпись, вторая строка и выравнивание
	internal static void LogMenuItems(string which, Component root)
	{
		var line = "";
		foreach (var item in root.GetComponentsInChildren<MainMenuItem>(true))
		{
			line += $" [{item.Text}{(item.SecondaryText != null ? "/" + item.SecondaryText : "")} {item.GetComponent<VerticalLayoutGroup>()?.childAlignment}]";
		}
		MpLog.Info($"LIVETEST-MENU which={which} role={LiveTest.Role} items={line}");
	}

	private static float _scaleBeforePause;

	// Кнопка паузы игры: масштаб времени 0 и обратно прежний
	private static bool PauseGame(bool on, out string reason)
	{
		var time = LazyManager<TimeManager>.Current;
		if (on)
		{
			_scaleBeforePause = time.TimeScale;
		}
		time.TimeScale = on ? 0f : _scaleBeforePause;
		reason = time.Paused == on ? "ok" : "pause_not_applied";
		return time.Paused == on;
	}

	// Хост пополняет компанию гостя: иначе лицензия и стройка в одном сценарии ей не по карману
	private static bool GrantToGuest(out string reason)
	{
		Company other = null;
		var companies = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			other = companies[i] != Company.Current ? companies[i] : other;
		}
		reason = !LiveTest.IsHost ? "grant_host_only" : other == null ? "company_not_found" : "ok";
		if (reason == "ok")
		{
			other.AddMoney(2000000.0, BudgetItem.Other);
		}
		return reason == "ok";
	}

	internal static bool PressButton(string labelKey)
	{
		string label = MpStrings.Get(labelKey);
		var button = Array.Find(UnityEngine.Object.FindObjectsOfType<Button>(),
			candidate => Array.Exists(candidate.GetComponentsInChildren<Text>(true), text => text.text == label));
		MpLog.Info($"LIVETEST: button '{labelKey}' pressed={(button != null ? 1 : 0)}");
		button?.onClick.Invoke();
		return button != null;
	}

	// Настоящая кнопка окна: шаг видит и то, что она вообще построена
	internal static bool PressReportButton(out string reason)
	{
		MpSettingsWindow.Open();
		var window = UIManager.Current.FindWindow<MpSettingsWindow>();
		string label = MpStrings.Get("mp_report_build");
		var button = window == null ? null : Array.Find(window.GetComponentsInChildren<Button>(true),
			candidate => Array.Exists(candidate.GetComponentsInChildren<Text>(true), text => text.text == label));
		reason = window == null ? "window_missing" : button == null ? "button_missing" : "ok";
		button?.onClick.Invoke();
		return button != null;
	}

	private static bool ShowSettingsTab(bool show, out string reason)
	{
		reason = "ok";
		var window = UIManager.Current.FindWindow<SettingsWindow>();
		if (!show)
		{
			window?.Close();
			return window != null;
		}
		window = UIManager.Current.CreateFrame<SettingsWindow>(Anchoring.Center);
		window.Show();
		// четыре вкладки игры и наша последняя
		int tabs = 5;
		window.SelectedTab = tabs - 1;
		var root = GameObject.Find("MpSettingsTabRoot");
		var texts = root != null ? root.GetComponentsInChildren<Text>(true) : Array.Empty<Text>();
		string shown = string.Join(" | ", Array.ConvertAll(texts, text => text.text));
		MpLog.Info($"LIVETEST-SETTINGS role={LiveTest.Role} tabs={tabs} selected={window.SelectedTab} texts={texts.Length}: {shown.Replace("\n", " ")}");
		if (texts.Length == 0)
		{
			reason = "tab_empty";
		}
		return texts.Length > 0;
	}

	// Обе стороны пишут в одни и те же секунды часов компьютера: строки сравниваются попарно
	private void WatchVehiclesAndCities()
	{
		long slot = (long)(DateTime.UtcNow.TimeOfDay.TotalSeconds / WatchInterval);
		if (slot == _watchSlot)
		{
			return;
		}
		_watchSlot = slot;
		var line = "";
		var vehicles = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < vehicles.Count; i++)
		{
			var vehicle = vehicles[i];
			if (vehicle != null && vehicle.IsAttached)
			{
				line += $" v{vehicle.Id}:{vehicle.Velocity:0.0}/{vehicle.Power01:0.00}/{vehicle.Brake01:0.00}";
			}
		}
		MpLog.Info($"LIVETEST-EFFORT slot={slot} role={LiveTest.Role}{line}");
		line = "";
		var cities = Manager<CityManager>.Current.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			line += $" {city.Id}:{city.Satisfaction:0.000}/{city.GrowIntervalDays:0.0}/{city.Status}";
		}
		int pending = 0;
		foreach (var depot in LazyManager<BuildingManager>.Current.GetAll<VehicleDepot>().ToList())
		{
			pending += depot.VehiclesPending ? 1 : 0;
		}
		MpLog.Info($"LIVETEST-CITIES slot={slot} role={LiveTest.Role} depotsPending={pending}{line}");
	}
}

using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.MainMenu.UI;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Обновление игры 0.90.0.1 (29.12.2026): удалён InGameMenuPopup, сменились
// MainMenuFrame.AddMenuItem → MainMenuItem.Create, SettingsWindow.AddPage(string, Action),
// TNTTool стал платным и сносит дополнительные дороги переездов.
internal static class UpdateCompat0901Tests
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
		Console.WriteLine("== UPDATE 2026-12-29 (0.90.0.1): compatibility ==");

		// 1. InGameMenuPopup удалён; новый патч на InGameMenuFrame.InitializeFrame/_menu.
		Check("InGameMenuFrame есть, InGameMenuPopup удалён",
			typeof(InGameMenuFrame) != null
			&& typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches.InGameMenuPopup_AddItems_Patch") == null);
		Check("InGameMenuFrame имеет InitializeFrame и поле _menu",
			typeof(InGameMenuFrame).GetMethod("InitializeFrame", Any) != null
			&& typeof(InGameMenuFrame).GetField("_menu", Any) != null);
		Check("InGameMenuFrame-патч зарегистрирован и использует MainMenuItem.Create/_menu",
			Array.IndexOf(ModEntry.PatchClasses, typeof(InGameMenuFrame_InitializeFrame_Patch)) >= 0
			&& Source("src/VoxelTycoonMP.Patches/Windows/Common/InGameMenuFrame_InitializeFrame_Patch.cs")
				.Contains("AccessTools.Field(typeof(InGameMenuFrame), \"_menu\")")
			&& Source("src/VoxelTycoonMP.Patches/Windows/Common/InGameMenuFrame_InitializeFrame_Patch.cs")
				.Contains("MainMenuItem.Create(items, MpStrings.Get(\"mp_menu_item\")"));

		// 2. MainMenuFrame: старых AddMenuItem нет, есть AddMenuItems(Transform) + MainMenuItem.Create.
		Check("MainMenuFrame.AddMenuItems(Transform) и MainMenuItem.Create(Transform,string,Action)",
			typeof(MainMenuFrame).GetMethod("AddMenuItems", Any, null, new[] { typeof(Transform) }, null) != null
			&& typeof(MainMenuFrame).GetMethod("AddMenuItem", Any) == null
			&& typeof(MainMenuItem).GetMethod("Create", Any, null,
				new[] { typeof(Transform), typeof(string), typeof(Action) }, null) != null
			&& typeof(MainMenuItem).GetProperty("SecondaryText", Any) != null);
		string mainMenu = Source("src/VoxelTycoonMP.Patches/Windows/Menu/MainMenuFrame_AddMenuItems_Patch.cs");
		Check("MainMenuFrame-патч: MainMenuItem.Create + SecondaryText, без AddMenuItemMethod",
			mainMenu.Contains("MainMenuItem.Create(items, MpStrings.Get(\"mp_title\")")
			&& mainMenu.Contains("hostMenuItem.SecondaryText = MpStrings.Get(\"mp_resume_world\")")
			&& mainMenu.Contains("reconnectMenuItem.SecondaryText = MpStrings.Get(\"mp_reconnect_sub\"")
			&& !mainMenu.Contains("AddMenuItemMethod"));

		// 3. SettingsWindow.AddPage(string, Action<SettingsControl>).
		Check("SettingsWindow.AddPage(string, Action<SettingsControl>) и нет старого AddPage(string)",
			typeof(SettingsWindow).GetMethod("AddPage", Any, null,
				new[] { typeof(string), typeof(Action<SettingsControl>) }, null) != null
			&& typeof(SettingsWindow).GetMethod("AddPage", Any, null, new[] { typeof(string) }, null) == null);
		Check("SettingsWindow-патч передаёт Action<SettingsControl> в новый AddPage",
			Source("src/VoxelTycoonMP.Patches/Windows/Menu/SettingsWindow_InitializeFrame_Patch.cs")
				.Contains("typeof(Action<SettingsControl>)")
			&& Source("src/VoxelTycoonMP.Patches/Windows/Menu/SettingsWindow_InitializeFrame_Patch.cs")
				.Contains("Action<SettingsControl> setup = control =>"));
		Check("TabbedRichWindow.Tabs и SettingsControl.ContentHost на месте",
			typeof(VoxelTycoon.UI.Windows.TabbedRichWindow).GetProperty("Tabs", Any) != null
			&& typeof(SettingsControl).GetProperty("ContentHost", Any) != null);

		// 4. TNT 0.90.0.1: цена/дополнительные дороги переездов.
		Check("TNTTool.Detonate/_price/_additionalCrossingRoads/CollectRemovalTargetsAndGetPrice",
			typeof(TNTTool).GetMethod("Detonate", Any, null, new[] { typeof(Xyz) }, null) != null
			&& typeof(TNTTool).GetField("_price", Any) != null
			&& typeof(TNTTool).GetField("_additionalCrossingRoads", Any) != null
			&& typeof(TNTTool).GetMethod("CollectRemovalTargetsAndGetPrice", Any, null,
				new[] { typeof(Xyz) }, null) != null);
		Check("TNTTool_Detonate_Patch зарегистрирован; TntPlan умеет строить план",
			Array.IndexOf(ModEntry.PatchClasses, typeof(TNTTool_Detonate_Patch)) >= 0
			&& typeof(TntPlan).GetMethod("Compute", Any, null, new[] { typeof(Xyz), typeof(int) }, null) != null
			&& typeof(TntPlan).GetMethod("ResolveRoads", Any, null, new[] { typeof(BuildingRefDto[]) }, null) != null
			&& typeof(TntPlan).GetMethod("RefsOf", Any, null,
				new[] { typeof(System.Collections.Generic.List<VoxelTycoon.Tracks.Roads.Road>) }, null) != null);
		string misc = Source("src/VoxelTycoonMP/Core/Session/MiscIntents.cs");
		string tnt = Source("src/VoxelTycoonMP.Patches/Build/TNT_Explode_Patch.cs");
		string detonate = Source("src/VoxelTycoonMP.Patches/Build/TNTTool_Detonate_Patch.cs");
		string tntPlan = Source("src/VoxelTycoonMP/World/TntPlan.cs");
		Check("TNT-порт: price/crossing roads в intent, host charge и replay",
			misc.Contains("ResearchId == 1")
			&& misc.Contains("TntPlan.Compute(center, radius)")
			&& misc.Contains("TntPriceMatches(msg.Money, plan.Price)")
			&& misc.Contains("MutationJournal.NoteMoney(plan.Price, payer.Id")
			&& misc.Contains("var roadRefs = TntPlan.RefsOf(plan.AdditionalRoads)")
			&& misc.Contains("msg.Obstacles = roadRefs")
			&& misc.Contains("RemoveRoads(TntPlan.ResolveRoads(msg.Obstacles))")
			&& detonate.Contains("TNT_Explode_Patch.HostLocalTnt(center, radius, price, roads, out hostExplosionStarted)")
			&& detonate.Contains("RefundLocal(price)")
			&& detonate.Contains("TntPlan.BuildTntMessage(center, radius, price, TntPlan.RefsOf(roads), true)")
			&& tnt.Contains("internal static void HostLocalTnt")
			&& tntPlan.Contains("ResearchId = paidTool ? 1 : 0")
			&& tntPlan.Contains("Money = price"));
		Check("TNT: хост-локальный Detonate публикует тот же план/цену",
			tnt.Contains("HostLocalTnt")
			&& tnt.Contains("TntPlan.BuildTntMessage(center, radius, price, roadRefs, paidTool)"));

		// 5. Переезды 0.90.0.1: ключевые типы/методы, которые использует LevelCrossings.
		var assembly = typeof(Train).Assembly;
		Check("Переезды: CrossingDeck/CrossingPlan/CrossingSection/LevelCrossing присутствуют",
			assembly.GetType("VoxelTycoon.Tracks.CrossingDeck") != null
			&& assembly.GetType("VoxelTycoon.Tracks.CrossingPlan") != null
			&& assembly.GetType("VoxelTycoon.Tracks.CrossingSection") != null
			&& assembly.GetType("VoxelTycoon.Tracks.LevelCrossing") != null);
		Check("RemoveHelper.AddCrossingRefund и Train.WarnCrossings на месте",
			typeof(VoxelTycoon.Tools.Remover.RemoveHelper).GetMethod("AddCrossingRefund", Any) != null
			&& typeof(Train).GetMethod("WarnCrossings", Any) != null);

		// 6. Поведение TNT-порта (а не только поиск подстрок):
		// подготовка инструмента радиусами 1/12/48 не должна падать NRE
		// (в 6954e9a TntPlan.Compute делал new TNTTool { Radius = ... } → _hotkey.SetCaption).
		foreach (int testRadius in new[] { 1, 12, 48 })
		{
			try
			{
				TNTTool prepared = TntPlan.CreateTool(testRadius);
				Check($"TntPlan.CreateTool({testRadius}) не бросает и даёт радиус {testRadius}",
					prepared != null && prepared.Radius == testRadius);
			}
			catch (Exception ex)
			{
				Check($"TntPlan.CreateTool({testRadius}) не бросает", false,
					ex.GetType().Name + ": " + ex.Message);
			}
		}
		Check("обрезка 60 -> 48 одинакова для инструмента и сообщения",
			TntPlan.ClampRadius(60) == 48
			&& TntPlan.CreateTool(60).Radius == 48
			&& TntPlan.BuildTntMessage(new Xyz(1, 2, 3), 60, 123.5, null, true).BuildPrice == 48);
		Check("ссылки доп. дорог снимаются ДО RemoveRoads (порядок в ApplyTnt)",
			misc.IndexOf("var roadRefs = TntPlan.RefsOf(plan.AdditionalRoads)", StringComparison.Ordinal) >= 0
			&& misc.IndexOf("var roadRefs = TntPlan.RefsOf(plan.AdditionalRoads)", StringComparison.Ordinal)
				< misc.IndexOf("RemoveRoads(plan.AdditionalRoads)", StringComparison.Ordinal));
		Check("гостевой RemoveRoads под DemolitionSync.SuppressSend, хост — без глушения",
			misc.Contains("RemoveRoadsOnGuest(TntPlan.ResolveRoads(msg.Obstacles))")
			&& misc.Contains("DemolitionSync.SuppressSend = true;")
			&& misc.Contains("DemolitionSync.SuppressSend = previous;"));
		Check("Detonate-патч берёт _price/_additionalCrossingRoads из __instance, не TntPlan.Compute",
			detonate.Contains("AccessTools.Field(typeof(TNTTool), \"_price\")")
			&& detonate.Contains("AccessTools.Field(typeof(TNTTool), \"_additionalCrossingRoads\")")
			&& !detonate.Contains("TntPlan.Compute(center"));
		Check("HostLocalTnt обрезает радиус до взрыва/рассылки",
			tnt.Contains("internal static void HostLocalTnt")
			&& tnt.Contains("radius = TntPlan.ClampRadius(radius);")
			&& tnt.Contains("MiscIntents.ExplodeTntAt(center.X, center.Y, center.Z, radius);")
			&& tnt.Contains("PublishHostEvent(center, radius, price, refs, true);"));
		Check("TNTTool_RadiusLimit_Patch ограничивает сетевой радиус 60 -> 48",
			Array.IndexOf(ModEntry.PatchClasses, typeof(TNTTool_RadiusLimit_Patch)) >= 0
			&& typeof(TNTTool).GetMethod("set_Radius", Any) != null);
		var savedNet = ModEntry.Net;
		bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
		try
		{
			ModEntry.Net = new NetSession();
			SharedState.Set("VTMP.IsActive", true);
			object[] args = { 60 };
			typeof(TNTTool_RadiusLimit_Patch).GetMethod("Prefix", Any)
				?.Invoke(null, args);
			Check("RadiusLimit.Prefix в сети: 60 -> 48", args[0] is int n && n == 48);
			SharedState.Set("VTMP.IsActive", false);
			args[0] = 60;
			typeof(TNTTool_RadiusLimit_Patch).GetMethod("Prefix", Any)
				?.Invoke(null, args);
			Check("RadiusLimit.Prefix вне сети: 60 не ограничивается", args[0] is int m && m == 60);
		}
		finally
		{
			ModEntry.Net = savedNet;
			SharedState.Set("VTMP.IsActive", savedActive);
		}
		Check("InGameMenuFrame-пункт получает childAlignment MiddleRight",
			Source("src/VoxelTycoonMP.Patches/Windows/Common/InGameMenuFrame_InitializeFrame_Patch.cs")
				.Contains("layout.childAlignment = TextAnchor.MiddleRight"));

		Console.WriteLine(_failed == 0 ? "UPDATE-COMPAT-0901: ALL OK" : $"UPDATE-COMPAT-0901: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Tracks;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Обновление игры 25.12.2026: регрессии на молчаливые поломки API, которые компилятор
// и цель-чек Harmony не видят (сменились типы приватных полей, override точки клика,
// новая семантика расписания/регионов/воды/света).
internal static class UpdateCompatTests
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

	// Клиент пропускает работу хоста, но не показатели, которые игра считает в том же методе
	private static void CheckClientKeepsPresentation()
	{
		float satisfaction = 0f;
		string detail;
		var city = (City)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(City));
		try
		{
			typeof(City).GetProperty("Type", Any).SetValue(city, CityType.Mixed);
			typeof(City).GetProperty("DemandSatisfaction", Any).SetValue(city, 0.3f);
			typeof(City).GetProperty("PassengerSatisfaction", Any).SetValue(city, 0.9f);
			CitySync.RefreshClientFigures(city, ref satisfaction);
			detail = "done";
		}
		catch (Exception ex)
		{
			// оценка — чистый расчёт; срок роста и статус без игры упираются в Unity
			detail = ex.GetBaseException().GetType().Name;
		}
		Check("показатели города клиент считает кодом игры", Math.Abs(satisfaction - 0.8f) < 0.001f
			&& detail != nameof(MissingMethodException), satisfaction + " / " + detail);
		Check("клиент обновляет статус города, депо и вид входов лабораторий и шахт",
			Source("src/VoxelTycoonMP.Patches/Economy/Cities/City_OnUpdate_Patch.cs").Contains("CitySync.RefreshClientFigures(")
				&& Source("src/VoxelTycoonMP.Patches/Vehicles/VehicleDepot_Update_Patch.cs").Contains("AnyPending(__instance)")
				&& Source("src/VoxelTycoonMP.Patches/Economy/Research/Lab_Update_Patch.cs").Contains("RefreshConnectors(__instance)")
				&& Source("src/VoxelTycoonMP.Patches/Economy/Mines/Mine_Update_Patch.cs").Contains("RefreshConnectors(__instance)"));
	}

	public static int Run()
	{
		_failed = 0;
		Console.WriteLine("== UPDATE 2026-12-25: compatibility ==");
		Check("протокол поднят до 39", MpLog.Version == 39, MpLog.Version.ToString());
		Check("версия мода v212", MpLog.ModVersion == "v212", MpLog.ModVersion);

		// MapSchematic: _heights теперь Dictionary<Xz, ColumnHeights>, Surface — short.
		var heightsField = typeof(WorldManager).GetField("_heights", Any);
		var columnType = heightsField?.FieldType.GetGenericArguments().ElementAtOrDefault(1);
		var surfaceField = columnType?.GetField("Surface", Any);
		Check("WorldManager._heights = Dictionary<Xz, ColumnHeights> с Surface",
			heightsField != null && columnType != null && surfaceField != null,
			columnType?.Name ?? "null");
		bool tableOk = false;
		if (columnType != null && surfaceField != null)
		{
			try
			{
				var dict = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>)
					.MakeGenericType(typeof(Xz), columnType));
				var value = Activator.CreateInstance(columnType);
				surfaceField.SetValue(value, Convert.ChangeType((short)7, surfaceField.FieldType));
				dict[new Xz(3, 4)] = value;
				var mapType = typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Ui.MapSchematic");
				var create = mapType?.GetMethod("CreateHeightTable", Any);
				var table = create?.Invoke(null, new object[] { dict });
				var tryGet = table?.GetType().GetMethod("TryGet");
				object[] args = { new Xz(3, 4), null };
				tableOk = table != null && tryGet != null && (bool)tryGet.Invoke(table, args) && (int)args[1] == 7;
			}
			catch (Exception ex)
			{
				tableOk = false;
				Console.WriteLine("  height table exception: " + ex.GetBaseException().Message);
			}
		}
		Check("MapSchematic читает ColumnHeights.Surface (без падения as Dictionary<Xz,int>)", tableOk);

		// SetIsEnabled получил две перегрузки; патч обязан явно целиться в 3-аргументную.
		var attr = typeof(VehicleExtensions_SetIsEnabled_Patch)
			.GetCustomAttributes<HarmonyPatch>(false).FirstOrDefault();
		var types = attr?.info?.argumentTypes;
		Check("SetIsEnabled-патч целится ровно в (Vehicle,bool,bool)",
			attr != null && types != null && types.Length == 3
				&& types[0] == typeof(Vehicle) && types[1] == typeof(bool) && types[2] == typeof(bool));

		// Новый официальный DepositWindow: override в DepositIndicator.OnClick обходит
		// старый патч LabelIndicator.OnClick. Перехватываем единый helper.
		Check("GameUIHelper_ShowDepositWindow патч зарегистрирован",
			Array.IndexOf(ModEntry.PatchClasses, typeof(GameUIHelper_ShowDepositWindow_Patch)) >= 0);
		Check("старый LabelIndicator.OnClick-патч удалён",
			typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches.LabelIndicator_OnClick_Deposit_Patch") == null);
		var depositIndicator = typeof(VoxelTycoon.Deposits.DepositIndicator);
		Check("DepositIndicator.OnClick теперь override (старый base-патч был бы мёртв)",
			depositIndicator.GetMethod("OnClick", Any)?.DeclaringType == depositIndicator);
		Check("MP DepositWindow вызывается из helper-патча и отменяет оригинал",
			Source("src/VoxelTycoonMP.Patches/Windows/Research/GameUIHelper_ShowDepositWindow_Patch.cs")
				.Contains("VoxelTycoonMP.Ui.DepositWindow.Open(deposit.Id)")
				&& Source("src/VoxelTycoonMP.Patches/Windows/Research/GameUIHelper_ShowDepositWindow_Patch.cs")
					.Contains("return false;"));

		// TerrainSync: новый DrainWater и автоматические результаты воды/лавы.
		var ops = Enum.GetNames(typeof(TerrainSync.Op));
		Check("TerrainSync знает Drain/WaterFill/TunnelFlood/LavaSolidify",
			ops.Contains("Drain") && ops.Contains("WaterFill") && ops.Contains("TunnelFlood") && ops.Contains("LavaSolidify"),
			string.Join(",", ops));
		string terrain = Source("src/VoxelTycoonMP/World/TerrainSync.cs");
		Check("хост не принимает автоматические water-op от клиента",
			terrain.Contains("terrain_system_op") && terrain.Contains("IsAutomaticOp((Op)msg.FlattenTargets[i])"));
		Check("DrainWater захватывается патчем и применяется на хосте/клиенте",
			Array.IndexOf(ModEntry.PatchClasses, typeof(WorldManager_DrainWater_Patch)) >= 0
				&& terrain.Contains("world.DrainWater(new Xz(x, z), false)"));
		Check("клиентские симуляции воды/лавы отключены (патчи зарегистрированы)",
			Array.IndexOf(ModEntry.PatchClasses, typeof(WaterFillSimulation_ClientSkip_Patch)) >= 0
				&& Array.IndexOf(ModEntry.PatchClasses, typeof(LavaCoolingSimulation_ClientSkip_Patch)) >= 0
				&& Source("src/VoxelTycoonMP/World/WaterSimulationSync.cs").Contains("net.IsActive && !net.IsHost"));
		// OnUpdate задаёт шейдеру высоту лавы: без него низкая земля у гостя светится жёлтым
		Check("клиент пропускает только расчёты, не весь WorldManager.OnUpdate",
			!Source("src/VoxelTycoonMP.Patches/World/WaterSimulationPatches.cs").Contains("[HarmonyPatch(typeof(WorldManager), \"OnUpdate\")]"));
		bool targetsResolved = false;
		try
		{
			var game = typeof(WorldManager).Assembly;
			targetsResolved = game.GetType("VoxelTycoon.WaterFillSimulation").GetMethod("Update", Any) != null
				&& game.GetType("VoxelTycoon.LavaCoolingSimulation").GetMethod("Update", Any) != null
				&& typeof(WorldManager).GetMethod("FillWater", Any, null, new[] { typeof(Xz), typeof(int) }, null) != null
				&& typeof(WorldManager).GetMethod("MarkTunnelWaterDirty", Any, null, new[] { typeof(Xyz) }, null) != null
				&& typeof(WorldManager).GetMethod("SolidifyLava", Any, null, new[] { typeof(Xyz) }, null) != null;
		}
		catch (Exception ex)
		{
			Console.WriteLine("  water targets exception: " + ex.GetBaseException().Message);
		}
		Check("цели отключения расчётов и auto-op патчи разрешаются на новой DLL", targetsResolved);

		CheckClientKeepsPresentation();

		// RegionManager.CanUnlock: соседний регион; проверка ДО денег и клиентского интента.
		string economy = Source("src/VoxelTycoonMP/Economy/EconomyIntents.cs");
		int gate = economy.IndexOf("if (!RegionUnlockable(regionManager, region, msg.RegionId))", StringComparison.Ordinal);
		int visible = economy.IndexOf("region.State != RegionState.Visible", StringComparison.Ordinal);
		int charge = economy.IndexOf("ChargeRegionPrice(msg, regionPrice)", StringComparison.Ordinal);
		Check("ApplyRegionUnlock: CanUnlock после Visible-гарда и до ChargeRegionPrice",
			visible >= 0 && gate > visible && charge > gate
				&& economy.Contains("regionManager.CanUnlock(region)"));
		string unlockPatch = Source("src/VoxelTycoonMP.Patches/Economy/Regions/RegionDetails_Unlock_Patch.cs");
		Check("клиентский Unlock-патч не шлёт интент для несоседнего Visible",
			unlockPatch.Contains("Manager<RegionManager>.Current.CanUnlock(region)"));

		// Расписание: новая позиция TaskIndex + inverse идёт в DTO, а не остаётся старой у хоста.
		Check("RouteDto несёт TaskIndex и TraverseOrderInversed",
			typeof(RouteDto).GetField("TaskIndex") != null
				&& typeof(RouteDto).GetField("TraverseOrderInversed") != null);
		string routeEdit = Source("src/VoxelTycoonMP/Vehicles/Routes/RouteEditSync.cs");
		Check("CaptureSchedule и ReplaceSchedule передают/применяют позицию",
			routeEdit.Contains("TaskIndex = vehicle.Schedule.TaskIndex")
				&& routeEdit.Contains("RestoreSchedulePosition(vehicle, dto.TaskIndex, dto.TraverseOrderInversed)"));

		// Свет: новый LightingManager.Hour синхронизируется от хоста, локальные правки клиента блочатся.
		Check("TimeSync несёт LightingHour/LightingHold",
			typeof(NetMessage).GetField("LightingHour") != null
				&& typeof(NetMessage).GetField("LightingHold") != null);
		Check("Lighting-патчи зарегистрированы",
			Array.IndexOf(ModEntry.PatchClasses, typeof(LightingManager_SetTimeOfDay_Patch)) >= 0
				&& Array.IndexOf(ModEntry.PatchClasses, typeof(LightingManager_HoldTime_Patch)) >= 0);

		// Затопление: клиент не дорисовывает прогресс устройства и анимацию шахты/лабы.
		Check("flood-aware production: Device_Update_Patch учитывает IsFlooded",
			Source("src/VoxelTycoonMP.Patches/Economy/Devices/Device_Update_Patch.cs").Contains("device.IsFlooded"));
		Check("flood-aware production: ApplyMineLabState/ApplyDeviceState учитывают IsFlooded",
			Source("src/VoxelTycoonMP/Economy/ProductionSync/ProductionSync.Client.cs").Contains("building.IsFlooded")
				&& Source("src/VoxelTycoonMP/Economy/ProductionSync/ProductionSync.Client.cs").Contains("bool flooded = device.IsFlooded"));

		// Переезды: новый CanBeRemovedSafe + refund через internal helper; wreck-суставы на клиенте.
		Check("OperationImpact.CheckOccupancy honours Track.CanBeRemovedSafe",
			Source("src/VoxelTycoonMP/Core/Pipeline/OperationImpact.cs").Contains("track.CanBeRemovedSafe"));
		Check("TrackSync.Refund добавляет AddCrossingRefund",
			typeof(TrackSync).Assembly.GetType("VoxelTycoonMP.TrackSync") != null
				&& Source("src/VoxelTycoonMP/World/TrackSync/TrackSync.cs").Contains("AddCrossingRefund"));
		// Переезд складывается сам из кусков, а его деньги и предупреждение о поезде мод повторяет
		// через internal-члены игры: пропажа любого — бесплатный переезд или поздний шлагбаум у гостя.
		var crossings = typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.LevelCrossings");
		Check("LevelCrossings: все члены игры найдены",
			crossings?.GetProperty("Bound", Any)?.GetValue(null, null) is true);
		Check("Постройка гостя: хост берёт надбавку за переезд",
			Source("src/VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs").Contains("LevelCrossings.SurchargeCompletedBy(built)"));
		Check("Снос гостя: хост возвращает надбавку за переезд",
			Source("src/VoxelTycoonMP/World/DemolitionRefund.cs").Contains("LevelCrossings.RefundFor("));
		// Рельсы, уложенные сразу с электрификацией: инструмент игры берёт ElectrificationPrice сверх цены,
		// снос возвращает её; замену соседа перестройщиком игра даёт бесплатно.
		string electrification = Source("src/VoxelTycoonMP/World/RailElectrification.cs");
		Check("Постройка гостя: хост берёт доплату за электрификацию рельсов",
			Source("src/VoxelTycoonMP/World/TrackSync/TrackSync.Segments.cs").Contains("RailElectrification.DueFor(built, replacements)")
				&& electrification.Contains("rail.Electrified ? rail.ElectrificationPrice : 0.0"));
		Check("Замена соседа после сноса не оплачивается как новая электрификация",
			Source("src/VoxelTycoonMP/World/TrackSync/TrackSync.cs").Contains("replacements: IsRebuilderReport(msg)")
				&& electrification.Contains("replacement && demolishedHere ? refunded"));
		Check("Снос гостя: хост возвращает доплату за электрификацию",
			Source("src/VoxelTycoonMP/World/DemolitionRefund.cs").Contains("RefundOf(rail, rail.ElectrificationPrice)"));
		Check("Гость предупреждает переезды перед поездом",
			Source("src/VoxelTycoonMP.Patches/Vehicles/Vehicle_OnUpdate_Patch.cs").Contains("LevelCrossings.WarnAhead(train)"));
		Check("ApplyHostWreckState создаёт wreck-couplings",
			Source("src/VoxelTycoonMP/Vehicles/VehicleSync/VehicleSync.Client.cs").Contains("CreateWreckCouplings"));
		Check("generic TrackRebuilder-патчи удалены (0.90: shared generic + LevelCrossing.CanRemove<T>)",
			typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches.RoadRebuilder_TryRebuildImmediately_Patch") == null
				&& typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches.RailRebuilder_TryRebuildImmediately_Patch") == null
				&& typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches.ConveyorRebuilder_TryRebuildImmediately_Patch") == null);
		Check("TNT.DepositEjecta перехвачен (0.90: случайные осадки обломков только в мультиплеере)",
			typeof(TNT).GetMethod("DepositEjecta", Any) != null
				&& Array.IndexOf(ModEntry.PatchClasses, typeof(TNT_EjectaDeposit_Patch)) >= 0);

		// Новый официальный WorldMapFrame — Frame, не MovingFrame: мини и HUD прячутся.
		string suppression = Source("src/VoxelTycoonMP.Ui/Map/MapOverlayController/MapOverlayController.UiSuppression.cs");
		Check("WorldMapFrame скрывает мини-карту и SessionHud",
			suppression.Contains("frame is WorldMapFrame") && suppression.Contains("SessionHud.SetHiddenByGameUi"));
		Check("официальный WorldMinimap в walk/ride скрывает мод-мини и HUD",
			Source("src/VoxelTycoonMP.Ui/Map/MapOverlayController/MapOverlayController.Session.cs")
				.Contains("IsOfficialMinimapActive"));

		Console.WriteLine(_failed == 0 ? "UPDATE-COMPAT: ALL OK" : $"UPDATE-COMPAT: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}
}

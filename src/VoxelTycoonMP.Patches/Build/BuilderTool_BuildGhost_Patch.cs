using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Постройка здания инструментом: клиент шлёт намерение хосту, хост после постройки рассылает подтверждение с точной ценой.
[HarmonyPatch(typeof(BuilderTool), "BuildGhost")]
public static class BuilderTool_BuildGhost_Patch
{
	// призрак и цена инструмента: один поиск на мод, им же пользуются соседние патчи и предпросмотр
	internal static readonly PropertyInfo GhostProp = AccessTools.Property(typeof(BuilderTool), "Ghost");

	internal static readonly MethodInfo GetPriceMethod = typeof(BuilderTool).GetMethod("GetPrice", BindingFlags.Instance | BindingFlags.NonPublic);

	private static HashSet<string> _neighborSnapshotBefore;

	private static bool Prefix(BuilderTool __instance, out Building __state)
	{
		__state = null;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return true;
		}
		var building = (Building)GhostProp.GetValue(__instance);
		var ghost = building;
		__state = building;
		var target = ghost;
		if (target == null)
		{
			if (net.IsHost)
			{
				return true;
			}
			// активный клиент без призрака: оригинал строил бы локально, мимо хоста
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		if (net.IsHost)
		{
			_neighborSnapshotBefore = BuildingExtraSync.SnapshotTracksAround(target.Position, 10);
			return true;
		}
		if (!Permissions.Check(Permissions.Buildings, "mp_act_build_buildings"))
		{
			// Страховочный гейт: клик без права обычно останавливается раньше —
			// BuilderTool_ValidateGhost_Permission_Patch ниже режет его до побочных
			// эффектов клика (снос замещаемых путей в OnBuildingGhost и пр.); сюда
			// доходим, только если тот префикс не сработал.
			// Игра после BuildGhost() обнуляет ссылку (Ghost = null), не уничтожив объект —
			// призрак нужно утилизировать нам, но не здесь и не Object.Destroy'ом. Производные
			// тулы обрамляют base.BuildGhost() своими подписками (коннектор склада регистрируется
			// ДО base, локация станции/депо — ПОСЛЕ), а снимаются они только событием Removing,
			// которое поднимает Building.Remove(). Поэтому призрак уходит в отложенный слот:
			// FinishPendingBuildMessage в конце кадра утилизирует его через Remove(), когда
			// обвязка производного тула уже отработала и подписалась.
			BuildCapture.PendingGhost = target;
			return false;
		}
		var intent = new NetMessage
		{
			Type = MsgType.BuildIntent,
			AssetId = target.AssetId,
			X = target.Position.X,
			Y = target.Position.Y,
			Z = target.Position.Z,
			Rotation = (int)target.Rotation,
			CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
		};
		if (BuildCapture.Take(out var flatten, out var obstacles))
		{
			intent.FlattenTargets = flatten;
			intent.Obstacles = obstacles;
		}
		intent.Extra = BuildingExtraSync.Capture(target);
		intent.BuildPrice = ReadExactPrice(__instance);
		BuildCapture.PendingMsg = intent;
		BuildCapture.PendingGhost = target;
		BuildCapture.PendingTool = __instance;
		try
		{
			ModEntry.BuildPreview?.MarkAwaiting(ReadExactPrice(__instance));
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuilderTool_BuildGhost_Patch.Prefix: BuildPreview.MarkAwaiting failed: {ex.Message}");
		}
		return false;
	}

	private static double ReadExactPrice(BuilderTool tool)
	{
		try
		{
			var method = GetPriceMethod;
			var field = typeof(BuilderTool).GetField("_removePrice", BindingFlags.Instance | BindingFlags.NonPublic);
			var flattenPriceField = typeof(BuilderTool).GetField("_flattenPrice", BindingFlags.Instance | BindingFlags.NonPublic);
			return (method != null ? ((double)method.Invoke(tool, null)) : 0.0) + (field != null ? ((double)field.GetValue(tool)) : 0.0)
				+ (flattenPriceField != null ? ((double)flattenPriceField.GetValue(tool)) : 0.0);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuilderTool_BuildGhost_Patch.ReadExactPrice", swallowed);
			return 0.0;
		}
	}

	private static void Postfix(BuilderTool __instance, Building __state)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || __state == null)
		{
			return;
		}
		MpLog.Info($"BuildGhost postfix: capturing host structure {__state.AssetId} @ {__state.Position}");
		var confirmed = new NetMessage
		{
			Type = MsgType.BuildConfirmed,
			AssetId = __state.AssetId,
			X = __state.Position.X,
			Y = __state.Position.Y,
			Z = __state.Position.Z,
			Rotation = (int)__state.Rotation,
			CompanyId = (byte)(__state.Company != null ? __state.Company.Id : 0),
			Extra = BuildingExtraSync.Capture(__state)
		};
		// Дети-пути здесь не снимаем: FinishPendingBuildMessage всё равно пересобирает
		// Extra свежим Capture+CaptureFromTool (встроенные пути) и переносит из этого
		// сообщения только NeighborTracks — хвостовой захват детей выбрасывался, даром
		// платя бокс-скан 21×21×7 на каждом хост-билде.
		BuildingExtraSync.CaptureNeighborDiff(confirmed.Extra, __state.Position, _neighborSnapshotBefore);
		_neighborSnapshotBefore = null;
		confirmed.BuildPrice = ReadExactPrice(__instance);
		BuildCapture.PendingMsg = confirmed;
		BuildCapture.PendingBuilt = __state;
		BuildCapture.PendingTool = __instance;
		try
		{
			ModEntry.BuildPreview?.OnBuildingPlaced();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuilderTool_BuildGhost_Patch.Postfix: BuildPreview.OnBuildingPlaced failed: {ex.Message}");
		}
	}
}

// Ранний гейт прав стройки: у активного клиента без права зданий ValidateGhost каждый
// кадр возвращает false, и ToolHelper.Execute(false) не пропускает клик — цепочка
// побочных эффектов клика (BuilderTool.OnUpdate: OnBuildingGhost со сносом замещаемых
// путей, RemoveObstacles, Flatten, списание цены) не начинается вовсе. Гейт в Prefix
// BuildGhost выше срабатывает слишком поздно: к вызову BuildGhost игра уже снесла
// замещаемые пути через BuilderToolTrackHandler.OnBuildingGhost, и снос уходил мимо
// запрета «mp_act_build_buildings» — в очередь демолишенов (separate) или локально
// с рассылкой DemolishConfirmed (coop). Permissions.Check здесь не зовём: он пишет
// PERM-DENIED в лог при каждом вызове, а ValidateGhost исполняется каждый кадр —
// условие ниже читается напрямую из памяти, без лога и тоста.
[HarmonyPatch(typeof(BuilderTool), "ValidateGhost")]
public static class BuilderTool_ValidateGhost_Permission_Patch
{
	private static bool Prefix(double price, Vector3 hintPosition, ref bool __result)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost || Permissions.Buildings)
		{
			return true;
		}
		// отказ виден сразу у курсора (как у Deposit-патча на этом же методе);
		// сбой показа подсказки не должен разблокировать клик — блок ниже безусловен
		try
		{
			LazyManager<ToolHintManager>.Current.ShowError(hintPosition, price,
				MpStrings.Get("mp_perm_denied", MpStrings.Get("mp_act_build_buildings")));
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuilderTool_ValidateGhost_Permission_Patch.ShowError", swallowed);
		}
		__result = false;
		return false;
	}
}

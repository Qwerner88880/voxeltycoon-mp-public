using System;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// 0.90.0.1: TNTTool.Detonate сначала сносит дополнительные дороги переездов, затем
// TNT.Explode; цена уже списана в ToolHelper.Execute. Гость не должен платить и
// сносить дороги локально до вердикта хоста; хост должен списать ту же цену и
// повторить снос дорог, а хост-локальный взрыв — попасть в журнал с этим планом.
[HarmonyPatch(typeof(TNTTool), "Detonate")]
public static class TNTTool_Detonate_Patch
{
	private static bool Prefix(TNTTool __instance, Xyz center)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true; // solo: ванильное поведение игры
			}
			// Считаем тот же план, что игра посчитала для этого Detonate (цена уже
			// списана ToolHelper.Execute, список дорог лежит в _additionalCrossingRoads).
			var plan = TntPlan.Compute(center, __instance.Radius);
			double price = plan.Price;
			var roads = plan.AdditionalRoads;
			if (net.IsHost)
			{
				TNT_Explode_Patch.HostLocalTnt(center, __instance.Radius, price, roads);
				return false;
			}
			// Активный гость: ToolHelper.Execute уже списал цену; возвращаем её до
			// проверки/отправки, а хост спишет авторитарно по проверенному плану.
			RefundLocal(price);
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (!Permissions.Check(Permissions.Demolish, "mp_act_demolish"))
			{
				return false;
			}
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TNTIntent,
				X = center.X,
				Y = center.Y,
				Z = center.Z,
				BuildPrice = __instance.Radius,
				Money = price,
				ResearchId = 1,
				Obstacles = TntPlan.RefsOf(roads)
			}));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TNTTool_Detonate_Patch failed: {ex.Message}");
			return false;
		}
	}

	private static void RefundLocal(double price)
	{
		if (price <= 0.0)
		{
			return;
		}
		try
		{
			Company.Current?.AddMoney(price, BudgetItem.Buildings);
		}
		catch (Exception ex)
		{
			MpLog.Error($"TNTTool local refund failed: {ex.Message}");
		}
	}
}

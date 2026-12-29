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
		double price = 0.0;
		bool refunded = false;
		bool clientPath = false;
		bool hostExplosionStarted = false;
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true; // solo: ванильное поведение игры
			}
			// Берём ровно то, что игра уже списала/собрала для этого Detonate:
			// пересчёт через новый TNTTool ломался на Radius setter (см. TntPlan.CreateTool)
			// и мог разойтись с показанной/списанной ценой.
			object priceObj = AccessTools.Field(typeof(TNTTool), "_price")?.GetValue(__instance);
			if (priceObj is double d && !double.IsNaN(d) && !double.IsInfinity(d) && d > 0.0)
			{
				price = d;
			}
			var liveRoads = AccessTools.Field(typeof(TNTTool), "_additionalCrossingRoads")?.GetValue(__instance) as List<Road>;
			var roads = liveRoads != null ? new List<Road>(liveRoads) : new List<Road>();
			int radius = TntPlan.ClampRadius(__instance.Radius);
			if (net.IsHost)
			{
				TNT_Explode_Patch.HostLocalTnt(center, radius, price, roads, out hostExplosionStarted);
				return false;
			}
			// Активный гость: ToolHelper.Execute уже списал цену; возвращаем её до
			// проверки/отправки, а хост спишет авторитарно по проверенному плану.
			clientPath = true;
			RefundLocal(price);
			refunded = true;
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (!Permissions.Check(Permissions.Demolish, "mp_act_demolish"))
			{
				return false;
			}
			net.SendToHost(MpJson.Serialize(TntPlan.BuildTntMessage(center, radius, price, TntPlan.RefsOf(roads), true)));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TNTTool_Detonate_Patch failed: {ex.Message}");
			if (price > 0.0 && ((clientPath && !refunded) || (!clientPath && !hostExplosionStarted)))
			{
				RefundLocal(price);
			}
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

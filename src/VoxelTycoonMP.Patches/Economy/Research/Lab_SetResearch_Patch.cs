using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Выбор исследования в лаборатории: клиент шлёт просьбу хосту; чужая лаборатория — отказ.
[HarmonyPatch(typeof(Lab), "set_Research")]
public static class Lab_SetResearch_Patch
{
	private static bool Prefix(Lab __instance, Research value, out Research __state)
	{
		// Старое значение нужно Postfix'у: ванильный сеттер при том же значении выходит
		// без изменений (early-return) — рассылать клиентам нечего.
		__state = __instance.Research;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost || EconomyIntents.Applying)
		{
			return true;
		}
		// при загрузке сейва игра сама выставляет исследование — оригинал; клиент не в игре —
		// блок (как у Mine.set_IsEnabled), иначе изменение прошло бы мимо хоста.
		if (SaveManager.LoadingMetadata != null)
		{
			return true;
		}
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		// чужая лаборатория: блок на клиенте с объяснением (как у рецептов устройств)
		if (CompanyRegistry.IsSeparate && __instance.Company != null && Company.Current != null && __instance.Company != Company.Current)
		{
			ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
			return false;
		}
		EconomyIntents.SendLabResearch(__instance, value);
		return false;
	}

	private static void Postfix(Lab __instance, Research value, Research __state)
	{
		if (EconomyIntents.Applying || __state == value)
		{
			// no-op присваивание (повторный выбор того же исследования) — значение не изменилось
			return;
		}
		bool hostLocal = HostLocalJournal.Eligible;
		var net = ModEntry.Net;
		bool broadcast = net != null && net.IsActive && net.IsHost && !ModEntry.ReplayingJournal && net.HasAudience();
		if (!hostLocal && !broadcast)
		{
			return;
		}
		try
		{
			var labRef = BuildCapture.RefOf(__instance);
			if (labRef == null)
			{
				return;
			}
			// Хост (активная сессия): сеттер игры уже применён (Prefix вернул true). Раньше выбор
			// исследования самим хостом не попадал в OpJournal и терялся при краш-реплее
			// (E-04). Гостевой интент применяется под Applying — его пишет конвейер;
			// реплей и активный клиент отсекаются Eligible.
			if (hostLocal)
			{
				HostLocalJournal.Append(new NetMessage
				{
					Type = MsgType.LabResearchIntent,
					LabRef = labRef,
					ResearchId = value?.AssetId ?? 0
				}, "lab research");
			}
			if (!broadcast)
			{
				return;
			}
			net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.LabResearchIntent,
				LabRef = labRef,
				ResearchId = value?.AssetId ?? 0
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"Lab research broadcast failed: {ex.Message}");
		}
	}
}

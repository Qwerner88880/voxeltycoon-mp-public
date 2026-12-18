using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Смена фильтра на конвейерном фильтре: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(ConveyorFilter), "set_Filter")]
public static class ConveyorFilter_Filter_Patch
{
	private static bool Prefix(ConveyorFilter __instance, Item value)
	{
		try
		{
			switch (ModEntry.DecideClientIntent())
			{
				case ModEntry.ClientIntentDecision.RunOriginal:
					return true;
				case ModEntry.ClientIntentDecision.Block:
					ModEntry.NotifyIntentBlocked();
					return false;
				default:
					ProductionControlIntent.SendFilter(__instance, value, isConnector: false);
					return false;
			}
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ConveyorFilter_Filter_Patch.Prefix", swallowed);
			// без решения: соло/хост — работаем как ваниль, активный клиент —
			// фильтр локально не меняем (как в StorageHelper_Set_Patch)
			var failNet = ModEntry.Net;
			return failNet == null || !failNet.IsActive || failNet.IsHost;
		}
	}
}

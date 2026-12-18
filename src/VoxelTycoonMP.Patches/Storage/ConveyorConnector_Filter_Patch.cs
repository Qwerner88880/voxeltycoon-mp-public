using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Смена фильтра на коннекторе конвейера: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(ConveyorConnector), "set_Filter")]
public static class ConveyorConnector_Filter_Patch
{
	private static bool Prefix(ConveyorConnector __instance, Item value)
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
					ProductionControlIntent.SendFilter(__instance, value, isConnector: true);
					return false;
			}
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ConveyorConnector_Filter_Patch.Prefix", swallowed);
			// без решения: соло/хост — работаем как ваниль, активный клиент —
			// фильтр локально не меняем (как в StorageHelper_Set_Patch)
			var failNet = ModEntry.Net;
			return failNet == null || !failNet.IsActive || failNet.IsHost;
		}
	}
}

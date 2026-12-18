using HarmonyLib;
using VoxelTycoon.Tracks.Conveyors;

namespace VoxelTycoonMP.Patches;

// Груз исчез с конвейера: хост сообщает клиентам, клиент забывает свой номер груза.
[HarmonyPatch(typeof(ConveyorCargoManager), "Despawn")]
public static class ConveyorCargoManager_Despawn_Patch
{
	private static void Prefix(ConveyorCargo cargo)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			ModEntry.Conveyor?.OnHostDespawn(cargo, net);
		}
		else
		{
			ModEntry.Conveyor?.OnLocalDespawn(cargo);
		}
	}
}

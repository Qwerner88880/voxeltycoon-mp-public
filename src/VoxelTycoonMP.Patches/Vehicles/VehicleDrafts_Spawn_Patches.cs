using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;

namespace VoxelTycoonMP.Patches;

// Без номера машину создаёт только депо для окна покупки; у машин от хоста номер всегда есть.
[HarmonyPatch(typeof(Car), nameof(Car.Spawn))]
public static class Car_Spawn_Patch
{
	private static void Prefix(ref int? id)
	{
		if (id == null && VehicleOrders.IsGuest)
		{
			id = VehicleDrafts.GuestId(LazyManager<TrackUnitManager>.Current.GenerateId());
		}
	}
}

[HarmonyPatch(typeof(Train), nameof(Train.Spawn))]
public static class Train_Spawn_Patch
{
	private static void Prefix(ref int? id)
	{
		if (id == null && VehicleOrders.IsGuest)
		{
			id = VehicleDrafts.GuestId(LazyManager<TrackUnitManager>.Current.GenerateId());
		}
	}
}

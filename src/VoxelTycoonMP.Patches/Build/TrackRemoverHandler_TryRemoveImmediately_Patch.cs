using System.Collections;
using HarmonyLib;
using VoxelTycoon.Tools.Remover.Handlers;

namespace VoxelTycoonMP.Patches;

// Инструмент сноса путей: у каждого вида свой обычный (не generic) обработчик, поэтому патч
// не задевает общий код TrackRebuilder<...>, на котором игра 0.90 падала при создании города.
[HarmonyPatch(typeof(RoadRemoverHandler), "TryRemoveImmediately")]
public static class RoadRemoverHandler_TryRemoveImmediately_Patch
{
	private static bool Prefix(object targets, ref bool __result)
	{
		// перехваченный снос для инструмента удался: дальше он снимает мост или тоннель целиком
		__result = TrackRebuildSync.DeferRemovalToHost(targets as IList);
		return !__result;
	}
}

[HarmonyPatch(typeof(RailRemoverHandler), "TryRemoveImmediately")]
public static class RailRemoverHandler_TryRemoveImmediately_Patch
{
	private static bool Prefix(object targets, ref bool __result)
	{
		// перехваченный снос для инструмента удался: дальше он снимает мост или тоннель целиком
		__result = TrackRebuildSync.DeferRemovalToHost(targets as IList);
		return !__result;
	}
}

[HarmonyPatch(typeof(ConveyorRemoverHandler), "TryRemoveImmediately")]
public static class ConveyorRemoverHandler_TryRemoveImmediately_Patch
{
	private static bool Prefix(object targets, ref bool __result)
	{
		// перехваченный снос для инструмента удался: дальше он снимает мост или тоннель целиком
		__result = TrackRebuildSync.DeferRemovalToHost(targets as IList);
		return !__result;
	}
}

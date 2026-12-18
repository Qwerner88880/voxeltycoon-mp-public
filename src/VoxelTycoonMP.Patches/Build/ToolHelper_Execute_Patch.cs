using System;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Audio;
using VoxelTycoon.Tools;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(ToolHelper), "Execute", new Type[]
{
	typeof(bool),
	typeof(double),
	typeof(BudgetItem),
	typeof(Vector3),
	typeof(Sound),
	typeof(Sound)
})]
// Запоминает цену правки рельефа, сделанной клиентом, чтобы хост списал столько же.
public static class ToolHelper_Execute_Patch
{
	private static void Postfix(bool predicate, double price)
	{
		var net = ModEntry.Net;
		if ((net != null && net.IsActive && !net.IsHost) && predicate && price > 0.0 && TerrainSync.InFlattenTool)
		{
			TerrainSync.NotePrice(price);
		}
	}
}

using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Узел сети складов не регистрируется дважды; клиент после регистрации применяет присланные связи.
[HarmonyPatch(typeof(StorageNetworkManager), "RegisterNode")]
public static class StorageNetworkManager_RegisterNode_Patch
{
	private static readonly FieldInfo NodesField = typeof(StorageNetworkManager).GetField("_nodes",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static bool Prefix(StorageNetworkManager __instance, IStorageNetworkNode node)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			// _nodes — публичный UniqueList<IStorageNetworkNode> (game StorageNetworkManager.cs:101),
			// поэтому Contains вызывается напрямую, без reflection-поиска метода и Invoke на каждый вызов
			if (NodesField?.GetValue(__instance) is UniqueList<IStorageNetworkNode> nodes && nodes.Contains(node))
			{
				MpLog.Dbg($"StorageNetwork: node {node.NodeId} already registered — idempotent skip");
				return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"RegisterNode guard failed (allowing original): {ex.Message}");
		}
		return true;
	}

	// ПОСТфикс, а не префикс: оригинал уже выполнил _idToNode.Add (game
	// StorageNetworkManager.cs:310), поэтому ConvergeLinks видит в карте и сам
	// узел-триггер — его заклинившиеся связи применяются в этом же проходе, а не
	// ждут следующей регистрации чужого узла (находка 110-F1)
	private static void Postfix()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return;
			}
			WorldStateSync.OnNodeRegistered();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StorageNetworkManager_RegisterNode_Patch.Postfix: WorldStateSync.OnNodeRegistered failed: {ex.Message}");
		}
	}
}

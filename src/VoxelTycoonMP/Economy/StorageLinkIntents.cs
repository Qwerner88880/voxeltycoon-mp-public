using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Переключение связей сети складов по запросу гостя.
public static class StorageLinkIntents
{
	// Приватный словарь узлов сети складов игры — FieldInfo резолвим один раз:
	// HandleStorageLinkIntent читает его на каждый линк-интент, а повторный
	// GetField в каждом сообщении только аллоцирует. Публичного lookup по id
	// у StorageNetworkManager нет, поэтому рефлексия неизбежна; null при
	// переименовании поля игрой уходит в reject ниже (fail-closed).
	internal static readonly FieldInfo IdToNodeField = typeof(StorageNetworkManager).GetField("_idToNode",
		BindingFlags.Instance | BindingFlags.NonPublic);

	internal static void HandleStorageLinkIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var networkManager = LazyManager<StorageNetworkManager>.Current;
			var nodesById = IdToNodeField?.GetValue(networkManager) as IDictionary;
			object sourceNodeLookup;
			if (nodesById == null)
			{
				sourceNodeLookup = null;
			}
			else
			{
				object sourceEntry = nodesById[msg.SourceNodeId];
				sourceNodeLookup = (sourceEntry is IStorageNetworkNode) ? sourceEntry : null;
			}
			var sourceNode = (IStorageNetworkNode)sourceNodeLookup;
			object targetNodeLookup;
			if (nodesById == null)
			{
				targetNodeLookup = null;
			}
			else
			{
				object targetEntry = nodesById[msg.TargetNodeId];
				targetNodeLookup = (targetEntry is IStorageNetworkNode) ? targetEntry : null;
			}
			var targetNode = (IStorageNetworkNode)targetNodeLookup;
			if (sourceNode == null || targetNode == null)
			{
				MpLog.Info($"LINK-DENIED: node not found {msg.SourceNodeId}->{msg.TargetNodeId}");
				MpOpContext.Reject("storage_node_not_found");
				return;
			}
			if (CompanyRegistry.IsSeparate)
			{
				var actorCompany = CommandHelpers.CompanyOfActorOrFallback(msg.CompanyId);
				// fail-closed: null-актор (ActorCompany отсоединилась) раньше обходил
				// проверку владения и переключал чужие линки — родные хендлеры
				// loan/city fund такого актора отвергают
				if (actorCompany == null)
				{
					MpLog.Info("LINK-DENIED: actor without company assignment");
					MpOpContext.Reject("no_company_assignment");
					return;
				}
				if (!LinkOwnedByCompany(sourceNode, actorCompany) || !LinkOwnedByCompany(targetNode, actorCompany))
				{
					MpLog.Info($"LINK-DENIED: foreign nodes {msg.SourceNodeId}->{msg.TargetNodeId}");
					MpOpContext.Reject("no_rights_other_company");
					return;
				}
			}
			// единая политика владения файла (как у device-хендлеров через
			// DeviceIntentOwnershipOk): OwnCompanyOnly/PersonalAuthorshipOnly действуют
			// и в coop — раньше вне separate линки не проверялись вовсе; реплей
			// байпасится внутри OwnershipPolicy.CanModify
			if (!DeviceIntents.DeviceIntentOwnershipOk(LinkBuildingOf(sourceNode)) || !DeviceIntents.DeviceIntentOwnershipOk(LinkBuildingOf(targetNode)))
			{
				MpLog.Info($"LINK-DENIED: ownership policy {msg.SourceNodeId}->{msg.TargetNodeId}");
				MpOpContext.Reject(OwnershipPolicy.DenyReasonForGroup());
				return;
			}
			// VT205-10: линк складов необратим; сбой после SetIsEnabled → Failed/taint.
			MutationJournal.NoteUncovered("storage link; not invertible");
			networkManager.SetIsEnabled(sourceNode, targetNode, msg.LinkEnabled);
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleStorageLinkIntent", ex);
		}
	}

	// Узел сети складов как здание: сам склад — Building, вложенный узел —
	// Component внутри родительского здания. Общая точка для сверки компании
	// (LinkOwnedByCompany) и политики владения (DeviceIntentOwnershipOk)
	private static Building LinkBuildingOf(IStorageNetworkNode node)
	{
		try
		{
			if (node is Building building)
			{
				return building;
			}
			var nodeComponent = node as Component;
			return nodeComponent.OrNull()?.GetComponentInParent<Building>();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.LinkBuildingOf", swallowed);
			return null;
		}
	}

	private static bool LinkOwnedByCompany(IStorageNetworkNode node, Company company)
	{
		try
		{
			var building = LinkBuildingOf(node);
			return building != null && building.Company == company;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.LinkOwnedByCompany", swallowed);
			return false;
		}
	}
}

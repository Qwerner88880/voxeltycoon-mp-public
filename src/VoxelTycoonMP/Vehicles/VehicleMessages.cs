using System;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Обработчики сообщений транспорта: покупка и правка машин, маршруты, депо, эвакуация.
internal sealed class VehicleMessages
{
	private readonly VehicleSync _vehicleSync;

	internal VehicleMessages(VehicleSync vehicleSync)
	{
		_vehicleSync = vehicleSync;
	}

	// MsgType.VehicleTowIntent
	internal void HandleCase_VehicleTowIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			VehicleIntents.HandleVehicleTowIntent(msg, senderPeerKey);
		}
	}

	// MsgType.ReplacementSettingsIntent
	internal void HandleCase_ReplacementSettingsIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			ReplacementSettingsIntents.HandleReplacementSettingsIntent(msg, senderPeerKey);
		}
	}

	// MsgType.ReplacementSettingsSync
	internal void HandleCase_ReplacementSettingsSync(NetMessage msg, int senderPeerKey)
	{
		ReplacementSettingsIntents.ApplyReplacementSettingsSync(msg);
	}

	// MsgType.VehicleLifecycle / VehicleAttach / VehicleDepotMembership / VehicleFleet / VehicleTaskState /
	// VehicleStatsSync
	internal void HandleCase_VehicleSync(NetMessage msg, int senderPeerKey)
	{
		// Позиции машин сюда НЕ входят: они идут мимо диспетчера бинарными kind 4/5
		// (VehiclePositions — LegacyDead в MessageClassification)
		_vehicleSync.Handle(msg);
		if (msg.Type == MsgType.VehicleFleet)
		{
			WorldRecovery.MarkResyncProgress(buildings: false);
		}
	}

	// MsgType.VehicleResyncRequest
	internal void HandleCase_VehicleResyncRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			// пустой список = полный флит ВСЕМ клиентам; иначе — по машине, с потолком
			bool fleet = msg.VehicleIds == null || msg.VehicleIds.Length == 0;
			if (fleet && !HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.VehicleFleet, 15f))
			{
				return;
			}
			if (!fleet)
			{
				// Точечный запрос тоже дорог: каждый запрошенный id рассылается полным
				// состоянием ВСЕМ пирам — без лимита один запрос стоил до 1024×N_пиров
				// сообщений и флуд лога. Легитимные окна — 10 с, режем только спам.
				if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.VehicleFleetPoint, 1f))
				{
					return;
				}
				if (msg.VehicleIds.Length > 1024)
				{
					// Потолок — анти-флуд, но молча усекать нельзя (аудит 075/F8): честный
					// клиент с большим парком шлёт все отсутствующие id разом, а полный отказ
					// не вариант — тип не командный, ack-канала нет, и повтор через кулдаун
					// снова превысил бы потолок (вечный отказ). Хвост не теряется: машины,
					// оставшиеся «отсутствующими», клиент перезапросит fleet-check'ом
					// (8 с + кулдаун 10 с на id). Лог — чтобы усечение было видно в общем журнале.
					int droppedCount = msg.VehicleIds.Length - 1024;
					MpLog.Info(
						$"RESYNC-TRUNCATED: VehicleResyncRequest from peer {senderPeerKey} — {msg.VehicleIds.Length} ids over cap, kept first 1024, dropped {droppedCount}");
					Array.Resize(ref msg.VehicleIds, 1024);
				}
			}
			VehicleSync.HandleResyncRequest(msg);
		}
	}

	// MsgType.VehicleSetEnabledIntent
	internal void HandleCase_VehicleSetEnabledIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide — тогглы машин восстанавливаются краш-реплеем
		if (ModEntry.HostApplySide)
		{
			// FindByIdSafe, а не игровой FindById: тот бросает KeyNotFoundException
			// на неизвестном id, и reject-ветка ниже была бы недостижима
			var vehicle = VehicleSync.FindByIdSafe(msg.VehicleId);
			if (vehicle == null)
			{
				// транспорт не найден — причина именно «включение не применено»
				// (purchase_failed здесь показывал игроку «покупка не выполнена»)
				MpOpContext.Reject("vehicle_enable_failed");
			}
			else if (OwnershipPolicy.EnsureCanModifyUnit(MpOpContext.ActorCompany(), vehicle, "vehicle set-enabled")
				&& VehicleCommands.TrySetVehicleEnabledForClient(msg) != ApplyResult.Applied && !MpOpContext.RejectedThisOp)
			{
				MpOpContext.Reject("vehicle_enable_failed");
			}
		}
		else
		{
			VehicleCommands.ApplyVehicleEnabled(msg);
		}
	}

	// MsgType.VehiclePurchaseIntent
	internal void HandleCase_VehiclePurchaseIntent(NetMessage msg, int senderPeerKey)
	{
		// баланс именно компании ПОКУПАТЕЛЯ (резолв тот же, что внутри
		// TryPurchaseVehicleForClient): Company.Current здесь — компания
		// хоста, и в separate-режиме строка вводила в заблуждение
		var buyerCompany = CommandHelpers.CompanyOfActorOrFallback(msg.Vehicle?.CompanyId ?? 0);
		MpLog.Info(
			$"BUY-BEGIN depot_ref={(msg.DepotRef != null ? $"{msg.DepotRef.AssetId}@{msg.DepotRef.X},{msg.DepotRef.Z}" : "null")} "
				+ $"consist={(msg.Vehicle?.Consist != null ? msg.Vehicle.Consist.Length : 0)} name={msg.Vehicle?.Name ?? "?"} "
				+ $"balance={(buyerCompany != null ? buyerCompany.Money.ToString("F0") : "?")}");
		Vehicle createdVehicle = null;
		ApplyResult purchaseResult = ApplyResult.Rejected;
		if (ModEntry.HostApplySide)
		{
			purchaseResult = VehicleCommands.TryPurchaseVehicleForClient(msg, out createdVehicle);
			switch (purchaseResult)
			{
				case ApplyResult.Failed:
					MpOpContext.NotePartialApply("purchase_partial");
					break;
				default:
					MpOpContext.Reject("purchase_failed");
					break;
				case ApplyResult.Applied:
					break;
			}
		}
		// копия расписания — только на применённую покупку: при Failed createdVehicle
		// может указывать на полу-созданную машину (out в catch не обнуляется), и её
		// вот-вот свернёт rollback/MpTaint — копия маршрута пережила бы откат
		if (purchaseResult == ApplyResult.Applied && createdVehicle != null)
		{
			// в журнал идёт номер хоста, а не черновика гостя
			msg.Vehicle.Id = createdVehicle.Id;
			if (msg.VehicleId != 0)
			{
				VehicleSync.CopyScheduleFromSource(createdVehicle, msg.VehicleId);
			}
		}
	}

	// MsgType.VehicleEditIntent
	internal void HandleCase_VehicleEditIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: правка состава тоже восстанавливается краш-реплеем
		// (черновик-механика чисто локальная, бродкасты — из патчей, в реплее
		// погашены net-гардами)
		if (ModEntry.HostApplySide)
		{
			switch (VehicleCommands.TryEditVehicleForClient(msg))
			{
				case ApplyResult.Failed:
					MpOpContext.NotePartialApply("consist_edit_failed");
					break;
				default:
					MpOpContext.Reject("consist_edit_failed");
					break;
				case ApplyResult.Applied:
					break;
			}
		}
	}

	// MsgType.RouteSyncMsg
	internal void HandleCase_RouteSyncMsg(NetMessage msg, int senderPeerKey)
	{
		string routeIdText = (msg.Route?.Id).ToString();
		var route = msg.Route;
		string routeState = route != null && route.Removed
			? "REMOVED"
			: $"tasks={msg.Route?.Tasks?.Length ?? 0} vehicles={msg.Route?.VehicleIds?.Length ?? 0}";
		MpLog.Info($"ROUTE id={routeIdText} {routeState}");
		RouteSync.ApplyRoute(msg.Route);
	}

	// MsgType.RouteEditIntent
	internal void HandleCase_RouteEditIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide — правки маршрутов восстанавливаются краш-реплеем.
		// Специфичную причину (route_tasks_unresolved, no_rights_other_company, …)
		// применитель уже поставил через MpOpContext.Reject — генерик добавляем только
		// при пустой причине: Reject перезаписывает её, и в ack игроку вместо
		// конкретной доезжал бы route_edit_failed (090-F3)
		if (ModEntry.HostApplySide && RouteEditSync.ApplyIntentOnHost(msg) != ApplyResult.Applied && !MpOpContext.RejectedThisOp)
		{
			MpOpContext.Reject("route_edit_failed");
		}
	}
}

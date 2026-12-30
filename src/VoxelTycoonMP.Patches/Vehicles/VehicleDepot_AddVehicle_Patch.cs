using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Машина добавлена в депо: хост сообщает клиентам.
[HarmonyPatch(typeof(VehicleDepot), "AddVehicle")]
public static class VehicleDepot_AddVehicle_Patch
{
	private static void Postfix(Vehicle vehicle, VehicleDepot __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			// Покупка, совершённая САМИМ хостом (UI или драйвер стенда), в op-поток
			// не попадает и общим путём CompleteHostOperation не журналируется:
			// без этой записи краш-восстановление теряло машину, купленную после
			// сейва (страж hostkill_journal). Покупка гостя идёт внутри op-окна
			// (CurrentOpSeq задан) и уже записана общим путём по интенту — здесь
			// она пропускается, иначе реплей купил бы дважды. Эталон записи —
			// SignalSync.BroadcastHostSignal. Уже купленная машина заехала на обслуживание: с ней
			// реплей покупал бы лишнюю
			if (vehicle != null && vehicle.Units.Count > 0 && !vehicle.IsBought
				&& MpOpContext.CurrentOpSeq == 0 && !ModEntry.ReplayingJournal)
			{
				try
				{
					var draft = VehicleSync.CaptureVehicle(vehicle);
					if (draft != null)
					{
						OperationStreams.BumpWorldSeq();
						var intent = new NetMessage
						{
							Type = MsgType.VehiclePurchaseIntent,
							DepotRef = BuildCapture.RefOf(__instance),
							Vehicle = draft,
							// OpSeq = мировой seq записи: ключ леджера при реплее
							// уникален на каждую покупку (нулевой дал бы коллизию
							// «уже списано» второй покупке подряд)
							OpSeq = OperationStreams.WorldSeq
						};
						TrackBuildSync.InjectWorldSeq(intent, OperationStreams.WorldSeq);
						OpJournal.Append(OperationStreams.WorldSeq, MpJson.Serialize(intent));
					}
				}
				catch (Exception ex)
				{
					MpLog.Swallowed("VehicleDepot_AddVehicle_Patch.JournalPurchase", ex);
				}
			}
			// Гарт «юнитов нет» — внутри SendLifecycle (unit-less черновики не рассылаются).
			VehicleSync.SendLifecycleAdded(vehicle);
			VehicleSync.SendDepotMembership(vehicle, __instance, added: true);
		}
	}
}

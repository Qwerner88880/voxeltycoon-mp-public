using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Ответы хоста на команды клиента (принято, отклонено, устарело) и сверка версий объектов, на которые команда опиралась.
public static class CommandPipeline
{
	public static void SendVersionSync(NetSession net, int peerKey, HashSet<string> subset)
	{
		try
		{
			string json = MpJson.Serialize(BuildVersionSync(subset));
			if (peerKey != 0)
			{
				NetSession.SendToPeerKey(peerKey, json);
			}
			else if (net != null && net.IsActive && net.HasAudience())
			{
				net.Broadcast(json);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendVersionSync failed: {ex.Message}");
		}
	}

	public static NetMessage BuildVersionSync(HashSet<string> subset)
	{
		var allVersions = ObjectVersions.All;
		var keys = new List<string>();
		var versions = new List<ulong>();
		if (subset == null)
		{
			foreach (var pair in allVersions)
			{
				keys.Add(pair.Key);
				versions.Add(pair.Value);
			}
		}
		else
		{
			foreach (string subsetKey in subset)
			{
				keys.Add(subsetKey);
				versions.Add(ObjectVersions.Get(subsetKey));
			}
		}
		var snapshotKeys = new List<string>();
		var routeDtos = new List<RouteDto>();
		// снапшоты собираются только в адресном (подмножественном) режиме;
		// полный heartbeat-синк шлёт версии без снапшотов
		IEnumerable<string> snapshotSource = subset != null ? keys : Array.Empty<string>();
		foreach (string snapshotKey in snapshotSource)
		{
			try
			{
				// снапшотятся только расписания «S:»-машин; конфигурационные «C:»-ключи
				// не собираются — клиентской «C:»-ветки применения нет, машины поднимает
				// miss-ресинк (L-134)
				if (snapshotKey.StartsWith("S:") && int.TryParse(snapshotKey.Substring(2), out var parsedId))
				{
					var vehicle = VehicleSync.FindByIdSafe(parsedId);
					if (vehicle != null)
					{
						// Машина в именованном маршруте снапшотируется всем маршрутом: снимок
						// одной машины нёс id маршрута и одну машину в списке, клиент применял
						// его как полный кадр маршрута — остальные машины выпадали из него
						var schedule = vehicle.Route != null
							? RouteSync.CaptureRoute(vehicle.Route)
							: RouteEditSync.CaptureSchedule(vehicle);
						if (schedule != null)
						{
							snapshotKeys.Add(snapshotKey);
							routeDtos.Add(schedule);
						}
					}
				}
			}
			catch (Exception ex)
			{
				// снапшот одной машины не собран: её не будет в VersionSync — клиент запросит по miss и получит ресинком
				MpLog.Swallowed("CommandPipeline.BuildVersionSync: vehicle snapshot", ex);
			}
		}
		return new NetMessage
		{
			Type = MsgType.VersionSync,
			VersionKeys = keys.ToArray(),
			VersionValues = versions.ToArray(),
			SnapshotKeys = snapshotKeys.ToArray(),
			SnapshotRoutes = routeDtos.ToArray()
		};
	}

	public static void SendAck(NetSession net, int peerKey, NetMessage command, int resultCode, long worldSeq, string reasonId = null)
	{
		try
		{
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.OperationResult,
				OpSeq = command.OpSeq,
				JoinNonce = command.JoinNonce,
				ResultCode = resultCode,
				WorldSeq = worldSeq,
				RejectReason = RejectReasonCodes.CodeOf(reasonId),
				ActorPlayerId = OperationStreams.PlayerIdOf(peerKey)
			});
			if (peerKey != 0)
			{
				NetSession.SendToPeerKey(peerKey, json);
			}
			else if (net != null && net.IsActive && net.HasAudience())
			{
				net.Broadcast(json);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendAck failed: {ex.Message}");
		}
	}

	public static int AckCodeOf(OperationStreams.Verdict verdict)
	{
		switch (verdict)
		{
			case OperationStreams.Verdict.DuplicateApplied:
				return NetSession.OpResultCodes.Ok;
			case OperationStreams.Verdict.DuplicateRejected:
				return NetSession.OpResultCodes.Rejected;
			case OperationStreams.Verdict.NoStream:
				return NetSession.OpResultCodes.NoStream;
			case OperationStreams.Verdict.NoRecord:
				// записи нет — клиентский код ждёт вердикта по op-seq; даём «no stream»:
				// клиент перезапросит статус вместо молчаливого generic-reject
				return NetSession.OpResultCodes.NoStream;
			case OperationStreams.Verdict.DuplicatePending:
				// операция ещё в полёте: финальный ack НЕ отправляется (-1), клиент продолжает
				// ждать настоящий вердикт (DeferredExpired означает другое)
				return -1;
			case OperationStreams.Verdict.ContentMismatch:
				return NetSession.OpResultCodes.ContentMismatch;
			case OperationStreams.Verdict.DuplicateStale:
				return NetSession.OpResultCodes.StaleVersion;
			default:
				MpLog.Dbg($"AckCodeOf: unmapped verdict {verdict}");
				return NetSession.OpResultCodes.Rejected;
		}
	}

	public static string FindVersionMismatch(HashSet<string> planned, NetMessage msg)
	{
		if (msg.ExpectedKeys == null || msg.ExpectedVersions == null || msg.ExpectedKeys.Length == 0)
		{
			return null;
		}
		for (int i = 0; i < msg.ExpectedKeys.Length && i < msg.ExpectedVersions.Length; i++)
		{
			string key = msg.ExpectedKeys[i];
			// версии — ulong: сравниваем без сужения до long (при больших счётчиках
			// (long)каст мог дать ложное несовпадение по знаку)
			if (planned.Contains(key) && msg.ExpectedVersions[i] != 0 && (ulong)msg.ExpectedVersions[i] != ObjectVersions.Get(key))
			{
				return key;
			}
		}
		return null;
	}

	public static long ClientVersionOf(NetMessage msg, string key)
	{
		if (msg.ExpectedKeys == null || msg.ExpectedVersions == null)
		{
			return 0;
		}
		for (int i = 0; i < msg.ExpectedKeys.Length && i < msg.ExpectedVersions.Length; i++)
		{
			if (msg.ExpectedKeys[i] == key)
			{
				return msg.ExpectedVersions[i];
			}
		}
		return 0;
	}
}

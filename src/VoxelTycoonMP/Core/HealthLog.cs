using System;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Периодические строки HOST HEALTH и POS HEALTH; счётчики окна — HealthCounters.
internal sealed class HealthLog
{
	private readonly VehicleSync _vehicleSync;

	internal HealthLog(VehicleSync vehicleSync)
	{
		_vehicleSync = vehicleSync;
	}

	internal void LogHostHealth(float pumpStartedAt, int inboxMessagesProcessed)
	{
		if (SessionContext.Net == null || !SessionContext.Net.IsHost)
		{
			return;
		}
		float hostPumpMs = (Time.realtimeSinceStartup - pumpStartedAt) * 1000f;
		if (hostPumpMs > HealthCounters.Current.HostPumpMaxMs)
		{
			HealthCounters.Current.HostPumpMaxMs = hostPumpMs;
		}
		if (inboxMessagesProcessed > HealthCounters.Current.HostPumpMaxBatch)
		{
			HealthCounters.Current.HostPumpMaxBatch = inboxMessagesProcessed;
		}
		float now = Time.unscaledTime;
		HealthCounters.Current.HostFrames++;
		if (now - HealthCounters.Current.LastHostLogAt > 30f)
		{
			float windowSeconds = Math.Max(0.01f, now - HealthCounters.Current.LastHostLogAt);
			HealthCounters.Current.LastHostLogAt = now;
			// FPS хоста и темп позиционного потока: отправка позиций учащается со скоростью
			// игры (HostSendIntervalSeconds), но не чаще кадров — ниже FPS темп и ниже
			float hostFps = HealthCounters.Current.HostFrames / windowSeconds;
			long posQueued = _vehicleSync.Positions.HostSnapshotsQueued;
			float posPacketsPerSecond = (posQueued - HealthCounters.Current.PositionsQueuedLast) / windowSeconds;
			HealthCounters.Current.PositionsQueuedLast = posQueued;
			HealthCounters.Current.HostFrames = 0;
			MpLog.Info(
				$"HOST HEALTH: gc gen0/30s={GC.CollectionCount(0) - HealthCounters.Current.Gen0} gen1/30s={GC.CollectionCount(1) - HealthCounters.Current.Gen1} "
					+ $"gen2/30s={GC.CollectionCount(2) - HealthCounters.Current.Gen2} heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB");
			HealthCounters.Current.Gen0 = GC.CollectionCount(0);
			HealthCounters.Current.Gen1 = GC.CollectionCount(1);
			HealthCounters.Current.Gen2 = GC.CollectionCount(2);
			MpLog.Info(
				$"HOST HEALTH: fps={hostFps:0.0} posPkt/s={posPacketsPerSecond:0.0} inboxLeft={SessionContext.Net.Inbox.Count} maxBatch={HealthCounters.Current.HostPumpMaxBatch}/100 maxPumpMs={HealthCounters.Current.HostPumpMaxMs:0} "
					+ $"outbox={NetSession.DescribeOutboxHealth() ?? "?"} tx30s={NetSession.DescribeTraffic()}");
			HealthCounters.Current.HostPumpMaxMs = 0f;
			HealthCounters.Current.HostPumpMaxBatch = 0;
		}
	}

	internal void LogPosHealthHost()
	{
		float now = Time.unscaledTime;
		if (now - HealthCounters.Current.LastPositionLogAt < 30f)
		{
			return;
		}
		HealthCounters.Current.LastPositionLogAt = now;
		try
		{
			var positions = _vehicleSync.Positions;
			MpLog.Info(
				$"POS HEALTH(host): queued={positions.HostSnapshotsQueued} estBytesQueued={positions.HostBytesQueued} | "
					+ $"materialized={NetSession.PositionPacketsMaterialized} sentBytes={NetSession.PositionBytesSent} "
					+ $"vehiclesSum={NetSession.PositionPacketVehicleSum} droppedByCollapse={NetSession.PositionSnapshotsDropped} "
					+ $"outbox={NetSession.DescribeOutboxHealth() ?? "?"} tx30s={NetSession.DescribeTraffic()} | interest: "
					+ $"{positions.HostInterestSummary ?? ""}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LogPosHealthHost failed: {ex.Message}");
		}
	}

	internal void LogPosHealthClient()
	{
		float now = Time.unscaledTime;
		if (now - HealthCounters.Current.LastPositionLogAt < 30f)
		{
			return;
		}
		HealthCounters.Current.LastPositionLogAt = now;
		try
		{
			var positions = _vehicleSync.Positions;
			MpLog.Info(
				$"POS HEALTH(client): rx={positions.ClientPacketsReceived} empty={positions.ClientEmptyPackets} staleDiscarded={positions.ClientStaleDiscarded} "
					+ $"foreignWorld={positions.ClientForeignWorldDiscarded} interpolated={positions.ClientInterpolated} "
					+ $"extrapolated={positions.ClientExtrapolated} chainFallbacks={positions.ClientChainFallbacks} tail={positions.ClientTailBad}/{positions.ClientTailChecks}:{positions.ClientTailWorst:0.0} headBad={positions.ClientHeadBad} headWorst={positions.ClientHeadWorst:0.0} headMean={positions.ClientHeadMean:0.00} catchups={positions.ClientCatchups}/{positions.ClientAheadHolds} "
					+ $"forkStops={positions.ClientForkStops} hardCorrections={positions.ClientHardCorrections} "
				+ $"reversalHolds={positions.ClientReversalHolds} turnedCatchups={positions.ClientTurnedCatchups} jumps={positions.ClientJumps} maxJump={positions.ClientMaxJump:0.0}m "
					+ $"renderDelay={positions.ClientRenderDelayMs}ms clockOffset={positions.ClientClockOffsetMs}ms "
					+ $"arrivalMedian={positions.ClientMedianArrivalGapMs:0}ms "
					+ $"lastProc={positions.ClientLastProcessingMs:0.0}ms inboxPending={NetSession.PositionInbox.Count}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LogPosHealthClient failed: {ex.Message}");
		}
	}
}

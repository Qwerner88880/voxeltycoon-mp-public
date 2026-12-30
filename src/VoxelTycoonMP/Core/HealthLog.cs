using System;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Периодические строки HOST HEALTH и POS HEALTH. Счётчики окна лежат в ModEntry: они живут весь процесс,
// а этот объект — только один мир.
internal sealed class HealthLog
{
	private readonly VehicleSync _vehicleSync;

	internal HealthLog(VehicleSync vehicleSync)
	{
		_vehicleSync = vehicleSync;
	}

	private static NetSession Net => ModEntry.Net;

	private static ref float _hostPumpMaxMs => ref ModEntry._hostPumpMaxMs;

	private static ref float _lastPosHealthLogAt => ref ModEntry._lastPosHealthLogAt;

	private static ref int _hcG0 => ref ModEntry._hcG0;

	private static ref int _hcG1 => ref ModEntry._hcG1;

	private static ref int _hcG2 => ref ModEntry._hcG2;

	private static ref int _hostHealthFrames => ref ModEntry._hostHealthFrames;

	private static ref long _hcPosQueuedLast => ref ModEntry._hcPosQueuedLast;

	private static ref int _hostPumpMaxBatch => ref ModEntry._hostPumpMaxBatch;

	private static ref float _lastHostHealthLogAt => ref ModEntry._lastHostHealthLogAt;

	internal void LogHostHealth(float pumpStartedAt, int inboxMessagesProcessed)
	{
		if (Net == null || !Net.IsHost)
		{
			return;
		}
		float hostPumpMs = (Time.realtimeSinceStartup - pumpStartedAt) * 1000f;
		if (hostPumpMs > _hostPumpMaxMs)
		{
			_hostPumpMaxMs = hostPumpMs;
		}
		if (inboxMessagesProcessed > _hostPumpMaxBatch)
		{
			_hostPumpMaxBatch = inboxMessagesProcessed;
		}
		float now = Time.unscaledTime;
		_hostHealthFrames++;
		if (now - _lastHostHealthLogAt > 30f)
		{
			float windowSeconds = Math.Max(0.01f, now - _lastHostHealthLogAt);
			_lastHostHealthLogAt = now;
			// FPS хоста и темп позиционного потока: отправка позиций учащается со скоростью
			// игры (HostSendIntervalSeconds), но не чаще кадров — ниже FPS темп и ниже
			float hostFps = _hostHealthFrames / windowSeconds;
			long posQueued = _vehicleSync.Positions.HostSnapshotsQueued;
			float posPacketsPerSecond = (posQueued - _hcPosQueuedLast) / windowSeconds;
			_hcPosQueuedLast = posQueued;
			_hostHealthFrames = 0;
			MpLog.Info(
				$"HOST HEALTH: gc gen0/30s={GC.CollectionCount(0) - _hcG0} gen1/30s={GC.CollectionCount(1) - _hcG1} "
					+ $"gen2/30s={GC.CollectionCount(2) - _hcG2} heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB");
			_hcG0 = GC.CollectionCount(0);
			_hcG1 = GC.CollectionCount(1);
			_hcG2 = GC.CollectionCount(2);
			MpLog.Info(
				$"HOST HEALTH: fps={hostFps:0.0} posPkt/s={posPacketsPerSecond:0.0} inboxLeft={Net.Inbox.Count} maxBatch={_hostPumpMaxBatch}/100 maxPumpMs={_hostPumpMaxMs:0} "
					+ $"outbox={NetSession.DescribeOutboxHealth() ?? "?"} tx30s={NetSession.DescribeTraffic()}");
			_hostPumpMaxMs = 0f;
			_hostPumpMaxBatch = 0;
		}
	}

	internal void LogPosHealthHost()
	{
		float now = Time.unscaledTime;
		if (now - _lastPosHealthLogAt < 30f)
		{
			return;
		}
		_lastPosHealthLogAt = now;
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
		if (now - _lastPosHealthLogAt < 30f)
		{
			return;
		}
		_lastPosHealthLogAt = now;
		try
		{
			var positions = _vehicleSync.Positions;
			MpLog.Info(
				$"POS HEALTH(client): rx={positions.ClientPacketsReceived} empty={positions.ClientEmptyPackets} staleDiscarded={positions.ClientStaleDiscarded} "
					+ $"foreignWorld={positions.ClientForeignWorldDiscarded} interpolated={positions.ClientInterpolated} "
					+ $"extrapolated={positions.ClientExtrapolated} chainFallbacks={positions.ClientChainFallbacks} tail={positions.ClientTailBad}/{positions.ClientTailChecks}:{positions.ClientTailWorst:0.0} headBad={positions.ClientHeadBad} headWorst={positions.ClientHeadWorst:0.0} headMean={positions.ClientHeadMean:0.00} catchups={positions.ClientCatchups}/{positions.ClientAheadHolds} "
					+ $"forkStops={positions.ClientForkStops} hardCorrections={positions.ClientHardCorrections} "
				+ $"reversalHolds={positions.ClientReversalHolds} jumps={positions.ClientJumps} maxJump={positions.ClientMaxJump:0.0}m "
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

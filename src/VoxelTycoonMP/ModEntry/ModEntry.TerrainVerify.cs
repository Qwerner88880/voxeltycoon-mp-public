using System;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Страховка урезанного сейва (TerrainTrim): клиент сверяет рельеф с контрольными клетками хоста.
public partial class ModEntry
{
	// MsgType.TerrainProbe
	private void HandleCase_TerrainProbe(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			return;
		}
		try
		{
			bool matches = TerrainTrim.Verify(msg.TerrainProbe, out int cells, out int mismatches);
			if (matches)
			{
				MpLog.Info($"TERRAIN-VERIFY ok: {cells} cells, {mismatches} differ");
				return;
			}
			MpLog.Error($"TERRAIN-VERIFY mismatch: {mismatches} of {cells} cells differ from the host");
			NotifyStatic(MpStrings.Get("mp_terrain_verify_failed", mismatches.ToString(), cells.ToString()));
			Net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TerrainTrimFailed,
				ZoneCounts = new[] { mismatches, cells }
			}));
		}
		catch (Exception swallowed)
		{
			MpLog.Error($"TERRAIN-VERIFY: сверка не выполнена: {swallowed.Message}");
		}
	}

	// MsgType.ModStateSync
	private void HandleCase_ModStateSync(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			return;
		}
		ModStateSync.Apply(msg);
	}

	// MsgType.ModFieldSync
	private void HandleCase_ModFieldSync(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			return;
		}
		ModFieldSync.Apply(msg);
	}

	// MsgType.TerrainTrimFailed
	private void HandleCase_TerrainTrimFailed(NetMessage msg, int senderPeerKey)
	{
		if (!Net.IsHost)
		{
			return;
		}
		// Рапорт может прислать только загрузившийся клиент: проба доставляется
		// из join-replay очереди, которая дренируется лишь Ready-пирам
		// (ContinueReplayFlush). Пакет от грузящегося/незнакомого пира — crafted:
		// один такой выключал бы урезание сейва до конца сессии для всех
		var peer = HostPeerRegistry.Find(senderPeerKey);
		if (peer == null || peer.Phase != HostPeerPhase.Ready)
		{
			MpLog.Info($"TERRAIN-VERIFY: TerrainTrimFailed от пира {senderPeerKey} "
				+ $"(фаза {peer?.Phase.ToString() ?? "unknown"}) отброшен — рапортует только загрузившийся клиент");
			return;
		}
		if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.TerrainTrimReport, 2f))
		{
			return;
		}
		// Легитимная пара — от провалившей сверки: расхождений больше порога
		// допустимости (тот же ProbeAcceptable, что у клиента) и не больше числа
		// проверенных клеток; иная пара — crafted, урезание не выключаем
		int mismatches = msg.ZoneCounts != null && msg.ZoneCounts.Length > 1 ? msg.ZoneCounts[0] : 0;
		int cells = msg.ZoneCounts != null && msg.ZoneCounts.Length > 1 ? msg.ZoneCounts[1] : 0;
		if (mismatches < 1 || mismatches > cells || TerrainTrim.ProbeAcceptable(mismatches, cells))
		{
			MpLog.Info($"TERRAIN-VERIFY: TerrainTrimFailed от пира {senderPeerKey} с неверной парой {mismatches}/{cells} отброшен");
			return;
		}
		TerrainTrim.DisableForSession();
		string who = PlayerRegistry.NameOf(OperationStreams.PlayerIdOf(senderPeerKey));
		MpLog.Error($"TERRAIN-VERIFY: client '{who}' reported a terrain mismatch ({mismatches}/{cells}); "
			+ "terrain trimming is off until the end of the session");
		NotifyStatic(MpStrings.Get("mp_terrain_trim_off", who));
	}
}

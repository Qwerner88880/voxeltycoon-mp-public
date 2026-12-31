using System;
using System.Globalization;
using System.Text;

namespace VoxelTycoonMP;

// Числовые столбцы строки показателей. Порядок совпадает с MetricsCsv.Header (проверяет patchtest).
// NaN — «не применимо» (например, согласие с хостом у самого хоста): в файле пустая клетка.
internal enum Col
{
	TimeS, WindowS, Frames, Fps, FrameAvgMs, FrameP95Ms, FrameMaxMs, ModAvgMs, ModP95Ms, ModMaxMs, ModSharePct,
	Slow33, Slow100, Slow33Pct, SectionMaxMs,
	RttMs, TxBps, RxBps, TxPps, RxPps, TxCmdBps, RxCmdBps, TxPosBps, RxPosBps, TxCargoBps, RxCargoBps,
	TxCursorBps, RxCursorBps, TxSaveBps, RxSaveBps,
	QueueInbox, QueuePositions, QueueCargo, QueueOutboxItems, QueueOutboxKb, QueuePending, QueueDeferred, CompressRatio,
	HeapMb, MonoUsedMb, MonoReservedMb, UnityAllocMb, UnityReservedMb, Gc0, Gc1, Gc2, MemGrowthMbMin, ModAllocKbS,
	WsBeats, WsMismatches, WsDiffZones, StateDiffGroups, WsRepairs, WsResyncRequests, MismatchNowS, MismatchMaxS,
	AgreePct, VehErrMeanM, VehErrMaxM, VehJumps, VehJumpMaxM, VehHardCorrections,
	Count
}

internal static class MetricsCsv
{
	internal const string Header = "t_s,window_s,frames,fps,frame_avg_ms,frame_p95_ms,frame_max_ms,mod_avg_ms,mod_p95_ms,mod_max_ms,mod_share_pct,"
		+ "slow33,slow100,slow33_pct,section_max_ms,"
		+ "rtt_ms,tx_bps,rx_bps,tx_pps,rx_pps,tx_cmd_bps,rx_cmd_bps,tx_pos_bps,rx_pos_bps,tx_cargo_bps,rx_cargo_bps,"
		+ "tx_cursor_bps,rx_cursor_bps,tx_save_bps,rx_save_bps,"
		+ "q_inbox,q_positions,q_cargo,q_outbox_items,q_outbox_kb,q_pending,q_deferred,compress_ratio,"
		+ "heap_mb,mono_used_mb,mono_reserved_mb,unity_alloc_mb,unity_reserved_mb,gc0,gc1,gc2,mem_growth_mb_min,mod_alloc_kb_s,"
		+ "ws_beats,ws_mismatches,ws_diff_zones,state_diff_groups,ws_repairs,ws_resync_requests,mismatch_now_s,mismatch_max_s,"
		+ "agree_pct,veh_err_mean_m,veh_err_max_m,veh_jumps,veh_jump_max_m,veh_hard_corrections,"
		+ "slow_section,verdict";

	public static double[] NewRow()
	{
		var row = new double[(int)Col.Count];
		for (int i = 0; i < row.Length; i++)
		{
			row[i] = double.NaN;
		}
		return row;
	}

	public static string Format(double[] row, string slowSection, string verdict)
	{
		var text = new StringBuilder(512);
		for (int i = 0; i < (int)Col.Count; i++)
		{
			if (!double.IsNaN(row[i]) && !double.IsInfinity(row[i]))
			{
				text.Append(Math.Round(row[i], 3).ToString(CultureInfo.InvariantCulture));
			}
			text.Append(',');
		}
		return text.Append(slowSection).Append(',').Append(verdict).ToString();
	}
}

using System;
using System.Diagnostics;
using System.Text;
using UnityEngine.Profiling;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Локальные показатели работы мода: расхождение с хостом, сеть, память, кадр. Только
/// читает чужие счётчики; ничего никуда не отправляет. В файл не попадают имена, номера и адреса.</summary>
internal static class MpMetrics
{
	private const double LogSeconds = 60;

	private sealed class State
	{
		public readonly MetricsAccumulator Totals = new();

		public MetricsFile File;

		public double[] LastRow;

		public long LastStamp;

		public double NextLogAt = LogSeconds;

		public long[] Wire;

		public int Gc0, Gc1, Gc2;

		public long CompressedRaw, CompressedWire;

		public VehiclePositionStream Vehicles;

		public double HeadSum;

		public long HeadCount, Jumps, HardCorrections;
	}

	private static readonly SessionData<State> Session = new();

	/// <summary>Накопленное за партию.</summary>
	internal static MetricsAccumulator Totals => Session.Current.Totals;

	/// <summary>Значения последнего закрытого окна; null — сетевой игры нет или окно ещё не набралось.</summary>
	internal static double[] LastRow => Session.Current.LastRow;

	// занятая куча Mono: разница вокруг кадра мода — приблизительный объём выделенного им
	internal static long UsedMemory() => Profiler.GetMonoUsedSizeLong();

	/// <summary>Конец кадра мода: allocBytes — прирост кучи за кадр (0, если прошла сборка мусора).</summary>
	internal static void EndFrame(MetricsFrameClock clock, long allocBytes)
	{
		try
		{
			var state = Session.Current;
			var net = ModEntry.Net;
			if (net == null || SessionController.Role == SessionRole.Off)
			{
				state.LastStamp = 0;
				return;
			}
			long now = Stopwatch.GetTimestamp();
			long previous = state.LastStamp;
			state.LastStamp = now;
			if (previous == 0)
			{
				Baseline(state);
				return;
			}
			double frameMs = (now - previous) * 1000.0 / Stopwatch.Frequency;
			var totals = state.Totals;
			totals.AddFrame(frameMs, clock.TotalMs, allocBytes);
			for (var section = FrameSection.Outside; section < FrameSection.Count; section++)
			{
				totals.NoteSection(section, clock.SectionMs(section));
			}
			if (!net.IsHost)
			{
				var world = WorldSyncStats.Current;
				totals.NoteAgreement(world.BeatsReceived > 0, world.Diverged || world.Stuck || StateHeal.MismatchLasts || LinkCheckGuest.DifferingKinds > 0, frameMs / 1000);
			}
			if (totals.WindowReady)
			{
				CloseWindow(state, net);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("MpMetrics.EndFrame", ex);
		}
	}

	// счётчики сети и сборок мусора общие на процесс: считаем прирост от начала окна
	private static void Baseline(State state)
	{
		state.Wire = NetSession.ReadWireCounters();
		state.Gc0 = GC.CollectionCount(0);
		state.Gc1 = GC.CollectionCount(1);
		state.Gc2 = GC.CollectionCount(2);
		FrameCompression.ReadTotals(out state.CompressedRaw, out state.CompressedWire);
	}

	private static void CloseWindow(State state, NetSession net)
	{
		var row = MetricsCsv.NewRow();
		double monoUsed = Megabytes(Profiler.GetMonoUsedSizeLong());
		string slowSection = state.Totals.TakeWindow(row, monoUsed);
		double seconds = row[(int)Col.WindowS];
		FillNetwork(state, net, row, seconds);
		FillMemory(state, row, monoUsed);
		if (!net.IsHost)
		{
			FillWorld(row);
			FillVehicles(state, row);
		}
		state.LastRow = row;
		var verdict = MetricsVerdict.Overall(row);
		bool record = MpSettings.Data.RecordMetrics;
		state.File = Record(record, state.File, MpLog.LogDirectory(), net.IsHost ? "host" : "guest",
			MetricsCsv.Format(row, slowSection, MetricsVerdict.Code(verdict)));
		if (record && state.Totals.SessionSeconds >= state.NextLogAt)
		{
			state.NextLogAt = state.Totals.SessionSeconds + LogSeconds;
			MpLog.Info("METRICS: " + Summary(row, slowSection, verdict));
		}
	}

	/// <summary>Дописать строку окна в файл партии, открыв его при первой строке.</summary>
	internal static MetricsFile Record(bool enabled, MetricsFile file, string folder, string role, string row)
	{
		if (!enabled)
		{
			return file;
		}
		file ??= new MetricsFile(folder, role,
			$"VoxelTycoonMP metrics mod={MpLog.ModVersion} game={ModCompatibility.GameVersion()} role={role}");
		file.Append(row);
		return file;
	}

	private static void FillNetwork(State state, NetSession net, double[] row, double seconds)
	{
		long[] wire = NetSession.ReadWireCounters();
		long[] before = state.Wire ?? wire;
		state.Wire = wire;
		double txBytes = 0, rxBytes = 0, txFrames = 0, rxFrames = 0;
		var tx = new double[WireGroups.Count];
		var rx = new double[WireGroups.Count];
		for (int i = 0; i < wire.Length; i += 2)
		{
			bool received = i >= NetSession.WireReceivedOffset;
			int kind = (received ? i - NetSession.WireReceivedOffset : i) / 2;
			double bytes = Math.Max(0, wire[i] - before[i]) / seconds;
			double frames = Math.Max(0, wire[i + 1] - before[i + 1]) / seconds;
			int group = WireGroups.Of(kind);
			(received ? rx : tx)[group] += bytes;
			// передача мира — разовый всплеск при входе: в общий поток игры не входит
			if (group == WireGroups.Save)
			{
				continue;
			}
			if (received)
			{
				rxBytes += bytes;
				rxFrames += frames;
			}
			else
			{
				txBytes += bytes;
				txFrames += frames;
			}
		}
		row[(int)Col.TxBps] = txBytes;
		row[(int)Col.RxBps] = rxBytes;
		row[(int)Col.TxPps] = txFrames;
		row[(int)Col.RxPps] = rxFrames;
		row[(int)Col.TxCmdBps] = tx[WireGroups.Commands];
		row[(int)Col.RxCmdBps] = rx[WireGroups.Commands];
		row[(int)Col.TxPosBps] = tx[WireGroups.Positions];
		row[(int)Col.RxPosBps] = rx[WireGroups.Positions];
		row[(int)Col.TxCargoBps] = tx[WireGroups.Cargo];
		row[(int)Col.RxCargoBps] = rx[WireGroups.Cargo];
		row[(int)Col.TxCursorBps] = tx[WireGroups.Cursors];
		row[(int)Col.RxCursorBps] = rx[WireGroups.Cursors];
		row[(int)Col.TxSaveBps] = tx[WireGroups.Save];
		row[(int)Col.RxSaveBps] = rx[WireGroups.Save];
		row[(int)Col.RttMs] = Rtt(net);
		row[(int)Col.QueueInbox] = net.Inbox.Count;
		row[(int)Col.QueuePositions] = NetSession.PositionInbox.Count + NetSession.PositionBinInbox.Count;
		row[(int)Col.QueueCargo] = NetSession.CargoBinInbox.Count;
		NetSession.ReadOutboxTotals(out long items, out long queuedBytes);
		row[(int)Col.QueueOutboxItems] = items;
		row[(int)Col.QueueOutboxKb] = queuedBytes / 1024.0;
		row[(int)Col.QueuePending] = PendingCommands.WaitingCount;
		row[(int)Col.QueueDeferred] = GuestConfirmations.PendingCount;
		FrameCompression.ReadTotals(out long raw, out long packed);
		if (packed > state.CompressedWire)
		{
			row[(int)Col.CompressRatio] = (double)(raw - state.CompressedRaw) / (packed - state.CompressedWire);
		}
		state.CompressedRaw = raw;
		state.CompressedWire = packed;
	}

	// гость меряет пинг до хоста, хост — худший из подключённых (у TCP хоста его нет)
	private static double Rtt(NetSession net)
	{
		if (!net.IsHost)
		{
			return PingSync.RttMs > 0 ? PingSync.RttMs : double.NaN;
		}
		double worst = double.NaN;
		foreach (int peerKey in PlayerRegistry.PeerKeys())
		{
			if (NetSession.TryGetPeerRttMs(peerKey, out int rtt) && rtt >= 0 && !(rtt <= worst))
			{
				worst = rtt;
			}
		}
		return worst;
	}

	private static void FillMemory(State state, double[] row, double monoUsed)
	{
		row[(int)Col.MonoUsedMb] = monoUsed;
		row[(int)Col.MonoReservedMb] = Megabytes(Profiler.GetMonoHeapSizeLong());
		row[(int)Col.UnityAllocMb] = Megabytes(Profiler.GetTotalAllocatedMemoryLong());
		row[(int)Col.UnityReservedMb] = Megabytes(Profiler.GetTotalReservedMemoryLong());
		int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
		row[(int)Col.Gc0] = gc0 - state.Gc0;
		row[(int)Col.Gc1] = gc1 - state.Gc1;
		row[(int)Col.Gc2] = gc2 - state.Gc2;
		state.Gc0 = gc0;
		state.Gc1 = gc1;
		state.Gc2 = gc2;
	}

	// счётчики сверки живут столько же, сколько сетевая игра: это итоги партии, не окна
	private static void FillWorld(double[] row)
	{
		var world = WorldSyncStats.Current;
		row[(int)Col.WsBeats] = world.BeatsReceived;
		row[(int)Col.WsMismatches] = world.Mismatches;
		row[(int)Col.WsDiffZones] = world.DifferingZones;
		string state = StateHeal.LastCheckText;
		if (state != null)
		{
			row[(int)Col.StateDiffGroups] = (state.Length == 0 ? 0 : state.Split(';').Length) + LinkCheckGuest.DifferingKinds;
		}
		row[(int)Col.WsRepairs] = world.Recoveries + LinkCheckGuest.Repairs;
		row[(int)Col.WsResyncRequests] = world.VectorRequests + world.ZoneKeyRequests + world.FullFallbacks + LinkCheckGuest.Requests;
	}

	private static void FillVehicles(State state, double[] row)
	{
		var vehicles = ModEntry.VehiclePositions;
		if (vehicles == null)
		{
			return;
		}
		if (!ReferenceEquals(vehicles, state.Vehicles))
		{
			state.Vehicles = vehicles;
			state.HeadSum = 0;
			state.HeadCount = state.Jumps = state.HardCorrections = 0;
		}
		long checks = vehicles.ProbeHeadCount - state.HeadCount;
		if (checks > 0)
		{
			row[(int)Col.VehErrMeanM] = (vehicles.ProbeHeadSum - state.HeadSum) / checks;
		}
		row[(int)Col.VehJumps] = vehicles.ProbeJumps - state.Jumps;
		row[(int)Col.VehHardCorrections] = vehicles.ClientHardCorrections - state.HardCorrections;
		vehicles.TakeProbePeaks(out float headMax, out float jumpMax);
		if (checks > 0)
		{
			row[(int)Col.VehErrMaxM] = headMax;
		}
		row[(int)Col.VehJumpMaxM] = jumpMax;
		state.HeadSum = vehicles.ProbeHeadSum;
		state.HeadCount = vehicles.ProbeHeadCount;
		state.Jumps = vehicles.ProbeJumps;
		state.HardCorrections = vehicles.ClientHardCorrections;
	}

	private static double Megabytes(long bytes) => bytes / 1048576.0;

	private static string Number(double[] row, Col column, double scale = 1)
	{
		double value = row[(int)column];
		return double.IsNaN(value) ? "-" : (value / scale).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
	}

	private static string Summary(double[] row, string slowSection, Verdict verdict)
	{
		return $"fps={Number(row, Col.Fps)} frame_p95={Number(row, Col.FrameP95Ms)}ms mod_p95={Number(row, Col.ModP95Ms)}ms "
			+ $"mod_max={Number(row, Col.ModMaxMs)}ms slow_section={slowSection} slow50={Number(row, Col.Slow50)} rtt={Number(row, Col.RttMs)}ms "
			+ $"rx={Number(row, Col.RxBps, 1024)}KB/s tx={Number(row, Col.TxBps, 1024)}KB/s mono={Number(row, Col.MonoUsedMb)}MB "
			+ $"growth={Number(row, Col.MemGrowthMbMin)}MB/min agree={Number(row, Col.AgreePct)}% veh_err={Number(row, Col.VehErrMeanM)}m "
			+ $"verdict={MetricsVerdict.Code(verdict)}";
	}

	/// <summary>Строки для «Скопировать сведения».</summary>
	internal static void Describe(StringBuilder text)
	{
		var row = LastRow;
		if (row == null)
		{
			return;
		}
		text.AppendLine($"Показатели (последние 10 с): {Summary(row, "-", MetricsVerdict.Overall(row))}");
		var totals = Session.Current.Totals;
		text.AppendLine($"Показатели за партию: {totals.SessionSeconds / 60:0} мин, кадров дольше 50 мс {totals.Slow50Total}, "
			+ $"дольше 100 мс {totals.Slow100Total}, наибольшее расхождение с хостом {totals.MismatchMaxSeconds:0} с");
	}

	/// <summary>Сколько кадров дольше 50 и 100 мс за партию — для окна настроек.</summary>
	internal static void SlowTotals(out long over50, out long over100)
	{
		over50 = Session.Current.Totals.Slow50Total;
		over100 = Session.Current.Totals.Slow100Total;
	}
}

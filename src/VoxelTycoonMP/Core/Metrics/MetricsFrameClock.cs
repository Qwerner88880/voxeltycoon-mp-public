using System;
using System.Diagnostics;

namespace VoxelTycoonMP;

internal enum FrameSection
{
	Outside,
	Session,
	ClientStreams,
	HostDuties,
	WorldSyncs,
	Join,
	Heartbeat,
	Inbox,
	Ui,
	Count
}

// Секундомер кадра мода: Mark закрывает прошлый участок и начинает следующий. Без выделения памяти.
internal sealed class MetricsFrameClock
{
	private readonly long[] _ticks = new long[(int)FrameSection.Count];

	private FrameSection _current;

	private long _start;

	private long _last;

	public double TotalMs { get; private set; }

	public void Start()
	{
		Array.Clear(_ticks, 0, _ticks.Length);
		_current = FrameSection.Outside;
		_start = _last = Stopwatch.GetTimestamp();
	}

	public void Mark(FrameSection next)
	{
		long now = Stopwatch.GetTimestamp();
		_ticks[(int)_current] += now - _last;
		_last = now;
		_current = next;
	}

	public void Stop()
	{
		Mark(_current);
		TotalMs = ToMs(_last - _start);
	}

	public double SectionMs(FrameSection section) => ToMs(_ticks[(int)section]);

	private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

	public static string NameOf(FrameSection section)
	{
		switch (section)
		{
			case FrameSection.Outside: return "outside";
			case FrameSection.Session: return "session";
			case FrameSection.ClientStreams: return "client_streams";
			case FrameSection.HostDuties: return "host_duties";
			case FrameSection.WorldSyncs: return "world_syncs";
			case FrameSection.Join: return "join";
			case FrameSection.Heartbeat: return "heartbeat";
			case FrameSection.Inbox: return "inbox";
			case FrameSection.Ui: return "ui";
			default: return "";
		}
	}
}

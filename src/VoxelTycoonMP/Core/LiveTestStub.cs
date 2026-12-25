#if !VTMP_LIVETEST
using System;

namespace VoxelTycoonMP;

// Production build: the live-test stand is not shipped. The real LiveTest and LiveTestScript
// (src/VoxelTycoonMP/LiveTest) compile only when MpLiveTest=true. These stubs keep the normal
// code compiling and make every test hook stay inactive.
public static class LiveTest
{
	private const string Flag = "--mp-livetest";

	public static bool Active => false;

	internal const string HistoryLabel = "host-history";

	internal static string Role => null;

	internal static bool IsHost => false;

	internal static string RunDirectory => null;

	internal static string Save => null;

	internal static string JoinAddress => null;

	internal static string PlayerName => null;

	internal static string Identity => null;

	internal static float DurationSeconds => 0f;

	internal static int Speed => 0;

	internal static float StartDelaySeconds => 0f;

	internal static int ScreenshotSeconds => 0;

	internal static bool Follow => false;

	internal static int FrameRateCap => 0;

	internal static string ScriptPath => null;

	internal static bool NewGame => false;

	internal static bool NoSteam => false;

	internal static bool LagActive => false;

	internal static float LagMilliseconds => 0f;

	internal static float LagJitterMilliseconds => 0f;

	internal static int Life => 1;

	internal static void NoteWorldStart()
	{
	}

	internal static void ParseCommandLine()
	{
	}

	internal static void ApplyProcessSettings()
	{
	}

	internal static bool LoadTestSave()
	{
		return false;
	}

	// Same argument contract as the real parser; patchtest exercises it on the production
	// assembly when the live-test build is not available.
	public static int Parse(string[] arguments, Action<string, string> accept)
	{
		int parsed = 0;
		for (int i = 0; i < arguments.Length; i++)
		{
			if (!string.Equals(arguments[i], Flag, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}
			for (int j = i + 1; j < arguments.Length; j++)
			{
				int equals = arguments[j].IndexOf('=');
				if (equals <= 0)
				{
					break;
				}
				accept(arguments[j].Substring(0, equals), arguments[j].Substring(equals + 1));
				parsed++;
			}
			break;
		}
		return parsed;
	}
}

public sealed class LiveTestScript
{
	public LiveTestScript(string path)
	{
	}

	public void OnSharedChunk(string chunk, bool history = false)
	{
	}

	internal string OwnActionHistory()
	{
		return "";
	}

	public void Tick(float elapsed)
	{
	}

	public void Snapshot(float elapsed, string trigger, string probeTarget = null)
	{
	}

	public void LogBuildingCensus(float elapsed)
	{
	}
}

internal sealed class LagDelayer : IDisposable
{
	internal LagDelayer(float baseMilliseconds, float jitterMilliseconds)
	{
	}

	internal void Schedule(Action deliver)
	{
		deliver();
	}

	public void Dispose()
	{
	}
}
#endif

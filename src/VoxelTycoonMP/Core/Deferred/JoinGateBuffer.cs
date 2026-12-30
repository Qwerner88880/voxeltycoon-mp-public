using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: команды пира, пришедшие до конца его входа, ждут здесь и потом идут обычным конвейером.
internal static class JoinGateBuffer
{
	private const int CommandLimit = 32;

	private const long ByteLimit = 8L * 1024 * 1024;

	private sealed class State
	{
		public readonly Dictionary<int, List<string>> Buffers = new();
	}

	private static readonly SessionData<State> World = new();

	internal static Dictionary<int, List<string>> Buffers => World.Current.Buffers;

	internal static bool TryAdd(int peerKey, string json)
	{
		try
		{
			if (!Buffers.TryGetValue(peerKey, out var buffered))
			{
				buffered = new List<string>();
				Buffers[peerKey] = buffered;
			}
			if (buffered.Count >= CommandLimit)
			{
				return false;
			}
			long bytes = 0;
			for (int i = 0; i < buffered.Count; i++)
			{
				bytes += NetSession.RetainedJsonCost(buffered[i]);
			}
			if (bytes + NetSession.RetainedJsonCost(json) > ByteLimit)
			{
				MpLog.Info($"JOIN-GATE: byte budget exceeded for peer {peerKey} — command not buffered");
				return false;
			}
			buffered.Add(json);
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("ModEntry.BufferJoinGateCommand", swallowed);
			return false;
		}
	}

	/// <summary>Забрать накопленное пиром; false — забирать нечего.</summary>
	internal static bool TryTake(int peerKey, out List<string> buffered)
	{
		if (!Buffers.TryGetValue(peerKey, out buffered) || buffered.Count == 0)
		{
			return false;
		}
		Buffers.Remove(peerKey);
		return true;
	}

	internal static void Drop(int peerKey)
	{
		Buffers.Remove(peerKey);
	}
}

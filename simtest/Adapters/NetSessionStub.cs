using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

/// <summary>Замена сетевой сессии мода: OperationStreams спрашивает у неё только эти две вещи.</summary>
internal static class NetSession
{
    public static readonly HashSet<int> Connected = new();

    public static bool HasPeer(int peerKey) => Connected.Contains(peerKey);

    public static bool IsCommandType(MsgType type) => MessageClassification.IsCommand(type);
}

/// <summary>Поля настоящего NetMessage, которые читает ZoneAnswer.</summary>
internal sealed class NetMessage
{
    public long WorldSeq;

    public int[] ZoneKeys;

    public string[] BuildingRefs;

    public int ChunkIndex;

    public int ChunkCount;
}

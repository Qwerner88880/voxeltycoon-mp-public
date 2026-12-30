using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Данные модов от хоста: на хосте чужая копия не применяется.
internal static class ModSyncMessages
{
	// MsgType.ModStateSync
	internal static void HandleCase_ModStateSync(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			return;
		}
		ModStateSync.Apply(msg);
	}

	// MsgType.ModFieldSync
	internal static void HandleCase_ModFieldSync(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			return;
		}
		ModFieldSync.Apply(msg);
	}
}

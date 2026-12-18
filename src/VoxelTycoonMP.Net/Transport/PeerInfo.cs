using System;

namespace VoxelTycoonMP.Net;

// Найденная в локальной сети игра: имя, адрес, порт, когда видели в последний раз.
public class PeerInfo
{
	public string SessionId;

	public string DisplayName;

	public string Address;

	public int TcpPort;

	public DateTime LastSeenUtc;
}

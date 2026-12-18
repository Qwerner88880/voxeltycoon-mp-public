namespace VoxelTycoonMP.Net;

// Стадия входа игрока на стороне хоста: идёт передача сейва, ждём готовности клиента, в игре.
public enum HostPeerPhase
{
	Transferring,
	WaitingReady,
	Ready
}

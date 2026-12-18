namespace VoxelTycoonMP.Net;

// Состояние сессии: от «не в сети» через подключение и загрузку мира до игры и переподключения.
public enum SessionState
{
	Solo,
	HostStarting,
	Hosting,
	HostClosing,
	Connecting,
	ReceivingCheckpoint,
	LoadingWorld,
	Ready,
	Reconnecting
}

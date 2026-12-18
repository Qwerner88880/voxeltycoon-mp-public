namespace VoxelTycoonMP.Net;

// Соединение с одним участником (TCP или Steam): отправить кадр, закрыть.
public interface IPeerConnection
{
	string RemoteDescription { get; }

	void Send(byte kind, byte[] payload);

	void Close();
}

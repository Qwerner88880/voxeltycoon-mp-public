namespace VoxelTycoonMP.Patches;

// Признак «клиент сейчас ставит здание»: в этот момент игра не должна создавать станции и депо в списке назначений — их пришлёт хост.
internal static class ClientBuildWindowHelper
{
	internal static bool IsClientBuildWindow()
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			return BuildCapture.Active;
		}
		return false;
	}
}

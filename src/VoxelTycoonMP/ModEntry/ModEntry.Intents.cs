using UnityEngine;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Общие для всех клиентских патчей точки входа: выполнить действие локально, отправить запрос или отказать.
public partial class ModEntry
{
	private static float _nextIntentBlockedNotifyAt;

	public static ClientIntentDecision DecideClientIntent()
	{
		var net = Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (SaveManager.LoadingMetadata != null)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (ProductionSync.ApplyingDeviceState)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (!SessionController.CanSubmitCommands)
		{
			return ClientIntentDecision.Block;
		}
		return ClientIntentDecision.SendIntent;
	}

	public static void NotifyIntentBlocked()
	{
		if (Time.unscaledTime >= _nextIntentBlockedNotifyAt)
		{
			_nextIntentBlockedNotifyAt = Time.unscaledTime + 5f;
			ShowNotification(MpStrings.Get("mp_wait_ready"));
		}
	}
}

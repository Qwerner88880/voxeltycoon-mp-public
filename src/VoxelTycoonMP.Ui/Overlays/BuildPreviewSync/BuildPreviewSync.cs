using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Ядро: поля-тайминги, словари удалённых превью, Dispose.
public partial class BuildPreviewSync
{
	// Стадии превью постройки (NetMessage.PreviewStage)
	private const byte StagePlacing = 0;    // игрок примеряет постройку

	private const byte StageAwaiting = 1;   // нажал «построить», ждёт подтверждения хоста

	private const byte StageClosed = 2;     // подтверждение пришло или истёк срок ожидания

	private const byte StageCancelled = 3;  // призрак убран без постройки

	private const float SendIntervalSeconds = 0.15f;

	private int _lastSentStage = -1;

	// когда отправлен StageAwaiting: грейс, в котором CaptureLocal не понижает
	// стадию обратно в StagePlacing на кадре клика (призрак уничтожается позже)
	private float _awaitingSentAt = -1f;

	private NetMessage _lastPlan;

	private readonly Dictionary<int, RemotePreview> _remoteById = new();

	private readonly Dictionary<string, RemotePreview> _remoteByName = new();

	private const float PickingLifetime = 2.5f;

	private const float AwaitingLifetime = 6f;

	private const float OwnAwaitingWatchdog = 5f;

	public void Dispose()
	{
		foreach (var pair in _remoteById)
		{
			pair.Value?.Destroy();
		}
		_remoteById.Clear();
		foreach (var preview in _remoteByName)
		{
			preview.Value?.Destroy();
		}
		_remoteByName.Clear();
	}
}

using System;
using System.Diagnostics;
using UnityEngine;
using VoxelTycoon.SceneControl;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Присмотр за кадрами мода: пришли ли они вообще, сбои и долгие паузы. Живёт вместе с ModEntry.
internal sealed class FrameWatch
{
	private readonly Func<bool> _seen;

	private readonly DependencyWaits _dependencyWaits;

	private readonly ConveyorSync _conveyorSync;

	private float _lastFrameAt;

	private int _gc0;

	private int _gc1;

	private int _gc2;

	private float _lastFreezeLogAt;

	private string _lastFrameError;

	private float _lastFrameErrorAt;

	internal FrameWatch(Func<bool> updatesSeen, DependencyWaits dependencyWaits, ConveyorSync conveyorSync)
	{
		_seen = updatesSeen;
		_dependencyWaits = dependencyWaits;
		_conveyorSync = conveyorSync;
	}

	private bool _updatesSeen => _seen();

	private static float _deferredLastPassMs => ModEntry._deferredLastPassMs;

	private static float _deferredMaxOpMs => ModEntry._deferredMaxOpMs;

	private static float _hostPumpMaxMs => ModEntry._hostPumpMaxMs;

	// первый кадр после загрузки мира не «фриз»: _lastFrameAt переживает загрузку
	// и отсчитывал 20-30 с создания мира как FRAME FREEZE (замер, а не ошибка мода)
	internal void ForgetLastFrame()
	{
		_lastFrameAt = 0f;
	}

	internal void NoteFrameError(Exception error)
	{
		string text = $"{error.GetType().Name}: {error.Message}";
		if (text == _lastFrameError && Time.unscaledTime - _lastFrameErrorAt < 60f)
		{
			return;
		}
		_lastFrameError = text;
		_lastFrameErrorAt = Time.unscaledTime;
		MpLog.Error($"OnUpdate: сбой кадра (повторы того же — раз в минуту): {error}");
	}

	internal void WatchFirstUpdates()
	{
		SceneController.Current.StartCoroutine(ModManagerGuard.Watch(() => _updatesSeen, ModManagerGuard.ReviveCurrent));
	}

	internal void FreezeWatchdog()
	{
		// кадры загрузки мира — не фризы мода: игра создаёт/читает мир десятки секунд
		if (SaveManager.LoadingMetadata != null)
		{
			_lastFrameAt = 0f;
			return;
		}
		float now = Time.unscaledTime;
		if (_lastFrameAt > 0f)
		{
			float freezeMs = (now - _lastFrameAt) * 1000f;
			if (freezeMs > 500f && now - _lastFreezeLogAt > 5f)
			{
				_lastFreezeLogAt = now;
				int gen0 = GC.CollectionCount(0);
				int gen1 = GC.CollectionCount(1);
				int gen2 = GC.CollectionCount(2);
				string gcLine = (gen0 != _gc0 || gen1 != _gc1 || gen2 != _gc2)
					? $"GC during frame! gen0:{gen0 - _gc0} gen1:{gen1 - _gc1} gen2:{gen2 - _gc2} "
						+ $"heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB"
					: $"no-GC (gen0/1/2 deltas 0), heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB";
				string stateLine =
					$"posPending={NetSession.PositionInbox?.Count ?? 0} deferredPending={GuestConfirmations.PendingCount} "
						+ $"registryWaiting={_dependencyWaits.Registry?.WaitingCount ?? 0} cargoBacklog={_conveyorSync.BacklogCount} "
						+ $"loadingNetSave={SaveSync.LoadingNetSave} state={SessionController.State}";
				// замер, а не ошибка мода: Error забивал «последние ошибки» диагностики
				MpLog.Info(
					$"FRAME FREEZE {(int)freezeMs}ms (deferPass={_deferredLastPassMs:0}ms maxOp={_deferredMaxOpMs:0}ms "
						+ $"pumpMax={_hostPumpMaxMs:0}ms) | {gcLine} | {stateLine}");
			}
		}
		_lastFrameAt = now;
		_gc0 = GC.CollectionCount(0);
		_gc1 = GC.CollectionCount(1);
		_gc2 = GC.CollectionCount(2);
	}

	internal static void TickTimed(string name, Action action)
	{
		var stopwatch = Stopwatch.StartNew();
		try
		{
			action();
		}
		finally
		{
			stopwatch.Stop();
			if (stopwatch.ElapsedMilliseconds > 100)
			{
				// замер, а не ошибка мода: Error забивал «последние ошибки» диагностики
				MpLog.Info($"TICK SLOW: {name} {stopwatch.ElapsedMilliseconds}ms");
			}
		}
	}
}

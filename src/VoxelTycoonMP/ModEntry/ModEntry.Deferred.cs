using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Отложенная работа живёт в Core/Deferred. Здесь — вход в неё из кадра и диспетчера, то, что ей нужно
// от ModEntry, и счётчики с паузами, которые переживают и смену сессии, и замену экземпляра.
public partial class ModEntry
{
	private readonly DependencyWaits _dependencyWaits = new();

	private static float _lastDeferredCommandRetry;

	private static float _lastDeferredRetry;

	private static float _lastDeferredHealthLogAt;

	private static float _nextOutcomeQueryAt;

	private static bool _dependencyWakeupsLast = true;

	internal static bool _deferredPoked;

	internal static long _deferredStatExpired;

	internal static long _deferredStatReadyApplied;

	internal static long _deferredStatSkipped;

	internal static long _deferredStatLegacyHandled;

	internal static float _deferredMaxPassMs;

	internal static float _deferredLastPassMs;

	internal static float _deferredMaxOpMs;

	internal static bool HasInstance => _instance != null;

	internal static DependencyWaits DependencyWaits => _instance?._dependencyWaits;

	/// <summary>Повторное применение отложенного идёт тем же диспетчером, что и пришедшее сейчас.</summary>
	internal static void ReplayDeferred(NetMessage msg, int peerKey = 0)
	{
		_instance.Handle(msg, peerKey);
	}

	private void RetryDeferredCommands()
	{
		RetryDeferredCommands(Time.unscaledTime, HostDeferredCommands.RetryCore);
	}

	internal void RetryDeferredCommands(float now, Action<DeferredCommand> retryCore)
	{
		HostDeferredCommands.Retry(now, ref _lastDeferredCommandRetry, retryCore);
	}

	/// <summary>Зовётся из всех точек рассылки PermissionSync на хосте.</summary>
	internal static void RevalidateDeferredAgainstPermissions()
	{
		HostDeferredCommands.Revalidate(PermissionDeniedReasonOf);
	}

	// порядок важен: переезд по настройке, готовое из реестра, список, истечение, вопросы хосту
	private void TickGuestDeferred()
	{
		DependencyWaits.ApplyWakeupsSetting(ref _dependencyWakeupsLast);
		_dependencyWaits.ProcessReady();
		GuestConfirmations.RetryDue(ref _lastDeferredRetry);
		_dependencyWaits.Sweep();
		_dependencyWaits.RecoveryTick();
	}

	private static void SendOutcomeQueryIfClient()
	{
		OperationOutcomes.QueryIfGuest(ref _nextOutcomeQueryAt);
	}
}

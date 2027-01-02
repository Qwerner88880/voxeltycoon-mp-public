using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Приём: HandleRemote, поиск/создание превью, тики, watchdog ожидания, экспирация.
public partial class BuildPreviewSync
{
	private float _awaitingSince = -1f;

	public void HandleRemote(NetMessage msg)
	{
		if (msg != null
			&& (msg.ActorPlayerId != 0 || !string.IsNullOrEmpty(msg.PlayerName))
			&& (msg.ActorPlayerId == 0 || msg.ActorPlayerId != MultiplayerState.MyPlayerId)
			&& MpSettings.Data.ShowPreviews)
		{
			FindOrCreate(msg).UpdateFrom(msg);
		}
	}

	private RemotePreview FindOrCreate(NetMessage msg)
	{
		if (msg.ActorPlayerId != 0 && _remoteById.TryGetValue(msg.ActorPlayerId, out var byId) && byId != null && !byId.IsNull)
		{
			return byId;
		}
		if (msg.ActorPlayerId == 0 && _remoteByName.TryGetValue(msg.PlayerName, out var byName) && byName != null && !byName.IsNull)
		{
			return byName;
		}
		var preview = new RemotePreview(string.IsNullOrEmpty(msg.PlayerName) ? $"#{msg.ActorPlayerId}" : msg.PlayerName);
		if (msg.ActorPlayerId != 0)
		{
			_remoteById[msg.ActorPlayerId] = preview;
		}
		else
		{
			_remoteByName[msg.PlayerName] = preview;
		}
		return preview;
	}

	// Чьи призраки зданий видны сейчас и где: читает самописец стенда
	internal List<(string Author, Vector3 At)> Shown()
	{
		var shown = new List<(string, Vector3)>();
		foreach (var preview in _remoteById.Values)
		{
			if (preview?.At != null)
			{
				shown.Add((preview.PlayerName, preview.At.Value));
			}
		}
		foreach (var preview in _remoteByName.Values)
		{
			if (preview?.At != null)
			{
				shown.Add((preview.PlayerName, preview.At.Value));
			}
		}
		return shown;
	}

	public void Tick()
	{
		try
		{
			// ушли из реестра игроков (дисконнект) — превью сносим немедленно,
			// не ждём пассивного таймаута
			List<int> toRemove = null;
			foreach (var entry in _remoteById)
			{
				if (entry.Value != null && !entry.Value.IsNull && !PlayerRegistry.IsKnown(entry.Key))
				{
					toRemove ??= new List<int>();
					toRemove.Add(entry.Key);
				}
			}
			if (toRemove != null)
			{
				foreach (int actorId in toRemove)
				{
					if (_remoteById.TryGetValue(actorId, out var preview) && preview != null)
					{
						preview.Destroy();
					}
					_remoteById.Remove(actorId);
				}
				MpLog.Dbg($"Preview: swept {toRemove.Count} preview(s) of disconnected actors");
			}
		}
		catch (Exception exSweep)
		{
			MpLog.Dbg($"Preview sweep failed: {exSweep.Message}");
		}
		Expire(_remoteById);
		Expire(_remoteByName);
		WatchdogOwnAwaiting();
	}

	private void WatchdogOwnAwaiting()
	{
		if (_lastSentStage != 1)
		{
			_awaitingSince = -1f;
		}
		else if (_awaitingSince < 0f)
		{
			_awaitingSince = Time.unscaledTime;
		}
		else if (Time.unscaledTime - _awaitingSince > OwnAwaitingWatchdog)
		{
			MpLog.Info("PREVIEW: закреплённое превью снято по таймауту (подтверждение не пришло)");
			try
			{
				SendStageMessage(StageClosed);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuildPreviewSync.WatchdogOwnAwaiting: SendStageMessage failed: {ex.Message}");
			}
			_lastPlan = null;
			_lastSentStage = -1;
			_awaitingSince = -1f;
		}
	}

	private void Expire(Dictionary<int, RemotePreview> store)
	{
		if (store.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		List<int> expiredKeys = null;
		foreach (var remote in store)
		{
			var preview = remote.Value;
			bool shouldExpire = preview?.IsNull ?? true;
			if (!shouldExpire)
			{
				float timeout = preview.Awaiting ? AwaitingLifetime : PickingLifetime;
				shouldExpire = now - preview.LastUpdate > timeout;
			}
			if (shouldExpire)
			{
				expiredKeys ??= new List<int>();
				expiredKeys.Add(remote.Key);
			}
		}
		if (expiredKeys == null)
		{
			return;
		}
		foreach (int expiredId in expiredKeys)
		{
			store[expiredId]?.Destroy();
			store.Remove(expiredId);
		}
	}

	private void Expire(Dictionary<string, RemotePreview> store)
	{
		List<string> expiredKeys = null;
		foreach (var remote in store)
		{
			var preview = remote.Value;
			if (preview == null || preview.IsNull)
			{
				expiredKeys ??= new List<string>();
				expiredKeys.Add(remote.Key);
				continue;
			}
			float timeout = preview.Awaiting ? AwaitingLifetime : PickingLifetime;
			if (Time.unscaledTime - preview.LastUpdate > timeout)
			{
				if (preview.Awaiting)
				{
					MpLog.Info($"Preview: pinned by-name plan '{remote.Key}' expired after {AwaitingLifetime}s without terminal");
				}
				preview.Destroy();
				expiredKeys ??= new List<string>();
				expiredKeys.Add(remote.Key);
			}
		}
		if (expiredKeys == null)
		{
			return;
		}
		foreach (string expiredName in expiredKeys)
		{
			store.Remove(expiredName);
		}
	}

	private static bool TryGetGhostBounds(object ghostBuilding, out Vector3 center, out Vector3 size)
	{
		center = default;
		size = default;
		var ghostComponent = ghostBuilding as Component;
		if (ghostComponent == null)
		{
			return false;
		}
		try
		{
			bool hasBounds = false;
			Bounds combined = default;
			var renderers = ghostComponent.GetComponentsInChildren<Renderer>();
			Vector3 currentSize;
			foreach (var renderer in renderers)
			{
				if (renderer == null
					|| !renderer.enabled
					|| renderer is ParticleSystemRenderer
					|| renderer is LineRenderer
					|| renderer is TrailRenderer)
				{
					continue;
				}
				var bounds = renderer.bounds;
				currentSize = bounds.size;
				if (currentSize.magnitude >= 0.001f)
				{
					if (hasBounds)
					{
						combined.Encapsulate(bounds);
						continue;
					}
					combined = bounds;
					hasBounds = true;
				}
			}
			if (hasBounds)
			{
				currentSize = combined.size;
				if (currentSize.magnitude >= 0.01f)
				{
					center = combined.center;
					size = combined.size;
					return true;
				}
			}
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildPreviewSync.TryGetGhostBounds", swallowed);
			return false;
		}
	}
}

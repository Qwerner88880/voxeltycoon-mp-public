using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Гость: после сбоя применения — какие постройки ещё ждём от ресинка, прежде чем снова доверять своему миру.
internal static class ResyncDependencies
{
	private sealed class State
	{
		public HashSet<string> Pending;

		public readonly HashSet<int> Unrestorable = new();

		public readonly List<string> Lost = new();
	}

	private static readonly SessionData<State> World = new();

	internal static bool HasPending => World.Current.Pending?.Count > 0;

	/// <summary>Ассета этой постройки у гостя нет — ждать её от хоста незачем.</summary>
	internal static bool IsUnrestorable(int assetId)
	{
		return World.Current.Unrestorable.Contains(assetId);
	}

	/// <summary>Постройки, запрошенные у хоста: пока они не появились, мир гостя не цел.</summary>
	internal static void Expect(List<string> hostKeys)
	{
		World.Current.Pending ??= new HashSet<string>();
		foreach (string hostKey in hostKeys)
		{
			int rotationComma = hostKey.LastIndexOf(',');
			World.Current.Pending.Add(rotationComma > 0 ? hostKey.Substring(0, rotationComma) : hostKey);
		}
	}

	// Гость: ассета постройки нет — она вычёркивается из ожидаемых ресинком как невосстановимая
	internal static void NoteUnrestorable(NetMessage msg)
	{
		World.Current.Unrestorable.Add(msg.AssetId);
		string pendingRefKey = $"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}";
		if (World.Current.Pending != null && World.Current.Pending.Remove(pendingRefKey))
		{
			World.Current.Lost.Add($"{pendingRefKey} (asset {msg.AssetId} unavailable)");
			ResolveIfSettled();
		}
	}

	private static void ResolveIfSettled()
	{
		try
		{
			if (WorldRecovery.ClientApplyBroken && World.Current.Pending != null && World.Current.Pending.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				World.Current.Pending = null;
				if (World.Current.Lost.Count > 0)
				{
					ModEntry.NotifyStatic(MpStrings.Get("mp_resync_incomplete",
						$"{World.Current.Lost.Count} ({string.Join("; ", World.Current.Lost.ToArray())})"));
					World.Current.Lost.Clear();
				}
				else
				{
					MpLog.Info("CLIENT-APPLY restored: all dependencies verified");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResolveResyncDependenciesIfSettled failed: {ex.Message}");
		}
	}

	internal static void OnTrackApplied(NetMessage msg)
	{
		if (!WorldRecovery.ClientApplyBroken || World.Current.Pending == null || msg.TrackSegments == null)
		{
			return;
		}
		bool trackPresent = true;
		var trackSegments = msg.TrackSegments;
		foreach (var segment in trackSegments)
		{
			if (segment == null)
			{
				continue;
			}
			string pendingRefKey = $"{segment.AssetId}@{segment.X},{segment.Y},{segment.Z}";
			if (World.Current.Pending.Contains(pendingRefKey))
			{
				if (BuildCapture.FindByRef(new BuildingRefDto
				{
					AssetId = segment.AssetId,
					X = segment.X,
					Y = segment.Y,
					Z = segment.Z,
					Rotation = segment.Rotation
				}) != null)
				{
					World.Current.Pending.Remove(pendingRefKey);
					continue;
				}
				trackPresent = false;
				MpLog.Dbg($"RESYNC-DEP: track segment not applied yet, dependency kept: {pendingRefKey}");
			}
		}
		if (trackPresent)
		{
			ResolveIfSettled();
		}
	}

	internal static void OnBuildApplied(NetMessage msg)
	{
		if (WorldRecovery.ClientApplyBroken)
		{
			string confirmKey = $"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}";
			if (World.Current.Pending == null || World.Current.Pending.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				World.Current.Pending = null;
				MpLog.Info("CLIENT-APPLY restored: BuildConfirmed applied successfully");
			}
			else if (World.Current.Pending.Remove(confirmKey) && World.Current.Pending.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				World.Current.Pending = null;
				MpLog.Info("CLIENT-APPLY restored: last requested dependency applied");
			}
		}
	}
}

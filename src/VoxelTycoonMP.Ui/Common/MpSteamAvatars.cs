using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Общий кэш аватарок Steam для HUD, комнаты и окна «Игроки».
internal static class MpSteamAvatars
{
	private const string CacheKey = "VTMP.Ui.SteamAvatars.Cache";

	private const string AttemptsKey = "VTMP.Ui.SteamAvatars.Attempts";

	private const int MaxAttempts = 90;

	internal static Sprite Get(PlayerRegistry.Entry player, out bool retryPending)
	{
		retryPending = false;
		if (player == null || !TryGetSteamId(player, out ulong steamId))
		{
			return null;
		}
		return Get(steamId, out retryPending);
	}

	internal static Sprite Get(ulong steamId, out bool retryPending)
	{
		retryPending = false;
		if (steamId == 0)
		{
			return null;
		}
		var cache = SharedState.GetOrCreate(CacheKey, () => new Dictionary<ulong, Sprite>());
		if (cache.TryGetValue(steamId, out Sprite cached) && cached != null)
		{
			return cached;
		}
		var attempts = SharedState.GetOrCreate(AttemptsKey, () => new Dictionary<ulong, int>());
		attempts.TryGetValue(steamId, out int count);
		if (count >= MaxAttempts)
		{
			return null;
		}
		attempts[steamId] = count + 1;
		var sprite = Load(steamId);
		if (sprite != null)
		{
			cache[steamId] = sprite;
			return sprite;
		}
		retryPending = count + 1 < MaxAttempts;
		return null;
	}

	private static bool TryGetSteamId(PlayerRegistry.Entry player, out ulong steamId)
	{
		steamId = 0;
		try
		{
			if (player.PlayerId == MultiplayerState.MyPlayerId)
			{
				steamId = SteamUser.GetSteamID().m_SteamID;
			}
			if (steamId == 0)
			{
				int peerKey = PlayerRegistry.PeerKeyOf(player.PlayerId);
				steamId = NetSession.PeerSteamIdOf(peerKey);
			}
			if (steamId != 0)
			{
				return true;
			}
			if (!string.IsNullOrEmpty(player.IdentityGuid))
			{
				foreach (var entry in SteamIdentityRegistry.PersistedSnapshot())
				{
					if (entry != null && entry.Guid == player.IdentityGuid && entry.SteamId != 0)
					{
						steamId = entry.SteamId;
						break;
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSteamAvatars.TryGetSteamId failed: {ex.Message}");
		}
		return steamId != 0;
	}

	private static Sprite Load(ulong steamId)
	{
		try
		{
			if (!SteamSnsTransport.SteamAvailable)
			{
				return null;
			}
			int handle = SteamFriends.GetMediumFriendAvatar(new CSteamID(steamId));
			if (handle == 0)
			{
				return null;
			}
			if (!SteamUtils.GetImageSize(handle, out uint width, out uint height) || width == 0 || height == 0)
			{
				return null;
			}
			int bytes = (int)(width * height * 4);
			var raw = new byte[bytes];
			if (!SteamUtils.GetImageRGBA(handle, raw, bytes))
			{
				return null;
			}
			var flipped = new byte[bytes];
			int stride = (int)(width * 4);
			for (int y = 0; y < height; y++)
			{
				Buffer.BlockCopy(raw, y * stride, flipped, (int)((height - 1 - y) * stride), stride);
			}
			RoundCorners(flipped, (int)width, (int)height);
			var texture = new Texture2D((int)width, (int)height, TextureFormat.RGBA32, false);
			texture.LoadRawTextureData(flipped);
			texture.Apply();
			return Sprite.Create(texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0.5f));
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSteamAvatars.Load failed: {ex.Message}");
			return null;
		}
	}

	private static void RoundCorners(byte[] rgba, int width, int height)
	{
		int radius = Math.Max(3, Math.Min(width, height) * 8 / 64);
		for (int y = 0; y < height; y++)
		{
			for (int x = 0; x < width; x++)
			{
				int dx = 0;
				int dy = 0;
				if (x < radius)
				{
					dx = radius - x;
				}
				else if (x >= width - radius)
				{
					dx = x - (width - radius - 1);
				}
				if (y < radius)
				{
					dy = radius - y;
				}
				else if (y >= height - radius)
				{
					dy = y - (height - radius - 1);
				}
				if (dx > 0 && dy > 0 && dx * dx + dy * dy > radius * radius)
				{
					rgba[(y * width + x) * 4 + 3] = 0;
				}
			}
		}
	}
}

using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Допуск к сессии. Список и переключатель хранятся в мете конкретного мира; общего
/// списка доверенных аккаунтов между мирами больше нет.</summary>
public static class SessionWhitelist
{
	private const ulong MinSteamId64 = 76561197960265728;

	private const ulong MaxSteamId64 = 0x01100001FFFFFFFF;

	private static readonly object Gate = new();

	private static readonly HashSet<int> _admittedPeers = new();

	public static void MarkAdmitted(int peerKey)
	{
		lock (Gate)
		{
			_admittedPeers.Add(peerKey);
		}
	}

	public static bool IsAdmitted(int peerKey)
	{
		lock (Gate)
		{
			return _admittedPeers.Contains(peerKey);
		}
	}

	public static void ForgetPeer(int peerKey)
	{
		lock (Gate)
		{
			_admittedPeers.Remove(peerKey);
		}
	}

	// VT205-26: снять все отметки допуска сессии (EndHosting/новый мир). Иначе peerKey
	// прошлой сессии оставался «допущенным» до переиспользования/конца процесса.
	public static void ClearAdmitted()
	{
		lock (Gate)
		{
			_admittedPeers.Clear();
		}
	}

	public static bool Enabled
	{
		get
		{
			lock (Gate)
			{
				return MpMeta.CurrentWhitelist?.Enabled ?? false;
			}
		}
	}

	public static bool IsValidSteamId64(ulong steamId)
	{
		return steamId >= MinSteamId64 && steamId <= MaxSteamId64;
	}

	public static List<MpMeta.WhitelistEntry> Snapshot()
	{
		lock (Gate)
		{
			var snapshot = new List<MpMeta.WhitelistEntry>();
			var entries = MpMeta.CurrentWhitelist?.Entries;
			if (entries == null)
			{
				return snapshot;
			}
			var seen = new HashSet<ulong>();
			for (int i = 0; i < entries.Count; i++)
			{
				if (entries[i] != null && seen.Add(entries[i].SteamId))
				{
					snapshot.Add(new MpMeta.WhitelistEntry
					{
						SteamId = entries[i].SteamId,
						Name = entries[i].Name
					});
				}
			}
			return snapshot;
		}
	}

	public static int Count
	{
		get
		{
			lock (Gate)
			{
				var entries = MpMeta.CurrentWhitelist?.Entries;
				if (entries == null)
				{
					return 0;
				}
				int count = 0;
				for (int i = 0; i < entries.Count; i++)
				{
					if (entries[i] == null)
					{
						continue;
					}
					bool duplicate = false;
					for (int j = 0; j < i; j++)
					{
						if (entries[j] != null && entries[j].SteamId == entries[i].SteamId)
						{
							duplicate = true;
							break;
						}
					}
					if (!duplicate)
					{
						count++;
					}
				}
				return count;
			}
		}
	}

	public static bool Contains(ulong steamId)
	{
		lock (Gate)
		{
			var entries = MpMeta.CurrentWhitelist?.Entries;
			if (entries == null)
			{
				return false;
			}
			for (int i = 0; i < entries.Count; i++)
			{
				if (entries[i] != null && entries[i].SteamId == steamId)
				{
					return true;
				}
			}
			return false;
		}
	}

	public static bool SetEnabled(bool on, string saveFilename)
	{
		lock (Gate)
		{
			var whitelist = MpMeta.CurrentWhitelist;
			if (whitelist == null)
			{
				return false;
			}
			bool was = whitelist.Enabled;
			whitelist.Enabled = on;
			whitelist.PerWorldScoped = true;
			if (MpMeta.SaveCurrentWhitelist(saveFilename))
			{
				return true;
			}
			whitelist.Enabled = was;
			return false;
		}
	}

	public static bool Add(ulong steamId, string name, string saveFilename, out string error)
	{
		error = null;
		if (!IsValidSteamId64(steamId))
		{
			error = "whitelist_bad_id";
			return false;
		}
		name = (name ?? "").Trim();
		if (name.Length > 40)
		{
			name = name.Substring(0, 40);
		}
		lock (Gate)
		{
			MpMeta.EnsureWhitelist();
			var whitelist = MpMeta.CurrentWhitelist;
			var entries = whitelist.Entries;
			whitelist.PerWorldScoped = true;
			for (int i = 0; i < entries.Count; i++)
			{
				if (entries[i].SteamId == steamId)
				{
					string previousName = entries[i].Name;
					entries[i].Name = name;
					if (MpMeta.SaveCurrentWhitelist(saveFilename))
					{
						return true;
					}
					entries[i].Name = previousName;
					error = "whitelist_save_failed";
					return false;
				}
			}
			entries.Add(new MpMeta.WhitelistEntry
			{
				SteamId = steamId,
				Name = name
			});
			if (MpMeta.SaveCurrentWhitelist(saveFilename))
			{
				return true;
			}
			entries.RemoveAll(e => e.SteamId == steamId);
			error = "whitelist_save_failed";
			return false;
		}
	}

	public static bool Remove(ulong steamId, string saveFilename, out string error)
	{
		error = null;
		lock (Gate)
		{
			var entries = MpMeta.CurrentWhitelist?.Entries;
			var removedEntries = entries?.FindAll(e => e.SteamId == steamId);
			if (entries == null || removedEntries == null || removedEntries.Count == 0)
			{
				return true;
			}
			entries.RemoveAll(e => e.SteamId == steamId);
			if (MpMeta.SaveCurrentWhitelist(saveFilename))
			{
				return true;
			}
			entries.AddRange(removedEntries);
			error = "whitelist_save_failed";
			return false;
		}
	}

	public static bool RemoveAndDisconnect(ulong steamId, string saveFilename, out string error)
	{
		bool ok = Remove(steamId, saveFilename, out error);
		if (!ok)
		{
			return false;
		}
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost)
			{
				foreach (int peerKey in PlayerRegistry.PeerKeys())
				{
					if (SteamIdentityRegistry.SteamIdOf(peerKey) == steamId)
					{
						HostPeerRegistry.MarkIntentional(peerKey);
						// VT205-26: снимаем допуск МГНОВЕННО, не ожидая фонового
						// reject+disconnect (до ~1.65с): в это окно команды пира уже
						// не должны приниматься (HostDropsUnadmitted/AcceptsSessionState).
						ForgetPeer(peerKey);
						NetSession.SendAdmissionDeniedAndDisconnect(peerKey, "whitelist_removed");
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SessionWhitelist.RemoveAndDisconnect failed: {ex.Message}");
		}
		return ok;
	}

	public static bool CheckAdmission(int peerKey, out string rejectReason)
	{
		rejectReason = null;
		if (!Enabled)
		{
			return true;
		}
		ulong steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		if (LiveTest.NoSteam && steamId == 0)
		{
			return true;
		}
		ulong hostId = SteamIdentity.SteamId64;
		if (hostId != 0 && steamId == hostId)
		{
			return true;
		}
		if (steamId == 0)
		{
			rejectReason = "whitelist_no_identity";
			return false;
		}
		if (Contains(steamId))
		{
			return true;
		}
		rejectReason = "whitelist_denied";
		return false;
	}
}

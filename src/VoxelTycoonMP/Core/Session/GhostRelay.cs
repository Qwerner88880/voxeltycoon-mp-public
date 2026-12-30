using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Релей призраков стройки (хост): последний призрак каждого пира копится и раз в 100 мс уходит остальным.
// Забывается вместе с сетевой сессией.
internal static class GhostRelay
{
	private sealed class State
	{
		public readonly Dictionary<int, string> Latest = new();

		// переиспользуемые буферы флеша (10 Гц, только главный поток): без них каждый флеш аллоцировал
		// бы свежую копию словаря-призраков и List<string> на каждого пира — мелкий мусор в кадровом пути
		public readonly List<KeyValuePair<int, string>> FlushBatch = new();

		public readonly List<string> PeerGhosts = new();

		public float LastFlush;
	}

	private static readonly object _ghostRelayLock = new();

	private static readonly SessionData<State> Session = new(_ghostRelayLock);

	private static Dictionary<int, string> _ghostRelayLatest => Session.Current.Latest;

	private static List<KeyValuePair<int, string>> _ghostRelayFlushBatch => Session.Current.FlushBatch;

	private static List<string> _ghostRelayPeerGhosts => Session.Current.PeerGhosts;

	private static ref float _lastGhostRelayFlush => ref Session.Current.LastFlush;

	internal static void Keep(int senderPeerKey, string ghostJson)
	{
		lock (_ghostRelayLock)
		{
			_ghostRelayLatest[senderPeerKey] = ghostJson;
		}
	}

	internal static void FlushGhostRelay()
	{
		if (Time.unscaledTime - _lastGhostRelayFlush < 0.1f)
		{
			return;
		}
		_lastGhostRelayFlush = Time.unscaledTime;
		lock (_ghostRelayLock)
		{
			if (_ghostRelayLatest.Count == 0)
			{
				return;
			}
			// снимок в переиспользуемый буфер под локом (как раньше — свежей копией):
			// хендлеры ждут, пока словарь не очищен; буфер живёт только до конца флеша
			_ghostRelayFlushBatch.Clear();
			_ghostRelayFlushBatch.AddRange(_ghostRelayLatest);
			_ghostRelayLatest.Clear();
		}
		foreach (var peerObject in NetSession.PeerObjects)
		{
			// призраки стройки — только допущенному соединению (после Hello)
			if (!NetSession.AcceptsSessionState(peerObject.Key))
			{
				continue;
			}
			_ghostRelayPeerGhosts.Clear();
			foreach (var queued in _ghostRelayFlushBatch)
			{
				if (queued.Key != peerObject.Key)
				{
					_ghostRelayPeerGhosts.Add(queued.Value);
				}
			}
			if (_ghostRelayPeerGhosts.Count == 1)
			{
				NetSession.SendToPeerKey(peerObject.Key, _ghostRelayPeerGhosts[0]);
				continue;
			}
			if (_ghostRelayPeerGhosts.Count > 1)
			{
				NetSession.SendToPeerKey(peerObject.Key, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostJsonBatch = _ghostRelayPeerGhosts.ToArray()
				}));
			}
		}
		// ссылки на чужие ghost-JSON не переживают флеш (ёмкость списков остаётся
		// для переиспользования — аллокаций на следующем флеше нет)
		_ghostRelayFlushBatch.Clear();
		_ghostRelayPeerGhosts.Clear();
	}
}

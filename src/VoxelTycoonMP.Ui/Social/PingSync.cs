using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Измерение пинга: клиент до хоста и хост до каждого клиента.
public static class PingSync
{
	private static float _lastSend;

	private static readonly Dictionary<int, float> _pendingPings = new();

	private const int MaxPendingPings = 8;

	internal const int MaxPingEchoJsonLength = 16 * 1024;

	public static int RttMs { get; private set; }

	/// <summary>Конец сессии: пинг и неотвеченные замеры прошлого хоста новому не принадлежат.</summary>
	public static void Reset()
	{
		RttMs = 0;
		_lastSend = 0f;
		_pendingPings.Clear();
		_hostProbeSentAt.Clear();
	}

	public static void UpdateClient(NetSession net)
	{
		if (net == null || !net.IsActive || net.IsHost || !net.IsConnected || Time.unscaledTime - _lastSend < 2f)
		{
			return;
		}
		// во время передачи сейва пинг бессмыслен: SNS-канал забит 500КБ-чанками
		// (надёжный упорядоченный поток — пинг стоит за ними секундами, лог: OUTBOX slow
		// до 6124мс) — держим последнее значение вместо пугающих 10с пиков
		if (SessionController.State == SessionState.ReceivingCheckpoint)
		{
			return;
		}
		_lastSend = Time.unscaledTime;
		// Приоритет — транспортный RTT от Steam: без прикладной очереди, это настоящий
		// пинг. Прикладной ping-pong (сеть + очереди + кадры обеих машин) остаётся
		// фолбэком для транспорта без RTT (TCP).
		if (NetSession.TryGetPeerRttMs(0, out int rttMs) && rttMs >= 0)
		{
			RttMs = rttMs;
			return;
		}
		int frameCount = Time.frameCount;
		_pendingPings[frameCount] = Time.realtimeSinceStartup;
		if (_pendingPings.Count > MaxPendingPings)
		{
			int oldestKey = int.MaxValue;
			foreach (int pingSeq in _pendingPings.Keys)
			{
				if (pingSeq < oldestKey)
				{
					oldestKey = pingSeq;
				}
			}
			if (oldestKey != int.MaxValue)
			{
				_pendingPings.Remove(oldestKey);
			}
		}
		// MpJson (NullValueHandling.Ignore): raw JsonConvert гонял 4КБ (все null-поля!)
		// каждые 2с через общую очередь — пинг мерял очередь, а не сеть (пики 10с)
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.Ping,
			CursorSeq = frameCount,
			WorldTime = _pendingPings[frameCount],
			RttMs = RttMs
		}));
	}

	// хост-зонды: CursorSeq < 0 = маркер нашего зонда (положительные — клиентские).
	// Вместе с отправкой помним адресата: id зонда мал и предсказуем, эхо от
	// постороннего пира не должно поглощать чужой ожидающий замер
	private sealed class HostProbe
	{
		public int PeerKey;

		public float SentAt;
	}

	private static readonly Dictionary<int, HostProbe> _hostProbeSentAt = new();

	private static int _hostProbeCounter;

	/// <summary>Хост меряет СКВОЗНОЙ отклик до каждого пира своими зондами
	/// (клиент эхает; RTT = сеть + очереди + кадры обеих машин — как ощущается).</summary>
	public static void HostTickProbes(NetSession net, List<int> peerKeys)
	{
		if (net == null || !net.IsActive || !net.IsHost || peerKeys == null || peerKeys.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		try
		{
			List<int> expired = null;
			foreach (var probe in _hostProbeSentAt)
			{
				if (now - probe.Value.SentAt > 10f)
				{
					(expired ??= new List<int>()).Add(probe.Key);
				}
			}
			if (expired != null)
			{
				for (int i = 0; i < expired.Count; i++)
				{
					_hostProbeSentAt.Remove(expired[i]);
				}
			}
			foreach (int peerKey in peerKeys)
			{
				int probeId = --_hostProbeCounter;
				_hostProbeSentAt[probeId] = new HostProbe { PeerKey = peerKey, SentAt = now };
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.Ping,
					CursorSeq = probeId
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PingSync.HostTickProbes: {ex.Message}");
		}
	}

	private static void HandleHostProbeEcho(NetMessage msg, int peerKey)
	{
		if (_hostProbeSentAt.TryGetValue(msg.CursorSeq, out var probe))
		{
			if (probe.PeerKey != peerKey)
			{
				// эхо чужого зонда: игнорируем, НЕ поглощая зонд — настоящий
				// адресат ещё может ответить и получить свой замер
				return;
			}
			_hostProbeSentAt.Remove(msg.CursorSeq);
			float rtt = Time.unscaledTime - probe.SentAt;
			if (rtt is > 0f and < 30f)
			{
				PlayerRegistry.HostSetPing(peerKey, Mathf.Max(0, (int)(rtt * 1000f)));
			}
		}
	}

	public static void HandlePingOnHost(NetMessage msg, int peerKey)
	{
		try
		{
			if (msg.CursorSeq < 0)
			{
				// эхо нашего зонда: измерили сквозной RTT — повторно не эхаем
				HandleHostProbeEcho(msg, peerKey);
				return;
			}
			string json = MpJson.Serialize(msg);
			if (json.Length > MaxPingEchoJsonLength)
			{
				MpLog.Info($"PING-DENIED: peer {peerKey} payload {json.Length} > {MaxPingEchoJsonLength}");
				return;
			}
			NetSession.SendToPeerKey(peerKey, json);
		}
		catch (Exception ex)
		{
			MpLog.Error($"PingSync pong failed: {ex.Message}");
		}
	}

	public static void HandlePongOnClient(NetMessage msg)
	{
		try
		{
			if (_pendingPings.TryGetValue(msg.CursorSeq, out var sentAt) && sentAt > 0f)
			{
				_pendingPings.Remove(msg.CursorSeq);
				float rtt = Time.realtimeSinceStartup - sentAt;
				RttMs = Mathf.Max(0, (int)(rtt * 1000f));
			}
		}
		catch (Exception ex)
		{
			// клиент: замер RTT одного пинга; следующий пинг пересчитает
			MpLog.Swallowed("PingSync.HandlePongOnClient", ex);
		}
	}
}

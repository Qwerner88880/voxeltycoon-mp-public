using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Исходы своих операций после обрыва: гость спрашивает, хост отвечает сводкой.
internal static class OperationOutcomes
{
	internal static void QueryIfGuest(ref float nextAt)
	{
		try
		{
			var net = SessionContext.Net;
			if (net != null && net.IsActive && !net.IsHost && net.IsConnected && Time.unscaledTime >= nextAt)
			{
				nextAt = Time.unscaledTime + 5f;
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.OutcomeQuery,
					JoinNonce = MultiplayerState.ClientJoinNonce
				}));
				MpLog.Info("OUTCOME-QUERY sent (unknown ops pending)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendOutcomeQueryIfClient failed: {ex.Message}");
		}
	}

	/// <summary>VT205-06: сводка исхода адресуется пиру по его каноническому nonce.
	/// Вызывающий не передаёт nonce из сообщения — берём его из HostPeerRegistry, а
	/// до Open (Hello-путь) — из потока, только что зарегистрированного за пиром.</summary>
	/// <summary>VT205-06: сводка исхода адресуется пиру по его каноническому nonce.
	/// Вызывающий не передаёт nonce из сообщения — берём его из HostPeerRegistry, а
	/// до Open (Hello-путь) — из потока, только что зарегистрированного за пиром.</summary>
	internal static void SendSummary(int peerKey)
	{
		try
		{
			var opSeqs = new List<long>();
			var outcomes = new List<byte>();
			var worldSeqs = new List<long>();
			string nonce = HostPeerRegistry.Find(peerKey)?.JoinNonce;
			if (string.IsNullOrEmpty(nonce))
			{
				nonce = OperationStreams.NonceOfPeer(peerKey);
			}
			if (string.IsNullOrEmpty(nonce))
			{
				MpLog.Info($"OPSTREAM summary skipped for peer {peerKey}: no registered nonce");
				return;
			}
			OperationStreams.GetSummary(peerKey, nonce, opSeqs, outcomes, worldSeqs);
			if (opSeqs.Count != 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.OperationSummary,
					// ответ адресован владельцу nonce: клиент сверяет его со своим
					JoinNonce = nonce,
					SummaryOpSeqs = opSeqs.ToArray(),
					SummaryOutcomes = outcomes.ToArray(),
					SummaryWorldSeqs = worldSeqs.ToArray()
				}));
				MpLog.Info($"OPSTREAM summary sent to peer {peerKey}: {opSeqs.Count} terminal op(s)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendOperationSummary failed: {ex.Message}");
		}
	}
}

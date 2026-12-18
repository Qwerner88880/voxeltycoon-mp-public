using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Рассылка реестра авторства хоста клиентам. Раньше реестр заполнял только хост, и у
/// клиента любое чужое здание (в т.ч. хоста) подписывалось «неизвестно»: авторство ездило
/// лишь в мете сейва хоста. Полный набор уходит при входе клиента пачками, дальше — дельты.
/// AuthorGuid — креденшал личности: в провод он попадает публичным wire-ключом, и только
/// автор-получатель видит свой настоящий GUID (TranslateForPeer).</summary>
public static class AuthorshipSync
{
	private const int BatchSize = 150;

	private static float _nextFlushAt;

	public static void SendFull(int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			SendBatches(AuthorshipRegistry.Snapshot(), peerKey, first: true);
			MpLog.Info($"AUTHORSHIP: full snapshot ({AuthorshipRegistry.Count}) sent to peer {peerKey}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"AuthorshipSync.SendFull failed: {ex.Message}");
		}
	}

	public static void FlushIfDirty()
	{
		try
		{
			if (UnityEngine.Time.unscaledTime < _nextFlushAt)
			{
				return;
			}
			_nextFlushAt = UnityEngine.Time.unscaledTime + 1f;
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			var delta = AuthorshipRegistry.TakeDirtyDelta();
			if (delta.Count == 0 || !net.HasAudience())
			{
				// без слушателей дельта не нужна: полный набор уйдёт при входе
				return;
			}
			// per-peer: чужие AuthorGuid уходят wire-ключами, поэтому сериализация
			// своя на пира (дельты малы, пиров ≤ 8 — стоимость копеечная)
			foreach (int peerKey in PlayerRegistry.PeerKeys())
			{
				SendBatches(delta, peerKey, first: false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"AuthorshipSync.FlushIfDirty failed: {ex.Message}");
		}
	}

	private static void SendBatches(List<AuthorshipRegistry.AuthorRecord> records, int peerKey, bool first)
	{
		string recipientGuid = PlayerRegistry.IdentityGuidOfPeer(peerKey);
		bool anyBatch = false;
		for (int offset = 0; offset < records.Count || (first && !anyBatch); offset += BatchSize)
		{
			int count = Math.Min(BatchSize, Math.Max(0, records.Count - offset));
			var batch = TranslateForPeer(records.GetRange(offset, count), recipientGuid);
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.AuthorshipSync,
				AuthorshipJson = JsonConvert.SerializeObject(batch),
				// full — только первая пачка: ApplyRemote при full пересоздаёт словарь,
				// флаг на каждой пачке затирал бы на клиенте все предыдущие (реестр > BatchSize)
				AuthorshipFull = first && offset == 0
			}));
			anyBatch = true;
		}
	}

	/// <summary>Хост: копия записей с ключами автора для конкретного получателя —
	/// свой GUID настоящий (клиент узнаёт свои постройки), чужие — публичные
	/// wire-ключи ростера, по которым клиент подписывает автора именем.</summary>
	internal static List<AuthorshipRegistry.AuthorRecord> TranslateForPeer(
		List<AuthorshipRegistry.AuthorRecord> records, string recipientGuid)
	{
		var translated = new List<AuthorshipRegistry.AuthorRecord>(records.Count);
		for (int i = 0; i < records.Count; i++)
		{
			var record = records[i];
			if (record == null)
			{
				continue;
			}
			string author = record.AuthorGuid;
			// null — надгробие удалённого объекта (ApplyRemote по null удаляет ключ):
			// подмена на wire-ключ превратила бы удаление в перезапись пустым автором
			translated.Add(new AuthorshipRegistry.AuthorRecord
			{
				ObjectKey = record.ObjectKey,
				AuthorGuid = author == null
					? null
					: (string.Equals(author, recipientGuid, StringComparison.Ordinal) ? author : PlayerRegistry.WireKeyOf(author)),
				AtUtcTicks = record.AtUtcTicks
			});
		}
		return translated;
	}

	public static void Apply(NetMessage msg)
	{
		try
		{
			if (string.IsNullOrEmpty(msg.AuthorshipJson))
			{
				return;
			}
			var records = JsonConvert.DeserializeObject<List<AuthorshipRegistry.AuthorRecord>>(msg.AuthorshipJson);
			AuthorshipRegistry.ApplyRemote(records, msg.AuthorshipFull);
		}
		catch (Exception ex)
		{
			MpLog.Error($"AuthorshipSync.Apply failed: {ex.Message}");
		}
	}
}

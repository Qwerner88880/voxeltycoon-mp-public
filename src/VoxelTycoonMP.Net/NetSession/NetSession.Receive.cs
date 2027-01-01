using System;
using System.Collections.Generic;
using System.Text;

namespace VoxelTycoonMP.Net;

// Приём: OnFrameReceived (диспетчер кадров) и разбор тега gen|peer.
public partial class NetSession
{
	public static Action<byte[], int> SaveChunkHandler;

	public static int ParseGenerationAndPeerTag(ref string json, out int peerKey)
	{
		peerKey = 0;
		try
		{
			int firstBar = json.IndexOf('|');
			if (firstBar < 0)
			{
				return -1;
			}
			if (!int.TryParse(json.Substring(0, firstBar), out var parsed))
			{
				// тег повреждён: -1 = «поколение неизвестно», потребители трактуют
				// такой кадр как текущее поколение. Прежний fallback ParsePeerTag
				// (одно-теговый парсер без поколения) парсил тот же токен, который
				// только что провалил TryParse — мёртвый вызов и метод удалены
				return -1;
			}
			int secondBar = json.IndexOf('|', firstBar + 1);
			if (secondBar < 0 || !int.TryParse(json.Substring(firstBar + 1, secondBar - firstBar - 1), out peerKey))
			{
				return -1;
			}
			json = json.Substring(secondBar + 1);
			return parsed;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.ParseGenerationAndPeerTag", swallowed);
			return -1;
		}
	}

	// живой прогон: искусственная задержка входящих кадров (null — задержки нет)
	private LagDelayer _liveTestLag;

	internal void OnFrameReceived(int peerKey, int generation, byte kind, byte[] payload)
	{
		if (!LiveTest.LagActive)
		{
			DeliverFrame(peerKey, generation, kind, payload);
			return;
		}
		// Сверка поколения — уже при доставке: поздний кадр прошлого соединения отбрасывается там же
		LagDelayer delayer = _liveTestLag;
		if (delayer == null)
		{
			delayer = new LagDelayer(LiveTest.LagMilliseconds, LiveTest.LagJitterMilliseconds);
			System.Threading.Interlocked.CompareExchange(ref _liveTestLag, delayer, null);
			delayer = _liveTestLag;
		}
		delayer.Schedule(() => DeliverFrame(peerKey, generation, kind, payload));
	}

	internal void DeliverFrame(int peerKey, int generation, byte kind, byte[] payload)
	{
		NoteWire(received: true, kind, payload?.Length ?? 0);
		bool jsonFrame = kind == FrameKindJson || kind == FrameKindJsonDeflate;
		if (jsonFrame && payload == null)
		{
			return;
		}
		long inboundGuestBytes = payload?.Length ?? 0;
		if (IsHost && peerKey != 0)
		{
			if (!TryConsumeInboundFrame(peerKey, inboundGuestBytes))
			{
				DisconnectPeer(peerKey, "inbound budget exceeded");
				return;
			}
		}
		else if (jsonFrame && inboundGuestBytes > InboundJsonMaxBytes)
		{
			return;
		}
		if (kind == FrameKindJsonDeflate)
		{
			long decompressCap = inboundGuestBytes * InboundJsonCompressionRatioCap + InboundJsonCompressionSlack;
			if (decompressCap > InboundJsonMaxBytes)
			{
				decompressCap = InboundJsonMaxBytes;
			}
			if (!FrameCompression.TryDecompress(payload, (int)decompressCap, out var inflated))
			{
				MpLog.Info($"RX: не удалось развернуть сжатый кадр от пира {peerKey} ({payload?.Length ?? 0}B)");
				if (IsHost && peerKey != 0)
				{
					DisconnectPeer(peerKey, "inbound compressed frame rejected");
				}
				return;
			}
			if (IsHost && peerKey != 0)
			{
				long extraBytes = (long)inflated.Length - inboundGuestBytes;
				if (extraBytes > 0 && !TryConsumeInboundFrameBytes(peerKey, extraBytes))
				{
					DisconnectPeer(peerKey, "inbound decompressed budget exceeded");
					return;
				}
			}
			kind = FrameKindJson;
			payload = inflated;
		}
		if (jsonFrame && payload.Length > InboundJsonMaxBytes)
		{
			if (IsHost && peerKey != 0)
			{
				DisconnectPeer(peerKey, "inbound json limit exceeded");
			}
			return;
		}
		switch (kind)
		{
			case 1:
				{
					// строка-префикс нужна только JSON-каналу: позиции/cargo (10Гц)
					// больше не аллоцируют её на каждый кадр
					string json = Encoding.UTF8.GetString(payload);
					if (!TryEnqueueInbox(generation, peerKey, json))
					{
						return;
					}
					NoteFrameLiveness(peerKey, generation);
					break;
				}
			case 3:
				// SaveChunk (передачу сейва) шлёт ТОЛЬКО хост (SaveSync.SendChunkFrame).
				// На хосте у этих кадров нет потребителя: DrainBinaryChunks вызывается
				// только клиентскими путями (pump в host-режиме спит, главный поток
				// дренажирует при !IsHost), и кадр от злонамеренного/битого клиента
				// копился бы в _binaryInbox до BinaryQueueByteCap=64МБ до конца сессии
				if (IsHost)
				{
					MpLog.Error(
						$"RX-WRONG-SIDE: хост получил кадр kind=3 ({payload?.Length ?? 0}B) от пира {peerKey} "
						+ "— отброшен (этот вид кадров шлёт только хост)");
					break;
				}
				if (generation == SessionGeneration)
				{
					NoteFrameLiveness(peerKey, generation);
					MpLog.Info($"RX-SAVECHUNK: {payload.Length}B gen={generation} (peer {peerKey})");
					try
					{
						// слот прежде per-copy static: join-времённое соединение читает эта копия,
						// а дренирует чанки инстанция мировой копии (F079); делегат — BCL-тип
						var sink = SaveSync.SharedChunkSink ?? SaveChunkHandler;
						sink?.Invoke(payload, generation);
						break;
					}
					catch (Exception ex)
					{
						MpLog.Error($"SaveChunk frame failed: {ex.Message}");
						break;
					}
				}
				break;
			case 4:
			case 5:
			case 6:
				// Позиции и бинарный груз шлёт ТОЛЬКО хост (BroadcastPositionBinary /
				// BroadcastCargoBinary). Очереди дренирует только клиентский конвейер
				// (ModEntry.TickClientStreams, вызывается при !IsHost), поэтому принятый
				// на хосте кадр этих видов лёг бы в очередь навсегда — до 32 МБ на кадр
				// (TcpPeerConnection.MaxFrameSize). Раньше роль отправителя не
				// проверялась вовсе, гейт был только по поколению сессии.
				// kind=2 (FrameKindStream) сюда НЕ входит: SendToHostStream — часть
				// протокола клиент→хост (её держит protocoltest), его дренирует
				// DrainStreamInboxOnHost.
				if (IsHost)
				{
					MpLog.Error(
						$"RX-WRONG-SIDE: хост получил кадр kind={kind} ({payload?.Length ?? 0}B) от пира {peerKey} "
						+ "— отброшен (этот вид кадров шлёт только хост)");
					break;
				}
				if (generation == SessionGeneration)
				{
					EnqueueStreamFrame(kind, payload);
					NoteFrameLiveness(peerKey, generation);
				}
				break;
			case 7:
				// курсор: размер и длина очереди ограничены — кадр от чужого пира не должен копиться
				if (generation == SessionGeneration && payload != null && payload.Length == CursorPacket.Length && CursorBinInbox.Count < 2048)
				{
					CursorBinInbox.Enqueue(new KeyValuePair<int, byte[]>(peerKey, payload));
					NoteFrameLiveness(peerKey, generation);
				}
				break;
			case 2:
				if (generation == SessionGeneration)
				{
					StreamInbox.Enqueue(payload);
					NoteFrameLiveness(peerKey, generation);
				}
				break;
			default:
				MpLog.Error($"ReadLoop (peer {peerKey}): unknown frame kind {kind}");
				break;
		}
	}

	// VT205-07: живость отмечается ТОЛЬКО по валидному принятому кадру. Раньше
	// NoteReceived стоял в начале DeliverFrame — до проверки размера/бюджета/допуска,
	// поэтому мелкий kind-7 keepalive или мусорный кадр бесконечно продлевали жизнь
	// соединению. Хост не засчитывает кадры пира, ещё не прошедшего допуск: его часы
	// тишины идут от регистрации (CheckPeerLiveness: UnadmittedSilenceLimitSeconds).
	private static void NoteFrameLiveness(int peerKey, int generation)
	{
		try
		{
			if (generation != SessionGeneration)
			{
				return;
			}
			if (IsHostSession && peerKey != 0 && !SessionWhitelist.IsAdmitted(peerKey))
			{
				return;
			}
			Liveness.NoteReceived(peerKey, LivenessNow());
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.NoteFrameLiveness", swallowed);
		}
	}

	// StreamInbox на хосте никто не читает: SendToHostStream в игровом коде не вызывается
	// (его держит только protocoltest, где очередь разбирает сам тест). Без дренажа
	// клиент может копить кадры по 32 МБ и увести хост в OOM. Здесь они именно
	// отбрасываются — потребителя у них на хосте нет.
	internal int DrainStreamInboxOnHost()
	{
		int drained = 0;
		while (StreamInbox.TryDequeue(out _))
		{
			drained++;
		}
		return drained;
	}

	private void EnqueueStreamFrame(byte kind, byte[] payload)
	{
		switch (kind)
		{
			case 2:
				StreamInbox.Enqueue(payload);
				break;
			case 4:
				PositionInbox.Enqueue(Encoding.UTF8.GetString(payload));
				break;
			case 5:
				PositionBinInbox.Enqueue(payload);
				break;
			default:
				CargoBinInbox.Enqueue(payload);
				break;
		}
	}
}

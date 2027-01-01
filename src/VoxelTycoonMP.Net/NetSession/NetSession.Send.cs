using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace VoxelTycoonMP.Net;

// Отправочные API: SendToPeerKey/SendToHost/Broadcast, обёртка команд, маршрутизация бродкаста по аудитории.
public partial class NetSession
{
	public static Func<NetMessage, NetMessage> CommandEnricher;

	public static event Action<long, string> CommandSent;

	public static void SendToPeerKey(int peerKey, string json, bool forceLowPriority = false)
	{
		try
		{
			var type = ExtractType(json);
			// TransferAbort обязан идти в обход join-replay: пир в момент обрыва
			// передачи всегда не-Ready, аборт парковался бы в replay и клиент
			// висел на «загрузке» вечно.
			// bypass-список — из единой таблицы классификации (ReplayBypass),
			// прежде девять сравнений вручную
			// пир ищется ОДИН раз: между повторными Find он мог уйти из реестра
			// (DisconnectPeer из сетевого потока / SweepExpiredRecovery) — NRE
			// глоталась общим catch ниже, и кадр проскакивал в прямую отправку
			if (!MessageClassification.BypassesReplay(type)
				&& MultiplayerState.JoinReplay
				&& HostPeerRegistry.Find(peerKey) is { } peer
				&& (peer.Phase != HostPeerPhase.Ready || !peer.Replay.IsEmpty))
			{
				// парковка и после MarkReady, пока replay-бэклог не пуст: иначе прямые
				// отправки (свежие полные ресинки) обгоняли остаток очереди, и устаревшие
				// паркованные снапшоты применялись ПОСЛЕ свежих, перетирая их
				HostPeerRegistry.EnqueueReplay(peerKey, json);
				return;
			}
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.SendToPeerKey failed: {exNet.Message}");
		}
		SendToPeerKeyDirect(peerKey, json, "SendToPeerKey", forceLowPriority);
	}

	/// <summary>Прямая отправка БЕЗ join-replay парковки и БЕЗ op-буфера.
	/// Единственное назначение — доставка сообщений, ИЗВЛЕЧЁННЫХ из replay-очереди
	/// (FlushReplay): обычный SendToPeerKey снова парковал их в хвост при непустом
	/// остатке — каждая партия из 80 вращалась вхолостую, а при бэклоге >80 блоки
	/// доставались в порядке [81..N, 1..80] — старое применялось после нового
	/// (на проверке: очередь 1..81 → «delivered 80», реально отправлено 0).
	/// Порядок извлечённых здесь = порядок очереди; свежие парковки остаются в хвосте
	/// за ними — инвариант «backlog раньше свежих» сохраняется.</summary>
	public static void SendToPeerKeyDirect(int peerKey, string json, string context = "ReplayDirect", bool forceLowPriority = false)
	{
		if (_opBufferActive)
		{
			// FlushReplay не вызывается внутри обработки команды (op-буфер активен
			// только между BeginOp/EndOpBuffer) — но на всякий случай не глотаем кадр
			lock (_opBuffer)
			{
				_opBuffer.Add(new BufferedFrame
				{
					Kind = 1,
					Payload = Encoding.UTF8.GetBytes(json),
					Recipients = new int[] { peerKey }
				});
				return;
			}
		}
		if (!PeerSenders.ContainsKey(peerKey))
		{
			MpLog.Dbg($"{context}: unknown peer {peerKey}");
			return;
		}
		try
		{
			// forceLowPriority — форс SendToPeerKeyLow, зеркалит BroadcastLow →
			// BroadcastInternal: прежде приоритет всегда пересчитывался по типу,
			// и не-bulk кадр из «Low»-метода молча уходил в высокую очередь
			SendReliableWithRetry(peerKey, FrameKindJson, Encoding.UTF8.GetBytes(json), blocking: false, $"{context}:{peerKey}", -1,
				!forceLowPriority && !IsBulkType(ExtractType(json)), 0);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"{context} {peerKey} failed: {ex.Message}");
		}
	}

	/// <summary>Адресная отправка с ФОРСИРОВАННЫМ низким приоритетом (интерес-зоны
	/// production-снапшотов: DeviceStatesSync/StorageSnapshot) — контракт зеркалит
	/// BroadcastLow: low независимо от типа, а не «по типу, который сегодня bulk».
	/// Раньше форса не было (чистая делегация SendToPeerKey), и будущий не-bulk
	/// вызыватель молча попадал бы в высокую очередь. Join-replay парковка
	/// сохраняется — отправка идёт через SendToPeerKey.</summary>
	public static void SendToPeerKeyLow(int peerKey, string json)
	{
		SendToPeerKey(peerKey, json, forceLowPriority: true);
	}

	public bool SendToPeer(int peerKey, string json)
	{
		if (!PeerSenders.ContainsKey(peerKey))
		{
			return false;
		}
		LogTx(json);
		try
		{
			// приоритет по типу — джойн-критичные Offer/Matched больше не
			// стоят в low за периодикой; SaveChunk остаётся low (bulk)
			SendReliableWithRetry(peerKey, FrameKindJson, Encoding.UTF8.GetBytes(json), blocking: false, "SendToPeer", -1,
				!MessageClassification.IsBulk(ExtractType(json)), 0);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendToPeer write failed: {ex.Message}");
			return false;
		}
		return true;
	}

	/// <summary>Кадр, который обязан уйти до остановки сессии (SessionClosing). Обычная
	/// рассылка асинхронна: Net.Stop() в том же кадре выбрасывал кадр из очереди, и гости
	/// узнавали только о разрыве связи. Уходит тем же путём, что reject-кадры перед
	/// закрытием: ограниченное ожидание постановки кадра в транспорт каждому допущенному пиру</summary>
	public void BroadcastBeforeStop(string json)
	{
		var targets = new List<int>();
		foreach (var target in PeerSenders)
		{
			if (ReceivesBroadcasts(target.Key))
			{
				targets.Add(target.Key);
			}
		}
		SendFramesBeforeStop(targets, json, "BroadcastBeforeStop");
	}

	/// <summary>То же одному получателю: гость сообщает хосту об уходе</summary>
	public void SendBeforeStop(int peerKey, string json)
	{
		if (PeerSenders.ContainsKey(peerKey))
		{
			SendFramesBeforeStop(new List<int> { peerKey }, json, "SendBeforeStop");
		}
	}

	// Каждый пир отправляется в своём воркере: ожидание постановки кадра занимает до
	// полутора секунд и подряд на каждого гостя заморозило бы кадр вызывающего потока.
	// Вызывающий ждёт всех не дольше двух секунд — дольше сессию не задерживаем
	private static void SendFramesBeforeStop(List<int> targets, string json, string context)
	{
		if (targets.Count == 0)
		{
			return;
		}
		var sent = new ManualResetEventSlim(initialState: false);
		int pending = targets.Count;
		for (int i = 0; i < targets.Count; i++)
		{
			int target = targets[i];
			ThreadPool.QueueUserWorkItem(_ =>
			{
				try
				{
					SendControlFrameBeforeClose(target, json, context);
				}
				finally
				{
					if (Interlocked.Decrement(ref pending) == 0)
					{
						sent.Set();
					}
				}
			});
		}
		if (!sent.Wait(2000))
		{
			MpLog.Info($"{context}: кадры не ушли за 2 с — сессия останавливается, часть гостей увидит разрыв связи");
		}
	}

	// «нет соединения с хостом» — не чаще раза в интервал: камера гостя в окне
	// переподключения зовёт SendToHost каждые 1–4 с, и эти ошибки вытесняли реальные
	// причины обрыва из кольца последних ошибок отчёта диагностики
	private const int NoHostLogIntervalMs = 5000;

	private int _noHostLoggedTick = -NoHostLogIntervalMs;

	private void LogNoHostThrottled()
	{
		int tick = Environment.TickCount;
		if (unchecked(tick - _noHostLoggedTick) >= NoHostLogIntervalMs)
		{
			_noHostLoggedTick = tick;
			// нет соединения — штатное состояние окна переподключения/меню (камера и
			// курсор продолжают слать 1–4 раза в секунду), не ошибка: Error-строка
			// вытесняла из кольца диагностики настоящие причины обрыва
			MpLog.Info("SendToHost: no host connection, message dropped.");
		}
	}

	public void SendToHost(string json, int expectedGeneration = -1)
	{
		if (!PeerSenders.ContainsKey(0))
		{
			LogNoHostThrottled();
			return;
		}
		json = WrapCommand(json);
		if (json == null)
		{
			return;
		}
		LogTx(json);
		try
		{
			SendReliableWithRetry(0, FrameKindJson, Encoding.UTF8.GetBytes(json), blocking: false, "SendToHost", expectedGeneration,
				!IsBulkType(ExtractType(json)), 0);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendToHost write failed: {ex}");
		}
	}

	public static bool IsCommandType(MsgType type)
	{
		// единая таблица классификации вместо ручного switch — новый тип
		// больше нельзя «забыть внести»: enforcement-тест + static-ctor проверяют
		// полноту (прежний switch молча возвращал false для незанесённых)
		return MessageClassification.IsCommand(type);
	}

	public void SendToHostRaw(string wrappedJson)
	{
		if (!PeerSenders.ContainsKey(0))
		{
			MpLog.Error("SendToHostRaw: no host connection, message dropped.");
			return;
		}
		LogTx(wrappedJson);
		try
		{
			SendReliableWithRetry(0, FrameKindJson, Encoding.UTF8.GetBytes(wrappedJson), blocking: false, "SendToHostRaw", -1,
				!IsBulkType(ExtractType(wrappedJson)), 0);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendToHostRaw write failed: {ex}");
		}
	}

	private static string WrapCommand(string json)
	{
		try
		{
			var type = ExtractType(json);
			if (!IsCommandType(type))
			{
				return json;
			}
			if (MultiplayerState.ClientFrozen)
			{
				if (!GetBool(KeyFrozenNotified))
				{
					SetBool(KeyFrozenNotified, value: true);
					MpLog.Info($"FROZEN: команда {type} отброшена — хост потерян, мутации заблокированы");
				}
				return null;
			}
			// гейт заморозки пройден — сессия ожила: перевзводим одноразовое
			// уведомление (прежде флаг взводился один раз на процесс, и повторные
			// заморозки резали команды уже молча)
			SetBool(KeyFrozenNotified, value: false);
			var message = MpJson.Deserialize<NetMessage>(json);
			if (message == null)
			{
				return json;
			}
			message.OpSeq = MultiplayerState.NextClientOpSeq();
			message.JoinNonce = MultiplayerState.ClientJoinNonce;
			message.WorldInstanceId = MultiplayerState.ClientWorldInstanceId;
			// ActorPlayerId в самой команде: журнал хоста пишет этот json как есть,
			// и краш-реплей восстанавливает актёра из сообщения — без поля все
			// eventId реплея вырождались в голый opSeq и коллидили между игроками
			message.ActorPlayerId = MultiplayerState.MyPlayerId;
			// VT205-17: WorldSeq — назначенный ХОСТОМ номер (OperationStreams/EndOpBuffer),
			// клиент не может выбирать его сам. Раньше long.MaxValue из raw JSON уходил
			// обратно в broadcast TrackBuildConfirmed и отравлял ClientWorldSeq/
			// LastTouchedByWorldSeq у всех клиентов. Команда всегда идёт с 0; хост
			// проставляет настоящий номер при публикации результата.
			MpOpContext.ClearClientWorldSeq(message);
			try
			{
				message = CommandEnricher?.Invoke(message) ?? message;
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.WrapCommand: CommandEnricher.Invoke failed: {exNet.Message}");
			}
			string wrapped = MpJson.Serialize(message);
			CommandSent?.Invoke(message.OpSeq, wrapped);
			return wrapped;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.WrapCommand", swallowed);
			return json;
		}
	}

	public void Broadcast(string json)
	{
		LogTx(json);
		BroadcastInternal(FrameKindJson, Encoding.UTF8.GetBytes(json));
	}

	/// <summary>Бинарный батч груза: тот же low-приоритет, что и JSON-батч.</summary>
	public void BroadcastCargoBinary(byte[] payload)
	{
		BroadcastInternal(FrameKindCargoBin, payload);
	}

	public void BroadcastLow(string json)
	{
		LogTx(json);
		// форсируем низкий приоритет независимо от типа (раньше был no-op:
		// BroadcastInternal пересчитывал приоритет и игнорировал вызывающий метод)
		BroadcastInternal(FrameKindJson, Encoding.UTF8.GetBytes(json), forceLowPriority: true);
	}

	private static void LogTx(string json)
	{
		// TX-трассировка — только в verbose-сессии (как конвейерные спавны в
		// ConveyorSync.Client): MpLog.Dbg пишет в файл ВСЕГДА (StreamWriter с
		// AutoFlush под FileGate), и строка на каждое исходящее сообщение —
		// синхронный сброшенный диск-IO из игрового потока ×5–20/с на активном
		// хосте. Гейт заодно убирает и ExtractType-парс payload: для приоритета
		// тип всё равно парсится в BroadcastInternal/SendReliableWithRetry.
		if (!MpLog.Verbose)
		{
			return;
		}
		try
		{
			var type = ExtractType(json);
			MpLog.Dbg($"TX {type} {json.Length}ch");
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.LogTx failed: {exNet.Message}");
		}
	}

	public static MsgType ExtractTypePublic(string json)
	{
		return ExtractType(json);
	}

	private static MsgType ExtractType(string json)
	{
		int pos = json.IndexOf("\"Type\":", StringComparison.Ordinal);
		if (pos < 0)
		{
			return (MsgType)(-1);
		}
		pos += 7;
		int digitsStart = pos;
		for (; pos < json.Length && json[pos] >= '0' && json[pos] <= '9'; pos++)
		{
		}
		if (pos == digitsStart)
		{
			return (MsgType)(-1);
		}
		return (MsgType)int.Parse(json.Substring(digitsStart, pos - digitsStart));
	}

	/// <summary>Можно ли слать этому соединению состояние сессии. На хосте — только
	/// допущенному: отметка ставится в единой точке допуска после проверки Steam, белого
	/// списка и вместимости и снимается при отключении. Соединение, принятое до Hello,
	/// стояло в общем списке и получало все рассылки хоста — мир, чат, строки журнала.
	/// У клиента в списке один хост, отметок он не ставит</summary>
	private static bool ReceivesBroadcasts(int peerKey)
	{
		return !IsHostSession || SessionWhitelist.IsAdmitted(peerKey);
	}

	/// <summary>То же — для адресных рассылок по списку соединений вне NetSession
	/// (зона позиций машин, камеры, призраки стройки) и для обработки запросов хостом.
	/// У клиента в списке один хост, отметок он не ставит — всегда true</summary>
	public static bool AcceptsSessionState(int peerKey)
	{
		return ReceivesBroadcasts(peerKey);
	}

	// кадр адресован этому пиру (или всем) и пир допущен до состояния сессии
	private static bool AddressedTo(int peerKey, IReadOnlyList<int> recipients)
	{
		return (recipients == null || recipients.Contains(peerKey)) && ReceivesBroadcasts(peerKey);
	}

	private static bool RouteDuringJoinWindow(byte kind, byte[] payload, IReadOnlyList<int> recipients = null)
	{
		if (kind != 1 && MultiplayerState.JoinReplay)
		{
			var loadingPeers = HostPeerRegistry.LoadingPeerKeys();
			if (loadingPeers.Count == 0)
			{
				return false;
			}
			foreach (var peerObject in PeerObjects)
			{
				int key = peerObject.Key;
				if (!loadingPeers.Contains(key) && AddressedTo(key, recipients))
				{
					try
					{
						// готовым пирам — тот же низкий приоритет, что у этих видов
						// в обычном broadcast: ВСЕ бинарные виды (стрим/чанки/позиции/
						// грузы) идут low, high — только JSON World/Control. Машины
						// готовых пиров не встают потому, что кадр уходит напрямую,
						// а не паркуется/пропускается из-за replay-окна грузящегося
						SendReliableWithRetry(peerObject.Key, kind, payload, blocking: false, "RouteBinary", -1, priority: false, 0);
					}
					catch (Exception exNet)
					{
						MpLog.Dbg($"NetSession.RouteDuringJoinWindow failed near SendReliableWithRetry (#2): {exNet.Message}");
					}
				}
			}
			return true;
		}
		if (kind != 1 || !MultiplayerState.JoinReplay)
		{
			return false;
		}
		string json;
		MsgType type;
		try
		{
			json = Encoding.UTF8.GetString(payload);
			type = ExtractType(json);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.RouteDuringJoinWindow", swallowed);
			return false;
		}
		// pump-флоу — из таблицы классификации (прежде список вручную);
		// эти типы разбирает SaveSync-pump, RouteDuringJoinWindow отдаёт их напрямую
		if (MessageClassification.IsPumpFlow(type))
		{
			return false;
		}
		var loadingNow = HostPeerRegistry.LoadingPeerKeys();
		// готовые пиры с недопитым бэклогом тоже держат окно:
		// их World-кадры встают В ОЧЕРЕДЬ за хвостом (не обгоняют), периодика — напрямую
		bool anyBacklog = HostPeerRegistry.AnyReplayRemaining();
		if (loadingNow.Count == 0 && !anyBacklog)
		{
			return false;
		}
		foreach (var peer in PeerObjects)
		{
			int peerKey = peer.Key;
			if (!AddressedTo(peerKey, recipients))
			{
				continue;
			}
			if (loadingNow.Contains(peerKey))
			{
				HostPeerRegistry.EnqueueReplay(peerKey, json);
				continue;
			}
			if (anyBacklog && MessageClassification.IsWorldLane(type) && HostPeerRegistry.HasReplayRemaining(peerKey))
			{
				HostPeerRegistry.EnqueueReplay(peerKey, json);
				continue;
			}
			try
			{
				// готовым пирам — приоритет ПО ТИПУ (контрольные кадры не
				// задвигаются периодикой, пока кто-то входит)
				SendReliableWithRetry(peer.Key, kind, payload, blocking: false, "RouteJson", -1,
					!MessageClassification.IsBulk(ExtractType(json)), 0);
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.RouteDuringJoinWindow failed near SendReliableWithRetry: {exNet.Message}");
			}
		}
		MpLog.Dbg($"JoinReplay: routed {type} (loading peers={loadingNow.Count}, recipients={recipients?.Count ?? (-1)})");
		return true;
	}

	private static bool BroadcastRawInternal(byte kind, byte[] payload, bool forceLowPriority = false)
	{
		bool priority = !forceLowPriority;
		switch (kind)
		{
			case 1:
				try
				{
					// зеркалит BroadcastInternal: форс BroadcastLow не затирается
					// пересчетом по типу — иначе буферизованный в op-окне не-bulk кадр
					// уходил бы из EndOpBuffer в ВЫСОКУЮ очередь вопреки контракту
					if (!forceLowPriority)
					{
						priority = !IsBulkType(ExtractType(Encoding.UTF8.GetString(payload)));
					}
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"NetSession.BroadcastRawInternal: IsBulkType failed: {exNet.Message}");
				}
				break;
			case 2:
			case 3:
			case 4:
			case 5:
			case 6:
				// все бинарные виды — bulk, НЕ control (стрим 2, чанки 3, позиции 4/5,
				// грузы 6): зеркалит BroadcastInternal и канонических отправителей тех же
				// кадров (SendToHostStream/BroadcastPositionBinary шлют их low) —
				// прежде kinds 2/4/5 без кейса наследовали priority=true (инверсия QoS)
				priority = false;
				break;
		}
		if (RouteDuringJoinWindow(kind, payload))
		{
			return true;
		}
		bool delivered = true;
		foreach (var peerObject in PeerObjects)
		{
			if (!ReceivesBroadcasts(peerObject.Key))
			{
				continue;
			}
			try
			{
				SendReliableWithRetry(peerObject.Key, kind, payload, blocking: false, "Broadcast", -1, priority, 0);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"Broadcast write to a peer failed: {ex.Message}");
				delivered = false;
			}
		}
		return delivered;
	}

	private void BroadcastInternal(byte kind, byte[] payload, bool forceLowPriority = false)
	{
		bool priority = !forceLowPriority;
		switch (kind)
		{
			case 1:
				try
				{
					// forceLowPriority не затирается пересчётом: BroadcastLow шлёт только
					// kind 1 (JSON), и безусловное присваивание отправляло его кадры в
					// ВЫСОКОприоритетную очередь — обещанное комментарием у BroadcastLow
					// «форсируем низкий независимо от типа» было no-op
					if (!forceLowPriority)
					{
						priority = !IsBulkType(ExtractType(Encoding.UTF8.GetString(payload)));
					}
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"NetSession.BroadcastInternal: IsBulkType failed: {exNet.Message}");
				}
				break;
			case 2:
			case 3:
			// все бинарные виды — bulk (стрим 2, чанки 3, позиции 4/5, грузы 6):
			// без кейса кадры падали в ПРИОРИТЕТНУЮ очередь и задвигали контрольные
			// (инверсия QoS — как прежде у kind 6); канонические отправители тех же
			// видов (SendToHostStream, BroadcastPositionBinary) шлют их low
			case 4:
			case 5:
			case 6:
				priority = false;
				break;
		}
		if (_opBufferActive)
		{
			lock (_opBuffer)
			{
				_opBuffer.Add(new BufferedFrame
				{
					Kind = kind,
					Payload = payload,
					Recipients = null,
					// forceLow сохраняется в буфер: EndOpBuffer передаст его в
					// BroadcastRawInternal — прежде флаг терялся на буферизации,
					// и BroadcastLow внутри окна операции уходил в высокую очередь
					ForceLow = forceLowPriority
				});
				return;
			}
		}
		if (RouteDuringJoinWindow(kind, payload))
		{
			return;
		}
		var peerObjects = PeerObjects;
		// вторая строка на каждый бродкаст — тоже только verbose (см. LogTx):
		// иначе LogTx гасится, а каждая рассылка всё равно фллушит файл
		if (MpLog.Verbose)
		{
			MpLog.Dbg($"Broadcast: peers={peerObjects.Count}, kind={kind}, {payload.Length} bytes");
		}
		foreach (var peer in peerObjects)
		{
			if (!ReceivesBroadcasts(peer.Key))
			{
				continue;
			}
			try
			{
				SendReliableWithRetry(peer.Key, kind, payload, blocking: false, "Broadcast", -1, priority, 0);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"Broadcast write to a peer failed: {ex.Message}");
			}
		}
	}

	public bool HasAudience()
	{
		if (IsHost)
		{
			// аудитория — только допущенные соединения: соединение до Hello включало
			// модовый автосейв, раздачу журнала и блокировало смену режима
			foreach (var peerObject in PeerObjects)
			{
				if (ReceivesBroadcasts(peerObject.Key))
				{
					return true;
				}
			}
			return false;
		}
		return PeerSenders.ContainsKey(0);
	}
}

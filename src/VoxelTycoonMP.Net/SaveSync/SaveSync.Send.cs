using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Отправка файла хостом: чанки с ретраями, чекспоинт-препресс, сейв мира по запросу клиента.
public partial class SaveSync
{
	private const int ChunkSize = 500000;

	private readonly object _precompressGate = new();

	private static readonly object _checkpointGate = new();

	private static Checkpoint _lastCheckpoint;

	private byte[] _precompressedBlob;

	private string _precompressedHash;

	private string _precompressedPath;

	private long _precompressedOriginalLength;

	private long _precompressedFileLength;

	private DateTime _precompressedWriteTime;

	private volatile bool _precompressRunning;

	private static int _nextSendTransferId;

	private void SendFile(string filename, int requesterKey = 0, long requesterWorldSeq = -1L)
	{
		// раньше SaveRequest шёл прямо в SendFile без единой точки допуска (OnClientJoined) —
		// пир мог получить SaveMatched + реплей журнала операций, ни разу не пройдя вайтлист,
		// просто отправив это сообщение напрямую. Проверяем отметку КОНКРЕТНОГО соединения,
		// не список заново — уже допущенного игрока Remove() без disconnect трогать не должен.
		// Нулевой ключ транспорт не выдаёт (AllocPeerKey >= 1) — он появляется только у кадра
		// с неразобранным тегом gen|peer|. Раньше такой запрос обходил ОБЕ проверки ниже и
		// с фолбэком _joiningPeerKey уходил вслепую — отказываем: неидентифицированному
		// отправителю файл из папки сейвов не отдаём.
		if (requesterKey == 0)
		{
			MpLog.Error("SaveRequest от неидентифицированного пира (тег gen|peer| не разобран) — отказ");
			return;
		}
		if (!SessionWhitelist.IsAdmitted(requesterKey))
		{
			MpLog.Info($"WHITELIST-DENIED: SaveRequest от недопущенного peer {requesterKey}");
			NetSession.SendAdmissionDeniedAndDisconnect(requesterKey, "whitelist_denied");
			return;
		}
		if (!IsServable(filename))
		{
			MpLog.Info($"SAVE-DENIED: peer {requesterKey} запросил файл '{filename}', который хост не предлагал");
			return;
		}
		// В уже идущей сессии копию можно получить только по офферу, который хост
		// выпустил после одобрения запроса в диалоге. Иначе допущенный клиент мог
		// прислать SaveRequest напрямую в обход AcceptSaveRequests и диалога. Вход и
		// реконнект идут, пока пир ещё не Ready, и этим гейтом не затрагиваются.
		HostPeerState requesterPeer = HostPeerRegistry.Find(requesterKey);
		if (requesterPeer != null && requesterPeer.Phase == HostPeerPhase.Ready)
		{
			if (!HasExportGrant(requesterKey, filename))
			{
				MpLog.Info($"SAVE-DENIED: ready peer {requesterKey} запросил копию '{filename}' без одобренного оффера");
				return;
			}
			NoteExportRequested(requesterKey, filename);
		}
		MpLog.Info($"SaveSync: file requested '{filename}', sending in background");
		// РЕКОННЕКТ-БЫСТРЫЕ-ПУТИ: клиент объявил версию своего кэша (WorldSeq>0 —
		// кэш-запрос, а не обычный). Совпала с текущей — мир идентичен, передача не нужна.
		// Протухла, но журнал операций покрывает разрыв — кэш + реплей операций вместо
		// полной передачи (клиент паркует их на время загрузки мира).
		if (requesterWorldSeq > 0 && requesterKey != 0 && OperationStreams.WorldSeq >= requesterWorldSeq)
		{
			if (requesterWorldSeq == OperationStreams.WorldSeq)
			{
				MpLog.Info($"INSTANT REJOIN: клиент с кэшем worldSeq={requesterWorldSeq} — передача пропущена");
				// SendToPeerKey глотает ошибки внутренними catch (void) — прежний catch здесь
				// был мёртв: тихий провал SaveMatched не включал фолбэк, и реконнектящийся
				// клиент висел до watchdog-таймаута. SendToPeer возвращает исход постановки
				// (как SaveOffer в OfferSave) — провал честно уводит на полную передачу ниже
				try
				{
					if (_net.SendToPeer(requesterKey, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.SaveMatched,
						SaveFilename = filename
					})))
					{
						return;
					}
					MpLog.Error($"INSTANT REJOIN: SaveMatched не принят к отправке (peer {requesterKey}) — полная передача");
				}
				catch (Exception exInstant)
				{
					MpLog.Error($"INSTANT REJOIN failed — полная передача: {exInstant.Message}");
				}
			}
			// REJOIN-REPLAY УДАЛЁН: журнал хранит сырые КОМАНДЫ
			// клиентов (ModEntry.Update Append(json)), а *Intent-хендлеры на клиенте
			// закрыты HostApplySide=false — реплейный хвост не применялся у
			// реконнектящегося и молча расходил мир. Быстрый путь остаётся только
			// INSTANT (точное совпадение seq); отставание = полная передача.
			// Честный реплей клиенту потребует журнал ПОДТВЕРЖДЕНИЙ (отдельный дизайн).
			else
			{
				MpLog.Info(
					$"Rejoin cache stale (клиент seq={requesterWorldSeq}, хост {OperationStreams.WorldSeq}) — полная передача "
						+ "(REJOIN-REPLAY удалён, баг-лист J1)");
			}
		}
		string path = ResolveSavePath(filename);
		if (path == null)
		{
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_outside_rejected"));
			return;
		}
		int fileTargetKey = requesterKey;
		if (!TryBeginSendFile(fileTargetKey))
		{
			// спам SaveRequest (или повторный Hello) запускал N параллельных передач
			// одному пиру: интерливинг TransferStart'ов на клиенте = гарантированный
			// out-of-order abort и цикл переподключений
			MpLog.Info($"SaveSync: peer {fileTargetKey} уже получает передачу — повторный запрос проигнорирован");
			return;
		}
		// VT205-01: гостю уходит ТОЛЬКО санитизированная копия (без сырых PlayerIdentityGuid).
		// Фолбэк на сам слот хоста убран: нет копии — отказ, а не утечка. Захват — ПОСЛЕ
		// занятия слота пира (отказ дубликата не удерживает копию) и СО СЧЁТЧИКОМ в
		// TransferCopies: при параллельных передачах одной копии файл удаляет только
		// последняя — раньше первый Release снимал его из-под File.ReadAllBytes второй
		// передачи (mp_sm_send_failed)
		string transferPath = TransferCopies.AcquireForTransfer(filename);
		if (transferPath == null)
		{
			MpLog.Error($"SaveSync: no guest-facing transfer snapshot for '{filename}' — refusing to send the raw save");
			EndSendFile(fileTargetKey);
			return;
		}
		path = transferPath;
		var sendThread = new Thread(() =>
		{
			SendFileCore(path, filename, fileTargetKey);
		})
		{
			IsBackground = true,
			Name = "VTMP-SendFile"
		};
		sendThread.Start();
	}

	// Валидация ЗАПРОШЕННОГО КЛИЕНТОМ имени файла (хостовая сторона SaveRequest):
	// канонизация и допуск только внутри SavesDirectory — защита от ../ и абсолютных
	// путей, которыми SaveRequest вытаскивал бы произвольные файлы диска.
	// null = путь вне каталога сейвов (вызывающий покажет mp_sm_outside_rejected).
	private static string ResolveSavePath(string filename)
	{
		try
		{
			if (string.IsNullOrEmpty(filename))
			{
				return null;
			}
			return ResolveSavePathUnder(SaveManager.SavesDirectory, filename);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SaveSync.ResolveSavePath", swallowed);
			return null;
		}
	}

	// T-11: путь под SavesDirectory без выхода наружу и без reparse-компонентов
	// (symlink/junction), которые иначе обходили строковую проверку префикса.
	internal static string ResolveSavePathUnder(string root, string filename)
	{
		if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(filename))
		{
			return null;
		}
		string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string fullPath = Path.GetFullPath(Path.Combine(rootFull, filename));
		string prefix = rootFull + Path.DirectorySeparatorChar;
		if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		string relative = fullPath.Substring(prefix.Length);
		string current = rootFull;
		if (IsReparsePoint(current))
		{
			return null;
		}
		foreach (string part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
			StringSplitOptions.RemoveEmptyEntries))
		{
			current = Path.Combine(current, part);
			if (IsReparsePoint(current))
			{
				return null;
			}
		}
		return fullPath;
	}

	private static bool IsReparsePoint(string path)
	{
		try
		{
			if (!Directory.Exists(path) && !File.Exists(path))
			{
				return false;
			}
			return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
		}
		catch (Exception ex)
		{
			// Недоступный компонент нельзя считать доверенным путём.
			MpLog.Error($"SavePath reparse check failed: {ex.Message}");
			return true;
		}
	}

	private readonly HashSet<int> _sendFilePeers = new();

	// пиры, чей клиент прислал TransferAbort (отказ от приёма); под тем же _sendFileGate.
	// Снимается в TryBeginSendFile: аборт из хвоста прошлой передачи не должен рвать
	// следующую (гонки нет — аборт и новый SaveRequest идут по одному надёжному каналу
	// соединения в порядке отправки)
	private readonly HashSet<int> _clientAbortedPeers = new();

	private readonly object _sendFileGate = new();

	/// <summary>Идёт ли сейчас передача мира этому пиру.</summary>
	private static bool IsSendingTo(int peerKey)
	{
		var instance = _instance;
		if (instance == null)
		{
			return false;
		}
		lock (instance._sendFileGate)
		{
			return instance._sendFilePeers.Contains(peerKey);
		}
	}

	private bool TryBeginSendFile(int targetKey)
	{
		if (targetKey == 0)
		{
			return true;
		}
		lock (_sendFileGate)
		{
			// атомарно с захватом слота снимаем отметку клиентского аборта
			_clientAbortedPeers.Remove(targetKey);
			return _sendFilePeers.Add(targetKey);
		}
	}

	private void EndSendFile(int targetKey)
	{
		if (targetKey == 0)
		{
			return;
		}
		lock (_sendFileGate)
		{
			_sendFilePeers.Remove(targetKey);
		}
	}

	/// <summary>Клиент прислал TransferAbort (например, очередь приёма переполнена и он
	/// сбросил приём): пометить пира — поток отправки прервёт передачу на ближайшем чанке,
	/// вместо выталкивания остатка сейва в соединение, которое клиент уже не читает.
	/// Отметка действует только на передачу этому пиру: ключ отправителя ставит транспорт.</summary>
	private void NoteClientTransferAbort(int peerKey, int transferId)
	{
		if (peerKey == 0)
		{
			// как в SendFile: кадр без тега gen|peer| не идентифицирует отправителя
			MpLog.Dbg("TRANSFER-ABORT от неидентифицированного пира — игнорируем");
			return;
		}
		lock (_sendFileGate)
		{
			_clientAbortedPeers.Add(peerKey);
		}
		MpLog.Info($"TRANSFER-ABORT received from client peer {peerKey} (transfer {transferId}) — останавливаем отправку");
	}

	private bool IsClientTransferAborted(int peerKey)
	{
		lock (_sendFileGate)
		{
			return peerKey != 0 && _clientAbortedPeers.Contains(peerKey);
		}
	}

	// Поток отправки сейва одному пиру: сжатый сейв -> анонс TransferStart -> бинарные чанки по
	// порядку. Обрыв на любом чанке — TransferAbort клиенту.
	private void SendFileCore(string path, string filename, int targetKey = 0)
	{
		var stopwatch = Stopwatch.StartNew();
		try
		{
			LoadPackedSave(path, filename, out byte[] packed, out string hash, out long originalLength);
			// количество чанков обязано считаться тем же ChunkSize, которым шлёт цикл ниже:
			// при рассинхроне (объявили 95 по 200КБ, послали 38 по 500КБ) клиент ждал чанк 94,
			// а хост на чанке 38 получал отрицательный размер и рвал передачу (стабильные 40%)
			int chunkCount = (packed.Length + (ChunkSize - 1)) / ChunkSize;
			int transferId = Interlocked.Increment(ref _nextSendTransferId);
			if (targetKey != 0)
			{
				try
				{
					AnnounceTransfer(targetKey, filename, chunkCount, packed.Length, hash, transferId);
				}
				catch (Exception exAnnounce)
				{
					// анонс не ушёл — останавливаем передачу ДО первого чанка: без TransferStart
					// клиент паркует чанки (DrainBinaryChunks ждёт анонс) до капа 64МБ и рвёт
					// вход mp_ss_queue_overflow — ложный след вместо немедленного отказа
					MpLog.Error($"SaveSync: TransferStart send failed: {exAnnounce.Message} — notifying client");
					NotifyTransferAborted(targetKey, transferId);
					StatusMessages.Enqueue(MpStrings.Get("mp_sm_send_failed", exAnnounce.Message));
					return;
				}
				// раз на передачу: полный отчёт Steam о соединении (виден ретранслятор)
				MpLog.Info($"TRANSFER-LINK-DETAILED (peer {targetKey}): {SteamSnsTransport.DescribeDetailedLink(targetKey)}");
			}
			bool viaBulk = false;
			double lastTelemetryAt = 0.0;
			bool transferAborted = false;
			bool clientAborted = false;
			int abortedAtChunk = -1;
			for (int i = 0; i < chunkCount; i++)
			{
				try
				{
					byte[] frame = BuildChunkFrame(packed, transferId, i);
					if (targetKey != 0)
					{
						if (HostPeerRegistry.Find(targetKey) == null)
						{
							MpLog.Info($"SaveSync: peer {targetKey} ушёл во время передачи — прерываем после чанка {i}/{chunkCount}");
							return;
						}
						if (IsClientTransferAborted(targetKey))
						{
							// клиент отказался от приёма (переполнение его очереди) и уже
							// не читает канал — довыталкивать остаток бессмысленно.
							// Без NotifyTransferAborted: отказ инициировал сам клиент
							MpLog.Info($"SaveSync: peer {targetKey} отказался от приёма (transfer {transferId}) — прерываем после чанка {i}/{chunkCount}");
							transferAborted = true;
							clientAborted = true;
							abortedAtChunk = i;
							break;
						}
						SendChunkFrame(targetKey, frame, i, ref viaBulk);
						// без искусственной паузы: SNS SendRate сам ограничивает поток
						if (i == chunkCount - 1 && HostPeerRegistry.Find(targetKey)?.Phase != HostPeerPhase.Ready)
						{
							// экспорт готовому пиру НЕ понижает фазу:
							// WaitingReady держал JOIN-GATE (команды в буфер без флеша)
							// и включал пир в LoadingPeerKeys навсегда — до реконнекта
							HostPeerRegistry.SetPhase(targetKey, HostPeerPhase.WaitingReady);
						}
						// телеметрия раз в секунду: где передача упирается (rate/out/pending)
						double telemetryAt = stopwatch.Elapsed.TotalSeconds;
						if (telemetryAt - lastTelemetryAt >= 1.0)
						{
							lastTelemetryAt = telemetryAt;
							MpLog.Info($"TRANSFER-LINK chunk {i + 1}/{chunkCount} ({(viaBulk ? "bulk" : "main")}): "
								+ SteamSnsTransport.DescribeLink(targetKey, viaBulk));
						}
					}
				}
				catch (Exception exChunk)
				{
					// обрыв доставки должен дойти до клиента, иначе он висит без ошибки
					MpLog.Error($"SaveSync: chunk {i}/{chunkCount} send failed: {exChunk.Message} — notifying client");
					NotifyTransferAborted(targetKey, transferId);
					transferAborted = true;
					abortedAtChunk = i;
					break;
				}
			}
			float elapsedSeconds = (float)stopwatch.Elapsed.TotalSeconds;
			// подтверждения доставки от клиента в протоколе НЕТ (ack — только у командного
			// конвейера OpSeq): раньше итог безусловно обещал «delivery confirmed by
			// client» и печатался даже после оборванной передачи
			string deliveryNote;
			if (clientAborted)
			{
				// аборт инициировал сам клиент (его TransferAbort) — уведомлять некого
				deliveryNote = $"transfer ABORTED by client at chunk {abortedAtChunk + 1}/{chunkCount}";
			}
			else if (transferAborted)
			{
				deliveryNote = $"transfer ABORTED at chunk {abortedAtChunk + 1}/{chunkCount} (client notified)";
			}
			else
			{
				deliveryNote = "all chunks queued to transport (no client ack in protocol)";
			}
			int sentChunks = transferAborted ? abortedAtChunk : chunkCount;
			MpLog.Info(
				$"SaveSync: written {sentChunks}/{chunkCount} chunks ({packed.Length}B compressed, original "
				+ $"{originalLength}B, hash {hash}) of '{filename}' in {elapsedSeconds:F1}s "
				+ $"({(elapsedSeconds > 0f ? ((long)(packed.Length / elapsedSeconds / 1024f)) : 0)} "
				+ $"KB/s); {deliveryNote}; link: {SteamSnsTransport.DescribeLink(targetKey, viaBulk)}");
		}
		catch (Exception sendError)
		{
			MpLog.Error($"SendFile failed: {sendError}");
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_send_failed", sendError.Message));
		}
		finally
		{
			TransferCopies.Release(path);
			EndSendFile(targetKey);
		}
	}

	// Сжатый сейв: заранее подготовленный, если он ещё актуален, иначе читаем файл и сжимаем.
	private void LoadPackedSave(string path, string filename, out byte[] packed, out string hash, out long originalLength)
	{
		if (TryTakePrecompressed(path, out packed, out hash, out originalLength))
		{
			MpLog.Info($"SaveSync: pre-compressed cache HIT '{filename}' {originalLength}B -> {packed.Length}B — без задержки компрессии");
			return;
		}
		byte[] saveBytes = File.ReadAllBytes(path);
		hash = ComputeHash(saveBytes);
		packed = GetOrBuildCheckpoint(path, saveBytes, hash).Packed;
		originalLength = saveBytes.LongLength;
		MpLog.Info($"SaveSync: checkpoint used '{filename}' {saveBytes.Length}B -> {packed.Length}B (single gzip pass)");
	}

	// Шлёт клиенту TransferStart по главному каналу. Отправка проверяемая: blocking:true
	// (как у чанков) — сбой постановки/отправки бросает исключение в SendFileCore, а не
	// глотается: SendToPeerKey молча игнорирует ошибки (void + внутренние catch), а без
	// анонса клиент копит чанки до mp_ss_queue_overflow. TransferStart — ReplayBypass
	// Control-полосы: replay-парковка и op-буфер ему не нужны (это не подтверждение
	// операции; чанки этого же потока и так идут напрямую), priority:true сохраняет
	// прежнюю hi-очередь (не-bulk тип шёл с высоким приоритетом и через SendToPeerKey).
	private void AnnounceTransfer(int targetKey, string filename, int chunkCount, int packedLength, string hash, int transferId)
	{
		NetSession.SendReliableWithRetry(targetKey, NetSession.FrameKindJson,
			Encoding.UTF8.GetBytes(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TransferStart,
				SaveFilename = filename,
				ChunkCount = chunkCount,
				SaveSize = packedLength,
				SaveHash = hash,
				TransferId = transferId,
				// граница входа S — seq сейва при создании (раньше не заполнялось,
				// SetJoinBoundary не срабатывал никогда).
				// ЭКСПОРТ готовому пиру: S не ставим (0) — клиент
				// иначе молча пропускал свежие World-кадры до устаревшего S
				WorldSeq = HostPeerRegistry.Find(targetKey)?.Phase == HostPeerPhase.Ready ? 0 : _lastOfferWorldSeq
			})),
			blocking: true, $"TransferStart:{transferId}", -1, priority: true, 0);
	}

	// Кадр чанка: 4 байта номера передачи, 4 байта номера чанка (оба big-endian), затем данные.
	private static byte[] BuildChunkFrame(byte[] packed, int transferId, int chunkIndex)
	{
		long offset = chunkIndex * (long)ChunkSize;
		int chunkLength = (int)Math.Min(ChunkSize, packed.Length - offset);
		byte[] frame = new byte[8 + chunkLength];
		frame[0] = (byte)(transferId >> 24);
		frame[1] = (byte)(transferId >> 16);
		frame[2] = (byte)(transferId >> 8);
		frame[3] = (byte)transferId;
		frame[4] = (byte)(chunkIndex >> 24);
		frame[5] = (byte)(chunkIndex >> 16);
		frame[6] = (byte)(chunkIndex >> 8);
		frame[7] = (byte)chunkIndex;
		Buffer.BlockCopy(packed, (int)offset, frame, 8, chunkLength);
		return frame;
	}

	// Конвейер: НЕ ждём отправки предыдущего чанка — SNS сам ограничит поток
	// (раньше blocking:true давал 200KB/787ms = 254KB/s = ровно SendRateMin)
	// blocking:true — при blocking:false ошибка "outbox full" на чанке 38 рвала передачу
	// (хост слал TransferAbort, клиент сбрасывал буфер на 40%). Скорость даёт
	// SendRate 4МБ/с + буфер 32МБ у bulk-канала + чанки 500КБ, а не снятие блокировки.
	// bulk-канал (второе SNS-соединение) прежде всего: мегабайты сейва
	// не должны блокировать контрольные сообщения главного канала
	// Sticky-канал на всю передачу: bulk и главный — РАЗНЫЕ соединения, порядок между
	// ними не гарантирован, а клиент требует строгую последовательность индексов.
	// Первый чанк решает канал (Busy на пробе НЕ переключает на главный — ждём);
	// выбранный bulk умер посреди — исключение -> TransferAbort
	// -> чистый ретрай (никаких тихих переключений посреди потока).
	private static void SendChunkFrame(int targetKey, byte[] frame, int chunkIndex, ref bool viaBulk)
	{
		if (chunkIndex == 0)
		{
			// проба = реальная отправка чанка 0: ровно один раз, без дубликата
			viaBulk = SendBulkWithBackoff(targetKey, frame, chunkIndex) == BulkSendResult.Sent;
			if (!viaBulk)
			{
				NetSession.SendReliableWithRetry(targetKey, NetSession.FrameKindSaveChunk, frame, blocking: true,
					$"SaveChunkBin:{chunkIndex}", -1, priority: false, 0);
			}
		}
		else if (viaBulk)
		{
			if (SendBulkWithBackoff(targetKey, frame, chunkIndex) != BulkSendResult.Sent)
			{
				throw new Exception($"bulk channel died mid-transfer (chunk {chunkIndex})");
			}
		}
		else
		{
			NetSession.SendReliableWithRetry(targetKey, NetSession.FrameKindSaveChunk, frame, blocking: true, $"SaveChunkBin:{chunkIndex}", -1, priority: false, 0);
		}
	}

	// Busy = буфер отправки Steam полон, канал жив: ждём на потоке отправки
	// (SendFileCore и так фоновый). Предел 60 с на чанк — дальше канал мёртв: закрываем
	// его, как и при любом Dead (вызывающий переключится на главный или бросит TransferAbort,
	// а повторная передача не будет снова ждать минуту на том же застрявшем канале).
	private static BulkSendResult SendBulkWithBackoff(int targetKey, byte[] frame, int chunkIndex)
	{
		var wait = Stopwatch.StartNew();
		while (true)
		{
			var sendResult = NetSession.TrySendBulk(targetKey, NetSession.FrameKindSaveChunk, frame);
			if (sendResult != BulkSendResult.Busy)
			{
				return sendResult;
			}
			if (wait.Elapsed.TotalSeconds >= 60.0)
			{
				MpLog.Info($"SaveSync: bulk buffer full {wait.Elapsed.TotalSeconds:F0}s (chunk {chunkIndex}) — закрываю bulk-канал");
				NetSession.CloseBulk(targetKey);
				return BulkSendResult.Dead;
			}
			Thread.Sleep(10);
		}
	}

	private static void NotifyTransferAborted(int targetKey, int transferId)
	{
		try
		{
			NetSession.SendToPeerKey(targetKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TransferAbort,
				TransferId = transferId
			}));
		}
		catch (Exception exAbort)
		{
			MpLog.Dbg($"TransferAbort send failed: {exAbort.Message}");
		}
	}

	private static Checkpoint GetOrBuildCheckpoint(string path, byte[] original, string originalHash)
	{
		long fileWriteTicks = 0;
		try
		{
			fileWriteTicks = File.GetLastWriteTimeUtc(path).Ticks;
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SaveSync.GetOrBuildCheckpoint: File.GetLastWriteTimeUtc failed: {exNet.Message}");
		}
		lock (_checkpointGate)
		{
			if (_lastCheckpoint != null
				&& string.Equals(_lastCheckpoint.Path, path, StringComparison.OrdinalIgnoreCase)
				&& _lastCheckpoint.FileTicks == fileWriteTicks
				&& _lastCheckpoint.OriginalLength == original.LongLength
				&& string.Equals(_lastCheckpoint.OriginalHash, originalHash, StringComparison.Ordinal))
			{
				return _lastCheckpoint;
			}
			byte[] packedBytes;
			using (var output = new MemoryStream())
			{
				using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
				{
					gzip.Write(original, 0, original.Length);
				}
				packedBytes = output.ToArray();
			}
			_lastCheckpoint = new Checkpoint
			{
				Path = path,
				FileTicks = fileWriteTicks,
				OriginalLength = original.LongLength,
				OriginalHash = originalHash,
				Packed = packedBytes
			};
			MpLog.Info($"Checkpoint built: {original.Length}B -> {packedBytes.Length}B (gzip fastest)");
			return _lastCheckpoint;
		}
	}

	public void PrecompressSaveAsync(string path)
	{
		try
		{
			if (string.IsNullOrEmpty(path) || !File.Exists(path))
			{
				return;
			}
			path = Path.GetFullPath(path);
			var file = new FileInfo(path);
			lock (_precompressGate)
			{
				if (_precompressRunning
					|| _precompressedBlob != null
						&& _precompressedPath == path
						&& _precompressedFileLength == file.Length
						&& _precompressedWriteTime == file.LastWriteTimeUtc)
				{
					return;
				}
				_precompressRunning = true;
			}
			var compressThread = new Thread(() =>
			{
				try
				{
					// Стат снимается ДО чтения и сверяется ПОСЛЕ сжатия: слот — перезаписываемый
					// путь (автосейв/вход второго клиента), и раньше Length/LastWriteTimeUtc
					// брались после чтения — перезапись за время gzip клала в кэш blob(v1)
					// под статом(v2). TryTakePrecompressed сверяет только стат и отдавал
					// устаревший сейв как актуальный, а все повторные входы падали «corrupt»
					// до следующего пересейва. Изменённый слот в кэш не кладём вовсе.
					var statBefore = new FileInfo(path);
					long lengthBefore = statBefore.Exists ? statBefore.Length : (-1);
					DateTime writeBefore = statBefore.Exists ? statBefore.LastWriteTimeUtc : DateTime.MinValue;
					byte[] saveBytes = File.ReadAllBytes(path);
					string precompressedHash = ComputeHash(saveBytes);
					byte[] packedBytes;
					using (var output = new MemoryStream())
					{
						using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
						{
							gzip.Write(saveBytes, 0, saveBytes.Length);
						}
						packedBytes = output.ToArray();
					}
					var statAfter = new FileInfo(path);
					long lengthAfter = statAfter.Exists ? statAfter.Length : (-1);
					DateTime writeAfter = statAfter.Exists ? statAfter.LastWriteTimeUtc : DateTime.MinValue;
					if (lengthBefore != lengthAfter || writeBefore != writeAfter || saveBytes.Length != lengthAfter)
					{
						MpLog.Info($"SaveSync: слот '{Path.GetFileName(path)}' изменился во время сжатия — кэш не обновлён");
						return;
					}
					lock (_precompressGate)
					{
						_precompressedBlob = packedBytes;
						_precompressedHash = precompressedHash;
						_precompressedPath = path;
						_precompressedOriginalLength = saveBytes.Length;
						_precompressedFileLength = lengthAfter;
						_precompressedWriteTime = writeAfter;
					}
					MpLog.Info(
						$"SaveSync: pre-compressed '{Path.GetFileName(path)}' {saveBytes.Length}B -> {packedBytes.Length}B (кэш готов)");
				}
				catch (Exception compressionError)
				{
					MpLog.Dbg($"Precompress failed (кэш не обновлён, передача сожмёт сама): {compressionError.Message}");
				}
				finally
				{
					lock (_precompressGate)
					{
						_precompressRunning = false;
					}
				}
			})
			{
				IsBackground = true,
				Name = "VTMP-Precompress"
			};
			compressThread.Start();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PrecompressSaveAsync: {ex.Message}");
		}
	}

	private bool TryTakePrecompressed(string path, out byte[] packed, out string hash, out long originalLength)
	{
		packed = null;
		hash = null;
		originalLength = 0;
		if (path == null || _precompressedBlob == null)
		{
			return false;
		}
		lock (_precompressGate)
		{
			try
			{
				path = Path.GetFullPath(path);
				var file = new FileInfo(path);
				if (!file.Exists
					|| _precompressedPath != path
					|| _precompressedFileLength != file.Length
					|| _precompressedWriteTime != file.LastWriteTimeUtc)
				{
					return false;
				}
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SaveSync.TryTakePrecompressed", swallowed);
				return false;
			}
			packed = _precompressedBlob;
			hash = _precompressedHash;
			originalLength = _precompressedOriginalLength;
			return true;
		}
	}

	/// <summary>true — мир записан. Раньше сбой записи оставался внутри: гости узнавали
	/// о нём по HostSaveResult, а хост видел «Партия сохранена.»</summary>
	public bool SaveWorldForClient(NetMessage msg = null, int requesterPeerKey = 0)
	{
		try
		{
			if (Company.Current == null)
			{
				_net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.HostSaveResult
				}));
				return false;
			}
			Stopwatch saveWatch = Stopwatch.StartNew();
			var metadata = MpWorldSave.Save("Multiplayer");
			saveWatch.Stop();
			long transferCopyMs = 0;
			bool transferCopyOk = true;
			// копия нужна только тому, кто просит свежий файл мира; обычное «сохранить партию» её не делает
			if (msg != null && msg.SaveFreshCopy)
			{
				Stopwatch copyWatch = Stopwatch.StartNew();
				// VT205-01: свежая копия строится санитизированной (TransferPrivacy);
				// без неё оффер не выставляем — сырой слот хоста не отдаём.
				transferCopyOk = !string.IsNullOrEmpty(TransferCopies.Create(metadata));
				copyWatch.Stop();
				transferCopyMs = copyWatch.ElapsedMilliseconds;
			}
			MpLog.Info($"SAVE-TIMING: worldSave={saveWatch.ElapsedMilliseconds}ms transferCopy={transferCopyMs}ms trim={(MpSettings.Data.TrimTerrainOnTransfer ? "on" : "off")} ok={metadata != null}");
			string probeJson = TerrainTrim.TakeProbeJson();
			if (probeJson != null)
			{
				if (requesterPeerKey != 0)
				{
					NetSession.SendToPeerKey(requesterPeerKey, probeJson);
				}
				else
				{
					_net.Broadcast(probeJson);
				}
			}
			bool hasSaveMetadata = metadata != null;
			_net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.HostSaveResult,
				SaveOk = hasSaveMetadata,
				SaveConfirmedFilename = (hasSaveMetadata && metadata != null) ? metadata.Filename : null
			}));
			if (!hasSaveMetadata)
			{
				return false;
			}
			MpLog.Info($"HostSave: world saved on client request: {metadata.Filename}");
			MultiplayerState.LastVerifiedSave = metadata.Filename;
			MpMeta.MarkSaved(metadata.Filename);
			try
			{
				_net.Broadcast(MpJson.Serialize(MpMeta.ToMessage()));
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SaveSync.SaveWorldForClient: _net.Broadcast failed: {exNet.Message}");
			}
			if (msg == null || !msg.SaveFreshCopy)
			{
				return true;
			}
			if (!transferCopyOk)
			{
				MpLog.Error("HostSave: guest-facing transfer snapshot failed — refusing to offer the raw host slot");
				// SendToPeerKey не бросает (void + внутренние catch) — отказ в копии
				// не должен ронять сохранение партии.
				if (requesterPeerKey != 0)
				{
					NetSession.SendToPeerKey(requesterPeerKey, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.HostSaveResult,
						SaveOk = false,
						SaveFreshCopy = true,
						Reason = HostDeclinedReason
					}));
				}
				return false;
			}
			try
			{
				NoteServable(metadata.Filename);
				if (msg.SaveFreshCopy && requesterPeerKey != 0)
				{
					// Адресная метка только запросившему: по ней его таймаут копии
					// стартует именно после одобренного сохранения, а не от чужого сейва.
					NetSession.SendToPeerKey(requesterPeerKey, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.HostSaveResult,
						SaveOk = true,
						SaveFreshCopy = true,
						SaveConfirmedFilename = metadata.Filename
					}));
				}
				QueueExportOffer(metadata, requesterPeerKey);
			}
			catch (Exception ex)
			{
				MpLog.Error($"HostSave copy offer failed: {ex.Message}");
			}
			return true;
		}
		catch (Exception saveError)
		{
			MpLog.Error($"SaveWorldForClient failed: {saveError}");
			try
			{
				_net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.HostSaveResult
				}));
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SaveSync.SaveWorldForClient failed: {exNet.Message}");
			}
			return false;
		}
	}

	public static ExtendedSaveMetadata FindContinueSave()
	{
		// Служебные сетевые копии (*_nettx — урезанные хоста, *_net — клиентские) свежее слота
		// (Date = момент копирования), а IsObsolete смотрит только версию билда: раньше
		// «продолжить» и оффер хоста-в-меню выбирали такую копию, мир писался в неё — и её
		// сносил TransferCopies/старт-свип вместе с прогрессом (потеря мира). Отсеиваем
		// по списку NetCopyMarker: это точная бухгалтерия обречённых файлов, а не подстрока
		// имени (сейв пользователя с «_net» в названии не прячем).
		return (from x in SaveManager.GetAllMetadata<ExtendedSaveMetadata>()
				where !NetCopyMarker.IsMarked(x.Filename)
				orderby x.Date descending
				select x).FirstOrDefault(x => !x.IsObsolete());
	}
}

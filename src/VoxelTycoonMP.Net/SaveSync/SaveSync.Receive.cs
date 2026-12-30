using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Приём на клиенте: TransferStart, бинарные чанки с квотой/переполнением, сборка, верификация хеша, загрузка мира.
public partial class SaveSync
{
	public static volatile bool LoadingNetSave;

	private readonly ConcurrentQueue<BinaryFrame> _binaryInbox = new();

	private long _binaryQueueBytes;

	private int _binaryOverflow;

	private bool _overflowAbortDone;

	private int _incomingTransferId;

	private float _incomingStartedAt;

	private float _applyPhaseStartedAt;

	private void HandleTransferStart(NetMessage msg)
	{
		try
		{
			_incomingStartedAt = Time.realtimeSinceStartup;
			// граница сейва — WorldSeq кадра TransferStart это S: кадры World
			// с seq <= S уже внутри сейва, клиент их пропустит после загрузки
			if (msg.WorldSeq > 0)
			{
				NetSession.SetJoinBoundary(msg.WorldSeq);
			}
			if (MultiplayerState.JoinCancelled)
			{
				if (!_loggedDropCancelled)
				{
					_loggedDropCancelled = true;
					MpLog.Info("TransferStart dropped: JoinCancelled");
				}
				ResetIncomingTransfer();
			}
			else if (IsStaleTransfer())
			{
				if (!_loggedDropStale)
				{
					_loggedDropStale = true;
					MpLog.Info(
						$"TransferStart dropped: stale (incoming={_incomingAttemptId ?? "<null>"} "
							+ $"current={MultiplayerState.JoinAttemptId ?? "<null>"})");
					MultiplayerState.StatusText = MpStrings.Get("mp_ss_attempt_mismatch");
				}
			}
			else
			{
				if (_incoming == null || msg.SaveFilename != null && _incomingFilename != null && msg.SaveFilename != _incomingFilename)
				{
					return;
				}
				if (msg.TransferId != 0 && msg.TransferId == _incomingTransferId)
				{
					MpLog.Dbg($"TRANSFER-START duplicate (transfer {msg.TransferId}) — ignored");
					return;
				}
				if (msg.ChunkCount <= 0)
				{
					// нулевая передача никогда не дошла бы до финального чанка
					MpLog.Error($"TRANSFER-START: ChunkCount={msg.ChunkCount} — abort");
					ResetIncomingTransfer();
					MultiplayerState.StatusText = MpStrings.Get("mp_ss_write_fail", "empty transfer");
					return;
				}
				_incomingChunkCount = msg.ChunkCount;
				_incomingTransferId = msg.TransferId;
				_incomingMissingOnly = msg.MissingOnly;
				AdoptTransferHash(msg);
				// повторная передача того же файла: без сброса chunk 0 фейлится
				// на проверке порядка со старым индексом и рвёт join
				_expectedChunkIndex = 0;
				Interlocked.Exchange(ref _binaryOverflow, 0);
				_overflowAbortDone = false;
				MultiplayerState.TotalBytes = Math.Max(0, msg.SaveSize);
				MultiplayerState.ProgressBytes = 0;
				MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_transfer_start", msg.ChunkCount, FormatSize(msg.SaveSize));
				MpLog.Info($"TRANSFER-START: {msg.ChunkCount} chunks, {msg.SaveSize}B compressed, transfer {msg.TransferId}");
				while (_binaryInbox.TryPeek(out var frame)
					&& (frame.Generation != NetSession.CurrentGeneration || frame.TransferId != _incomingTransferId)
					&& _binaryInbox.TryDequeue(out var discardedFrame))
				{
					ref long binaryQueueBytes = ref _binaryQueueBytes;
					byte[] bytes = discardedFrame.Bytes;
					Interlocked.Add(ref binaryQueueBytes, -(bytes?.Length ?? 0));
				}
				DrainBinaryChunks();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleTransferStart failed: {ex.Message}");
		}
	}

	// Оффер мог быть послан до очередного сейва хоста: SendFile читает файл заново, и
	// его hash в TransferStart — актуальный для реально отдаваемых байтов. Старый hash
	// из оффера давал ложный «CORRUPT» после перезаписи слота между offer и TransferStart.
	private void AdoptTransferHash(NetMessage msg)
	{
		if (string.IsNullOrEmpty(msg.SaveHash) || string.Equals(_incomingHash, msg.SaveHash, StringComparison.Ordinal))
		{
			return;
		}
		MpLog.Info("TRANSFER-START: save changed since offer — using the hash of the served file");
		_incomingHash = msg.SaveHash;
	}

	public void ResetIncomingTransfer()
	{
		try
		{
			NetSession.CloseBulk(0);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SaveSync.ResetIncomingTransfer: NetSession.CloseBulk", swallowed);
		}
		KeepPartial(Interlocked.Exchange(ref _incoming, null));
		_incomingTransferId = 0;
		_incomingChunkCount = 0;
		_expectedChunkIndex = 0;
		ClearCopyPending();
	}

	private void EnqueueBinaryChunk(byte[] frame, int generation)
	{
		if (frame != null && frame.Length > 8 && Interlocked.CompareExchange(ref _binaryOverflow, 0, 0) == 0)
		{
			int transferId = (frame[0] << 24) | (frame[1] << 16) | (frame[2] << 8) | frame[3];
			if (Interlocked.Add(ref _binaryQueueBytes, frame.Length) > BinaryQueueByteCap)
			{
				Interlocked.Add(ref _binaryQueueBytes, -frame.Length);
				Interlocked.Exchange(ref _binaryOverflow, 1);
				return;
			}
			_binaryInbox.Enqueue(new BinaryFrame
			{
				Bytes = frame,
				Generation = generation,
				TransferId = transferId
			});
		}
	}

	private void AbortTransferOnOverflow()
	{
		int incomingTransferId = _incomingTransferId;
		MpLog.Error($"SaveChunk queue overflow (cap {BinaryQueueByteCap}B) — transfer {incomingTransferId} ABORTED by owner");
		MultiplayerState.StatusText = MpStrings.Get("mp_ss_queue_overflow");
		MultiplayerState.Progress = -1;
		ResetIncomingTransfer();
		// сообщаем хосту (TransferAbort — Both): без этого он продолжал выталкивать
		// весь сейв (до 60 с на чанк при Busy) в соединение, которое клиент уже не
		// читает — кадры молча ронял гейт EnqueueBinaryChunk. SendToHost не бросает
		// исключений (нет соединения — сообщение просто теряется, хост останется
		// на собственном таймауте канала)
		_net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.TransferAbort,
			TransferId = incomingTransferId
		}));
		var binaryFrames = new List<BinaryFrame>();
		while (_binaryInbox.TryDequeue(out var frame))
		{
			if (frame.Generation != NetSession.CurrentGeneration || incomingTransferId == 0 || frame.TransferId == incomingTransferId)
			{
				ref long binaryQueueBytes = ref _binaryQueueBytes;
				byte[] bytes = frame.Bytes;
				Interlocked.Add(ref binaryQueueBytes, -(bytes?.Length ?? 0));
			}
			else
			{
				binaryFrames.Add(frame);
			}
		}
		foreach (var queuedFrame in binaryFrames)
		{
			_binaryInbox.Enqueue(queuedFrame);
		}
	}

	public void DrainBinaryChunks()
	{
		if (Interlocked.CompareExchange(ref _binaryOverflow, 0, 0) == 1 && !_overflowAbortDone)
		{
			_overflowAbortDone = true;
			AbortTransferOnOverflow();
		}
		int drainedCount = 0;
		while (drainedCount < 4096 && _binaryInbox.TryPeek(out var frame))
		{
			if (frame.Generation != NetSession.CurrentGeneration)
			{
				if (_binaryInbox.TryDequeue(out var staleFrame))
				{
					ref long binaryQueueBytes = ref _binaryQueueBytes;
					byte[] bytes = staleFrame.Bytes;
					Interlocked.Add(ref binaryQueueBytes, -(bytes?.Length ?? 0));
				}
				continue;
			}
			if (_incomingTransferId == 0)
			{
				// блока до анонса — ПАРКИНГ вместо отбрасывания:
				// chunk-0 по bulk-каналу может обогнать TransferStart по main —
				// SNS доставляет кадры однократно, отбрасывание = вечное ожидание.
				// Ждём анонс (return = элемент остаётся в очереди).
				// Страховка от копления до 64МБ — byte-cap уже в EnqueueBinaryChunk.
				return;
			}
			if (_incomingTransferId != 0 && frame.TransferId == _incomingTransferId)
			{
				if (!_binaryInbox.TryDequeue(out var nextFrame))
				{
					break;
				}
				ref long queuedByteCount = ref _binaryQueueBytes;
				byte[] frameBytes = nextFrame.Bytes;
				Interlocked.Add(ref queuedByteCount, -(frameBytes?.Length ?? 0));
				HandleBinaryChunk(nextFrame.Bytes, nextFrame.TransferId);
				drainedCount++;
				continue;
			}
			// кадр ЧУЖОЙ передачи в голове: раньше тут стоял break без декеюита, и дренаж
			// вставал НАВСЕГДА — следующий вызов упирался в тот же кадр, а очередь
			// упиралась в кап 64МБ и рвала уже текущую передачу. Порядок между bulk и
			// главным каналом не гарантирован, поэтому хвост прошлой передачи вполне
			// может прийти после TransferStart новой. Отбрасываем и продолжаем.
			if (_binaryInbox.TryDequeue(out var foreignFrame))
			{
				ref long foreignByteCount = ref _binaryQueueBytes;
				byte[] foreignBytes = foreignFrame.Bytes;
				Interlocked.Add(ref foreignByteCount, -(foreignBytes?.Length ?? 0));
				MpLog.Info(
					$"BINARY: отброшен кадр чужой передачи (transfer={foreignFrame.TransferId} != "
						+ $"{_incomingTransferId}) — раньше он блокировал дренаж до конца сессии");
			}
			continue;
		}
	}

	private void HandleBinaryChunk(byte[] frame, int transferId)
	{
		try
		{
			if (frame == null || frame.Length <= 8 || _incoming == null)
			{
				return;
			}
			if (IsStaleTransfer() || MultiplayerState.JoinCancelled)
			{
				ResetIncomingTransfer();
				return;
			}
			int chunkIndex = (frame[4] << 24) | (frame[5] << 16) | (frame[6] << 8) | frame[7];
			if (_incomingTransferId != 0 && transferId != _incomingTransferId)
			{
				return;
			}
			if (chunkIndex != _expectedChunkIndex)
			{
				MpLog.Error($"SaveChunk(binary): out-of-order index {chunkIndex} (expected {_expectedChunkIndex}) — aborting transfer");
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_out_of_order");
				MultiplayerState.Progress = -1;
				ResetIncomingTransfer();
				return;
			}
			int chunkLength = frame.Length - 8;
			if (_incoming.Length + chunkLength > 629145600)
			{
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_too_big");
				MultiplayerState.Progress = -1;
				ResetIncomingTransfer();
				return;
			}
			_expectedChunkIndex++;
			if (_expectedChunkIndex % 10 == 0)
			{
				MpLog.Info($"SAVE-PROGRESS: chunk {_expectedChunkIndex}/{_incomingChunkCount} ({MultiplayerState.ProgressBytes / 1024}KB)");
			}
			_incoming.Write(frame, 8, chunkLength);
			MultiplayerState.ProgressBytes += chunkLength;
			MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
			int progressPercent = MultiplayerState.Progress = (int)((chunkIndex + 1) * 100.0 / Math.Max(1, _incomingChunkCount));
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_downloading_pct", progressPercent);
			if (_incomingChunkCount > 0 && chunkIndex == _incomingChunkCount - 1)
			{
				FinishIncoming();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleBinaryChunk failed: {ex.Message}");
		}
	}

	private void HandleChunk(NetMessage msg)
	{
		if (_incoming == null || msg.SaveFilename != _incomingFilename)
		{
			return;
		}
		byte[] chunkBytes;
		try
		{
			chunkBytes = Convert.FromBase64String(msg.ChunkDataBase64 ?? string.Empty);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SaveChunk: invalid Base64 (index {msg.ChunkIndex}): {ex.Message} — aborting transfer");
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_corrupt_chunk");
			MultiplayerState.Progress = -1;
			ResetIncomingTransfer();
			return;
		}
		if (_incomingChunkCount == 0)
		{
			_incomingChunkCount = msg.ChunkCount;
		}
		if (msg.ChunkIndex != _expectedChunkIndex || msg.ChunkCount != _incomingChunkCount)
		{
			MpLog.Error(
				$"SaveChunk: out-of-order index {msg.ChunkIndex} (expected {_expectedChunkIndex}, count {msg.ChunkCount} vs "
					+ $"{_incomingChunkCount}) — aborting transfer");
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_out_of_order");
			MultiplayerState.Progress = -1;
			ResetIncomingTransfer();
			return;
		}
		_expectedChunkIndex++;
		if (_incoming.Length + chunkBytes.Length > 629145600)
		{
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_too_big");
			MultiplayerState.Progress = -1;
			ResetIncomingTransfer();
			return;
		}
		_incoming.Write(chunkBytes, 0, chunkBytes.Length);
		int progressPercent = MultiplayerState.Progress = (int)((msg.ChunkIndex + 1) * 100.0 / Math.Max(1, msg.ChunkCount));
		MultiplayerState.ProgressBytes += chunkBytes.Length;
		MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
		MultiplayerState.StatusText = MpStrings.Get("mp_ss_downloading_pct", progressPercent);
		if (msg.ChunkIndex == msg.ChunkCount - 1)
		{
			FinishIncoming();
		}
	}

	private long _incomingWorldSeq;

	// Последний чанк принят: распаковать, сверить хеш, записать сетевую копию сейва и либо
	// поставить её на загрузку (вход в игру), либо оставить как экспорт.
	private void FinishIncoming()
	{
		if (IsStaleTransfer() || MultiplayerState.JoinCancelled)
		{
			MpLog.Info($"SaveSync: transfer of stale attempt discarded (attempt {_incomingAttemptId ?? "<null>"})");
			_incoming = null;
			_incomingAttemptId = null;
			MultiplayerState.StatusText = MpStrings.Get("mp_cancelled");
			MultiplayerState.Progress = -1;
			return;
		}
		if (_incomingIsExport)
		{
			StartExportIncomingApply();
			return;
		}
		byte[] saveBytes = _incoming.ToArray();
		float transferSeconds = Time.realtimeSinceStartup - _incomingStartedAt;
		MpLog.Info(
			$"TRANSFER-DONE: {saveBytes.Length}B in {transferSeconds:F1}s "
				+ $"({(transferSeconds > 0f ? ((long)(saveBytes.Length / transferSeconds / 1024f)) : 0)} KB/s); "
				+ $"link: {SteamSnsTransport.DescribeLink(0, bulk: false)}");
		_applyPhaseStartedAt = Time.realtimeSinceStartup;
		bool incomingCompressed = _incomingCompressed;
		string incomingFilename = _incomingFilename;
		string incomingHash = _incomingHash;
		_incoming = null;
		_incomingFilename = null;
		if (incomingCompressed)
		{
			try
			{
				saveBytes = Gunzip(saveBytes);
				MpLog.Info($"SaveSync: decompressed save to {saveBytes.Length}B");
				if (_incomingMissingOnly)
				{
					saveBytes = AssembleWorld(saveBytes);
					MpLog.Info($"BLOCKS: мир собран из кусков, {saveBytes.Length}B");
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"SaveSync: decompression failed: {ex.Message}");
				ForgetPieces();
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_decompress_fail");
				MultiplayerState.Progress = -1;
				return;
			}
		}
		if (ComputeHash(saveBytes) != incomingHash)
		{
			MpLog.Error("SaveSync: received save is CORRUPT (hash mismatch), discarding");
			ForgetPieces();
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_corrupt");
			MultiplayerState.Progress = -1;
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_received_corrupt"));
			return;
		}
		MpLog.Info($"SaveSync: received save intact ({saveBytes.Length}B), saving and loading");
		MultiplayerState.LastMpSaveHash = incomingHash;
		RememberWorld(saveBytes);
		if (!TryWriteNetworkCopy(incomingFilename, saveBytes, out string fileName))
		{
			return;
		}
		// кэш реконнекта пишем только после успешной верификации (распаковка/хеш/запись
		// копии): провал любой из них не должен протравливать кэш новой версией — иначе
		// повторный вход с неизменным WorldSeq хоста уйдёт в INSTANT REJOIN (SaveMatched
		// грузит локальный файл без сверки хеша) и мир разойдётся с хостом
		CacheForInstantReconnect(incomingFilename, incomingHash);
		MultiplayerState.StatusText = MpStrings.Get("mp_ss_received");
		MultiplayerState.Progress = 100;
		MultiplayerState.LastMpSaveFilename = fileName;
		if (SessionController.Role == SessionRole.Client)
		{
			SessionController.Transition(SessionRole.Client, SessionState.LoadingWorld, "queue load");
		}
		QueueLoad(fileName, _incomingAttemptId);
	}

	// Экспортная копия у уже играющего гостя: распаковка/хеш/запись — в фоне,
	// чтобы приём большого сейва не морозил главный поток; на главный возвращаем
	// только статус, хеш и уведомление.
	private void StartExportIncomingApply()
	{
		byte[] saveBytes = _incoming.ToArray();
		float transferSeconds = Time.realtimeSinceStartup - _incomingStartedAt;
		MpLog.Info(
			$"TRANSFER-DONE: {saveBytes.Length}B in {transferSeconds:F1}s "
				+ $"({(transferSeconds > 0f ? ((long)(saveBytes.Length / transferSeconds / 1024f)) : 0)} KB/s); "
				+ $"link: {SteamSnsTransport.DescribeLink(0, bulk: false)}");
		bool incomingCompressed = _incomingCompressed;
		string incomingFilename = _incomingFilename;
		string incomingHash = _incomingHash;
		_incoming = null;
		_incomingFilename = null;
		_exportApplyInProgress = true;
		ThreadPool.QueueUserWorkItem(_ => ProcessExportIncoming(saveBytes, incomingCompressed, incomingFilename, incomingHash));
	}

	private void ProcessExportIncoming(byte[] saveBytes, bool compressed, string incomingFilename, string incomingHash)
	{
		DateTime started = DateTime.UtcNow;
		try
		{
			if (compressed)
			{
				try
				{
					saveBytes = Gunzip(saveBytes);
					MpLog.Info($"SaveSync: decompressed save to {saveBytes.Length}B");
				}
				catch (Exception ex)
				{
					MpLog.Error($"SaveSync: decompression failed: {ex.Message}");
					FailExportIncoming("mp_ss_decompress_fail", null, false);
					return;
				}
			}
			if (ComputeHash(saveBytes) != incomingHash)
			{
				MpLog.Error("SaveSync: received save is CORRUPT (hash mismatch), discarding");
				FailExportIncoming("mp_ss_corrupt", null, true);
				return;
			}
			string fileName = FreeNetworkCopyName(incomingFilename);
			MpLog.Info($"SaveSync: network copy name {fileName} (deleted after load)");
			string path = Path.Combine(SaveManager.SavesDirectory, fileName);
			WriteFileAtomically(path, saveBytes);
			MpLog.Info($"SAVE-APPLY: decompress+write {saveBytes.Length}B in {(DateTime.UtcNow - started).TotalSeconds:F1}s");
			MultiplayerState.RunOnMainThread(() => CompleteExportIncoming(fileName, incomingFilename, incomingHash, saveBytes.Length));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SaveSync: export copy apply failed: {ex.Message}");
			FailExportIncoming(null, ex.Message, false);
		}
	}

	private void CompleteExportIncoming(string fileName, string incomingFilename, string incomingHash, int byteLength)
	{
		_exportApplyInProgress = false;
		MultiplayerState.LastMpSaveHash = incomingHash;
		CacheForInstantReconnect(incomingFilename, incomingHash);
		FinishExportCopy(fileName, byteLength);
	}

	private void FailExportIncoming(string statusKey, string detail, bool corrupt)
	{
		MultiplayerState.RunOnMainThread(() =>
		{
			_exportApplyInProgress = false;
			_incomingIsExport = false;
			MultiplayerState.StatusText = statusKey != null ? MpStrings.Get(statusKey) : MpStrings.Get("mp_ss_write_fail", detail);
			MultiplayerState.Progress = -1;
			if (corrupt)
			{
				StatusMessages.Enqueue(MpStrings.Get("mp_sm_received_corrupt"));
			}
			else if (detail != null)
			{
				StatusMessages.Enqueue(MpStrings.Get("mp_ss_write_fail", detail));
			}
		});
	}

	// Кэш для мгновенного реконнекта: имя файла хоста + версия мира на момент снятия.
	// filename/hash приходят локальными копиями из FinishIncoming — поля приёма к моменту
	// вызова уже погашены; _incomingWorldSeq переживает до следующего HandleOffer.
	private void CacheForInstantReconnect(string incomingFilename, string incomingHash)
	{
		if (MultiplayerState.ClientCacheEnabled && _incomingWorldSeq > 0)
		{
			MultiplayerState.CachedSaveWorldSeq = _incomingWorldSeq;
			MultiplayerState.CachedSaveFilename = incomingFilename;
			MultiplayerState.CachedSaveHash = incomingHash;
			PersistCacheMetaToDisk();
		}
	}

	// Запись сетевой копии сейва. false = отказ уже оформлен (статус/прогресс/очередь).
	private bool TryWriteNetworkCopy(string incomingFilename, byte[] saveBytes, out string fileName)
	{
		try
		{
			fileName = FreeNetworkCopyName(incomingFilename);
			MpLog.Info($"SaveSync: network copy name {fileName} (deleted after load)");
			string networkCopyPath = Path.Combine(SaveManager.SavesDirectory, fileName);
			if (!_incomingIsExport)
			{
				NetCopyMarker.Add(fileName);
			}
			WriteFileAtomically(networkCopyPath, saveBytes);
			float applySeconds = Time.realtimeSinceStartup - _applyPhaseStartedAt;
			MpLog.Info($"SAVE-APPLY: decompress+write {saveBytes.Length}B in {applySeconds:F1}s");
			// Экспортная копия НЕ регистрируется для удаления — иначе
			// CleanupTempNetSave уничтожит файл при следующем входе в мир.
			if (!_incomingIsExport)
			{
				MultiplayerState.PendingNetSavePath = networkCopyPath;
			}
			return true;
		}
		catch (Exception writeError)
		{
			fileName = null;
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_write_fail", writeError.Message);
			MultiplayerState.Progress = -1;
			StatusMessages.Enqueue(MpStrings.Get("mp_ss_write_fail", writeError.Message));
			return false;
		}
	}

	// Экспортная копия: только сохранить и уведомить, мир не грузим.
	private void FinishExportCopy(string fileName, int byteLength)
	{
		_incomingIsExport = false;
		MpLog.Info($"SaveSync: EXPORT copy saved: {fileName} ({byteLength}B) — not loading, not registered for cleanup");
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				ModEntry.NotifyStatic(MpStrings.Get("mp_export_saved", fileName));
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SaveSync.FinishIncoming: ModEntry.NotifyStatic failed: {exNet.Message}");
			}
		});
	}

	// Распаковка с квотой 700 МБ (защита от gzip-бомбы).
	private static byte[] Gunzip(byte[] packed)
	{
		using var stream = new MemoryStream(packed);
		using var gzip = new GZipStream(stream, CompressionMode.Decompress);
		using var output = new MemoryStream();
		byte[] decompressBuffer = new byte[81920];
		long decompressedBytes = 0;
		int readCount;
		while ((readCount = gzip.Read(decompressBuffer, 0, decompressBuffer.Length)) > 0)
		{
			decompressedBytes += readCount;
			if (decompressedBytes > 734003200)
			{
				throw new IOException("decompressed save exceeds 700MB quota");
			}
			output.Write(decompressBuffer, 0, readCount);
		}
		return output.ToArray();
	}

	// Имя для сетевой копии: <имя>_net<расширение>, при занятости — _net1.._net99, затем с меткой времени.
	private static string FreeNetworkCopyName(string incomingFilename)
	{
		string fileName = Path.GetFileName(incomingFilename);
		string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
		string extension = Path.GetExtension(fileName);
		string networkCopyName = $"{fileNameWithoutExtension}_net{extension}";
		for (int i = 1; i < 100; i++)
		{
			if (!File.Exists(Path.Combine(SaveManager.SavesDirectory, networkCopyName)))
			{
				break;
			}
			networkCopyName = $"{fileNameWithoutExtension}_net{i}{extension}";
		}
		if (File.Exists(Path.Combine(SaveManager.SavesDirectory, networkCopyName)))
		{
			networkCopyName = $"{fileNameWithoutExtension}_net_{DateTime.Now.Ticks}{extension}";
		}
		return networkCopyName;
	}

	// атомарно: temp + rename — краш посреди записи не оставит
	// обрезанный файл под правдоподобным именем в папке сейвов
	private static void WriteFileAtomically(string path, byte[] bytes)
	{
		string temporaryPath = $"{path}.tmp";
		try
		{
			File.WriteAllBytes(temporaryPath, bytes);
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			File.Move(temporaryPath, path);
		}
		catch
		{
			try
			{
				File.Delete(temporaryPath);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SaveSync.WriteFileAtomically: File.Delete", swallowed);
			}
			throw;
		}
	}

	private void QueueLoad(string filename, string attemptId = null)
	{
		MultiplayerState.RunOnMainThread(() =>
		{
			if (MultiplayerState.JoinCancelled || attemptId != null && attemptId != MultiplayerState.JoinAttemptId)
			{
				MultiplayerState.StatusText = MpStrings.Get("mp_cancelled");
			}
			else
			{
				var metadata =
					SaveSerializer.ReadMetadata<ExtendedSaveMetadata>(Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(filename)));
				EditSaveMetadataWindow.GetPacksForSave(metadata, out var packIds, out var missingPacks);
				if (!ActivePackResolver.ApplyToSave(packIds, missingPacks))
				{
					MultiplayerState.StatusText = MpStrings.Get("mp_pack_missing");
					MpLog.Error("Network load aborted: active multiplayer pack not resolved");
					// дословно повторяем схему отказа RejectJoinForMods (этот же путь входа):
					// гасим прогресс и останавливаем сеть — иначе клиент висит в LoadingWorld
					// со «100%» до ручной отмены (линк-ватчдог не сработает: хост ещё жив)
					MultiplayerState.Progress = -1;
					try
					{
						_net.Stop();
					}
					catch (Exception swallowed)
					{
						MpLog.Swallowed("SaveSync.QueueLoad: Net.Stop", swallowed);
					}
				}
				else if (missingPacks != null && missingPacks.Count > 0)
				{
					// в обычной загрузке игра показала бы окно «не хватает модов»; наш путь его обходит
					var report = new ModCompatibility.Report { LocalGame = UnityEngine.Application.version }; // главный поток (QueueLoad)
					foreach (var missing in missingPacks)
					{
						string packKey = missing?.Id?.ToString() ?? "?";
						report.Add(packKey, string.IsNullOrEmpty(missing?.Title) ? packKey : missing.Title, missing: true);
					}
					RejectJoinForMods(report);
				}
				else
				{
					LoadingNetSave = true;
					try
					{
						LoadGameHelper.Load(metadata, packIds);
					}
					finally
					{
						LoadingNetSave = false;
					}
					if (MultiplayerState.JoinCancelled || attemptId != null && attemptId != MultiplayerState.JoinAttemptId)
					{
						MultiplayerState.ExitAfterLoad = true;
						MpLog.Info("QueueLoad: late cancel — controlled exit after load (ExitAfterLoad)");
					}
				}
			}
		});
	}
}

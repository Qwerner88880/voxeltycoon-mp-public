using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Экспортная копия: разрешение только по одобренному хостом офферу, повтор оффера
// и клиентский таймаут. Плюс фоновое чтение/хеш, чтобы хост не замирал на главном
// потоке при запросе копии.
public partial class SaveSync
{
	private readonly object _exportGate = new();

	// Не больше двух параллельных фоновых офферов: каждый держит весь сейв в памяти.
	private readonly SemaphoreSlim _exportOfferSlots = new(2, 2);

	private readonly Dictionary<int, (string Filename, long ExpiresAtTicks)> _exportGrants = new();

	private readonly Dictionary<int, (string Filename, long AckedAtTicks)> _exportAcks = new();

	private bool _copyPending;

	private long _copyDeadlineTicks;

	private long _lastClientSaveAtTicks;

	private long _lastClientCopyAtTicks;

	// Номера клиентских запросов копии: busy на повторный запрос не должен снимать
	// ожидание/таймаут у первого, ещё не завершённого запроса.
	private long _copyRequestSeq;

	private long _copyPendingSeq;

	internal const string HostDeclinedReason = "host_declined";

	internal const string HostBusyReason = "host_busy";

	// Клиентский запрос сохранения/копии: локальный антиспам (30 с на вид запроса,
	// как у хоста) и взвод ожидания оффера для копии. Возвращает false и остаток
	// секунд, если запрос ещё нельзя отправлять.
	public bool TryBeginClientSaveRequest(bool freshCopy, out int waitSeconds)
	{
		waitSeconds = 0;
		if (_net == null || _net.IsHost)
		{
			return true;
		}
		long now = DateTime.UtcNow.Ticks;
		lock (_exportGate)
		{
			long last = freshCopy ? _lastClientCopyAtTicks : _lastClientSaveAtTicks;
			if (last > 0 && now - last < TimeSpan.FromSeconds(30).Ticks)
			{
				waitSeconds = Math.Max(1, (int)Math.Ceiling((TimeSpan.FromSeconds(30).Ticks - (now - last)) / (double)TimeSpan.TicksPerSecond));
				return false;
			}
			if (freshCopy)
			{
				_lastClientCopyAtTicks = now;
				_copyRequestSeq++;
				if (!_copyPending)
				{
					_copyPending = true;
					_copyPendingSeq = _copyRequestSeq;
					_copyDeadlineTicks = 0;
				}
			}
			else
			{
				_lastClientSaveAtTicks = now;
			}
			return true;
		}
	}

	private void NoteHostSaveResult(bool saveOk, bool freshCopy)
	{
		if (!saveOk || !freshCopy || _net == null || _net.IsHost)
		{
			return;
		}
		lock (_exportGate)
		{
			if (!_copyPending)
			{
				return;
			}
			_copyDeadlineTicks = DateTime.UtcNow.AddSeconds(30).Ticks;
		}
	}

	// Клиент вызывает на главном потоке каждый кадр (TickOutsideSession): мировой
	// экземпляр SaveSync не имеет живого pump-потока — его Stop() зовётся при входе.
	public void TickCopyDelivery()
	{
		if (_net == null || _net.IsHost)
		{
			return;
		}
		long now = DateTime.UtcNow.Ticks;
		lock (_exportGate)
		{
			if (!_copyPending || _copyDeadlineTicks == 0 || now < _copyDeadlineTicks)
			{
				return;
			}
			_copyPending = false;
			_copyDeadlineTicks = 0;
			_copyPendingSeq = 0;
		}
		MpLog.Info("COPY-TIMEOUT: host saved the party but no HostSaveFileOffer arrived in 30s");
		StatusMessages.Enqueue(MpStrings.Get("mp_copy_not_received"));
	}

	// Оффер пришёл (или приём сброшен): клиентский таймаут больше не нужен.
	private void ClearCopyPending()
	{
		lock (_exportGate)
		{
			_copyPending = false;
			_copyDeadlineTicks = 0;
			_copyPendingSeq = 0;
		}
	}

	// host_busy на копию: если после взведённого ожидания клиент успел отправить
	// ещё один запрос (seq больше), это отказ дублю — первый pending не трогаем.
	private void NoteCopyBusy()
	{
		lock (_exportGate)
		{
			if (_copyPending && _copyRequestSeq > _copyPendingSeq)
			{
				return;
			}
			_copyPending = false;
			_copyDeadlineTicks = 0;
			_copyPendingSeq = 0;
		}
	}

	private void GrantExportCopy(int peerKey, string filename)
	{
		lock (_exportGate)
		{
			_exportGrants[peerKey] = (filename, DateTime.UtcNow.AddSeconds(180).Ticks);
			_exportAcks.Remove(peerKey);
		}
	}

	private bool HasExportGrant(int peerKey, string filename)
	{
		lock (_exportGate)
		{
			if (!_exportGrants.TryGetValue(peerKey, out var grant))
			{
				return false;
			}
			if (grant.ExpiresAtTicks <= DateTime.UtcNow.Ticks)
			{
				_exportGrants.Remove(peerKey);
				return false;
			}
			return string.Equals(grant.Filename, filename, StringComparison.OrdinalIgnoreCase);
		}
	}

	private void NoteExportRequested(int peerKey, string filename)
	{
		lock (_exportGate)
		{
			_exportAcks[peerKey] = (filename, DateTime.UtcNow.Ticks);
		}
	}

	private bool IsExportRequested(int peerKey, string filename)
	{
		lock (_exportGate)
		{
			if (!_exportAcks.TryGetValue(peerKey, out var ack))
			{
				return false;
			}
			if (DateTime.UtcNow.Ticks - ack.AckedAtTicks > TimeSpan.FromSeconds(60).Ticks)
			{
				return false;
			}
			return string.Equals(ack.Filename, filename, StringComparison.OrdinalIgnoreCase);
		}
	}

	// Хост сохранил мир и получил адресный запрос на копию: читаем/хешируем в фоне,
	// затем шлём HostSaveFileOffer с повтором, пока клиент не попросит файл.
	private void QueueExportOffer(ExtendedSaveMetadata metadata, int requesterPeerKey)
	{
		if (metadata == null || string.IsNullOrEmpty(metadata.Filename))
		{
			return;
		}
		if (requesterPeerKey == 0)
		{
			MpLog.Error("HostSave copy offer: no requester peer — copy offer aborted");
			return;
		}
		string filename = metadata.Filename;
		string displayName = metadata.Name;
		int generation = NetSession.CurrentGeneration;
		// Держим ref: иначе Release/PurgeOld могут удалить снимок, пока оффер его читает.
		// VT205-01: предлагаем только санитизированную копию, сырой слот хоста — никогда.
		string path = TransferCopies.AcquireForTransfer(filename);
		if (path == null)
		{
			MpLog.Error($"HostSave copy offer: no guest-facing transfer snapshot for '{filename}' — refusing to offer the raw host slot");
			return;
		}
		var offerThread = new Thread(() => RunExportOffer(filename, displayName, requesterPeerKey, path, generation))
		{
			IsBackground = true,
			Name = "VTMP-ExportOffer"
		};
		offerThread.Start();
	}

	private void RunExportOffer(string filename, string displayName, int requesterPeerKey, string path, int generation)
	{
		_exportOfferSlots.Wait();
		try
		{
			Stopwatch readWatch = Stopwatch.StartNew();
			byte[] saveBytes = SaveFileGate.Read(() => File.ReadAllBytes(path));
			readWatch.Stop();
			Stopwatch hashWatch = Stopwatch.StartNew();
			string hash = ComputeHash(saveBytes);
			hashWatch.Stop();
			MpLog.Info($"OFFER-TIMING: bytes={saveBytes.LongLength} read={readWatch.ElapsedMilliseconds}ms hash={hashWatch.ElapsedMilliseconds}ms");
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.HostSaveFileOffer,
				SaveFilename = filename,
				SaveDisplayName = displayName,
				SaveSize = saveBytes.LongLength,
				SaveHash = hash,
				SaveCompressed = true,
				SaveIsExport = true
			});
			GrantExportCopy(requesterPeerKey, filename);
			for (int attempt = 1; attempt <= 4; attempt++)
			{
				if (!ExportOfferStillApplies(generation) || IsExportRequested(requesterPeerKey, filename))
				{
					return;
				}
				NetSession.SendToPeerKey(requesterPeerKey, json);
				MpLog.Info($"HostSave: copy offer attempt {attempt}/4 sent to peer {requesterPeerKey}");
				for (int wait = 0; wait < 50; wait++)
				{
					Thread.Sleep(100);
					if (IsExportRequested(requesterPeerKey, filename))
					{
						MpLog.Info($"HostSave: copy offer acknowledged by peer {requesterPeerKey} on attempt {attempt}");
						return;
					}
					if (!ExportOfferStillApplies(generation))
					{
						return;
					}
				}
			}
			MpLog.Error($"HostSave: copy offer to peer {requesterPeerKey} was not acknowledged after 4 attempts");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HostSave copy offer failed: {ex.Message}");
		}
		finally
		{
			TransferCopies.Release(path);
			_exportOfferSlots.Release();
		}
	}

	private bool ExportOfferStillApplies(int generation)
	{
		return generation == NetSession.CurrentGeneration
			&& SessionController.Role == SessionRole.Host
			&& _net != null && _net.IsActive;
	}
}

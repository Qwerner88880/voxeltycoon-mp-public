using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;

namespace VoxelTycoonMP.Net;

// Соединение с участником по TCP: кадры «длина + вид + данные», чтение и запись — в отдельных потоках.
public sealed class TcpPeerConnection : IPeerConnection
{
	// лимит кадра транспорта; предохранитель бомбы FrameCompression.MaxInflated привязан
	// к этой константе — развёрнутый сжатый кадр обязан влезать в ту же рамку
	internal const int MaxFrameSize = 33554432;

	// предел байт, стоящих в бэклоге отправки одного пира: сверх него Send сигнализирует
	// лимит отправки, и NetSession.Outbox паркует кадры ЭТОГО пира с паузами — пир,
	// переставший читать (zero window), тормозит только собственную очередь
	private const int SendBacklogLimitBytes = 4194304;

	private readonly TcpClient _client;

	private readonly NetworkStream _stream;

	private readonly int _peerKey;

	private readonly Action<byte, byte[]> _onFrame;

	private readonly Action _onClosed;

	private readonly string _roleName;

	// рукопожатие «отправители ↔ писатель»: в сокет пишет ТОЛЬКО WriteLoop, поэтому
	// кадры пира не перемешиваются; _sendFailure — первый фатальный сбой записи,
	// после него Send отказывает сразу, не ставя кадры в очередь
	private readonly object _sendSync = new();

	private readonly Queue<byte[]> _sendBacklog = new();

	private int _sendBacklogBytes;

	private Exception _sendFailure;

	private int _closed;

	public string RemoteDescription { get; }

	public TcpPeerConnection(TcpClient client, int peerKey,
		Action<byte, byte[]> onFrame, Action onClosed, string roleName)
	{
		_client = client ?? throw new ArgumentNullException("client");
		_peerKey = peerKey;
		_onFrame = onFrame;
		_onClosed = onClosed;
		_stream = client.GetStream();
		_stream.WriteTimeout = 10000;
		// отключаем алгоритм Nagle: мелкие кадры (команды, курсоры) не должны
		// ждать ACK, иначе в паре с delayed ACK получаем лишние ~200 мс лага
		client.NoDelay = true;
		try
		{
			RemoteDescription = client.Client?.RemoteEndPoint?.ToString() ?? "tcp";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TcpPeerConnection.TcpPeerConnection: RemoteEndPoint.ToString", swallowed);
			RemoteDescription = "tcp";
		}
		_roleName = roleName;
	}

	// Потоки чтения/записи запускаются НЕ в конструкторе, а отсюда — по явному вызову
	// после регистрации соединения в NetSession. Запущенные из конструктора, они могли
	// вызвать _onClosed до возврата конструктора: вызывающий ещё не присвоил объект
	// (лямбда в NetSession.Peers читала null), затем регистрировал уже мёртвое
	// соединение и поднимал IsConnected без RaiseLinkLost. Вызвать ровно один раз.
	internal void Start()
	{
		var readThread = new Thread(ReadLoop)
		{
			IsBackground = true,
			Name = _roleName
		};
		readThread.Start();
		// отдельный поток записи: блокирующий Write с WriteTimeout уходит из единого
		// outbox-воркера — медленный пир больше не задерживает отправку остальным
		// (head-of-line blocking), см. SendBacklogLimitBytes
		var writeThread = new Thread(WriteLoop)
		{
			IsBackground = true,
			Name = "VTMP-Write"
		};
		writeThread.Start();
	}

	// Только постановка в бэклог писателя — не блокируется на сокете. Что кадр
	// реально ушёл в сеть, Send не обещал и раньше (ядро буферизует запись).
	public void Send(byte kind, byte[] payload)
	{
		int frameLength = 1 + payload.Length;
		// копия кадра обязательна: payload остаётся во владении отправителя (outbox завершает
		// item сразу после Send), а кадр живёт в бэклоге до записи WriteLoop — SteamPeerConnection
		// копирует по той же причине; пул буферов не заводим: net48 без System.Buffers, а bespoke-пул
		// ради ~10 мелких кадров в секунду — оверинжиниринг
		byte[] frame = new byte[4 + frameLength];
		frame[0] = (byte)(frameLength >> 24);
		frame[1] = (byte)(frameLength >> 16);
		frame[2] = (byte)(frameLength >> 8);
		frame[3] = (byte)frameLength;
		frame[4] = kind;
		Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);
		lock (_sendSync)
		{
			if (_sendFailure != null)
			{
				throw _sendFailure;
			}
			if (Volatile.Read(ref _closed) == 1)
			{
				throw new InvalidOperationException("connection closed");
			}
			// бэклог полон — «буфер отправки транспорта полон, канал жив»: SnsSendLimitException
			// здесь общий для транспортов сигнал (очередь отправки ловит его ПО ИМЕНИ типа,
			// как и bulk-каналы) — кадр уйдёт в паркинг пира с паузой, соединение не рвётся.
			// Пустой бэклог принимает кадр любого размера — иначе крупнейший кадр
			// (чанк сейва до MaxFrameSize) не влез бы в лимит никогда
			if (_sendBacklog.Count > 0 && _sendBacklogBytes + frame.Length > SendBacklogLimitBytes)
			{
				throw new SnsSendLimitException($"tcp send backlog full (peer {_peerKey}): {_sendBacklogBytes}B queued");
			}
			_sendBacklog.Enqueue(frame);
			_sendBacklogBytes += frame.Length;
			Monitor.Pulse(_sendSync);
		}
	}

	public void Close()
	{
		if (Interlocked.Exchange(ref _closed, 1) == 1)
		{
			return;
		}
		try
		{
			_client.Close();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"TcpPeerConnection.Close failed: {exNet.Message}");
		}
		// разбудить писателя: он спит в Monitor.Wait и должен выйти по _closed
		// (кадр посреди Write вместо этого получит исключение от закрытого сокета)
		lock (_sendSync)
		{
			Monitor.PulseAll(_sendSync);
		}
	}

	// Единственный писатель сокета: кадры уходят строго по одному из головы бэклога,
	// фрейминг не перемешивается. Любой сбой записи фатален, таймаут (WriteTimeout) —
	// в том числе: по семантике SO_SNDTIMEO после сработавшего таймаута блокирующей
	// записи соединение остаётся в неопределённом состоянии — префикс кадра мог уже
	// уйти в сеть, и следующий кадр дописался бы «в середину» обрезанного, сдвинув
	// границы кадров у принимающего пира. Дроп кадра с продолжением записи в тот же
	// сокет недопустим — только разрыв (здесь сокета касается лишь этот цикл:
	// Send только ставит в очередь, outbox таймаута записи не встречает).
	// Фатальный сбой запоминается и рвёт соединение: следующие Send падают сразу,
	// а сессия узнаёт об отвале через закрытие читающей стороны.
	private void WriteLoop()
	{
		try
		{
			while (true)
			{
				byte[] frame;
				lock (_sendSync)
				{
					while (_sendBacklog.Count == 0)
					{
						if (Volatile.Read(ref _closed) == 1)
						{
							return;
						}
						Monitor.Wait(_sendSync);
					}
					frame = _sendBacklog.Dequeue();
					_sendBacklogBytes -= frame.Length;
				}
				// замер без аллокации: GetTimestamp — статический QPC-счётчик, объект Stopwatch
				// на каждый кадр не нужен; перевод в мс — тот же идиом, что HostPeerRegistry.MonotonicMs.
				// Исключения записи (включая таймаут WriteTimeout) уходят в общий фатальный
				// путь ниже — частично записанный кадр несовместим с продолжением, см. шапку метода
				long startedAt = Stopwatch.GetTimestamp();
				_stream.Write(frame, 0, frame.Length);
				_stream.Flush();
				long elapsedMs = (Stopwatch.GetTimestamp() - startedAt) * 1000 / Stopwatch.Frequency;
				if (elapsedMs > 50 && MpLog.Verbose)
				{
					MpLog.Dbg($"NET Send SLOW: {elapsedMs}ms, {frame.Length - 5}B, kind={frame[4]}, peer {_peerKey}");
				}
			}
		}
		catch (Exception ex)
		{
			// Причина сбоя — сама запись (нас ещё никто не закрывал): не дописанный кадр
			// и весь бэклог для верхнего уровня уже «отправлены» (Send вернулся, outbox
			// завершил items без ошибки), и этот лог — единственный след их потери,
			// поэтому Error, а не Dbg. Если сокет закрыт снаружи (DisconnectPeer/Stop или
			// обрыв раньше увидел читатель) — сбой записи лишь эхо уже названной причины,
			// достаточно Dbg.
			bool closedOutside = Volatile.Read(ref _closed) == 1;
			int droppedFrames;
			int droppedBytes;
			lock (_sendSync)
			{
				_sendFailure = ex;
				droppedFrames = _sendBacklog.Count;
				droppedBytes = _sendBacklogBytes;
				_sendBacklog.Clear();
				_sendBacklogBytes = 0;
			}
			if (closedOutside)
			{
				MpLog.Dbg($"WriteLoop (peer {_peerKey}) exception: {ex.Message}");
			}
			else
			{
				MpLog.Error($"WriteLoop (peer {_peerKey}): write failed: {ex.Message}; dropped frames: {droppedFrames} queued ({droppedBytes}B) + 1 writing");
			}
			// сокет может быть ещё жив для чтения — рвём целиком: читающий поток
			// выйдет, сессия закроет пир по месту (UnregisterPeerDelegates/LinkLost)
			Close();
		}
	}

	private void ReadLoop()
	{
		try
		{
			byte[] header = new byte[4];
			while (TryReadExact(header, 4))
			{
				int frameLength = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
				if (frameLength is < 1 or > MaxFrameSize)
				{
					// return, а не break: строка ниже цикла «connection closed by peer» описывает
					// обрыв ПИРА, а здесь причина уже названа выше — собственный отказ протокола
					MpLog.Error($"ReadLoop (peer {_peerKey}): invalid frame length {frameLength}, closing.");
					return;
				}
				if (_peerKey != 0 && frameLength - 1 > NetSession.InboundGuestFrameMaxBytes)
				{
					// Размер уже известен, payload ещё не выделен. Раньше кадр 9-32 МиБ
					// выделялся и только потом отбрасывался в DeliverFrame (и не тратил токены).
					MpLog.Info($"ReadLoop (peer {_peerKey}): guest payload {frameLength - 1}B > "
						+ $"{NetSession.InboundGuestFrameMaxBytes}B — closing before allocation");
					return;
				}
				// вид кадра читаем отдельно (header уже разобран, его первый байт свободен),
				// а payload — сразу в итоговый буфер: одна аллокация на кадр вместо двух
				// и без полноразмерного BlockCopy (для чанка сейва в MaxFrameSize это
				// минус пик 32 МБ и лишнее копирование всего кадра)
				if (!TryReadExact(header, 1))
				{
					break;
				}
				byte kind = header[0];
				int payloadLength = frameLength - 1;
				byte[] payload = new byte[payloadLength];
				if (!TryReadExact(payload, payload.Length))
				{
					break;
				}
				try
				{
					_onFrame(kind, payload);
				}
				catch (Exception ex)
				{
					MpLog.Error($"Frame handler failed (peer {_peerKey}): {ex.Message}");
				}
			}
			MpLog.Dbg($"ReadLoop (peer {_peerKey}): connection closed by peer.");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ReadLoop (peer {_peerKey}) exception: {ex.Message}");
		}
		finally
		{
			Close();
			try
			{
				_onClosed();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"TcpPeerConnection.ReadLoop: _onClosed failed: {exNet.Message}");
			}
		}
	}

	private bool TryReadExact(byte[] buffer, int count)
	{
		int read;
		for (int i = 0; i < count; i += read)
		{
			read = _stream.Read(buffer, i, count - i);
			if (read <= 0)
			{
				return false;
			}
		}
		return true;
	}
}

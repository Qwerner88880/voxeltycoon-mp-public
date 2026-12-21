using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Поиск игр в локальной сети: хост рассылает UDP-объявление, клиент слушает и держит список найденных сессий.
public class AutoDiscovery
{
	private class DiscoveryPacket
	{
		public string SessionId;

		public string PlayerName;

		public int TcpPort;
	}

	private const int DiscoveryPort = 25567;

	private const double PeerTimeoutSeconds = 8.0;

	// Потолок имени из пакета — как для PlayerName в чате (ChatLog): вход из сети может быть
	// сколь угодно длинным и с управляющими символами, а имя идёт в кнопки диалогов UI
	private const int MaxPlayerNameLength = 40;

	// VT205-27: LAN-флуд UDP-датаграммами не должен растить словарь находок и
	// раздувать UI: ограничиваем датаграмму, длину ключа SessionId и число пиров.
	private const int MaxDatagramBytes = 2048;

	private const int MaxSessionIdLength = 64;

	private const int MaxPeers = 256;

	public readonly string SessionId = Guid.NewGuid().ToString("N");

	public readonly int TcpPort;

	private readonly string _playerName;

	private readonly ConcurrentDictionary<string, PeerInfo> _peers = new();

	// Время последней вычистки устаревших записей из _peers; трогается только потоком ListenLoop
	private DateTime _lastPrunedUtc = DateTime.UtcNow;

	private UdpClient _udp;

	private volatile bool _running;

	private volatile bool _announce;

	// Поколение запуска (тот же урок, что у OpJournal writer'а и SaveSync.Pump): при
	// Stop→Start этого же экземпляра _running взводится заново, и спящий в Thread.Sleep
	// поток прошлого запуска продолжал бы работать параллельно с новой парой — двойные
	// объявления, второй приёмник. Поколение поднимает только Start и передаёт потокам
	// параметром (чтение в самом потоке ловило TOCTOU): старое навсегда в прошлом
	private int _loopGeneration;

	// Активный экземпляр держится в слоте AppDomain, а не в static-поле: сборка мода
	// грузится в процесс повторно (меню и мир — разные копии), static у каждой свой, и
	// экземпляр чужой копии (например, объявление хоста из копии мира) иначе никто не
	// останавливает — ModEntry.Deinitialize его не трогает, а per-copy static новой копии
	// не видит: осиротевший UDP-слушатель и пара потоков на каждый цикл меню↔мир.
	// В слоте лежит Action (тип BCL): экземпляр чужой копии сборки нельзя привести к
	// местному типу, но делегат BCL вызывается из любой копии
	private const string ActiveStopperSlot = "VTMP.AutoDiscoveryStopper";

	private Action _registeredStop;

	public AutoDiscovery(string playerName, int tcpPort)
	{
		_playerName = string.IsNullOrEmpty(playerName) ? "Player" : playerName;
		TcpPort = tcpPort;
	}

	public void Start(bool announce = true)
	{
		if (_running)
		{
			// повторный Start живого экземпляра раньше молча поднимал второй сокет
			// (старый оставался открытым) и вторую пару потоков
			return;
		}
		StopInstanceInSlot();
		_udp = new UdpClient();
		_udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, optionValue: true);
		_udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
		_udp.EnableBroadcast = true;
		// регистрируем только поднятым: при исключении в Bind выше слот пуст, _running
		// не взведён — повторный Start этого экземпляра не превратится в молчаливый no-op
		_running = true;
		_announce = announce;
		int loopGeneration = Interlocked.Increment(ref _loopGeneration);
		_registeredStop = new Action(Stop);
		SharedState.Set(ActiveStopperSlot, _registeredStop);
		var broadcastThread = new Thread(BroadcastLoop)
		{
			IsBackground = true,
			Name = "VTMP-Discover-Send"
		};
		broadcastThread.Start(loopGeneration);
		var listenThread = new Thread(ListenLoop)
		{
			IsBackground = true,
			Name = "VTMP-Discover-Recv"
		};
		listenThread.Start(loopGeneration);
	}

	public void Stop()
	{
		_running = false;
		// снимаем регистрацию, если в слоте ещё мы; чужую (уже заменённую) не трогаем
		if (_registeredStop != null && SharedState.Get<Action>(ActiveStopperSlot) == _registeredStop)
		{
			SharedState.Set(ActiveStopperSlot, null);
		}
		try
		{
			_udp?.Close();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"AutoDiscovery.Stop: _udp.Close failed: {exNet.Message}");
		}
	}

	// Погасить предыдущий активный экземпляр (возможно, из другой копии сборки).
	// Вызовы Start идут только из главного потока (меню/BeginHosting/EndHosting),
	// поэтому слот без блокировки: одновременных Start из двух копий не бывает
	private static void StopInstanceInSlot()
	{
		var previous = SharedState.Get<Action>(ActiveStopperSlot);
		if (previous == null)
		{
			return;
		}
		try
		{
			previous();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("AutoDiscovery.Start: stop previous instance", swallowed);
		}
	}

	public List<PeerInfo> GetPeers()
	{
		var cutoff = DateTime.UtcNow.AddSeconds(-PeerTimeoutSeconds);
		return _peers.Values.Where(p => p.LastSeenUtc >= cutoff)
			.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
	}

	// Устаревшие записи вычищаем в потоке-приёмнике, а не только фильтром в GetPeers: SessionId
	// у хоста новый на каждый цикл хостинга, и без вычистки _peers рос бы весь процесс. Записи
	// добавляет только ListenLoop, поэтому чистим по факту upsert'а, но не чаще раза в таймаут —
	// чтобы не перебирать словарь на каждый пакет (пакеты идут раз в 2 с от каждого хоста)
	private void PruneStalePeers(bool force = false)
	{
		var now = DateTime.UtcNow;
		if (!force && (now - _lastPrunedUtc).TotalSeconds < PeerTimeoutSeconds)
		{
			return;
		}
		_lastPrunedUtc = now;
		var cutoff = now.AddSeconds(-PeerTimeoutSeconds);
		foreach (var pair in _peers)
		{
			if (pair.Value.LastSeenUtc < cutoff)
			{
				_peers.TryRemove(pair.Key, out _);
			}
		}
	}

	private void BroadcastLoop(object state)
	{
		int myGeneration = (int)state;
		var endPoint = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
		var packet = new DiscoveryPacket
		{
			SessionId = SessionId,
			PlayerName = _playerName,
			TcpPort = TcpPort
		};
		byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(packet));
		while (_running && myGeneration == Volatile.Read(ref _loopGeneration))
		{
			if (_announce)
			{
				try
				{
					_udp.Send(bytes, bytes.Length, endPoint);
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"AutoDiscovery.BroadcastLoop: _udp.Send failed: {exNet.Message}");
				}
			}
			Thread.Sleep(2000);
		}
	}

	private void ListenLoop(object state)
	{
		int myGeneration = (int)state;
		var remoteEP = new IPEndPoint(IPAddress.Any, 0);
		// Transient-сбои UDP (WSAECONNRESET от ICMP port-unreachable после Send,
		// WSAENETRESET при смене интерфейса/VPN/sleep-resume) не должны убивать
		// слушателя навсегда: раньше любой исключение делал break при живом _running,
		// UI продолжал «поиск игр» с мёртвым слушателем. Выходим только по остановке;
		// между ретраями маленькая пауза, чтобы не крутиться вплотную при стойкой ошибке.
		int consecutiveFailures = 0;
		while (_running && myGeneration == Volatile.Read(ref _loopGeneration))
		{
			byte[] bytes;
			try
			{
				bytes = _udp.Receive(ref remoteEP);
				consecutiveFailures = 0;
			}
			catch (ObjectDisposedException)
			{
				// сокет закрыт Stop()'ом — штатный выход
				break;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("AutoDiscovery.ListenLoop: _udp.Receive", swallowed);
				if (!_running)
				{
					break;
				}
				consecutiveFailures++;
				Thread.Sleep(Math.Min(consecutiveFailures, 10) * 100);
				continue;
			}
			if (bytes.Length > MaxDatagramBytes)
			{
				continue;
			}
			DiscoveryPacket packet;
			try
			{
				packet = JsonConvert.DeserializeObject<DiscoveryPacket>(Encoding.UTF8.GetString(bytes));
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("AutoDiscovery.ListenLoop: JsonConvert.DeserializeObject", swallowed);
				continue;
			}
			if (packet != null && packet.SessionId != null && packet.SessionId.Length <= MaxSessionIdLength
				&& !(packet.SessionId == SessionId))
			{
				if (packet.TcpPort is < 1 or > 65535)
				{
					// мусорный или чужой пакет: с портом вне диапазона вход всё равно не состоялся
					// бы (TcpClient.BeginConnect бросает ArgumentOutOfRangeException) — молча
					// пропускаем, как и собственные эхо-объявления выше
					continue;
				}
				var displayName = MpUi.Sanitize(packet.PlayerName, MaxPlayerNameLength);
				if (!_peers.ContainsKey(packet.SessionId) && _peers.Count >= MaxPeers)
				{
					PruneStalePeers(force: true);
					if (_peers.Count >= MaxPeers)
					{
						continue;
					}
				}
				_peers[packet.SessionId] = new PeerInfo
				{
					SessionId = packet.SessionId,
					DisplayName = string.IsNullOrEmpty(displayName)
						? remoteEP.Address.ToString()
						: displayName,
					Address = remoteEP.Address.ToString(),
					TcpPort = packet.TcpPort,
					LastSeenUtc = DateTime.UtcNow
				};
				PruneStalePeers();
			}
		}
	}
}

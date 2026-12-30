using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Курсоры и камеры других игроков: отправка своих, приём и сглаживание чужих.
public class CursorSync
{
		private sealed class RemoteCursor
		{
			// чей это курсор (0 = хост): чистка «призраков» в NoteConfirmedAttempt
			// идёт по игроку, а не по имени в ключе
			public int PlayerId;

			private readonly RemoteCursorOverlay _overlay;

		private ushort _lastSeq;

		private bool _hasSeq;

		private float _lastEnqueueTime;

		private Vector3 _basePos;

		private float _vx;

		private float _vz;

		private float _baseAt;

		private Vector3 _lastShown;

		private bool _hasShown;

		public bool IsNull => _overlay == null;

		public RemoteCursor(string playerName)
		{
			_lastEnqueueTime = -999f;
			var overlayObject = new GameObject($"VTMP_RemoteCursorOverlay_{playerName}");
			_overlay = overlayObject.AddComponent<RemoteCursorOverlay>();
			_overlay.PlayerName = playerName;
		}

		/// <summary>Новый отсчёт позиции + скорость. Дальше курсор едет по скорости (до MaxExtrapolation)
		/// и мягко подтягивается к новому отсчёту — без часов отправителя и без буфера.</summary>
		public void Enqueue(ushort seq, bool hasSeq, Vector3 position, float vx, float vz)
		{
			_overlay.PlayerId = PlayerId;
			if (hasSeq && _hasSeq && !CursorPacket.IsNewer(seq, _lastSeq))
			{
				return;
			}
			if (hasSeq)
			{
				_lastSeq = seq;
				_hasSeq = true;
			}
			float now = Time.unscaledTime;
			if (!_hasShown || Vector3.Distance(_lastShown, position) > 30f)
			{
				_lastShown = position;
				_hasShown = true;
			}
			_basePos = position;
			_vx = vx;
			_vz = vz;
			_baseAt = now;
			_lastEnqueueTime = now;
		}

		public void Tick(float freezeSeconds, float hideSeconds)
		{
			float now = Time.unscaledTime;
			float silentSeconds = now - _lastEnqueueTime;
			if (silentSeconds > hideSeconds)
			{
				_overlay.SetHidden();
				return;
			}
			if (silentSeconds > freezeSeconds)
			{
				_overlay.SetState(_lastShown, lost: true);
				return;
			}
			float age = Mathf.Min(now - _baseAt, MaxExtrapolationSeconds);
			var target = new Vector3(_basePos.x + _vx * age, _basePos.y, _basePos.z + _vz * age);
			float blend = 1f - Mathf.Exp(-Mathf.Min(Time.unscaledDeltaTime, 0.1f) * SmoothingRate);
			_lastShown = Vector3.Lerp(_lastShown, target, blend);
			_overlay.SetState(_lastShown, lost: false);
		}

		public bool IsSilentFor(float seconds)
		{
			return Time.unscaledTime - _lastEnqueueTime > seconds;
		}

		public void Hide()
		{
			_overlay?.SetHidden();
		}

		public void Destroy()
		{
			if (_overlay != null)
			{
				UnityEngine.Object.Destroy(_overlay.gameObject);
			}
		}
	}

	// Адаптивная частота отправки: медленное движение — 5 Гц, быстрое (≥3 клеток от прошлой
	// отправленной) — до 15 Гц; в покое — один «жив» раз в 4 с (приёмник прячет курсор после
	// StaleHideSeconds=6 с тишины). При остановке уходит один пакет с нулевой скоростью сразу.
	private const float MovingSendInterval = 0.2f;

	private const float FastSendInterval = 0.066f;

	private const float FastMoveVoxels = 3f;

	private const float IdleSendInterval = 4f;

	// Приёмник экстраполирует по скорости не дольше этого, дальше стоит на месте
	private const float MaxExtrapolationSeconds = 0.3f;

	// Скорость сходимости показываемой точки к целевой (1/с): ~70 мс запаздывания
	private const float SmoothingRate = 14f;

	// Игрок, у которого камера далеко от курсора, получает его не чаще раза в это время
	private const float FarSendInterval = 1.5f;

	// слот троттлинга far-релея (пир×источник), не обновлявшийся так долго, выметается:
	// получатель ушёл или курсор давно не «далеко»; свежие слоты не трогаем
	private const float RelaySlotTtlSeconds = 60f;

	// минимальный интервал релея пакетов одного источника: честный отправитель шлёт курсор
	// не чаще 20/с (FastSendInterval=15 Гц, стоп-пакет — через 0.05с после последнего),
	// окно чуть ниже не задевает честный трафик. Без pacing'а misconduct-клиент (очередь
	// до 2048 пакетов, дренаж 256/кадр) усиливался бы хостом всем пирам, а far-троттлинг
	// обходится курсором «ближе камеры» получателей. Пропущенный пакет безвреден:
	// следующий несёт свежий seq/позицию, Enqueue принимает его поверх старого.
	private const float RelaySourceMinInterval = 0.04f;

	// порог тишины должен быть длиннее «жив» в покое (IdleSendInterval = 4 с) с запасом на потерю пакета,
	// иначе у стоящего игрока каждые 4 с мигало «(нет связи)»
	private const float StaleFreezeSeconds = 7f;

	private const float StaleHideSeconds = 15f;

	private const float SilentRemoveSeconds = 60f;

	// камера — отдельный от курсора канал: курсор = точка наведения,
	// камера = «область игрока», её и использует переход «к игроку». Шлётся редко —
	// это не следящий индикатор, а данные для прыжка камеры
	private const float CameraSendInterval = 1f;

	private const float CameraStaleSeconds = 12f;

	private static readonly Dictionary<int, float> _lastCameraAtByPlayerId = new();

	private static readonly Dictionary<int, Vector3> _lastCameraByPlayerId = new();

	// зум камеры игрока (прото 30): радиус интерес-зоны от масштаба
	private static readonly Dictionary<int, float> _lastCameraDistanceByPlayerId = new();

	private float _lastCameraSendTime = -999f;

	private const float CameraKeepaliveSeconds = 4f;

	private float _lastCameraKeepaliveAt = -999f;

	private Vector3? _lastCameraTarget;

	private float _lastCameraDistanceSent;

	private float _lastSendTime;

	private Xyz? _lastSentPos;

	private int _sendSeq;

	private bool _movingSent;

	private readonly Dictionary<long, float> _lastRelayAt = new();

	// последний релей источника (playerId): pacing до far-троттлинга, см. RelaySourceMinInterval
	private readonly Dictionary<int, float> _lastSourceRelayAt = new();

	private bool _loggedShowCursorsOff;

	private readonly Dictionary<string, RemoteCursor> _remote = new();

	private static readonly Dictionary<int, Vector3> _lastByPlayerId = new();

	private readonly Dictionary<int, string> _confirmedAttempt = new();

	private readonly Dictionary<int, string> _attemptByPeer = new();

	public void Update(NetSession net)
	{
		SendMine(net);
		SendMyCamera(net);
		TickRemote();
	}

	private void SendMyCamera(NetSession net)
	{
		if (net == null || !net.IsActive || Time.unscaledTime - _lastCameraSendTime < CameraSendInterval)
		{
			return;
		}
		// камера нужна для прыжка «к игроку» и радиуса интерес-зоны: слать её имеет смысл при
		// реальном сдвиге или зуме, иначе раз в CameraKeepaliveSeconds (4 с) — чтобы данные
		// у приёмника не успели устареть по CameraStaleSeconds (12 с)
		bool cameraKeepaliveDue = Time.unscaledTime - _lastCameraKeepaliveAt >= CameraKeepaliveSeconds;
		try
		{
			var cameraView = GameCameraView.Current;
			if (cameraView == null)
			{
				return;
			}
			var target = cameraView.Target;
			bool cameraMoved = !_lastCameraTarget.HasValue
				|| Vector3.Distance(_lastCameraTarget.Value, target) >= 0.75f
				|| Mathf.Abs(_lastCameraDistanceSent - cameraView.Distance) >= 1f;
			if (!cameraMoved && !cameraKeepaliveDue)
			{
				return;
			}
			_lastCameraTarget = target;
			_lastCameraDistanceSent = cameraView.Distance;
			_lastCameraKeepaliveAt = Time.unscaledTime;
			_lastCameraSendTime = Time.unscaledTime;
			// без JoinAttemptId приёмник (HandleRemoteCamera -> IsFromConfirmedAttempt)
			// отбрасывал КАЖДОЕ входящее сообщение — камера не работала вообще ни у кого
			// после подтверждения входа. Без ActorPlayerId камера хоста (никто её не
			// проставляет за него, в отличие от клиентской — ту хост назначает сам при приёме)
			// всегда отбрасывалась по ActorPlayerId==0 в HandleRemoteCamera.
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.CameraPosition,
				ActionX = target.x,
				ActionY = target.y,
				ActionZ = target.z,
				// зум камеры (5..400): хост масштабирует радиус интерес-зоны позиций
				CameraDistance = cameraView.Distance,
				ActorPlayerId = MultiplayerState.MyPlayerId,
				JoinAttemptId = MultiplayerState.JoinAttemptId
			});
			if (net.IsHost)
			{
				net.Broadcast(json);
			}
			else
			{
				net.SendToHost(json);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CursorSync.SendMyCamera: {ex.Message}");
		}
	}

	public void HandleRemoteCamera(NetMessage msg)
	{
		// ActorPlayerId==0 = PlayerRegistry.HostPlayerId (сам хост), НЕ «не задано» — камера
		// хоста поэтому обязана проходить. IsFromConfirmedAttempt(0, ...) трактует id 0 как
		// подтверждённого хоста на клиенте (на хосте 0 — незарегистрированный пир, отбрасывается),
		// так что отдельного случая «не хост, но 0» тут не бывает —
		// единственный отправитель (SendMyCamera) всегда проставляет свой настоящий id.
		if (msg == null || !IsFromConfirmedAttempt(msg.ActorPlayerId, msg.JoinAttemptId))
		{
			return;
		}
		if (float.IsNaN(msg.ActionX)
			|| float.IsInfinity(msg.ActionX)
			|| float.IsNaN(msg.ActionY)
			|| float.IsInfinity(msg.ActionY)
			|| float.IsNaN(msg.ActionZ)
			|| float.IsInfinity(msg.ActionZ)
			|| Math.Abs(msg.ActionX) > 1000000f
			|| Math.Abs(msg.ActionY) > 1000000f
			|| Math.Abs(msg.ActionZ) > 1000000f)
		{
			return;
		}
		lock (_lastCameraByPlayerId)
		{
			_lastCameraByPlayerId[msg.ActorPlayerId] = new Vector3(msg.ActionX, msg.ActionY, msg.ActionZ);
			_lastCameraAtByPlayerId[msg.ActorPlayerId] = Time.unscaledTime;
			if (msg.CameraDistance > 0f && !float.IsNaN(msg.CameraDistance) && !float.IsInfinity(msg.CameraDistance))
			{
				_lastCameraDistanceByPlayerId[msg.ActorPlayerId] = Mathf.Clamp(msg.CameraDistance, 5f, 400f);
			}
			else
			{
				_lastCameraDistanceByPlayerId.Remove(msg.ActorPlayerId);
			}
		}
	}

	/// <summary>«Область камеры» игрока — для перехода «к игроку», не для следящего маркера.
	/// false, если данных нет или они старше CameraStaleSeconds (локальное монотонное время).</summary>
	public static bool TryGetPlayerCameraPosition(int playerId, out Vector3 position)
	{
		return TryGetPlayerCameraPosition(playerId, out position, out _);
	}

	/// <summary>С возрастом позиции: карта приглушает точку старше 9с,
	/// скрывает старше 12с (CameraStaleSeconds) — раньше «замершая» точка выглядела как игрок стоит на месте.</summary>
	public static bool TryGetPlayerCameraPosition(int playerId, out Vector3 position, out float ageSeconds)
	{
		return TryGetPlayerCameraPosition(playerId, out position, out ageSeconds, out _);
	}

	/// <summary>С дистанцией камеры (0 = источник не прислал): хост масштабирует
	/// радиус интерес-зоны от зума игрока (прото 30).</summary>
	public static bool TryGetPlayerCameraPosition(int playerId, out Vector3 position, out float ageSeconds, out float cameraDistance)
	{
		lock (_lastCameraByPlayerId)
		{
			if (_lastCameraByPlayerId.TryGetValue(playerId, out position) && _lastCameraAtByPlayerId.TryGetValue(playerId, out var at))
			{
				ageSeconds = Time.unscaledTime - at;
				cameraDistance = _lastCameraDistanceByPlayerId.TryGetValue(playerId, out var dist) ? dist : 0f;
				if (ageSeconds <= CameraStaleSeconds)
				{
					return true;
				}
				position = default;
				ageSeconds = 0f;
				cameraDistance = 0f;
				return false;
			}
		}
		position = default;
		ageSeconds = 0f;
		cameraDistance = 0f;
		return false;
	}

	// Имя отправителя в пакет не входит: приёмник берёт его из PlayerRegistry по id
	private void SendMine(NetSession net)
	{
		if (net == null || !net.IsActive)
		{
			return;
		}
		Xyz? lastSentPos;
		try
		{
			lastSentPos = VoxelRaycaster.TryGetVoxelPosition(Input.mousePosition);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("CursorSync.SendMine: VoxelRaycaster.TryGetVoxelPosition", swallowed);
			lastSentPos = null;
		}
		if (!lastSentPos.HasValue)
		{
			if (!_lastSentPos.HasValue)
			{
				return;
			}
			lastSentPos = _lastSentPos;
		}
		var position = lastSentPos.Value;
		float now = Time.unscaledTime;
		float since = now - _lastSendTime;
		bool changed = !_lastSentPos.HasValue
			|| position.X != _lastSentPos.Value.X
			|| position.Y != _lastSentPos.Value.Y
			|| position.Z != _lastSentPos.Value.Z;
		bool send;
		float vx = 0f;
		float vz = 0f;
		if (changed)
		{
			float moved = _lastSentPos.HasValue
				? Mathf.Abs(position.X - _lastSentPos.Value.X) + Mathf.Abs(position.Z - _lastSentPos.Value.Z)
				: 0f;
			float interval = moved >= FastMoveVoxels ? FastSendInterval : MovingSendInterval;
			send = since >= interval;
			if (send && _lastSentPos.HasValue && since > 0f && since < 1f)
			{
				vx = (position.X - _lastSentPos.Value.X) / since;
				vz = (position.Z - _lastSentPos.Value.Z) / since;
			}
		}
		else if (_movingSent)
		{
			// остановились: сразу пакет с нулевой скоростью, иначе приёмник довёл бы
			// курсор по инерции мимо точки остановки
			send = since >= 0.05f;
		}
		else
		{
			send = since >= IdleSendInterval;
		}
		if (!send)
		{
			return;
		}
		_lastSendTime = now;
		_lastSentPos = position;
		_movingSent = vx != 0f || vz != 0f;
		_sendSeq++;
		byte[] packet = CursorPacket.Pack(MultiplayerState.MyPlayerId, (ushort)_sendSeq, position.X, position.Y, position.Z, vx, vz);
		if (packet == null)
		{
			return;
		}
		if (net.IsHost)
		{
			var cursor = new Vector3(position.X + 0.5f, position.Y + 1f, position.Z + 0.5f);
			RelayCursor(net, packet, MultiplayerState.MyPlayerId, -1, cursor);
		}
		else
		{
			net.SendCursorToHost(packet);
		}
	}

	/// <summary>Хост: разослать пакет курсора клиентам, кроме отправителя. Интерес по камере:
	/// если камера получателя далеко от курсора, пакеты идут не чаще FarSendInterval.</summary>
	private void RelayCursor(NetSession net, byte[] packet, int sourcePlayerId, int excludePeerKey, Vector3 cursor)
	{
		float now = Time.unscaledTime;
		// pacing по источнику: ограничивает усиление флуда ДО разбора пиров — far-троттлинг
		// режет только «далёким» получателям и не работает без данных об их камерах.
		// Локальный ApplyCursor на хосте не гейтится — свой экран хоста видит полный поток
		if (_lastSourceRelayAt.TryGetValue(sourcePlayerId, out float lastSourceAt)
			&& now - lastSourceAt < RelaySourceMinInterval)
		{
			return;
		}
		_lastSourceRelayAt[sourcePlayerId] = now;
		foreach (var peer in NetSession.PeerObjects)
		{
			int peerKey = peer.Key;
			if (peerKey == excludePeerKey)
			{
				continue;
			}
			// состояние сессии — только допущенному соединению (после Hello)
			if (!NetSession.AcceptsSessionState(peerKey))
			{
				continue;
			}
			int targetPlayerId = OperationStreams.PlayerIdOf(peerKey);
			if (targetPlayerId == sourcePlayerId)
			{
				continue;
			}
			if (IsFarFromCamera(targetPlayerId, cursor))
			{
				long slot = ((long)peerKey << 32) | (uint)sourcePlayerId;
				if (_lastRelayAt.TryGetValue(slot, out float lastAt) && now - lastAt < FarSendInterval)
				{
					continue;
				}
				_lastRelayAt[slot] = now;
				// peerKey монотонен и не переиспользуется: записи троттлинга ушедших
				// пиров сами не вытесняются. Копия ключей на каждый far-relay аллоцировала
				// список в горячем пути — вместо сверки с PeerObjects выметаем слоты
				// по протухшей метке в значении: получатель ушёл или курсор давно
				// не «далеко». Для троттлинга это неотличимо — слот старше FarSendInterval
				// и так пропускает следующий пакет без задержки
				if (_lastRelayAt.Count > 64)
				{
					List<long> staleSlots = null;
					foreach (var pair in _lastRelayAt)
					{
						if (now - pair.Value > RelaySlotTtlSeconds)
						{
							staleSlots ??= new List<long>();
							staleSlots.Add(pair.Key);
						}
					}
					if (staleSlots != null)
					{
						foreach (long staleSlot in staleSlots)
						{
							_lastRelayAt.Remove(staleSlot);
						}
					}
				}
			}
			net.SendCursorToPeer(peerKey, packet);
		}
	}

	private static bool IsFarFromCamera(int playerId, Vector3 cursor)
	{
		if (!TryGetPlayerCameraPosition(playerId, out var camera, out _, out float distance))
		{
			return false;
		}
		float radius = 60f + (distance > 0f ? distance : 100f) * 1.5f;
		float dx = cursor.x - camera.x;
		float dz = cursor.z - camera.z;
		return dx * dx + dz * dz > radius * radius;
	}

	/// <summary>Бинарный пакет курсора (kind 7). Хост: id/имя/попытка берутся по транспорту, пакет
	/// ретранслируется другим клиентам; клиент: id в пакете проставил хост.</summary>
	public void HandleBinary(NetSession net, int senderPeerKey, byte[] payload)
	{
		if (net == null || !CursorPacket.TryUnpack(payload, out var data))
		{
			return;
		}
		bool isHost = net.IsHost;
		int playerId = data.PlayerId;
		string attempt;
		if (isHost)
		{
			playerId = OperationStreams.PlayerIdOf(senderPeerKey);
			if (playerId == 0)
			{
				return;
			}
			attempt = AttemptOfPeer(senderPeerKey);
			if (!IsFromConfirmedAttempt(playerId, attempt))
			{
				return;
			}
		}
		else
		{
			lock (_confirmedAttempt)
			{
				_confirmedAttempt.TryGetValue(playerId, out attempt);
			}
		}
		// имя из реестра, не из пакета: NameOf непуста по контракту (пустой ростер →
		// локализованный фолбэк «Игрок {id}»/«Хост»), отдельной проверки не требуется
		string name = PlayerRegistry.NameOf(playerId);
		var position = new Vector3(data.X + 0.5f, data.Y + 1f, data.Z + 0.5f);
		ApplyCursor(name, attempt, playerId, data.Seq, true, position, data.Vx, data.Vz);
		if (isHost)
		{
			byte[] relayed = CursorPacket.Pack(playerId, data.Seq, data.X, data.Y, data.Z, data.Vx, data.Vz);
			RelayCursor(net, relayed, playerId, senderPeerKey, position);
		}
	}

	private void ApplyCursor(string name, string attempt, int playerId, ushort seq, bool hasSeq, Vector3 position, float vx, float vz)
	{
		string cursorKey = $"name:{name}|{attempt}";
		if (!_remote.TryGetValue(cursorKey, out var cursor) || cursor == null || cursor.IsNull)
		{
			cursor = new RemoteCursor(name);
			_remote[cursorKey] = cursor;
		}
		cursor.PlayerId = playerId;
		cursor.Enqueue(seq, hasSeq, position, vx, vz);
		if (playerId == 0)
		{
			return;
		}
		lock (_lastByPlayerId)
		{
			_lastByPlayerId[playerId] = position;
		}
	}

	public static bool TryGetPlayerPosition(int playerId, out Vector3 position)
	{
		lock (_lastByPlayerId)
		{
			return _lastByPlayerId.TryGetValue(playerId, out position);
		}
	}

	public static void ForgetPositions()
	{
		lock (_lastByPlayerId)
		{
			_lastByPlayerId.Clear();
		}
		lock (_lastCameraByPlayerId)
		{
			_lastCameraByPlayerId.Clear();
			_lastCameraAtByPlayerId.Clear();
			_lastCameraDistanceByPlayerId.Clear();
		}
	}

	public void NoteConfirmedAttempt(int playerId, string attempt)
	{
		if (playerId == 0 || string.IsNullOrEmpty(attempt))
		{
			return;
		}
		lock (_confirmedAttempt)
		{
			_confirmedAttempt[playerId] = attempt;
		}
		// пакеты этого игрока до подтверждения падали в ключ с пустой попыткой
		// («name:X|»), после подтверждения пойдут под настоящим ключом — призрак
		// под старым иначе замирал бы с меткой lost до SilentRemoveSeconds и
		// дублировал живой курсор
		string liveKey = $"name:{PlayerRegistry.NameOf(playerId)}|{attempt}";
		List<string> deadCursorKeys = null;
		foreach (var pair in _remote)
		{
			if (pair.Value != null && pair.Value.PlayerId == playerId && pair.Key != liveKey)
			{
				deadCursorKeys ??= new List<string>();
				deadCursorKeys.Add(pair.Key);
			}
		}
		if (deadCursorKeys != null)
		{
			foreach (string deadKey in deadCursorKeys)
			{
				_remote[deadKey]?.Destroy();
				_remote.Remove(deadKey);
			}
		}
	}

	public void NotePeerAttempt(int peerKey, string attempt)
	{
		if (peerKey == 0 || string.IsNullOrEmpty(attempt))
		{
			return;
		}
		lock (_attemptByPeer)
		{
			_attemptByPeer[peerKey] = attempt;
			// чистим только отключённые пиры: раньше срезались произвольные ключи словаря,
			// включая играющих — их курсоры снова отбрасывались бы хостом
			if (_attemptByPeer.Count > 64)
			{
				var peerKeys = new List<int>(_attemptByPeer.Keys);
				foreach (int key in peerKeys)
				{
					if (key != peerKey && !NetSession.PeerObjects.ContainsKey(key))
					{
						_attemptByPeer.Remove(key);
					}
				}
			}
		}
	}

	public string AttemptOfPeer(int peerKey)
	{
		lock (_attemptByPeer)
		{
			return _attemptByPeer.TryGetValue(peerKey, out string attemptId) ? attemptId : null;
		}
	}

	public Dictionary<int, string> ConfirmedAttemptsSnapshot()
	{
		lock (_confirmedAttempt)
		{
			return new Dictionary<int, string>(_confirmedAttempt);
		}
	}

	public bool IsFromConfirmedAttempt(int playerId, string attempt)
	{
		if (playerId == 0)
		{
			// id 0 = HostPlayerId, но легитимность зависит от роли приёмника:
			// КЛИЕНТ получает 0 только от самого хоста (клиенты к нему не подключаются,
			// релеи хост штампует реальными id) — камера/курсор хоста обязаны проходить
			// (см. HandleRemoteCamera); ХОСТ получает 0 только от незарегистрированного
			// пира (PlayerIdOf == 0 до внесения в реестр) — раньше принимали безусловно,
			// и курсор/камера постороннего применялись на хосте и ретранслировались всем
			// как данные ХОСТА. Бинарный путь (HandleBinary) отклоняет ровно так же.
			return SessionController.Role == SessionRole.Client;
		}
		lock (_confirmedAttempt)
		{
			if (!_confirmedAttempt.TryGetValue(playerId, out var confirmedAttempt))
			{
				return true;
			}
			return string.Equals(confirmedAttempt, attempt, StringComparison.Ordinal);
		}
	}

	public void RemovePlayer(int playerId, string attempt = null)
	{
		if (playerId == 0)
		{
			return;
		}
		lock (_confirmedAttempt)
		{
			_confirmedAttempt.Remove(playerId);
		}
		// оверлеи чистим по игроку, как призраков в NoteConfirmedAttempt: PlayerId каждому
		// курсору проставляется в ApplyCursor и всегда свежий. Матч по суффиксу ключа с
		// попыткой оставлял оверлей при attempt==null (запись попытки не состоялась или
		// потерялась) — курсор ушедшего замирал с меткой «нет связи» и доживал до
		// чистки молчунов (SilentRemoveSeconds). Параметр attempt для сопоставления
		// избыточен, в сигнатуре оставлен ради вызывающих.
		List<string> removedCursorIds = null;
		foreach (var pair in _remote)
		{
			if (pair.Value != null && pair.Value.PlayerId == playerId)
			{
				removedCursorIds ??= new List<string>();
				removedCursorIds.Add(pair.Key);
			}
		}
		if (removedCursorIds != null)
		{
			foreach (string cursorId in removedCursorIds)
			{
				_remote[cursorId]?.Destroy();
				_remote.Remove(cursorId);
			}
		}
		lock (_lastByPlayerId)
		{
			_lastByPlayerId.Remove(playerId);
		}
		lock (_lastCameraByPlayerId)
		{
			_lastCameraByPlayerId.Remove(playerId);
			_lastCameraAtByPlayerId.Remove(playerId);
			_lastCameraDistanceByPlayerId.Remove(playerId);
		}
	}

	private void TickRemote()
	{
		if (_remote.Count == 0)
		{
			return;
		}
		bool showCursors = MpSettings.Data.ShowCursors;
		if (!showCursors && !_loggedShowCursorsOff)
		{
			_loggedShowCursorsOff = true;
			MpLog.Info("CURSOR: remote скрыты — настройка ShowCursors=false (галка в настройках мода)");
		}
		// sweep молчунов идёт и при ShowCursors=false: ранний return до чистки
		// копил оверлеи ушедших игроков в _remote до конца сессии
		List<string> staleCursorIds = null;
		foreach (var cursorEntry in _remote)
		{
			if (showCursors)
			{
				cursorEntry.Value.Tick(StaleFreezeSeconds, StaleHideSeconds);
			}
			else
			{
				cursorEntry.Value.Hide();
			}
			if (cursorEntry.Value.IsSilentFor(SilentRemoveSeconds))
			{
				staleCursorIds ??= new List<string>();
				staleCursorIds.Add(cursorEntry.Key);
			}
		}
		if (staleCursorIds == null)
		{
			return;
		}
		foreach (string cursorId in staleCursorIds)
		{
			_remote[cursorId]?.Destroy();
			_remote.Remove(cursorId);
		}
	}

	/// <summary>Снос всех оверлеев чужих курсоров при завершении сессии без смены сцены
	/// (EndHosting оставляет хоста в том же мире): после перехода в Solo кадровый насос
	/// не доходит до TickRemote, и замершие курсоры рисовали бы в одиночной игре бессрочно.
	/// Пути со сменой сцены (LeaveSession/HandleHostDisconnected) чистятся выгрузкой сцены.</summary>
	public void ClearRemoteCursors()
	{
		foreach (var pair in _remote)
		{
			pair.Value?.Destroy();
		}
		_remote.Clear();
	}

	public void Dispose()
	{
		ClearRemoteCursors();
	}

	// Пакеты курсоров (kind 7) из сетевого потока — в основном потоке игры
	internal void DrainPackets()
	{
		int budget = 256;
		while (budget-- > 0 && NetSession.CursorBinInbox.TryDequeue(out var item))
		{
			try
			{
				HandleBinary(ModEntry.Net, item.Key, item.Value);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ModEntry.DrainCursorPackets", swallowed);
			}
		}
	}

	internal void AppendPlayerAttempts(NetMessage roster)
	{
		var attempts = ConfirmedAttemptsSnapshot();
		int[] playerIds = roster.PlayerIds;
		roster.PlayerAttempts = new string[playerIds?.Length ?? 0];
		for (int i = 0; i < roster.PlayerAttempts.Length; i++)
		{
			int playerId = playerIds[i];
			roster.PlayerAttempts[i] = (playerId != 0 && attempts.TryGetValue(playerId, out var attemptId)) ? attemptId : null;
		}
	}
}

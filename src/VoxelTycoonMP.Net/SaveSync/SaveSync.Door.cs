using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Ожидание входа: хост держит гостя у двери (ответ хоста, очередь) и сообщает ему, что происходит;
// гость показывает это и не считает хост зависшим.
public partial class SaveSync
{
	private readonly JoinDoor _door = new();

	private double _nextDoorTickAt;

	// ---------------------------------------------------------------- хост

	// Поток pump: главный поток на время сохранения мира стоит, а гость в это время ждёт известий
	private void SendDueJoinStatuses()
	{
		var due = _door.DueStatuses();
		if (due == null)
		{
			return;
		}
		foreach (var status in due)
		{
			NetSession.SendToPeerKey(status.Key, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.JoinStatus,
				Reason = status.Value,
				BuildId = MpLog.BuildId,
				GameVersion = ModCompatibility.GameVersion()
			}));
		}
	}

	internal bool IsWaitingAtDoor(int peerKey)
	{
		return _door.IsWaiting(peerKey);
	}

	internal bool IsWaitingAtDoor(ulong steamId)
	{
		return _door.WaitingBySteamId(steamId) != null;
	}

	internal void ForgetJoiner(int peerKey)
	{
		_door.Forget(peerKey);
		if (peerKey != 0 && peerKey == _joiningPeerKey)
		{
			ForgetHostBlocks();
		}
	}

	/// <summary>Хост нажал «Отклонить»: ждущему гостю — отказ сразу.</summary>
	internal void DeclineJoinRequest(ulong steamId)
	{
		_door.NoteDeclined(steamId);
		var guest = _door.WaitingBySteamId(steamId);
		if (guest != null)
		{
			RefuseWaiting(guest, "host_declined");
		}
	}

	private void RefuseWaiting(JoinDoor.Guest guest, string reason)
	{
		_door.Forget(guest.PeerKey);
		MpLog.Info($"JOIN-DOOR: peer {guest.PeerKey} ('{guest.PlayerName ?? "?"}') — отказ: {reason}");
		NetSession.SendAdmissionDeniedAndDisconnect(guest.PeerKey, reason);
	}

	// Незнакомый игрок ждёт у двери, а хост видит запрос «разрешить?»: после «Разрешить» гость
	// входит сам. Отказ с просьбой зайти ещё раз сбивал с толку — в первых логах живых игроков
	// так закончились 12 входов из 41
	private void AskHostOrRefuse(int peerKey, string playerName, NetMessage hello, string reason)
	{
		ulong steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		bool unknownPlayer = reason == "whitelist_denied" && steamId != 0;
		if (!unknownPlayer || _door.RecentlyDeclined(steamId))
		{
			string refusal = unknownPlayer ? "host_declined" : reason;
			MpLog.Info($"WHITELIST-DENIED: peer {peerKey} ('{playerName ?? "?"}'): {refusal}");
			_door.Forget(peerKey);
			NetSession.SendAdmissionDeniedAndDisconnect(peerKey, refusal);
			return;
		}
		if (HoldAtDoor(peerKey, playerName, hello, JoinPhase.WaitingHost, reason))
		{
			string watermark = hello?.ReleaseWatermark;
			MultiplayerState.RunOnMainThread(() => JoinRequests.ShowJoinRequest(steamId, playerName, watermark));
		}
	}

	// true — гость ждёт у двери; false — ждать негде, гостю уже отказано
	private bool HoldAtDoor(int peerKey, string playerName, NetMessage hello, string phase, string refusal)
	{
		ulong steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		bool known = _door.PhaseOf(peerKey) == phase;
		if (!_door.Hold(peerKey, steamId, hello, phase, out int replaced))
		{
			MpLog.Info($"JOIN-DOOR: peer {peerKey} ('{playerName ?? "?"}') — ждущих уже {JoinDoor.MaxWaiting}, отказ");
			NetSession.SendAdmissionDeniedAndDisconnect(peerKey, refusal);
			return false;
		}
		if (replaced != 0)
		{
			NetSession.DisconnectPeer(replaced, "same player is waiting on a new connection");
		}
		if (!known)
		{
			MpLog.Info($"JOIN-DOOR: peer {peerKey} ('{playerName ?? "?"}') ждёт: {phase}");
		}
		return true;
	}

	// С этой минуты и до оффера гость получает «готовлю мир»: сохранение большого мира занимает
	// десятки секунд, а гость считал хост зависшим через 20
	private void NotePreparing(int peerKey, NetMessage hello)
	{
		_door.Hold(peerKey, SteamIdentityRegistry.SteamIdOf(peerKey), hello, JoinPhase.Preparing, out int replaced);
		if (replaced != 0)
		{
			NetSession.DisconnectPeer(replaced, "same player joined on a new connection");
		}
	}

	/// <summary>Главный поток хоста: кому из ждущих пора войти. Проверяется само условие допуска, а не
	/// нажатие кнопки: «Разрешить», добавление через список и выключение списка впускают одинаково.</summary>
	internal void TickDoor()
	{
		if (!_net.IsHost || !_net.IsActive)
		{
			return;
		}
		double now = _door.Clock();
		if (now < _nextDoorTickAt)
		{
			return;
		}
		_nextDoorTickAt = now + 0.5;
		foreach (var guest in _door.Waiting())
		{
			if (!NetSession.HasPeer(guest.PeerKey))
			{
				_door.Forget(guest.PeerKey);
				continue;
			}
			if (!SessionWhitelist.CheckAdmission(guest.PeerKey, out string reason))
			{
				if (reason != "whitelist_denied")
				{
					RefuseWaiting(guest, reason);
				}
				else if (_door.IsExpired(guest))
				{
					RefuseWaiting(guest, "host_no_answer");
				}
				else if (guest.Phase != JoinPhase.WaitingHost)
				{
					// пока стоял в очереди, хост убрал его из доверенных
					_door.Hold(guest.PeerKey, guest.SteamId, guest.Hello, JoinPhase.WaitingHost, out _);
				}
				continue;
			}
			if (_door.IsExpired(guest))
			{
				RefuseWaiting(guest, "host_busy_joining");
				continue;
			}
			// тот же вход, что после проверки билета Steam; пока хост занят другим гостем, этот
			// останется у двери в очереди
			OnSteamAuthenticated(guest.PeerKey, guest.Hello);
		}
	}

	// ---------------------------------------------------------------- гость

	/// <summary>Известие от хоста: он жив и занят входом этого гостя.</summary>
	private static void HandleJoinStatus(NetMessage msg)
	{
		MultiplayerState.NoteHostSignal();
		NoteHostVersions(msg);
		// напоминание, разошедшееся с оффером: мир уже идёт, статус показывает приём
		if (SessionController.State is not (SessionState.Connecting or SessionState.Reconnecting))
		{
			return;
		}
		MultiplayerState.StatusText = JoinStatusText(msg.Reason);
	}

	internal static void NoteHostVersions(NetMessage msg)
	{
		if (!string.IsNullOrEmpty(msg.BuildId))
		{
			MultiplayerState.HostBuildId = msg.BuildId;
			MultiplayerState.HostGameVersion = msg.GameVersion;
		}
	}

	internal static string JoinStatusText(string phase)
	{
		switch (phase)
		{
			case JoinPhase.WaitingHost:
				return MpStrings.Get("mp_join_waiting_host");
			case JoinPhase.Queue:
				return MpStrings.Get("mp_join_queue");
			default:
				return MpStrings.Get("mp_ss_preparing");
		}
	}
}

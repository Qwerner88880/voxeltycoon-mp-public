using System;
using System.Collections.Generic;
using System.Diagnostics;
using Steamworks;
using VoxelTycoon;
using VoxelTycoon.Integrations.Steam;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: проверка Steam-билета подключившегося игрока.
public static class SteamAuth
{
	public enum Verdict
	{
		Proceed,
		Pending,
		Failed
	}

	private class Pending
	{
		public int PeerKey;

		public NetMessage Hello;

		public ulong SteamId;

		public long Stamp;
	}

	private static readonly object Gate = new();

	private static readonly Dictionary<ulong, Pending> PendingBySteam = new();

	private static readonly Dictionary<int, ulong> PeerToSteam = new();

	private static Callback<ValidateAuthTicketResponse_t> _callback;

	private static Action<int, NetMessage> _onAuthenticated;

	private static readonly long TimeoutTicks = TimeSpan.FromSeconds(10.0).Ticks / 10000000 * Stopwatch.Frequency;

	// Тестовый seam (InternalsVisibleTo PatchTest): в headless-тестах нет Steam-рантайма,
	// поэтому вердикт Begin задаётся детерминированно. В продакшене поле всегда null;
	// сбрасывается в Shutdown и в ResetStaticSessionState.
	internal static Func<int, NetMessage, bool, Verdict> BeginOverride;

	public static bool SteamAvailable
	{
		get
		{
			try
			{
				var steamManager = Manager<SteamManager>.Current;
				return steamManager != null && steamManager.Initialized;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SteamAuth.SteamAvailable", swallowed);
				return false;
			}
		}
	}

	public static void Initialize(Action<int, NetMessage> onAuthenticated)
	{
		Shutdown();
		if (!SteamAvailable)
		{
			MpLog.Info("STEAM auth disabled (Steam not initialized)");
			return;
		}
		_onAuthenticated = onAuthenticated;
		_callback = Callback<ValidateAuthTicketResponse_t>.Create(OnValidateAuthTicket);
		MpLog.Info("STEAM auth active: clients must present a valid auth ticket");
	}

	public static void Shutdown()
	{
		try
		{
			_callback?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamAuth.Shutdown: _callback.Dispose failed: {ex.Message}");
		}
		_callback = null;
		_onAuthenticated = null;
		BeginOverride = null;
		lock (Gate)
		{
			foreach (var pair in PendingBySteam)
			{
				EndSession(pair.Key);
			}
			PendingBySteam.Clear();
			PeerToSteam.Clear();
		}
	}

	public static Verdict Begin(int peerKey, NetMessage hello, bool transportVerified)
	{
		try
		{
			var beginOverride = BeginOverride;
			if (beginOverride != null)
			{
				return beginOverride(peerKey, hello, transportVerified);
			}
			// Хост живого прогона с steam=0: на одной машине все процессы под одним Steam-аккаунтом,
			// и второй пир с тем же SteamId ниже заменяет первого — «трое и больше» иначе не прогнать.
			// Такой хост принимает пиры без билета, как хост без Steam (путь LAN). Только процесс
			// с --mp-livetest в командной строке: своему же хосту владелец и так волен всё
			if (LiveTest.NoSteam)
			{
				MpLog.Info($"LIVETEST: steam auth off — peer {peerKey} accepted without ticket");
				return Verdict.Proceed;
			}
			if (transportVerified && hello.SteamId != 0)
			{
				MpLog.Info($"STEAM-AUTH transport-verified: peer {peerKey} steamId {hello.SteamId} (no ticket needed)");
				SteamIdentityRegistry.Bind(peerKey, hello.SteamId, hello);
				return Verdict.Proceed;
			}
			if (!SteamAvailable)
			{
				return Verdict.Proceed;
			}
			if (hello.SteamId == 0 || string.IsNullOrEmpty(hello.SteamAuthTicket))
			{
				MpLog.Info($"STEAM-AUTH-DENIED: Hello without ticket from peer {peerKey} (Steam required)");
				return Verdict.Failed;
			}
			byte[] ticket;
			try
			{
				ticket = Convert.FromBase64String(hello.SteamAuthTicket);
			}
			catch
			{
				MpLog.Info($"STEAM-AUTH-DENIED: bad ticket base64 from peer {peerKey}");
				return Verdict.Failed;
			}
			int stalePeerKey = 0;
			lock (Gate)
			{
				if (PendingBySteam.TryGetValue(hello.SteamId, out var pending))
				{
					if (pending.PeerKey == peerKey)
					{
						return Verdict.Pending;
					}
					MpLog.Info(
						$"STEAM-AUTH: дубль SteamId {hello.SteamId} — старый pending peer "
							+ $"{pending.PeerKey} снят, обрабатываем новый peer {peerKey}");
					try
					{
						SteamUser.EndAuthSession(new CSteamID(hello.SteamId));
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"SteamAuth.Begin: SteamUser.EndAuthSession failed: {ex.Message}");
					}
					PendingBySteam.Remove(hello.SteamId);
					if (PeerToSteam.TryGetValue(pending.PeerKey, out var boundSteamId) && boundSteamId == hello.SteamId)
					{
						PeerToSteam.Remove(pending.PeerKey);
					}
					stalePeerKey = pending.PeerKey;
				}
			}
			if (stalePeerKey != 0)
			{
				// снятие из PendingBySteam гасит 10-секундный auth-таймаут: без
				// дисконнекта старый пир оставался подключённым и неаутентифицированным
				// неограниченно долго (ping поддерживал liveness)
				NetSession.DisconnectPeer(stalePeerKey, "steam_auth_duplicate");
			}
			var steamId = new CSteamID(hello.SteamId);
			var beginResult = SteamUser.BeginAuthSession(ticket, ticket.Length, steamId);
			if (beginResult != 0)
			{
				MpLog.Info($"STEAM-AUTH-DENIED: BeginAuthSession {beginResult} from peer {peerKey}");
				return Verdict.Failed;
			}
			lock (Gate)
			{
				PendingBySteam[hello.SteamId] = new Pending
				{
					PeerKey = peerKey,
					Hello = hello,
					SteamId = hello.SteamId,
					Stamp = Stopwatch.GetTimestamp()
				};
			}
			MpLog.Info($"STEAM-AUTH pending: peer {peerKey} steamId {hello.SteamId}");
			return Verdict.Pending;
		}
		catch (Exception ex)
		{
			MpLog.Error($"SteamAuth.Begin failed: {ex.Message}");
			return Verdict.Failed;
		}
	}

	private static void OnValidateAuthTicket(ValidateAuthTicketResponse_t response)
	{
		try
		{
			MultiplayerState.RunOnMainThread(() =>
			{
				ulong steamID = response.m_SteamID.m_SteamID;
				Pending pending;
				int revokedPeerKey = 0;
				lock (Gate)
				{
					if (!PendingBySteam.TryGetValue(steamID, out pending))
					{
						if (response.m_eAuthSessionResponse == EAuthSessionResponse.k_EAuthSessionResponseAuthTicketCanceled)
						{
							// Билет отменил САМ его владелец (SteamIdentity.Shutdown на смене сцены
							// меню→мир — билет запрашивала копия меню; штатный выход; таймаут запроса),
							// а не внешний отзыв: личность уже подтверждена при входе и привязана
							// в SteamIdentityRegistry, билет хосту больше не нужен. Разрыв здесь кидал
							// («steam_auth_failed») каждого TCP-клиента с включённым Steam сразу
							// после загрузки мира. Auth-сессию гасим (билет мёртв, мониторинга
							// отзыва для него больше не будет), соединение не трогаем; реальные
							// отзывы (VAC-бан, вход в другом месте, бан издателя) у НЕ отменённых
							// владельцем билетов по-прежнему разрывают сессию. PeerToSteam
							// не чистим: он нужен OnPeerDisconnected для парного EndAuthSession.
							EndSession(steamID);
							MpLog.Info($"STEAM-AUTH: ticket canceled by owner (steamId {steamID}) — auth session closed, peer stays connected");
							return;
						}
						// поздний ответ по уже аутентифицированному билету (отзыв,
						// VAC-бан, вход в другом месте): раньше молчаливый return
						// оставлял пира подключённым при отозванном билете
						if (response.m_eAuthSessionResponse != 0)
						{
							foreach (var bound in PeerToSteam)
							{
								if (bound.Value == steamID)
								{
									revokedPeerKey = bound.Key;
									break;
								}
							}
							if (revokedPeerKey != 0)
							{
								PeerToSteam.Remove(revokedPeerKey);
							}
						}
						if (revokedPeerKey == 0)
						{
							return;
						}
					}
					else
					{
						PendingBySteam.Remove(steamID);
					}
				}
				if (revokedPeerKey != 0)
				{
					MpLog.Info($"STEAM-AUTH-DENIED: late validate {response.m_eAuthSessionResponse} peer {revokedPeerKey}");
					EndSession(steamID);
					NetSession.DisconnectPeer(revokedPeerKey, "steam_auth_failed");
					return;
				}
				if (pending.PeerKey != 0)
				{
					PeerToSteam[pending.PeerKey] = steamID;
				}
				if (response.m_eAuthSessionResponse == 0)
				{
					MpLog.Info($"STEAM-AUTH ok: peer {pending.PeerKey} steamId {steamID}");
					SteamIdentityRegistry.Bind(pending.PeerKey, steamID, pending.Hello);
					_onAuthenticated?.Invoke(pending.PeerKey, pending.Hello);
				}
				else
				{
					MpLog.Info($"STEAM-AUTH-DENIED: validate {response.m_eAuthSessionResponse} peer {pending.PeerKey}");
					EndSession(steamID);
					NetSession.DisconnectPeer(pending.PeerKey, "steam_auth_failed");
				}
			});
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnValidateAuthTicket failed: {ex.Message}");
		}
	}

	public static void Tick()
	{
		try
		{
			if (!SteamAvailable)
			{
				return;
			}
			List<ulong> timedOut = null;
			long timestamp = Stopwatch.GetTimestamp();
			lock (Gate)
			{
				foreach (var pair in PendingBySteam)
				{
					if (timestamp - pair.Value.Stamp > TimeoutTicks)
					{
						(timedOut ??= new List<ulong>()).Add(pair.Key);
					}
				}
			}
			if (timedOut == null)
			{
				return;
			}
			for (int i = 0; i < timedOut.Count; i++)
			{
				Pending pending;
				lock (Gate)
				{
					// С момента сбора списка pending по этому steamId мог быть заменён
					// (межпоточный Begin, ветка дубль-SteamId) или уже снят другим путём:
					// сверяемся с фактическим содержимым словаря — свежий pending не срезаем,
					// свой таймаут он получит в одном из следующих Tick
					if (!PendingBySteam.TryGetValue(timedOut[i], out pending)
						|| timestamp - pending.Stamp <= TimeoutTicks)
					{
						continue;
					}
					PendingBySteam.Remove(timedOut[i]);
				}
				EndSession(timedOut[i]);
				MpLog.Info($"STEAM-AUTH timeout: peer {pending.PeerKey}");
				NetSession.DisconnectPeer(pending.PeerKey, "steam_auth_timeout");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SteamAuth.Tick failed: {ex.Message}");
		}
	}

	public static void OnPeerDisconnected(int peerKey)
	{
		try
		{
			lock (Gate)
			{
				if (PeerToSteam.TryGetValue(peerKey, out var steamId))
				{
					PeerToSteam.Remove(peerKey);
					if (PendingBySteam.TryGetValue(steamId, out var pending) && pending.PeerKey == peerKey)
					{
						PendingBySteam.Remove(steamId);
					}
					// Этот steamId может уже держать ДРУГОЙ пир: замена «призрачного»
					// соединения того же аккаунта (SteamIdentityRegistry.Bind рвёт старый пир,
					// а его отложенный OnJoinPeerDisconnected приходит уже ПОСЛЕ BeginAuthSession
					// нового) или pending нового пира ещё в полёте. EndAuthSession здесь погасил
					// бы чужую auth-сессию: новый пир терял бы мониторинг отзыва билета
					// (ветка late validate), pending-пир — свой ответ валидации. Парной очистки
					// ждём от дисконнекта последнего держателя / таймаута / Shutdown.
					if (PendingBySteam.ContainsKey(steamId))
					{
						return;
					}
					foreach (var bound in PeerToSteam)
					{
						if (bound.Value == steamId)
						{
							return;
						}
					}
					EndSession(steamId);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamAuth.OnPeerDisconnected failed: {ex.Message}");
		}
	}

	private static void EndSession(ulong steamId)
	{
		try
		{
			SteamUser.EndAuthSession(new CSteamID(steamId));
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamAuth.EndSession: SteamUser.EndAuthSession failed: {ex.Message}");
		}
	}
}

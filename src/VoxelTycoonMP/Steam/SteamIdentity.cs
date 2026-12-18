using System;
using System.Diagnostics;
using System.Threading;
using Steamworks;
using VoxelTycoon;
using VoxelTycoon.Integrations.Steam;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Клиент: получение Steam-билета для предъявления хосту.
public static class SteamIdentity
{
	private static Callback<GetAuthSessionTicketResponse_t> _ticketCallback;

	private static HAuthTicket _ticketHandle;

	private static byte[] _ticketData;

	private static uint _ticketLength;

	private static volatile bool _ticketReady;

	// volatile: пишется колбэком OnTicketResponse на главном потоке, читается
	// спин-циклом WaitForTicket в join-потоке — как и _ticketReady
	private static volatile bool _ticketFailed;

	private static long _ticketRequestedAt;

	// таймаут ожидания GetAuthSessionTicketResponse_t: без него непришедший ответ
	// оставлял _ticketHandle != default навсегда, и все повторные запросы — no-op
	private static readonly long TicketTimeoutTicks = TimeSpan.FromSeconds(10.0).Ticks / 10000000 * Stopwatch.Frequency;

	private static bool SteamAvailable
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
				MpLog.Swallowed("SteamIdentity.SteamAvailable", swallowed);
				return false;
			}
		}
	}

	public static ulong SteamId64
	{
		get
		{
			try
			{
				return SteamAvailable ? SteamUser.GetSteamID().m_SteamID : 0;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SteamIdentity.SteamId64: SteamUser.GetSteamID", swallowed);
				return 0;
			}
		}
	}

	public static bool TicketReady => _ticketReady;

	/// <summary>Билет для Hello. Steam принимает каждый билет один раз
	/// (k_EAuthSessionResponseAuthTicketInvalidAlreadyUsed), поэтому предъявленный билет
	/// изымается из кэша: следующий запрос дождётся нового. Кэш жил до конца копии сборки, и
	/// «Повторить», вход после «Разрешить» и второй реконнект уходили с использованным билетом</summary>
	public static string TakeTicket()
	{
		string ticket = TicketBase64;
		if (ticket != null)
		{
			_ticketReady = false;
			_ticketLength = 0;
			_ticketRequestedAt = 0;
		}
		return ticket;
	}

	/// <summary>Снять метку сбоя: true — запрос билета сорвался (ошибка Steam или таймаут
	/// ответа) с прошлого чтения. Читает её тот, кто решает, ждать ли билет, — и не ждёт</summary>
	public static bool TakeTicketFailure()
	{
		bool failed = _ticketFailed;
		_ticketFailed = false;
		return failed;
	}

	public static string TicketBase64
	{
		get
		{
			try
			{
				return (_ticketReady && _ticketLength != 0) ? Convert.ToBase64String(_ticketData, 0, (int)_ticketLength) : null;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SteamIdentity.TicketBase64: Convert.ToBase64String", swallowed);
				return null;
			}
		}
	}

	public static void RequestTicket()
	{
		try
		{
			if (!SteamAvailable || _ticketReady)
			{
				return;
			}
			bool stale = false;
			if (_ticketHandle != default)
			{
				// _ticketRequestedAt == 0 — предъявленный билет (TakeTicket): ждущего запроса нет,
				// отменяем его и просим новый; иначе запрос либо ещё в полёте (ждём колбэк), либо
				// завис — за таймаутом билеты нет, сбрасываем хендл и пробуем заново
				bool presented = _ticketRequestedAt == 0;
				if (!presented && Stopwatch.GetTimestamp() - _ticketRequestedAt <= TicketTimeoutTicks)
				{
					return;
				}
				stale = !presented;
				CancelStaleTicket(stale);
			}
			_ticketCallback ??= Callback<GetAuthSessionTicketResponse_t>.Create(OnTicketResponse);
			// Метка зависшего запроса остаётся вызывающему: он снимет её (TakeTicketFailure) и не
			// станет ждать новый запрос. Раньше она гасилась здесь же, и снаружи сбой не был виден
			if (!stale)
			{
				_ticketFailed = false;
			}
			_ticketData = new byte[1024];
			_ticketHandle = SteamUser.GetAuthSessionTicket(_ticketData, _ticketData.Length, out _ticketLength);
			_ticketRequestedAt = Stopwatch.GetTimestamp();
			var ticketHandle = _ticketHandle;
			MpLog.Info($"STEAM auth ticket requested (handle {ticketHandle})");
		}
		catch (Exception ex)
		{
			MpLog.Error($"RequestTicket failed: {ex.Message}");
			_ticketFailed = true;
		}
	}

	// stale = false — отменяется предъявленный хосту билет: это не сбой, ошибки в лог нет
	private static void CancelStaleTicket(bool stale)
	{
		try
		{
			SteamUser.CancelAuthTicket(_ticketHandle);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamIdentity.CancelStaleTicket: SteamUser.CancelAuthTicket failed: {ex.Message}");
		}
		_ticketHandle = default;
		_ticketFailed = stale;
		if (stale)
		{
			MpLog.Error("STEAM auth ticket: no callback within timeout — cancelling stale request");
		}
	}

	public static bool WaitForTicket(int timeoutMs, Func<bool> cancelled = null)
	{
		try
		{
			if (!SteamAvailable)
			{
				return false;
			}
			RequestTicket();
			// зависший запрос только что отменён и перепрошит — ждём уже его ответ
			TakeTicketFailure();
			var stopwatch = Stopwatch.StartNew();
			while (!_ticketReady && !_ticketFailed && stopwatch.ElapsedMilliseconds < timeoutMs)
			{
				if (cancelled != null && cancelled())
				{
					return false;
				}
				Thread.Sleep(50);
			}
			return _ticketReady;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SteamIdentity.WaitForTicket", swallowed);
			return false;
		}
	}

	private unsafe static void OnTicketResponse(GetAuthSessionTicketResponse_t response)
	{
		try
		{
			// ответ мог прийти от уже отменённого по таймауту запроса (CancelStaleTicket
			// + повторный RequestTicket): чужой хендл не должен менять состояние текущего
			if (response.m_hAuthTicket != _ticketHandle)
			{
				MpLog.Dbg($"STEAM auth ticket: ignoring stale callback (handle {response.m_hAuthTicket}, current {_ticketHandle})");
				return;
			}
			if (response.m_eResult == EResult.k_EResultOK)
			{
				_ticketReady = true;
				MpLog.Info($"STEAM auth ticket ready ({_ticketLength} bytes)");
			}
			else
			{
				_ticketFailed = true;
				_ticketHandle = default;
				MpLog.Error($"STEAM auth ticket failed: {*&response.m_eResult}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnTicketResponse failed: {ex.Message}");
		}
	}

	public static void Shutdown()
	{
		try
		{
			if (_ticketHandle != default)
			{
				SteamUser.CancelAuthTicket(_ticketHandle);
				_ticketHandle = default;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamIdentity.Shutdown failed: {ex.Message}");
		}
		try
		{
			_ticketCallback?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamIdentity.Shutdown: _ticketCallback.Dispose failed: {ex.Message}");
		}
		_ticketCallback = null;
		_ticketReady = false;
		_ticketFailed = false;
		_ticketData = null;
		_ticketLength = 0;
		_ticketRequestedAt = 0;
	}
}

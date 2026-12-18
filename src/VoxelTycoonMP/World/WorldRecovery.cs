using System;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Клиент: добор недостающих объектов мира у хоста — повтор запросов и общий таймаут.
public static class WorldRecovery
{
	private static bool _clientApplyBroken;

	private static bool _resyncRequested;

	private static bool _resyncGotBuildings;

	private static bool _resyncGotVehicles;

	// повторная отправка неотвеченных запросов + общий таймаут ресинка
	private static float _brokenAt;

	private static float _nextResendAt;

	// флоты получены, но успешный BuildConfirmed так и не пришёл: с этого момента
	// тикает второй таймаут (без него клиент мог зависать в broken бессрочно —
	// объект, исключённый из дозапроса как unrestorable, больше не доставляется)
	private static float _awaitConfirmSince;

	private const float ResendInterval = 10f;

	private const float ResyncTimeout = 120f;

	public static bool ClientApplyBroken => _clientApplyBroken;

	public static void Reset()
	{
		_clientApplyBroken = false;
		_resyncRequested = false;
		_resyncGotBuildings = false;
		_resyncGotVehicles = false;
		_brokenAt = 0f;
		_nextResendAt = 0f;
		_awaitConfirmSince = 0f;
	}

	/// <summary>Каждый тик клиента: перепосылаем запрос, ответ на который не пришёл
	/// (частичная отправка раньше оставляла клиента в вечном ожидании), и следим
	/// за таймаутом всего ресинка.</summary>
	public static void Tick()
	{
		if (!_clientApplyBroken)
		{
			return;
		}
		try
		{
			float now = Time.unscaledTime;
			if (!_resyncRequested)
			{
				// флоты получены — перепосылать нечего, но слепо ждать BuildConfirmed
				// нельзя: при невосстановимом объекте подтверждение не придёт никогда
				if (_awaitConfirmSince > 0f && now - _awaitConfirmSince > ResyncTimeout)
				{
					MpLog.Error($"CLIENT-APPLY no BuildConfirmed within {ResyncTimeout}s after fleets — нужен ручной ре-джойн");
					ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
					_awaitConfirmSince = 0f;
				}
				return;
			}
			if (now - _brokenAt > ResyncTimeout)
			{
				MpLog.Error($"CLIENT-APPLY resync timeout ({ResyncTimeout}s) — нужен ручной ре-джойн");
				ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
				_resyncRequested = false;
				return;
			}
			if (now < _nextResendAt)
			{
				return;
			}
			_nextResendAt = now + ResendInterval;
			if (!_resyncGotBuildings)
			{
				ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest
				}));
				MpLog.Dbg("CLIENT-APPLY: resend BuildingResyncRequest");
			}
			if (!_resyncGotVehicles)
			{
				ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleResyncRequest
				}));
				MpLog.Dbg("CLIENT-APPLY: resend VehicleResyncRequest");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldRecovery.Tick: {ex.Message}");
		}
	}

	public static void BreakClientApply(string reason)
	{
		if (_clientApplyBroken)
		{
			return;
		}
		_clientApplyBroken = true;
		_resyncRequested = true;
		_resyncGotBuildings = false;
		_resyncGotVehicles = false;
		_brokenAt = Time.unscaledTime;
		_nextResendAt = Time.unscaledTime + ResendInterval;
		MpLog.Info($"CLIENT-APPLY broken: {reason} — requesting resync of this client only");
		ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
		try
		{
			ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest
			}));
			ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VehicleResyncRequest
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"BreakClientApply resync request failed: {ex.Message}");
		}
	}

	public static void MarkResyncProgress(bool buildings)
	{
		if (_clientApplyBroken && _resyncRequested)
		{
			if (buildings)
			{
				_resyncGotBuildings = true;
			}
			else
			{
				_resyncGotVehicles = true;
			}
			if (_resyncGotBuildings && _resyncGotVehicles)
			{
				_resyncRequested = false;
				_awaitConfirmSince = Time.unscaledTime;
				MpLog.Info("CLIENT-APPLY: fleets received; awaiting actual BuildConfirmed to clear broken flag");
			}
		}
	}

	public static void OnBuildConfirmedSuccess()
	{
		if (_clientApplyBroken && !ModEntry.HasResyncPending)
		{
			// настоящий гейт завершённости — ModEntry._resyncPendingRefs: раньше флаг
			// снимался по первому успешному BuildConfirmed даже при висящих resync-сегментах
			_clientApplyBroken = false;
			_awaitConfirmSince = 0f;
			MpLog.Info("CLIENT-APPLY restored: BuildConfirmed applied, no pending resync");
		}
	}
}

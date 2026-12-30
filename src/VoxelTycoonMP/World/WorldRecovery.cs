using System;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Клиент: добор недостающих объектов мира у хоста — повтор запросов и общий таймаут.
public static class WorldRecovery
{
	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal bool ClientApplyBroken;

		internal bool ResyncRequested;

		internal bool ResyncGotBuildings;

		internal bool ResyncGotVehicles;

		// повторная отправка неотвеченных запросов + общий таймаут ресинка
		internal float BrokenAt;

		internal float NextResendAt;

		// флоты получены, но успешный BuildConfirmed так и не пришёл: с этого момента
		// тикает второй таймаут (без него клиент мог зависать в broken бессрочно —
		// объект, исключённый из дозапроса как unrestorable, больше не доставляется)
		internal float AwaitConfirmSince;
	}

	private static readonly SessionData<State> Session = new();

	private const float ResendInterval = 10f;

	private const float ResyncTimeout = 120f;

	public static bool ClientApplyBroken => Session.Current.ClientApplyBroken;

	public static void Reset()
	{
		Session.Reset();
	}

	/// <summary>Каждый тик клиента: перепосылаем запрос, ответ на который не пришёл
	/// (частичная отправка раньше оставляла клиента в вечном ожидании), и следим
	/// за таймаутом всего ресинка.</summary>
	public static void Tick()
	{
		if (!Session.Current.ClientApplyBroken)
		{
			return;
		}
		try
		{
			float now = Time.unscaledTime;
			if (!Session.Current.ResyncRequested)
			{
				// флоты получены — перепосылать нечего, но слепо ждать BuildConfirmed
				// нельзя: при невосстановимом объекте подтверждение не придёт никогда
				if (Session.Current.AwaitConfirmSince > 0f && now - Session.Current.AwaitConfirmSince > ResyncTimeout)
				{
					MpLog.Error($"CLIENT-APPLY no BuildConfirmed within {ResyncTimeout}s after fleets — нужен ручной ре-джойн");
					ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
					Session.Current.AwaitConfirmSince = 0f;
				}
				return;
			}
			if (now - Session.Current.BrokenAt > ResyncTimeout)
			{
				MpLog.Error($"CLIENT-APPLY resync timeout ({ResyncTimeout}s) — нужен ручной ре-джойн");
				ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
				Session.Current.ResyncRequested = false;
				return;
			}
			if (now < Session.Current.NextResendAt)
			{
				return;
			}
			Session.Current.NextResendAt = now + ResendInterval;
			if (!Session.Current.ResyncGotBuildings)
			{
				ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest
				}));
				MpLog.Dbg("CLIENT-APPLY: resend BuildingResyncRequest");
			}
			if (!Session.Current.ResyncGotVehicles)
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
		if (Session.Current.ClientApplyBroken)
		{
			return;
		}
		Session.Current.ClientApplyBroken = true;
		Session.Current.ResyncRequested = true;
		Session.Current.ResyncGotBuildings = false;
		Session.Current.ResyncGotVehicles = false;
		Session.Current.BrokenAt = Time.unscaledTime;
		Session.Current.NextResendAt = Time.unscaledTime + ResendInterval;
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
		if (Session.Current.ClientApplyBroken && Session.Current.ResyncRequested)
		{
			if (buildings)
			{
				Session.Current.ResyncGotBuildings = true;
			}
			else
			{
				Session.Current.ResyncGotVehicles = true;
			}
			if (Session.Current.ResyncGotBuildings && Session.Current.ResyncGotVehicles)
			{
				Session.Current.ResyncRequested = false;
				Session.Current.AwaitConfirmSince = Time.unscaledTime;
				MpLog.Info("CLIENT-APPLY: fleets received; awaiting actual BuildConfirmed to clear broken flag");
			}
		}
	}

	public static void OnBuildConfirmedSuccess()
	{
		if (Session.Current.ClientApplyBroken && !ModEntry.HasResyncPending)
		{
			// настоящий гейт завершённости — ModEntry._resyncPendingRefs: раньше флаг
			// снимался по первому успешному BuildConfirmed даже при висящих resync-сегментах
			Session.Current.ClientApplyBroken = false;
			Session.Current.AwaitConfirmSince = 0f;
			MpLog.Info("CLIENT-APPLY restored: BuildConfirmed applied, no pending resync");
		}
	}
}

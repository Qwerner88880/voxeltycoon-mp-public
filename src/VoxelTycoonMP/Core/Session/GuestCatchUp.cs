using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Что хост отдаёт гостю, загрузившему мир: придержанные сообщения, состояние мира и партии,
// дочистка очереди повтора и надгробия маршрутов.
internal sealed class GuestCatchUp
{
	private float _lastReplayFlushAt;

	// как часто хост дочищает очереди повтора готовых пиров
	// 15.10: бэклог роста городов (тысячи CityBuilding) отдавался по 80 за 0,5 с = 160/с и разгребался ~1,5 минуты;
	// всё это время подтверждения действий гостя стояли в той же очереди, и он кликал по 24 раза.
	// Теперь 120 за 0,25 с = 480/с (клиент применяет здание города за ~2 мс — нагрузка на кадр остаётся ниже ~1 с/с)
	private const float ReplayFlushIntervalSeconds = 0.25f;

	private const int ReplayFlushBatch = 120;

	private const float ResendIntervalSeconds = 10f;

	private float _nextResendAt;

	private readonly ProductionSync _productionSync;

	private readonly ConveyorSync _conveyorSync;

	private readonly HashSet<int> _knownRouteIds;

	private readonly JoinPause _joinPause;

	private readonly DisconnectPause _disconnectPause;

	private Func<LiveTestScript> _liveTest;

	private Action<int> _flushJoinGate;

	private Action _broadcastPartyState;

	internal GuestCatchUp(ProductionSync productionSync, ConveyorSync conveyorSync, HashSet<int> knownRouteIds,
		JoinPause joinPause, DisconnectPause disconnectPause)
	{
		_productionSync = productionSync;
		_conveyorSync = conveyorSync;
		_knownRouteIds = knownRouteIds;
		_joinPause = joinPause;
		_disconnectPause = disconnectPause;
	}

	// Что остаётся за ModEntry: сценарий стенда, буфер ворот входа и рассылка состава партии
	internal GuestCatchUp Bind(Func<LiveTestScript> liveTest, Action<int> flushJoinGate, Action broadcastPartyState)
	{
		_liveTest = liveTest;
		_flushJoinGate = flushJoinGate;
		_broadcastPartyState = broadcastPartyState;
		return this;
	}

	private LiveTestScript _liveTestScript => _liveTest();

	private void FlushJoinGateBuffer(int peerKey)
	{
		_flushJoinGate(peerKey);
	}

	private void BroadcastPartyState()
	{
		_broadcastPartyState();
	}

	// Хост: клиент загрузил мир. Отдать ему придержанные на время входа сообщения, снять паузы,
	// затем довести его мир до текущего состояния (летопись, производство, конвейеры, машины,
	// маршруты) и разослать всем права, правила и список игроков.
	internal void OnClientReady(int peerKey = 0)
	{
		try
		{
			MpLog.Info("Client ready: sending full state resync");
			if (HostPeerRegistry.MarkReady(peerKey, out var _))
			{
				DeliverHeldMessages(peerKey);
			}
			if (!HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				// окно гасится только при ПУСТЫХ бэклогах:
				// раньше хвост >80 дренировался по 0.5с уже «вне окна» — свежие
				// кадры обгоняли старшие, StaleGuard резал дельты
				MultiplayerState.JoinReplay = false;
				_joinPause.ResumeIfPausedForJoin();
			}
			_disconnectPause.PlayerReady(peerKey);
			ResearchSync.SendCompanyResearchSync();
			// peerKey 0 (старт мира при подключённой аудитории) — «всем готовым»:
			// адресные SendFull с литеральным 0 дропаются в Send.cs как unknown peer 0,
			// поэтому 0 разворачиваем в ключи готовых пиров — иначе полресинка тихий no-op
			if (peerKey != 0)
			{
				SendPostReadyState(peerKey);
			}
			else
			{
				List<int> readyPeerKeys = HostPeerRegistry.AllPeerKeys();
				for (int readyIndex = 0; readyIndex < readyPeerKeys.Count; readyIndex++)
				{
					if (HostPeerRegistry.Find(readyPeerKeys[readyIndex])?.Phase == HostPeerPhase.Ready)
					{
						SendPostReadyState(readyPeerKeys[readyIndex]);
					}
				}
			}
			WireSync.SendAll(SessionContext.Net);
			if (JoinPause.CloseJoinAttempt(peerKey, success: true))
			{
				_joinPause.ResumeIfPausedForJoin();
			}
			ResyncWorldFor(peerKey);
			BroadcastPartyState();
		}
		catch (Exception readyError)
		{
			MpLog.Error($"OnClientReady failed: {readyError}");
		}
	}

	// адресная часть пост-готовности одному пиру: авторство, контракты, моды, мировой бит, летопись, история действий стенда
	private void SendPostReadyState(int peerKey)
	{
		SendPartyState(peerKey);
		SendChronicleSnapshot(peerKey);
		SendLiveTestHistory(peerKey);
	}

	private static void SendPartyState(int peerKey)
	{
		AuthorshipSync.SendFull(peerKey);
		ContractSync.SendFull(peerKey);
		ModStateSync.SendFull(peerKey);
		ModFieldSync.SendFull(peerKey);
		SendReplacementPolicies(peerKey);
		WorldSyncHost.SendBeatTo(peerKey);
	}

	/// <summary>Хост: изменение выполненной команды не ушло гостям. Рассылки по изменению считают его доставленным и
	/// сами не повторят, поэтому играющим уходит то же состояние, что и вошедшему. Пропавшие постройки, провода и
	/// маршруты находит и постоянная сверка, грузы конвейеров — их собственный счёт событий.</summary>
	internal void ResendLostChanges()
	{
		if (!CommandPipeline.PublishLost || Time.unscaledTime < _nextResendAt || MultiplayerState.JoinReplay)
		{
			return;
		}
		_nextResendAt = Time.unscaledTime + ResendIntervalSeconds;
		CommandPipeline.TakePublishLost();
		MpLog.Error("PUBLISH-LOST: changes of an applied command did not reach the guests, sending them the state again");
		try
		{
			ResearchSync.SendCompanyResearchSync();
			foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
			{
				if (HostPeerRegistry.Find(peerKey)?.Phase == HostPeerPhase.Ready)
				{
					SendPartyState(peerKey);
					_productionSync.ForceFullSnapshotForPeer(peerKey);
					CommandPipeline.SendVersionSync(SessionContext.Net, peerKey, null);
				}
			}
			WireSync.SendAll(SessionContext.Net);
			SendFleetAndLabs();
			WorldStateSync.SendFullSnapshotToAll();
		}
		catch (Exception ex)
		{
			MpLog.Error($"PUBLISH-LOST resend failed: {ex}");
		}
	}

	// Стенд прогона: вошедшему в готовность гостю — вся прежняя история LIVETEST-ACTION хоста
	// (кусок общего лога с меткой LiveTest.HistoryLabel). Общий лог уходит только тем, кто слушал
	// в тот момент, и поздно вошедший гость иначе не получает ни целей ранних построек хоста, ни
	// снимков их доставки. Вне стенда метод ничего не делает.
	private void SendLiveTestHistory(int peerKey)
	{
		if (!LiveTest.Active || !LiveTest.IsHost || _liveTestScript == null)
		{
			return;
		}
		string history = _liveTestScript.OwnActionHistory();
		if (string.IsNullOrEmpty(history))
		{
			return;
		}
		MpLog.Info($"LIVETEST: history of own actions sent to peer {peerKey} ({history.Length} chars)");
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
		{
			Type = MsgType.LogShare,
			LogText = history,
			LogFrom = LiveTest.HistoryLabel
		}));
	}

	// per-company пороги автозамены: перезашедший клиент получает свою политику сразу,
	// а не после первого собственного интента — до этого значок/цены считались по
	// глобальным порогам; MinValue = «не задано» (тем же маркером пользуется интент)
	private static void SendReplacementPolicies(int peerKey)
	{
		try
		{
			foreach (var policy in ReplacementPolicy.Policies())
			{
				if (float.IsNaN(policy.WearThreshold) && float.IsNaN(policy.MoneyMultiplier))
				{
					continue;
				}
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ReplacementSettingsSync,
					CompanyGuid = policy.CompanyGuid,
					ReplacementMoneyThreshold = float.IsNaN(policy.MoneyMultiplier) ? float.MinValue : policy.MoneyMultiplier,
					ReplacementWearThreshold = float.IsNaN(policy.WearThreshold) ? float.MinValue : policy.WearThreshold,
					ReplacementWearToggled = policy.WearToggled
				}));
			}
		}
		catch (Exception replacementError)
		{
			MpLog.WorldFault("ModEntry.SendReplacementPolicies", replacementError);
		}
	}

	// Команды, придержанные воротами входа, возвращаются в конвейер; сообщения, копившиеся
	// для пира, пока он грузил мир, уходят ему в исходном порядке.
	private void DeliverHeldMessages(int peerKey)
	{
		FlushJoinGateBuffer(peerKey);
		// стартовый снимок конвейеров НЕ здесь: OnClientReady сразу после этого зовёт
		// ResyncWorldFor, который и отправляет его — дубль удваивал джойн-трафик
		// (полный перебор CollectAllCargoes батчами по 128 на каждом входе)
		// DIRECT, не SendToPeerKey: обычный путь перепарковывал извлечённое
		// обратно в replay при непустом остатке — партия вращалась вхолостую
		// и переставляла блоки
		// maxPerFlush не задаём — первая партия дефолтных 80, хвост до-дренируется
		// ContinueReplayFlush порциями ReplayFlushBatch под ещё открытым окном
		// JoinReplay (оно гасится только по пустым бэклогам — см. OnClientReady)
		int replayedCount = HostPeerRegistry.FlushReplay(peerKey, (json, key) =>
		{
			NetSession.SendToPeerKeyDirect(key, json);
		});
		if (replayedCount > 0)
		{
			MpLog.Info($"JoinReplay: delivered {replayedCount} held messages to peer {peerKey}");
		}
	}

	private static void SendChronicleSnapshot(int peerKey)
	{
		try
		{
			var chronicleEvents = Chronicle.SnapshotJsonAfter(0L);
			if (chronicleEvents.Count > 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleSnapshot,
					Reason = JsonConvert.SerializeObject(chronicleEvents.ToArray())
				}));
			}
		}
		catch (Exception chronicleError)
		{
			MpLog.Dbg($"OnClientReady Chronicle snapshot failed: {chronicleError.Message}");
		}
	}

	// Ресинк мира при входе: адресно вошедшему пиру уходят производство,
	// конвейеры и версии объектов (peerKey 0 — всем). Машины, маршруты и
	// лаборатории — net.Broadcast внутри SendFullVehicleState/SendAllRoutes/
	// SendAllLabResearch (per-peer отправок для них нет): каждый вход/реконнект
	// по-прежнему грузит ВСЕХ клиентов полным флотом, всеми маршрутами и
	// лабораториями — объём пропорционален размеру мира на каждого игрока.
	private void ResyncWorldFor(int peerKey)
	{
		if (peerKey != 0)
		{
			try
			{
				_productionSync.ForceFullSnapshotForPeer(peerKey);
			}
			catch (Exception exPeerResync)
			{
				MpLog.Dbg($"OnClientReady peer resync: {exPeerResync.Message}");
			}
		}
		else
		{
			_productionSync.ForceFullSnapshot();
		}
		TaskStateSync.OnClientReady();
		CommandPipeline.SendVersionSync(SessionContext.Net, peerKey, null);
		if (peerKey != 0)
		{
			_conveyorSync.SendInitialToPeer(SessionContext.Net, peerKey);
		}
		else
		{
			_conveyorSync.FullResync(SessionContext.Net);
		}
		SendFleetAndLabs();
	}

	private static void SendFleetAndLabs()
	{
		if (Company.Current != null)
		{
			var vehicles = VehicleSync.AllVehicles();
			for (int vehicleIndex = 0; vehicleIndex < vehicles.Count; vehicleIndex++)
			{
				var vehicle = vehicles[vehicleIndex];
				try
				{
					VehicleSync.SendFullVehicleState(vehicle);
				}
				catch (Exception vehicleResyncError)
				{
					MpLog.Error($"OnClientReady vehicle resync failed: {vehicleResyncError.Message}");
				}
			}
		}
		RouteSync.SendAllRoutes(SessionContext.Net);
		EconomyIntents.SendAllLabResearch();
	}

	internal void ContinueReplayFlush()
	{
		try
		{
			float now = Time.unscaledTime;
			if (now - _lastReplayFlushAt < ReplayFlushIntervalSeconds)
			{
				return;
			}
			_lastReplayFlushAt = now;
			foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
			{
				var peer = HostPeerRegistry.Find(peerKey);
				// только Ready: SendToPeerKey возвращает извлечённое обратно в очередь,
				// пока пир не Ready — периодический флеш ротирует очередь и ломает
				// порядок зависимых операций (подключившемуся пиру OnClientReady отдаёт
				// первую партию — до 80, дефолт maxPerFlush, — а весь хвост до-дренируется
				// именно здесь, порциями ReplayFlushBatch)
				if (peer != null && peer.Phase == HostPeerPhase.Ready && HostPeerRegistry.HasReplayRemaining(peerKey))
				{
					// DIRECT — см. OnClientReady: обычная отправка перепарковывает извлечённое
					int replayedCount = HostPeerRegistry.FlushReplay(peerKey, (json, key) =>
					{
						NetSession.SendToPeerKeyDirect(key, json);
					}, ReplayFlushBatch);
					if (replayedCount > 0)
					{
						MpLog.Dbg($"JoinReplay continue: {replayedCount} -> peer {peerKey}");
					}
				}
			}
			// бэклоги опустошены и никто не грузится — окно
			// закрывается здесь, а не «по готовности последнего» (см. OnClientReady)
			if (MultiplayerState.JoinReplay && !HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				MultiplayerState.JoinReplay = false;
				_joinPause.ResumeIfPausedForJoin();
				MpLog.Info("JoinReplay: бэклоги опустошены — окно джойна закрыто");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ContinueReplayFlush: {ex.Message}");
		}
	}

	internal void SendRouteTombstones()
	{
		try
		{
			if (_knownRouteIds.Count == 0)
			{
				return;
			}
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			var liveRouteIds = new HashSet<int>();
			for (int i = 0; i < routes.Count; i++)
			{
				liveRouteIds.Add(routes[i].Id);
			}
			foreach (int knownRouteId in _knownRouteIds)
			{
				if (!liveRouteIds.Contains(knownRouteId))
				{
					RouteSync.SendRouteById(knownRouteId, removed: true);
				}
			}
			_knownRouteIds.IntersectWith(liveRouteIds);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendRouteTombstones failed: {ex.Message}");
		}
	}
}

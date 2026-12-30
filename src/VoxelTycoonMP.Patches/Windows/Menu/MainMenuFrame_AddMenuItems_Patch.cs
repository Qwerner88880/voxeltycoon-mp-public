using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.Game.UI;
using VoxelTycoon.MainMenu.UI;
using VoxelTycoon.Serialization;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Пункты главного меню: «Мультиплеер» и «переподключиться» после потери связи; подключение к найденной или указанной игре.
[HarmonyPatch(typeof(MainMenuFrame), "AddMenuItems")]
public static class MainMenuFrame_AddMenuItems_Patch
{
	private static MainMenuItem _reconnectItem;

	internal static MainMenuItem ReconnectMenuItem => _reconnectItem;

	// Кэш клиентской копии мира отключён (MultiplayerState.ClientCacheEnabled = false): любой вход —
	// свежая передача от хоста, поэтому Hello всегда несёт ClientSaveHash = null (хост трактует null
	// как «передать мир целиком»). Хвост чтения LastMpSave* был недостижим при const false и удалён;
	// если кэш снова включат — восстанавливать чтение здесь: единственная сборка Hello (BuildHello) идёт через этот метод.
	private static string GetLocalSaveHash()
	{
		return null;
	}

#if GAME_089
	private static void Postfix(MainMenuFrame __instance)
	{
		// в 0.89 пункты добавляет само окно меню, контейнер не передаётся
		MainMenuFrame items = __instance;
#else
	private static void Postfix(MainMenuFrame __instance, Transform items)
	{
#endif
		ModEntry.ResumeMenuBuilt();
		try
		{
			if (items == null)
			{
				MpLog.Error("MainMenuFrame.AddMenuItems: контейнер items не передан — пункты мультиплеера недоступны");
				return;
			}
#if GAME_089
			var menuItem = items.Add(MpStrings.Get("mp_title"), ShowNetworkScreen);
#else
			var menuItem = MainMenuItem.Create(items, MpStrings.Get("mp_title"), ShowNetworkScreen);
#endif
			if (menuItem != null)
			{
				menuItem.transform.SetSiblingIndex(menuItem.transform.GetSiblingIndex() - 1);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Failed to add main menu item: {ex}");
		}
		try
		{
			_reconnectItem = null;
			string resumeSlot = MultiplayerState.ResumeHostSlot;
			if (string.IsNullOrEmpty(resumeSlot))
			{
				resumeSlot = MpSettings.Data.ResumeSlot;
				if (!string.IsNullOrEmpty(resumeSlot))
				{
					MultiplayerState.ResumeHostSlot = resumeSlot;
				}
			}
			if (!string.IsNullOrEmpty(resumeSlot))
			{
				bool lost = !File.Exists(Path.Combine(SaveManager.SavesDirectory, resumeSlot));
				// файл партии пропал, но копии есть: тот же пункт меню ведёт к ним
				if (!lost || PartyBackups.ListFor(MpWorldSave.BackupsDirectory, resumeSlot).Count > 0)
				{
#if GAME_089
					var hostMenuItem = items.Add(MpStrings.Get("mp_resume_title"),
#else
					var hostMenuItem = MainMenuItem.Create(items, MpStrings.Get("mp_resume_title"),
#endif
						lost ? () => MpConfirmDialogs.ShowLanHostWarning(() => PartyBackupsWindow.Open(resumeSlot))
							: () => MpConfirmDialogs.ShowLanHostWarning(ModEntry.ResumeParty));
					if (hostMenuItem != null)
					{
						hostMenuItem.SecondaryText = MpStrings.Get("mp_resume_world");
						if (lost)
						{
							hostMenuItem.SecondaryText = MpStrings.Get("mp_resume_from_backup");
						}
						hostMenuItem.transform.SetSiblingIndex(0);
						// resume-пункт — НЕ реконнект-пункт: раньше он присваивался _reconnectItem
						// с ранним return, и при открытом окне реконнекта Update-патч прятал resume
						// после 120 с и подменял подпись отсчётом; оба пункта живут независимо
					}
				}
				else
				{
					MultiplayerState.ResumeHostSlot = null;
					MpSettings.Data.ResumeSlot = "";
					MpSettings.Save();
				}
			}
			string reconnectMenuHost = MultiplayerState.ReconnectMenuHost;
			if (!string.IsNullOrEmpty(reconnectMenuHost) && Time.realtimeSinceStartup < MultiplayerState.ReconnectMenuUntil)
			{
#if GAME_089
				var reconnectMenuItem = items.Add(MpStrings.Get("mp_reconnect_now"), () =>
#else
				var reconnectMenuItem = MainMenuItem.Create(items, MpStrings.Get("mp_reconnect_now"), () =>
#endif
				{
					string reconnectHost = MultiplayerState.ReconnectMenuHost;
					if (!string.IsNullOrEmpty(reconnectHost))
					{
						MpConfirmDialogs.ShowLanJoinWarning(() =>
						{
							MultiplayerState.ReconnectMenuUntil = 0f;
							JoinByAddress(reconnectHost);
						});
					}
				});
				if (reconnectMenuItem != null)
				{
					reconnectMenuItem.SecondaryText = MpStrings.Get("mp_reconnect_sub", reconnectMenuHost, 0);
					reconnectMenuItem.transform.SetSiblingIndex(0);
					_reconnectItem = reconnectMenuItem;
				}
			}
			else if (!string.IsNullOrEmpty(reconnectMenuHost))
			{
				MultiplayerState.ReconnectMenuHost = null;
			}
			// Успешная миграция раньше удаляла только .sav, оставляя .sav.mpmeta.json.
			// Игра выбирала его для Continue и показывала имя удалённого чекпоинта.
			ModeMigration.CleanupOrphanCheckpointMetadata();
		}
		catch (Exception reconnectError)
		{
			MpLog.Error($"Reconnect menu item failed: {reconnectError.Message}");
		}
	}

	public static void RefreshLiveDialog()
	{
		// Live-статус теперь показывают угловые уведомления, а не старый Dialog.
	}

	private static void ShowNetworkScreen()
	{
		try
		{
			NetworkHomeWindow.Open();
			MpLog.Info($"NetworkHomeWindow opened (menu load #{SharedState.Get<int>("VTMP.MenuLoads")})");
		}
		catch (Exception ex)
		{
			MpLog.Error($"NetworkHomeWindow failed (attempt 1, menu load #{SharedState.Get<int>("VTMP.MenuLoads")}): {ex}");
			// Единственный наблюдаемый случай: NRE внутри AddComponent при открытии из 4-й
			// загрузки меню, за секунды до выхода из игры — похоже на гонку с разборкой сцены.
			// Повтор в следующем кадре лечит гонку; при повторной ошибке уходим в диалоги.
			try
			{
				MultiplayerState.MainThreadActions.Enqueue(() =>
				{
					try
					{
						NetworkHomeWindow.Open();
						MpLog.Info("NetworkHomeWindow recovered on retry (next frame)");
					}
					catch (Exception exRetry)
					{
						MpLog.Error($"NetworkHomeWindow failed (attempt 2, systematic?), falling back to dialogs: {exRetry}");
						ShowFallbackDialog();
					}
				});
			}
			catch (Exception exQueue)
			{
				MpLog.Error($"Retry queue failed: {exQueue.Message}");
				ShowFallbackDialog();
			}
		}
	}

	private static void ShowFallbackDialog()
	{
		try
		{
			GuestConnectWindow.Open();
		}
		catch (Exception ex)
		{
			MpLog.Error($"Fallback connect screen failed: {ex.Message}");
		}
	}

	// реестр авторства клиента — только копия хоста: записи прошлой сессии (после перезапуска хоста мир другой)
	// оставались и расходились с хостом на сотни записей (STATE-CHECK aut: 693 против 1028, плейтест 15.10).
	// Общий для входа через Steam и по TCP/LAN (раньше сброс был только в Steam-пути)
	private static void ResetClientCopies()
	{
		AuthorshipRegistry.Reset();
	}

	// Общая подготовка входа (Steam и TCP/LAN): сброс клиентских копий, клиентская инфраструктура,
	// переход Client/Connecting и стартовый статус. Релизный гейт каждый вход проверяет сам,
	// до этого вызова; null — вход не начат (нет сети).
	private static NetSession BeginClientJoin(string transitionReason, string displayName)
	{
		ResetClientCopies();
		MainMenuEntry.EnsureClientInfrastructure();
		var net = MainMenuEntry.Net;
		if (net == null)
		{
			return null;
		}
		SessionController.ClearHostIntent("joining");
		SessionController.Transition(SessionRole.Client, SessionState.Connecting, transitionReason);
		MultiplayerState.StatusText = MpStrings.Get("mp_me_connecting_to", displayName);
		MultiplayerState.Progress = -1;
		return net;
	}

	// Hello (тип 0, bypass pump) — единая сборка для обоих транспортов; ProtocolVersion, BuildId,
	// ReleaseWatermark, AssemblyHash, Steam-тикет и nonce проверяет хост — поля менять только здесь.
	private static NetMessage BuildHello(string attemptId)
	{
		return new NetMessage
		{
			Type = MsgType.Hello,
			ProtocolVersion = MpLog.Version,
			BuildId = MpLog.BuildId,
			GameVersion = ModCompatibility.GameVersion(),
			ClientSaveHash = GetLocalSaveHash(),
			ReleaseWatermark = VoxelTycoonMP.Net.ReleaseWatermark.Value,
			AssemblyHash = VoxelTycoonMP.AntiTamper.OwnHashHexForHello(),
			SteamId = SteamIdentity.SteamId64,
			SteamAuthTicket = SteamIdentity.TakeTicket(),
			PlayerIdentityGuid = MpSettings.IdentityGuid,
			PlayerName = MpSettings.DisplayName,
			JoinNonce = MultiplayerState.ClientJoinNonce,
			JoinAttemptId = attemptId,
			HasWorldPieces = SaveSync.HoldsWorldPieces
		};
	}

	private static void SendHello(NetSession net, string attemptId, int generation, string displayName)
	{
		MultiplayerState.RestartHostSignalAge();
		net.SendToHost(MpJson.Serialize(BuildHello(attemptId)), generation);
		if (!JoinAttemptChanged(attemptId, generation))
		{
			MultiplayerState.StatusText = MpStrings.Get("mp_me_connected_waiting", displayName);
		}
	}

	// Попытка ведётся, пока мир не начал грузиться: хост может готовить его долго, а обрыв
	// посреди скачивания — повод подключиться заново, а не оставлять окно с «нет движения»
	private static void WatchJoin(NetSession net, string attemptId, int generation, string displayName, string reasonTag)
	{
		var watch = new JoinWatch(MultiplayerState.MonotonicSeconds());
		while (true)
		{
			if (JoinAttemptChanged(attemptId, generation))
			{
				CloseEndedAttempt(attemptId, generation, net, reasonTag);
				return;
			}
			switch (watch.Next(ReadJoinFacts(), MultiplayerState.MonotonicSeconds()))
			{
				case JoinWatch.Step.Done:
					return;
				case JoinWatch.Step.HostSilent:
					MultiplayerState.StatusText = MpStrings.Get("mp_host_silent_seconds", displayName, (int)JoinWatch.HostSilenceSeconds);
					MultiplayerState.Progress = -1;
					FailTerminalJoin(attemptId, generation, net, $"{reasonTag} host silent");
					return;
				case JoinWatch.Step.GiveUp:
					// причину, если её назвал приём мира, не затираем
					if (!NetSession.HasPeer(0))
					{
						MultiplayerState.StatusText = MpStrings.Get("mp_join_link_lost", displayName);
					}
					MultiplayerState.Progress = -1;
					FailTerminalJoin(attemptId, generation, net, $"{reasonTag} retries exhausted");
					return;
				case JoinWatch.Step.Reconnect:
					MpLog.Info($"{reasonTag} join: попытка {watch.Attempts} подключиться заново "
						+ $"(связь={(NetSession.HasPeer(0) ? "есть" : "нет")}, получено {MultiplayerState.ProgressBytes}B)");
					Rejoin(net, attemptId, generation, displayName);
					break;
			}
			Thread.Sleep(200);
		}
	}

	private static JoinWatch.Facts ReadJoinFacts()
	{
		long total = MultiplayerState.TotalBytes;
		long received = MultiplayerState.ProgressBytes;
		var state = SessionController.State;
		return new JoinWatch.Facts
		{
			State = state,
			LinkUp = NetSession.HasPeer(0),
			HostSignalAge = MultiplayerState.HostSignalAge,
			HostSignals = MultiplayerState.HostSignals,
			TransferSilence = Time.realtimeSinceStartup - MultiplayerState.LastProgressAt,
			ReceivedBytes = received,
			AllReceived = state == SessionState.ReceivingCheckpoint && total > 0 && received >= total,
			TransferFailed = state == SessionState.ReceivingCheckpoint && MultiplayerState.Progress < 0
		};
	}

	// Новое соединение и новый Hello той же попытки входа: окно и отмена остаются прежними. Приём
	// прошлой передачи сбрасывает сам поток pump, когда придёт новый оффер
	private static void Rejoin(NetSession net, string attemptId, int generation, string displayName)
	{
		if (NetSession.HasPeer(0))
		{
			NetSession.DisconnectPeer(0, "join retry");
		}
		SessionController.Transition(SessionRole.Client, SessionState.Connecting, "join retry");
		MultiplayerState.Progress = 0;
		MultiplayerState.StatusText = MpStrings.Get("mp_join_retrying", displayName);
		bool connected = false;
		// без Dispose: ответ транспорта может прийти и позже предела ожидания
		var answered = new ManualResetEventSlim(false);
		net.BeginReconnect(5000, ok =>
		{
			connected = ok;
			answered.Set();
		});
		answered.Wait(15000);
		if (!connected || JoinAttemptChanged(attemptId, generation))
		{
			return;
		}
		SteamIdentity.WaitForTicket(60000, () => JoinAttemptChanged(attemptId, generation));
		if (JoinAttemptChanged(attemptId, generation))
		{
			return;
		}
		// хост узнаёт повтор Hello по nonce: новое соединение — новый вход
		MultiplayerState.RegenerateClientJoinNonce();
		SendHello(net, attemptId, generation, displayName);
	}

	// Хост отказал или сеть остановлена: роль гостя снимается вместе с сетью, иначе меню считало
	// сессию живой. Отмену и новую попытку игрока не трогаем — они убирают за собой сами
	private static void CloseEndedAttempt(string attemptId, int generation, NetSession net, string reasonTag)
	{
		if (MultiplayerState.JoinCancelled || MultiplayerState.JoinAttemptId != attemptId
			|| SessionController.State is not (SessionState.Connecting or SessionState.ReceivingCheckpoint))
		{
			return;
		}
		FailTerminalJoin(attemptId, generation, net, $"{reasonTag} refused");
	}

	private static bool JoinAttemptChanged(string attemptId, int generation)
	{
		return MultiplayerState.JoinCancelled
			|| MultiplayerState.JoinAttemptId != attemptId
			|| NetSession.CurrentGeneration != generation;
	}

	// Общий ствол фонового join-потока: stale-проверки, подключение (connect — транспортный шаг,
	// SNS-коннект или StartClient), Steam-тикет, отправка Hello и сопровождение входа до загрузки
	// мира (WatchJoin). Различия путей — только теги логов и имя потока; до выделения это были
	// две построчные копии (JoinPeerViaSteam/JoinPeer), успевшие разойтись в деталях.
	private static void RunJoinAttempt(NetSession net, string displayName, string logTag, string reasonTag, string threadName, Action<int> connect)
	{
		string attemptId = MultiplayerState.JoinAttemptId;
		int generation = NetSession.CurrentGeneration;
		var joinThread = new Thread(() =>
		{
			try
			{
				if (!MultiplayerState.JoinCancelled && attemptId != null)
				{
					if (MultiplayerState.JoinAttemptId != attemptId || NetSession.CurrentGeneration != generation)
					{
						MpLog.Info($"{logTag} join thread: stale before connect ({attemptId}), exiting silently");
					}
					else
					{
						connect(generation);
						// Медленный ответ Steam (на живой машине видели 44 с) не должен превращаться
						// в Hello без билета: хост со Steam такой Hello отвергает. Ждём до 60 с,
						// но отмену/смену попытки замечаем сразу, не блокируя поток на весь срок.
						SteamIdentity.WaitForTicket(60000, () => JoinAttemptChanged(attemptId, generation));
						if (MultiplayerState.JoinCancelled
							|| MultiplayerState.JoinAttemptId != attemptId
							|| NetSession.CurrentGeneration != generation)
						{
							MpLog.Info($"{logTag} join thread: attempt changed during ticket wait, exiting silently (no net.Stop)");
						}
						else
						{
							SendHello(net, attemptId, generation, displayName);
							WatchJoin(net, attemptId, generation, displayName, reasonTag);
						}
					}
				}
			}
			catch (Exception ex)
			{
				MultiplayerState.StatusText = MpStrings.Get("mp_me_connect_failed", displayName, ex.Message);
				MultiplayerState.Progress = -1;
				MpLog.Error($"{logTag} join failed: {ex.Message}");
				FailTerminalJoin(attemptId, generation, net, $"{reasonTag} connect failed");
			}
		})
		{
			IsBackground = true,
			Name = threadName
		};
		joinThread.Start();
	}

	// Вход к хосту по Steam (SNS/P2P). Публичный: лобби-флоу стартует вход через AppDomain-слот
	// "VTMP.BeginSteamJoin" (MainMenuEntry), в т.ч. из другой копии сборки.
	public static void JoinPeerViaSteam(ulong hostSteamId, string displayName)
	{
		if (ModEntry.RefuseIfReleaseBlocked())
		{
			return;
		}
		var net = BeginClientJoin($"join(sns) {hostSteamId}", displayName);
		if (net == null)
		{
			return;
		}
		if (SteamSnsTransport.SteamAvailable && MultiplayerState.JoinAttemptId != null && !MultiplayerState.JoinCancelled)
		{
			// лобби-флоу уже открыл JoinFlowWindow и сгенерировал nonce (BeginLobbyAttempt) —
			// переиспользуем живую попытку; TCP-вход всегда начинает новую (retry попытку обнуляет)
			MultiplayerState.JoinCancelled = false;
			MpLog.Info($"JoinPeerViaSteam: reusing existing attempt {MultiplayerState.JoinAttemptId} (lobby flow)");
		}
		else
		{
			OpenLiveDialog($"steam:{hostSteamId}");
		}
		RunJoinAttempt(net, displayName, "SNS", "sns", "VTMP-Join-SNS", _ => net.ConnectToHostViaSteam(hostSteamId));
	}

	private static void FailTerminalJoin(string attemptId, int generation, NetSession net, string reason)
	{
		try
		{
			if (MultiplayerState.JoinAttemptId == null || !(MultiplayerState.JoinAttemptId != attemptId))
			{
				MultiplayerState.JoinAttemptId = null;
				SessionController.ResetToSolo($"join failed: {reason}");
				net?.StopIfGeneration(generation);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"FailTerminalJoin failed: {ex.Message}");
		}
	}

	public static void JoinByAddress(string address)
	{
		// порт прошлого соединения — только для ТОГО ЖЕ хоста (LastHostPort не привязан к адресу):
		// проба достижимости в Update-патче меряет именно его, и хост может слушать 25567+
		// (StartHost перебирает занятые порты); чужому адресу — дефолтный порт
		int tcpPort = string.Equals(address, NetSession.LastHostAddress, StringComparison.Ordinal) && NetSession.LastHostPort > 0
			? NetSession.LastHostPort
			: NetSession.DefaultPort;
		JoinPeer(new PeerInfo
		{
			Address = address,
			DisplayName = address,
			TcpPort = tcpPort
		});
	}

	// Вход к хосту по TCP/LAN (LAN-пиры, адреса, реконнект); sns:-адрес уходит в Steam-путь.
	private static void JoinPeer(PeerInfo peer)
	{
		if (ModEntry.RefuseIfReleaseBlocked())
		{
			return;
		}
		if (!string.IsNullOrEmpty(peer.Address)
			&& peer.Address.StartsWith("sns:", StringComparison.OrdinalIgnoreCase)
			&& ulong.TryParse(peer.Address.Substring(4).Trim(), out var steamId))
		{
			MpLog.Info($"JoinPeer: sns address {peer.Address} -> SNS join path");
			JoinPeerViaSteam(steamId, peer.DisplayName);
			return;
		}
		var net = BeginClientJoin($"join {peer.Address}", peer.DisplayName);
		if (net == null)
		{
			return;
		}
		MpSettings.RememberHost(peer.Address, peer.DisplayName);
		OpenLiveDialog(peer.Address);
		RunJoinAttempt(net, peer.DisplayName, "TCP", "tcp", "VTMP-Join",
			generation => net.StartClient(peer.Address, peer.TcpPort, 3000, generation));
	}

	private static void OpenLiveDialog(string address = null)
	{
		MultiplayerState.JoinAttemptId = Guid.NewGuid().ToString("N").Substring(0, 8);
		MultiplayerState.RegenerateClientJoinNonce();
		MultiplayerState.JoinCancelled = false;
		MultiplayerState.WorldDownloadedAgain = false;
		MultiplayerState.ProgressBytes = 0;
		MultiplayerState.TotalBytes = 0;
		MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
		string attemptId = MultiplayerState.JoinAttemptId;
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				JoinFlowWindow.Open(attemptId, address);
			}
			catch (Exception ex)
			{
				MpLog.Error($"JoinFlowWindow failed, falling back to dialog: {ex}");
				ShowFallbackLiveDialog();
			}
		});
	}

	private static void ShowFallbackLiveDialog()
	{
		try
		{
			GuestConnectWindow.Open();
		}
		catch (Exception ex)
		{
			MpLog.Error($"Fallback connect screen failed: {ex.Message}");
		}
	}
}

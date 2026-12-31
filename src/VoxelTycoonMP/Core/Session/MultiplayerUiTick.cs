using System;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Побочные тики кадра: HUD и маркеры, рассылка списка игроков, автосейв хоста и горячие клавиши.
// Живёт вместе с ModEntry: следующий мир начинает отсчёт автосейва заново.
internal sealed class MultiplayerUiTick
{
	private float _nextPlayersSync;

	private float _nextHostPingProbe;

	private float _nextAutosaveCheck;

	private float _lastAutosaveAt;

	private readonly Action<NetMessage> _appendPlayerAttempts;

	private readonly Action _tryConvergedClientCacheSave;

	internal MultiplayerUiTick(Action<NetMessage> appendPlayerAttempts, Action tryConvergedClientCacheSave)
	{
		_appendPlayerAttempts = appendPlayerAttempts;
		_tryConvergedClientCacheSave = tryConvergedClientCacheSave;
	}

	internal float LastAutosaveAt => _lastAutosaveAt;

	private void AppendPlayerAttempts(NetMessage roster)
	{
		_appendPlayerAttempts(roster);
	}

	private void TryConvergedClientCacheSave()
	{
		_tryConvergedClientCacheSave();
	}

	internal void TickMultiplayerUi()
	{
		try
		{
			SessionHud.Ensure();
			PresenceMarkers.Ensure();
			if (!SessionContext.Net.IsHost)
			{
				ActionIndicators.Ensure();
				WorldRecovery.Tick();
				// клиентский кэш выключен (ClientCacheEnabled = false) — компилятор вырезает
				// вызов целиком, траты на клиент-кадр нет; перевключение одним const
				// оживит ветку без правок здесь (контракт — SaveManager_Save_Patch)
				if (MultiplayerState.ClientCacheEnabled)
				{
					TryConvergedClientCacheSave();
				}
				PingSync.UpdateClient(SessionContext.Net);
				StatsSync.ClientRequestFullIfNeeded();
			}
			else
			{
				if (Time.unscaledTime >= _nextPlayersSync)
				{
					_nextPlayersSync = Time.unscaledTime + 1f;
					PlayerRegistry.SetSelf(MpSettings.DisplayName, $"#{ColorUtility.ToHtmlStringRGB(MpSettings.PlayerColorOrAuto)}");
					if (Time.unscaledTime >= _nextHostPingProbe)
					{
						_nextHostPingProbe = Time.unscaledTime + 2f;
						PingSync.HostTickProbes(SessionContext.Net, PlayerRegistry.PeerKeys());
					}
					if (SessionContext.Net.HasAudience())
					{
						foreach (int peerKey in PlayerRegistry.PeerKeys())
						{
							// per-peer: настоящий GUID личности в ростере виден только
							// самому владельцу записи (см. PlayerRegistry.HostToMessage)
							var partyState = PlayerRegistry.HostToMessage(peerKey);
							try
							{
								AppendPlayerAttempts(partyState);
							}
							catch (Exception ex)
							{
								MpLog.Dbg($"ModEntry.TickMultiplayerUi: AppendPlayerAttempts failed: {ex.Message}");
							}
							partyState.PlayerId = PlayerRegistry.PlayerIdOfPeer(peerKey);
							NetSession.SendToPeerKey(peerKey, MpJson.Serialize(partyState));
						}
					}
					else
					{
						PlayerRegistry.HostBuildSnapshot();
					}
				}
				TickAutosave();
			}
			TickHotkeys();
		}
		catch (Exception uiError)
		{
			MpLog.Dbg($"TickMultiplayerUi failed: {uiError.Message}");
		}
	}

	private void TickAutosave()
	{
		int autosaveMinutes = MpMeta.Current.AutosaveMinutes;
		// Хост-автосейв мода работает и без аудитории: пока раздача включена,
		// ванильный TryAutosave подавлен, и иначе одиночное ожидание гостя
		// осталось бы вообще без автосейва.
		if (autosaveMinutes <= 0 || MpTaint.Active || SessionContext.Net == null || !SessionContext.Net.IsActive || !SessionContext.Net.IsHost || Time.unscaledTime < _nextAutosaveCheck)
		{
			return;
		}
		_nextAutosaveCheck = Time.unscaledTime + 30f;
		if (_lastAutosaveAt <= 0f || Time.unscaledTime - _lastAutosaveAt >= autosaveMinutes * 60f)
		{
			if (_lastAutosaveAt <= 0f)
			{
				_lastAutosaveAt = Time.unscaledTime;
				return;
			}
			_lastAutosaveAt = Time.unscaledTime;
			SaveRequests.HostSaveNow();
		}
	}

	private void TickHotkeys()
	{
		if (MpUi.IsTyping)
		{
			return;
		}
		try
		{
			if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
			{
				if (MpSettings.Data.ShowChat)
				{
					ChatWindow.Toggle();
				}
			}
			else if (Input.GetKeyDown(KeyCode.Tab) && Input.GetKey(KeyCode.LeftControl))
			{
				PlayersWindow.Open();
			}
			else if (Input.GetKeyDown(KeyCode.Q) && Input.GetKey(KeyCode.LeftAlt))
			{
				PresenceMarkers.SendLookHere();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TickHotkeys failed: {ex.Message}");
		}
	}
}

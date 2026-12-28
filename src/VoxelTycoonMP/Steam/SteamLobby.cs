using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Steamworks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using System.Text;

namespace VoxelTycoonMP;

// Лобби Steam: создание, приглашения друзей, вход по коду и по приглашению.
public static class SteamLobby
{
	private static readonly string SlotLobbyId = "VTMP.Lobby.SteamId";

	private static readonly string SlotJoinCode = "VTMP.Lobby.JoinCode";

	private static readonly string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

	private static readonly string KeyJoinCode = "join_code";

	private static readonly string KeyHostBuild = "host_build";

	private static readonly string KeyHostGame = "host_game";

	private static readonly string KeyModId = "vtmp_mod";

	private static readonly string ModIdValue = "voxeltycoonmp";

	// Мировая копия сборки загружена и не выгружена; приглашение, отложенное до главного меню.
	// Слоты, а не static: подписчик приглашения может жить в любой из копий сборки
	private const string SlotWorldActive = "VTMP.World.Active";

	private const string SlotPendingInvite = "VTMP.Lobby.PendingInvite";

	// AppDomain-shared слоты для ВСЕХ Steam-хендлов: игра перезагружает сборку
	// Assembly.Load(bytes) на каждой постройке меню, у каждой копии свои static —
	// обычные поля дублировали бы регистрации Steam. Поля ниже превращены в свойства
	// c AppDomain-хранилищем: все существующие места чтения/записи работают как раньше,
	// но любая копия видит ОДНИ и ТЕ ЖЕ хендлы (AdGet больше не мёртвый код).
	private static T AdGet<T>(string key) where T : class
	{
		return SharedState.Raw(key) as T;
	}

	private static void AdSet<T>(string key, T value) where T : class
	{
		// null тоже пишем: SetData(key, null) УДАЛЯЕТ слот — иначе ReleaseListeners
		// оставлял бы в хранилище disposed-хендл, и следующая копия получила бы его из AdGet
		SharedState.Set(key, value);
	}

	private static Callback<GameLobbyJoinRequested_t> _joinRequested
	{
		get => AdGet<Callback<GameLobbyJoinRequested_t>>("VTMP.SL._joinRequested");
		set
		{
			AdSet("VTMP.SL._joinRequested", value);
		}
	}

	private static Callback<GameRichPresenceJoinRequested_t> _richPresenceJoinRequested
	{
		get => AdGet<Callback<GameRichPresenceJoinRequested_t>>("VTMP.SL._richPresenceJoinRequested");
		set
		{
			AdSet("VTMP.SL._richPresenceJoinRequested", value);
		}
	}

	private static CallResult<LobbyCreated_t> _lobbyCreated
	{
		get => AdGet<CallResult<LobbyCreated_t>>("VTMP.SL._lobbyCreated");
		set
		{
			AdSet("VTMP.SL._lobbyCreated", value);
		}
	}

	private static CallResult<LobbyMatchList_t> _lobbyMatchList
	{
		get => AdGet<CallResult<LobbyMatchList_t>>("VTMP.SL._lobbyMatchList");
		set
		{
			AdSet("VTMP.SL._lobbyMatchList", value);
		}
	}

	private static CallResult<LobbyEnter_t> _lobbyEnter
	{
		get => AdGet<CallResult<LobbyEnter_t>>("VTMP.SL._lobbyEnter");
		set
		{
			AdSet("VTMP.SL._lobbyEnter", value);
		}
	}

	private static bool _coreReady
	{
		get => SharedState.Get<bool>("VTMP.SL._coreReady");
		set => SharedState.Set("VTMP.SL._coreReady", value);
	}

	private static readonly string SlotLobbyAttempt = "VTMP.Lobby.Attempt";

	private static bool SteamOk => SteamSnsTransport.SteamAvailable;

	public static string JoinCode => SharedState.Get<string>(SlotJoinCode);

	// SlotLobbyId пишется и вошедшему клиенту (OnLobbyEnter), поэтому одного id мало:
	// «лобби хоста» = id есть И эта машина хостит сессию. Без проверки Role свойство
	// true у любого вошедшего в лобби, и хостовые гейты (инвайт/лимит, ShowInviteDialog
	// ниже, код в PlayersWindow) открывались бы клиенту.
	// Role живёт в AppDomain-слоте (SessionController), так что проверка видна из любой копии сборки.
	public static bool IsHostLobbyActive =>
		!string.IsNullOrEmpty(SharedState.Get<string>(SlotLobbyId)) && SessionController.Role == SessionRole.Host;

	private static string CurrentLobbyAttempt => SharedState.Get<string>(SlotLobbyAttempt);

	// Событие обязано жить в AppDomain-слоте, а не в static-поле: подписчик вешается
	// ОДИН раз за процесс первой копией сборки (MainMenuEntry, гейт VTMP.LobbyCodeHooked),
	// а Invoke делает OnLobbyCreated мировой копии — per-copy событие со второй копии пусто,
	// и тост с кодом комнаты терялся. Action<string> — BCL-тип, делегат переживает
	// перезагрузки сборки (паттерн VTMP.BeginSteamJoin / MpUiRoute).
	private static Action<string> _notifyLobbyCode
	{
		get => AdGet<Action<string>>("VTMP.SL._notifyLobbyCode");
		set => AdSet("VTMP.SL._notifyLobbyCode", value);
	}

	public static event Action<string> NotifyLobbyCode
	{
		add => _notifyLobbyCode += value;
		remove => _notifyLobbyCode -= value;
	}

	public struct FriendLobby
	{
		public ulong LobbyId;

		public string FriendName;
	}

	/// <summary>Друзья Steam, которые прямо сейчас раздают игру этого мода: имя друга и его
	/// комната. Вход без кода — по имени. Rich presence «connect» ставит хост при создании лобби.</summary>
	public static List<FriendLobby> GetFriendLobbies()
	{
		var result = new List<FriendLobby>();
		if (!SteamOk)
		{
			return result;
		}
		try
		{
			var appId = SteamUtils.GetAppID();
			int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
			for (int i = 0; i < friendCount; i++)
			{
				var friend = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
				if (!SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t gameInfo) || gameInfo.m_gameID.AppID() != appId)
				{
					continue;
				}
				string connect = SteamFriends.GetFriendRichPresence(friend, "connect");
				if (ulong.TryParse(connect, out ulong lobbyId) && lobbyId != 0)
				{
					result.Add(new FriendLobby
					{
						LobbyId = lobbyId,
						FriendName = SteamFriends.GetFriendPersonaName(friend)
					});
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.GetFriendLobbies failed: {ex.Message}");
		}
		return result;
	}

	public static void ShowInviteDialog()
	{
		try
		{
			if (SteamOk && IsHostLobbyActive && ulong.TryParse(SharedState.Get<string>(SlotLobbyId), out var lobbyId))
			{
				SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(lobbyId));
				MpLog.Info($"LOBBY: invite overlay opened for {lobbyId}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ShowInviteDialog failed: {ex.Message}");
		}
	}

	public static void HostLobby()
	{
		try
		{
			if (!SteamOk)
			{
				MpLog.Info("LOBBY: Steam not available — code join disabled (LAN/TCP continues)");
				return;
			}
			EnsureCore();
			_lobbyCreated = new CallResult<LobbyCreated_t>(OnLobbyCreated);
			var call = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePublic, MpSettings.MaxPlayers);
			_lobbyCreated.Set(call, OnLobbyCreated);
			MpLog.Info("LOBBY: CreateLobby requested");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HostLobby failed: {ex.Message}");
		}
	}

	public static void EnsureListeners()
	{
		EnsureCore();
	}

	public static void ReleaseListeners()
	{
		try
		{
			_joinRequested?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.ReleaseListeners: _joinRequested.Dispose failed: {ex.Message}");
		}
		_joinRequested = null;
		try
		{
			_richPresenceJoinRequested?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.ReleaseListeners: _richPresenceJoinRequested.Dispose failed: {ex.Message}");
		}
		_richPresenceJoinRequested = null;
		_coreReady = false;
	}

	private static void EnsureCore()
	{
		if (!_coreReady)
		{
			_coreReady = true;
			_joinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
			_richPresenceJoinRequested = Callback<GameRichPresenceJoinRequested_t>.Create(OnRichPresenceJoinRequested);
		}
	}

	private static void OnLobbyCreated(LobbyCreated_t result, bool ioFailure)
	{
		try
		{
			if (ioFailure || result.m_eResult != EResult.k_EResultOK)
			{
				MpLog.Error($"LOBBY: create failed: {(ioFailure ? "IO failure" : result.m_eResult.ToString())}");
				return;
			}
			var lobby = new CSteamID(result.m_ulSteamIDLobby);
			string code = GenerateCode();
			bool modIdSet = SteamMatchmaking.SetLobbyData(lobby, KeyModId, ModIdValue);
			// код в данных лобби — ТОЛЬКО ХЕШ: публичное лобби enumerable
			// любым (фильтр vtmp_mod), и сырое join_code/host_steamid уходили
			// в открытые данные. Поиск по коду фильтрует по хешу;
			// host_steamid для джойна не нужен (инвайт несёт Steam сам)
			string joinCodeHash = HashCode(code);
			// сбой хеша → ключ не пишем вовсе: отсутствующий join_code не сматчится
			// ни с одним фильтром поиска, а searchableByCode ниже скроет нерабочий код
			bool joinCodeSet = joinCodeHash != null && SteamMatchmaking.SetLobbyData(lobby, KeyJoinCode, joinCodeHash);
			if (!SteamMatchmaking.SetLobbyData(lobby, KeyHostGame, ModCompatibility.GameVersion()))
			{
				MpLog.Info("LOBBY: версия игры в данные лобби не записалась — гость увидит только версию мода");
			}
			if (!SteamMatchmaking.SetLobbyData(lobby, KeyHostBuild, MpLog.BuildId))
			{
				// без build-метки проверка версии на входе молча пропускается
				MpLog.Dbg("LOBBY: Steam refused host_build lobby data");
			}
			if (!SteamMatchmaking.SetLobbyJoinable(lobby, true))
			{
				MpLog.Error("LOBBY: Steam refused SetLobbyJoinable — clients may fail to enter");
			}
			// лимит могли поменять, пока лобби создавалось
			if (!SteamMatchmaking.SetLobbyMemberLimit(lobby, MpSettings.MaxPlayers))
			{
				MpLog.Info($"LOBBY: Steam refused member limit {MpSettings.MaxPlayers} (host admission still enforces it)");
			}
			SharedState.Set(SlotLobbyId, result.m_ulSteamIDLobby.ToString());
			// поиск по коду матчится по KeyModId+KeyJoinCode: при отказе Steam лобби
			// останется публичным, но ненаходимым — НЕ показываем хосту нерабочий код
			bool searchableByCode = modIdSet && joinCodeSet;
			if (searchableByCode)
			{
				SharedState.Set(SlotJoinCode, code);
			}
			else
			{
				MpLog.Error("LOBBY: Steam refused lobby data (mod id / join code) — searching by code will NOT find this lobby");
			}
			try
			{
				SteamFriends.SetRichPresence("connect", result.m_ulSteamIDLobby.ToString());
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"SteamLobby.OnLobbyCreated: SteamFriends.SetRichPresence failed: {ex.Message}");
			}
			MpLog.Info($"LOBBY created: code {code}, lobby {result.m_ulSteamIDLobby} — share the code with friends");
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					MultiplayerState.StatusText = null;
					if (searchableByCode)
					{
						_notifyLobbyCode?.Invoke(code);
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SteamLobby.OnLobbyCreated failed: {ex.Message}");
				}
			});
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnLobbyCreated failed: {ex.Message}");
		}
	}

	private static string GenerateCode()
	{
		// parameterless Random на Mono сеется от TickCount: два хоста, стартовавшие
		// в один тик, получали бы одинаковый код (фильтр по хешу нашёл бы оба лобби)
		char[] chars = new char[6];
		int n = 0;
		// 256 % 31 = 8: хвостовые байты [248..255] отбрасываем (rejection sampling),
		// иначе первые 8 символов алфавита были бы на 12,5% вероятнее — модульный сдвиг
		int accepted = 256 - 256 % CodeAlphabet.Length;
		while (n < chars.Length)
		{
			var bytes = Guid.NewGuid().ToByteArray();
			for (int i = 0; i < bytes.Length && n < chars.Length; i++)
			{
				if (bytes[i] < accepted)
				{
					chars[n++] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
				}
			}
		}
		return new string(chars);
	}

	/// <summary>стабильный хеш кода комнаты для данных лобби — сырое значение
	/// утекало бы публичному перечислению. 16 hex стабильны между машинами.
	/// При сбое — null: вызыватели не пишут хеш в данные лобби и не фильтруют
	/// по нему (одинаковый сентинел у двух сбойных машин матчил бы чужое лобби).</summary>
	private static string HashCode(string code)
	{
		try
		{
			using var sha = System.Security.Cryptography.SHA256.Create();
			byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes($"vtmp:{code ?? ""}"));
			var sb = new StringBuilder(16);
			for (int i = 0; i < 8; i++)
			{
				sb.Append(bytes[i].ToString("x2"));
			}
			return sb.ToString();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LOBBY HashCode: {ex.Message}");
			return null;
		}
	}

	private static bool JoinInFlight()
	{
		try
		{
			if (MultiplayerState.JoinAttemptId != null && !MultiplayerState.JoinCancelled)
			{
				MpLog.Info("LOBBY join ignored: attempt already in flight");
				return true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.JoinInFlight failed: {ex.Message}");
		}
		return false;
	}

	public static void JoinByLobbyId(ulong lobbyId, string label)
	{
		try
		{
			if (JoinInFlight())
			{
				return;
			}
			string attempt = BeginLobbyAttempt();
			ulong capturedLobbyId = lobbyId;
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					JoinFlowWindow.Open(attempt, $"lobby:{capturedLobbyId}");
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SteamLobby.JoinByLobbyId: JoinFlowWindow.Open failed: {ex.Message}");
				}
			});
			MpLog.Info($"LOBBY: join by lobbyId {lobbyId} ({label})");
			CallResult<LobbyEnter_t>.APIDispatchDelegate onEntered = (r, f) =>
			{
				OnLobbyEnter(r, f, attempt);
			};
			_lobbyEnter = new CallResult<LobbyEnter_t>(onEntered);
			var call = SteamMatchmaking.JoinLobby(new CSteamID(lobbyId));
			_lobbyEnter.Set(call, onEntered);
		}
		catch (Exception ex)
		{
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"JoinByLobbyId failed: {ex.Message}");
		}
	}

	public static void JoinBySteamId(ulong hostSteamId, string label)
	{
		try
		{
			if (JoinInFlight())
			{
				return;
			}
			string attempt = BeginLobbyAttempt();
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					JoinFlowWindow.Open(attempt, $"steam:{hostSteamId}");
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SteamLobby.JoinBySteamId: JoinFlowWindow.Open failed: {ex.Message}");
				}
			});
			MpLog.Info($"LOBBY: direct join by steamId {hostSteamId} ({label})");
			var beginJoin = SharedState.Raw("VTMP.BeginSteamJoin") as Action<ulong, string>;
			if (beginJoin == null)
			{
				// делегат ещё не зарегистрирован: без FailAttempt флаг «join в процессе»
				// застревал навсегда — все следующие попытки молча игнорировались
				MpLog.Error("LOBBY join by steamId: BeginSteamJoin not registered — failing attempt");
				FailAttempt("mp_lobby_join_failed", 0);
				return;
			}
			MultiplayerState.RunOnMainThread(() =>
			{
				if (AttemptValid(attempt) && beginJoin != null)
				{
					beginJoin(hostSteamId, label);
				}
			});
		}
		catch (Exception ex)
		{
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"JoinBySteamId failed: {ex.Message}");
		}
	}

	public static void JoinByCode(string code)
	{
		try
		{
			if (JoinInFlight())
			{
				return;
			}
			string attempt = BeginLobbyAttempt();
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					JoinFlowWindow.Open(attempt, $"code:{code}");
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SteamLobby.JoinByCode: JoinFlowWindow.Open failed: {ex.Message}");
				}
			});
			if (!SteamOk)
			{
				// после BeginLobbyAttempt ранний выход без FailAttempt оставлял
				// JoinAttemptId висеть — все следующие входы молча отбрасывались
				FailAttempt("mp_lobby_no_steam");
				return;
			}
			code = (code ?? "").Trim().ToUpperInvariant();
			if (code.Length != 6)
			{
				FailAttempt("mp_lobby_bad_code");
				return;
			}
			string codeHash = HashCode(code);
			if (codeHash == null)
			{
				// без рабочего хеша поиск по коду не имеет смысла, а фильтр по
				// сбойному значению матчил бы чужое лобби с таким же сбоем
				FailAttempt("mp_lobby_join_failed");
				return;
			}
			EnsureCore();
			CallResult<LobbyMatchList_t>.APIDispatchDelegate onMatchList = (result, ioFailure) =>
			{
				OnLobbyMatchList(result, ioFailure, code, attempt);
			};
			_lobbyMatchList = new CallResult<LobbyMatchList_t>(onMatchList);
			SteamMatchmaking.AddRequestLobbyListStringFilter(KeyModId, ModIdValue, 0);
			SteamMatchmaking.AddRequestLobbyListStringFilter(KeyJoinCode, codeHash, 0);
			SteamMatchmaking.AddRequestLobbyListResultCountFilter(1);
			SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
			var call = SteamMatchmaking.RequestLobbyList();
			_lobbyMatchList.Set(call, onMatchList);
			MpLog.Info($"LOBBY: searching by code {code}");
			SetClientStatus("mp_lobby_searching", code);
		}
		catch (Exception ex)
		{
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"JoinByCode failed: {ex.Message}");
		}
	}

	private static void OnLobbyMatchList(LobbyMatchList_t result, bool ioFailure, string code, string attempt)
	{
		try
		{
			if (!AttemptValid(attempt))
			{
				MpLog.Dbg($"LOBBY: stale match list for {code} (attempt invalidated)");
				return;
			}
			if (ioFailure || result.m_nLobbiesMatching == 0)
			{
				MpLog.Info($"LOBBY: no lobby for code {code}");
				SetClientStatus("mp_lobby_not_found", code);
				InvalidateLobbyAttempt();
				MultiplayerState.JoinAttemptId = null;
				return;
			}
			var lobbyByIndex = SteamMatchmaking.GetLobbyByIndex(0);
			string capturedAttempt = attempt;
			CallResult<LobbyEnter_t>.APIDispatchDelegate onEntered = (r, f) =>
			{
				OnLobbyEnter(r, f, capturedAttempt);
			};
			_lobbyEnter = new CallResult<LobbyEnter_t>(onEntered);
			var call = SteamMatchmaking.JoinLobby(lobbyByIndex);
			_lobbyEnter.Set(call, onEntered);
			MpLog.Info($"LOBBY: joining lobby {lobbyByIndex.m_SteamID}");
		}
		catch (Exception ex)
		{
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"OnLobbyMatchList failed: {ex.Message}");
		}
	}

	private static void OnLobbyEnter(LobbyEnter_t result, bool ioFailure, string attempt = null)
	{
		try
		{
			if (attempt != null && !AttemptValid(attempt))
			{
				MpLog.Info("LOBBY: stale enter result (attempt invalidated) — leaving");
				try
				{
					SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
					return;
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("SteamLobby.OnLobbyEnter near SteamMatchmaking.LeaveLobby", swallowed);
					return;
				}
			}
			if (ioFailure || result.m_EChatRoomEnterResponse != 1)
			{
				MpLog.Error($"LOBBY: enter failed: {(ioFailure ? "IO failure" : result.m_EChatRoomEnterResponse.ToString())}");
				SetClientStatus("mp_lobby_join_failed");
				InvalidateLobbyAttempt();
				MultiplayerState.JoinAttemptId = null;
				return;
			}
			var lobby = new CSteamID(result.m_ulSteamIDLobby);
			string lobbyData = SteamMatchmaking.GetLobbyData(lobby, KeyHostBuild);
			// хоста определяет Steam (владелец лобби), а не поле данных —
			// поле host_steamid в данных лобби не нужно: его отсутствие не должно ломать вход
			var lobbyOwner = SteamMatchmaking.GetLobbyOwner(lobby);
			ulong hostId = lobbyOwner.m_SteamID;
			if (hostId == 0)
			{
				FailAttempt("mp_lobby_join_failed", result.m_ulSteamIDLobby);
				MpLog.Error("LOBBY: no lobby owner — leaving");
				return;
			}
			if (!string.IsNullOrEmpty(lobbyData) && lobbyData != MpLog.BuildId)
			{
				var own = SideVersions.Own;
				var host = new SideVersions(SteamMatchmaking.GetLobbyData(lobby, KeyHostGame), lobbyData);
				MultiplayerState.HostBuildId = host.Build;
				MultiplayerState.HostGameVersion = host.Game;
				SetClientStatus("mp_lobby_build_mismatch", host.Text(own), $"{own.Text(host)}. {MpStrings.Get(own.AdviceKey(host))}");
				MpLog.Error($"LOBBY: build mismatch host={lobbyData} local={MpLog.BuildId}");
				SteamMatchmaking.LeaveLobby(lobby);
				InvalidateLobbyAttempt();
				MultiplayerState.JoinAttemptId = null;
				return;
			}
			SharedState.Set(SlotLobbyId, result.m_ulSteamIDLobby.ToString());
			MpLog.Info($"LOBBY entered: host {hostId} build {lobbyData} — starting join flow");
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					// трактовка attempt==null — как в проверке выше по методу:
					// непрослеживаемый вход не рвём (AttemptValid(null)=false рвал бы)
					if (attempt != null && !AttemptValid(attempt))
					{
						MpLog.Info("LOBBY join: attempt invalidated before connection, leaving");
						try
						{
							SteamMatchmaking.LeaveLobby(new CSteamID(result.m_ulSteamIDLobby));
							return;
						}
						catch (Exception swallowed)
						{
							MpLog.Swallowed("SteamLobby.OnLobbyEnter near SteamMatchmaking.LeaveLobby (#2)", swallowed);
							return;
						}
					}
					if (SharedState.Raw("VTMP.BeginSteamJoin") is not Action<ulong, string> action)
					{
						FailAttempt("mp_lobby_join_failed", result.m_ulSteamIDLobby);
						MpLog.Error("LOBBY join: BeginSteamJoin not registered");
					}
					else
					{
						action(hostId, $"lobby:{result.m_ulSteamIDLobby}");
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"Lobby connect failed: {ex.Message}");
					SetClientStatus("mp_lobby_join_failed");
				}
			});
		}
		catch (Exception ex)
		{
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"OnLobbyEnter failed: {ex.Message}");
		}
	}

	private static void OnRichPresenceJoinRequested(GameRichPresenceJoinRequested_t requested)
	{
		try
		{
			if (!SteamOk)
			{
				return;
			}
			if (SessionController.Role != SessionRole.Off)
			{
				MpLog.Info($"LOBBY: rich presence join ignored — session active ({SessionController.Role})");
			}
			else
			{
				if (JoinInFlight())
				{
					return;
				}
				if (ulong.TryParse(requested.m_rgchConnect, out var deferredLobbyId) && DeferInviteWhileInWorld(deferredLobbyId))
				{
					return;
				}
				string rpAttempt = BeginLobbyAttempt();
				string rgchConnect = requested.m_rgchConnect;
				MpLog.Info($"LOBBY: rich presence join from friend {requested.m_steamIDFriend.m_SteamID} connect={rgchConnect}");
				if (!ulong.TryParse(rgchConnect, out var lobbyId) || lobbyId == 0)
				{
					FailAttempt("mp_lobby_join_failed", 0);
					return;
				}
				ulong rpCapturedLobbyId = lobbyId;
				MultiplayerState.RunOnMainThread(() =>
				{
					try
					{
						JoinFlowWindow.Open(rpAttempt, $"lobby:{rpCapturedLobbyId}");
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"SteamLobby.OnRichPresenceJoinRequested: JoinFlowWindow.Open failed: {ex.Message}");
					}
				});
				var lobby = new CSteamID(lobbyId);
				CallResult<LobbyEnter_t>.APIDispatchDelegate onEntered = (r, f) =>
				{
					OnLobbyEnter(r, f, rpAttempt);
				};
				_lobbyEnter = new CallResult<LobbyEnter_t>(onEntered);
				var call = SteamMatchmaking.JoinLobby(lobby);
				_lobbyEnter.Set(call, onEntered);
			}
		}
		catch (Exception ex)
		{
			// попытка уже могла начаться (BeginLobbyAttempt выше): без FailAttempt
			// JoinAttemptId висел бы и блокировал все следующие входы
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"OnRichPresenceJoinRequested failed: {ex.Message}");
		}
	}

	private static void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t requested)
	{
		try
		{
			if (!SteamOk)
			{
				return;
			}
			if (SessionController.Role != SessionRole.Off)
			{
				MpLog.Info($"LOBBY: invite ignored — session active ({SessionController.Role})");
			}
			else
			{
				if (JoinInFlight())
				{
					return;
				}
				if (DeferInviteWhileInWorld(requested.m_steamIDLobby.m_SteamID))
				{
					return;
				}
				var steamIDLobby = requested.m_steamIDLobby;
				string inviteAttempt = BeginLobbyAttempt();
				ulong capturedLobbyId = steamIDLobby.m_SteamID;
				MultiplayerState.RunOnMainThread(() =>
				{
					try
					{
						JoinFlowWindow.Open(inviteAttempt, $"lobby:{capturedLobbyId}");
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"SteamLobby.OnGameLobbyJoinRequested: JoinFlowWindow.Open failed: {ex.Message}");
					}
				});
				MpLog.Info($"LOBBY: join requested by friend {requested.m_steamIDFriend.m_SteamID} -> lobby {steamIDLobby.m_SteamID}");
				CallResult<LobbyEnter_t>.APIDispatchDelegate onEntered = (r, f) =>
				{
					OnLobbyEnter(r, f, inviteAttempt);
				};
				_lobbyEnter = new CallResult<LobbyEnter_t>(onEntered);
				var call = SteamMatchmaking.JoinLobby(steamIDLobby);
				_lobbyEnter.Set(call, onEntered);
			}
		}
		catch (Exception ex)
		{
			// попытка уже могла начаться (BeginLobbyAttempt выше): без FailAttempt
			// JoinAttemptId висел бы и блокировал все следующие входы
			FailAttempt("mp_lobby_join_failed", 0);
			MpLog.Error($"OnGameLobbyJoinRequested failed: {ex.Message}");
		}
	}

	/// <summary>Мировая копия сборки загружена (true) или выгружена (false). Ставит мировая копия
	/// в начале Initialize и в Deinitialize</summary>
	public static void NoteWorldCopy(bool active)
	{
		SharedState.Set(SlotWorldActive, active);
	}

	// Приглашение, принятое в одиночной игре: вход идёт из главного меню. Запущенный из мира
	// вход разбирал общую очередь писем параллельно с копией меню, а при смене мира его
	// соединение закрывала выгрузка мировой копии. Приглашение запоминается, игроку
	// предлагается сохранить игру и выйти в меню; в меню вход продолжается сам.
	// true — приглашение отложено, вход не начинать
	private static bool DeferInviteWhileInWorld(ulong lobbyId)
	{
		try
		{
			if (lobbyId == 0 || !SharedState.Get<bool>(SlotWorldActive))
			{
				return false;
			}
			SharedState.Set(SlotPendingInvite, lobbyId.ToString(CultureInfo.InvariantCulture));
			MpLog.Info($"LOBBY: invite deferred to the main menu (lobby {lobbyId})");
			MultiplayerState.RunOnMainThread(ShowDeferredInviteDialog);
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"SteamLobby.DeferInviteWhileInWorld failed: {ex.Message}");
			return false;
		}
	}

	private static void ShowDeferredInviteDialog()
	{
		try
		{
			MpCornerNotifications.ShowInvite(null,
				() => VoxelTycoon.CoroutineRunner.Run(SaveAndLeaveToMenu()),
				() => SharedState.Set(SlotPendingInvite, null));
		}
		catch (Exception ex)
		{
			MpLog.Error($"LOBBY: deferred invite dialog failed: {ex.Message}");
			SharedState.Set(SlotPendingInvite, null);
		}
	}

	// Сохранить игру тем же вызовом, что окно сохранения игры: в слот, из которого мир
	// загружен, а для новой игры — под предложенным игрой именем; затем выйти в главное меню.
	// Сбой записи — остаёмся в мире, приглашение снимается. Отложенное приглашение ждёт в слоте
	// до меню (ResumePendingInvite)
	private static IEnumerator SaveAndLeaveToMenu()
	{
		var game = VoxelTycoon.SceneControl.SceneController.Current as VoxelTycoon.Game.GameController;
		if (game == null)
		{
			yield break;
		}
		string slot = MpWorldSave.CurrentSlotFilename;
		VoxelTycoon.Promise<VoxelTycoon.Serialization.ExtendedSaveMetadata> saving;
		if (!string.IsNullOrEmpty(slot))
		{
			saving = game.Save(VoxelTycoon.LazyManager<VoxelTycoon.Serialization.CurrentSaveMetadata>.Current.Name, slot);
		}
		else
		{
			saving = game.Save(VoxelTycoon.Serialization.SaveManager.GetSuggestedSaveName());
		}
		yield return saving;
		if (saving.IsFailed)
		{
			MpLog.Error($"LOBBY: save before leaving to the menu failed: {saving.Exception?.Message}");
			SharedState.Set(SlotPendingInvite, null);
			ModEntry.ShowNotification(MpStrings.Get("mp_invite_save_failed"));
			yield break;
		}
		VoxelTycoon.Helper.GoToMainMenu();
	}

	/// <summary>Главное меню после выхода из одиночной игры: отложенное приглашение продолжает
	/// вход тем же путём, что приглашение, принятое в меню. Вызывается покадрово копией меню;
	/// без отложенного приглашения не делает ничего</summary>
	public static void ResumePendingInvite()
	{
		try
		{
			if (!(SharedState.Raw(SlotPendingInvite) is string pending) || pending.Length == 0)
			{
				return;
			}
			SharedState.Set(SlotPendingInvite, null);
			if (SessionController.Role != SessionRole.Off || !SteamOk
				|| !ulong.TryParse(pending, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lobbyId))
			{
				MpLog.Info("LOBBY: deferred invite dropped — no Steam or a session is already active");
				return;
			}
			JoinByLobbyId(lobbyId, "invite accepted in a solo game");
		}
		catch (Exception ex)
		{
			MpLog.Error($"SteamLobby.ResumePendingInvite failed: {ex.Message}");
		}
	}

	public static void Shutdown()
	{
		try
		{
			if (ulong.TryParse(SharedState.Get<string>(SlotLobbyId), out var lobbyId))
			{
				SteamMatchmaking.LeaveLobby(new CSteamID(lobbyId));
				MpLog.Info($"LOBBY left: {lobbyId}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.Shutdown failed: {ex.Message}");
		}
		SharedState.Set(SlotLobbyId, null);
		SharedState.Set(SlotJoinCode, null);
		try
		{
			SteamFriends.ClearRichPresence();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.Shutdown: SteamFriends.ClearRichPresence failed: {ex.Message}");
		}
		try
		{
			_lobbyCreated?.Cancel();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.Shutdown: _lobbyCreated.Cancel failed: {ex.Message}");
		}
		try
		{
			_lobbyMatchList?.Cancel();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.Shutdown: _lobbyMatchList.Cancel failed: {ex.Message}");
		}
		try
		{
			_lobbyEnter?.Cancel();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SteamLobby.Shutdown: _lobbyEnter.Cancel failed: {ex.Message}");
		}
		_lobbyCreated = null;
		_lobbyMatchList = null;
		_lobbyEnter = null;
		InvalidateLobbyAttempt();
	}

	private static string BeginLobbyAttempt()
	{
		string attemptId = Guid.NewGuid().ToString("N").Substring(0, 8);
		SharedState.Set(SlotLobbyAttempt, attemptId);
		MultiplayerState.JoinAttemptId = attemptId;
		MultiplayerState.RegenerateClientJoinNonce();
		MultiplayerState.JoinCancelled = false;
		return attemptId;
	}

	public static void InvalidateLobbyAttempt()
	{
		SharedState.Set(SlotLobbyAttempt, null);
		MultiplayerState.JoinAttemptId = null;
		MultiplayerState.JoinCancelled = true;
	}

	private static void FailAttempt(string reasonKey, ulong lobbyToLeave = 0)
	{
		try
		{
			SetClientStatus(reasonKey);
			if (lobbyToLeave != 0)
			{
				try
				{
					SteamMatchmaking.LeaveLobby(new CSteamID(lobbyToLeave));
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SteamLobby.FailAttempt: SteamMatchmaking.LeaveLobby failed: {ex.Message}");
				}
			}
			InvalidateLobbyAttempt();
			MultiplayerState.JoinAttemptId = null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"FailAttempt: {ex.Message}");
		}
	}

	private static bool AttemptValid(string attempt)
	{
		if (attempt != null && attempt == CurrentLobbyAttempt && !MultiplayerState.JoinCancelled)
		{
			return MultiplayerState.JoinAttemptId == attempt;
		}
		return false;
	}

	private static void SetClientStatus(string key, object arg0 = null, object arg1 = null)
	{
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				MultiplayerState.StatusText = arg0 == null
					? MpStrings.Get(key)
					: (arg1 == null ? MpStrings.Get(key, arg0) : MpStrings.Get(key, arg0, arg1));
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"SteamLobby.SetClientStatus: MpStrings.Get failed: {ex.Message}");
			}
		});
	}
}

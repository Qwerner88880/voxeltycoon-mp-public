using System;
using System.Collections.Generic;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Список участников сессии: id, имя, цвет, состояние и пинг. Хост ведёт его и рассылает, клиенты получают копию.
public static class PlayerRegistry
{
	public static bool IsKnown(int playerOrActorId)
	{
		try
		{
			// поиск по _snapshot под _gate без копии списка: свойство Players
			// аллоцирует новый List на каждый вызов, а Tick превью зовёт это
			// каждый кадр на каждую удалённую запись
			return Find(playerOrActorId) != null;
		}
		catch
		{
			// сбой проверки ≠ «известен» — fail-closed:
			// исключение открывало проверку любому id
			return false;
		}
	}

	public enum PlayerState : byte
	{
		Playing,
		Joining,
		Recovering
	}

	public sealed class Entry
	{
		public int PlayerId;

		public string Name = "";

		public string ColorHex = "";

		// стабильная личность (MpSettings.PlayerGuid / SteamIdentityRegistry):
		// авторство объектов привязывается к ней, а не к имени/peerKey (переживает реконнект)
		public string IdentityGuid = "";

		public int PingMs = -1;

		public PlayerState State;

		public bool IsHost => PlayerId == HostPlayerId;
	}

	private const int HostPlayerId = 0;

	private static readonly object _gate = new();

	private static readonly Dictionary<int, Entry> _byPeer = new();

	private static List<Entry> _snapshot = new();

	// Одноразовые публичные ключи личностей для провода (только хост). GUID личности —
	// креденшал (в non-Steam заявляющий GUID получает компанию его владельца), поэтому
	// чужие GUID не покидают хост: в PlayersSync и AuthorshipSync каждый пир видит свой
	// GUID настоящим (сравнения «это моя постройка» у клиента продолжают сходиться), а
	// чужие — этим стабильным в пределах сессии ключом, по которому клиент соединяет
	// автора здания с записью ростера. Вид «w» + 32 hex — не совпадает ни с реальным
	// GUID (32 hex), ни с «anon:…»; заявка такого ключа в Hello отклоняется.
	private static readonly Dictionary<string, string> _wireKeys = new();

	private static readonly Entry _self = new()
	{
		PlayerId = HostPlayerId,
		PingMs = 0
	};

	public static List<Entry> Players
	{
		get
		{
			lock (_gate)
			{
				return new List<Entry>(_snapshot);
			}
		}
	}

	public static Entry Find(int playerId)
	{
		lock (_gate)
		{
			for (int i = 0; i < _snapshot.Count; i++)
			{
				if (_snapshot[i].PlayerId == playerId)
				{
					return _snapshot[i];
				}
			}
		}
		return null;
	}

	public static string NameOf(int playerId)
	{
		var player = Find(playerId);
		if (player != null && !string.IsNullOrEmpty(player.Name))
		{
			return player.Name;
		}
		if (playerId != HostPlayerId)
		{
			return MpStrings.Get("mp_fallback_player", playerId);
		}
		return MpStrings.Get("mp_fallback_host");
	}

	public static void SetSelf(string name, string colorHex)
	{
		lock (_gate)
		{
			_self.PlayerId = HostPlayerId;
			_self.Name = name ?? "";
			_self.ColorHex = colorHex ?? "";
			_self.PingMs = 0;
			_self.State = PlayerState.Playing;
		}
	}

	public static void HostAddPeer(int peerKey, int playerId, string name, string colorHex, string identityGuid = null)
	{
		if (peerKey == 0)
		{
			return;
		}
		lock (_gate)
		{
			if (!_byPeer.TryGetValue(peerKey, out var player))
			{
				player = new Entry();
				_byPeer[peerKey] = player;
			}
			player.PlayerId = playerId;
			// ник из сети — санитизированный и ограниченный: rich-text теги
			// игры (<color=..>, <b>) проходили в UI и чат
			string safeName = (name ?? "").Replace("<", "").Replace(">", "").Trim();
			if (safeName.Length > 32)
			{
				safeName = safeName.Substring(0, 32);
			}
			player.Name = UniqueNameLocked(string.IsNullOrWhiteSpace(safeName) ? MpStrings.Get("mp_fallback_player", playerId) : safeName,
				peerKey);
			player.ColorHex = colorHex ?? "";
			if (!string.IsNullOrEmpty(identityGuid))
			{
				player.IdentityGuid = identityGuid;
			}
			else if (string.IsNullOrEmpty(player.IdentityGuid))
			{
				// клиент не прислал личность: одноразовая, чтобы проверки авторства не
				// откатывались на личность хоста
				player.IdentityGuid = $"anon:{Guid.NewGuid():N}";
			}
			player.State = PlayerState.Joining;
		}
	}

	/// <summary>Ник уникален в сессии: раньше клиент мог назваться именем хоста или
	/// другого игрока — в чате, на курсоре и в списке одинаковое имя и тот же цвет
	/// (цвет выводится из имени). Совпадение — суффикс « (2)», « (3)»…</summary>
	private static string UniqueNameLocked(string name, int peerKey)
	{
		string candidate = name;
		for (int suffix = 2; suffix < 100 && NameTakenLocked(candidate, peerKey); suffix++)
		{
			candidate = $"{name} ({suffix})";
		}
		return candidate;
	}

	private static bool NameTakenLocked(string name, int peerKey)
	{
		if (string.Equals(_self.Name, name, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		foreach (var pair in _byPeer)
		{
			if (pair.Key != peerKey && string.Equals(pair.Value.Name, name, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}
		return false;
	}

	public static List<int> PeerKeysInState(PlayerState state)
	{
		var peerKeys = new List<int>();
		lock (_gate)
		{
			foreach (var pair in _byPeer)
			{
				if (pair.Value.State == state)
				{
					peerKeys.Add(pair.Key);
				}
			}
			return peerKeys;
		}
	}

	public static string NameOfPeer(int peerKey)
	{
		lock (_gate)
		{
			return _byPeer.TryGetValue(peerKey, out var player) ? player.Name : null;
		}
	}

	public static string IdentityGuidOfPeer(int peerKey)
	{
		lock (_gate)
		{
			return _byPeer.TryGetValue(peerKey, out var player) ? player.IdentityGuid : null;
		}
	}

	/// <summary>Хост: публичный ключ личности для провода. Чужой GUID на проводе —
	/// утечка креденшала (см. поле _wireKeys); одному GUID всегда один ключ в пределах
	/// сессии, чтобы клиент сводил ростер и авторство одной величиной.</summary>
	public static string WireKeyOf(string identityGuid)
	{
		if (string.IsNullOrEmpty(identityGuid))
		{
			return "";
		}
		lock (_gate)
		{
			if (!_wireKeys.TryGetValue(identityGuid, out var wireKey))
			{
				wireKey = "w" + Guid.NewGuid().ToString("N");
				_wireKeys[identityGuid] = wireKey;
			}
			return wireKey;
		}
	}

	/// <summary>Форма публичного провода-ключа («w» + 32 hex): заявку такого значения
	/// в Hello считаем попыткой подмены — легитимный GUID выглядит иначе.</summary>
	public static bool IsWireKeyShape(string value)
	{
		if (value == null || value.Length != 33 || value[0] != 'w')
		{
			return false;
		}
		for (int i = 1; i < value.Length; i++)
		{
			bool hex = value[i] >= '0' && value[i] <= '9' || value[i] >= 'a' && value[i] <= 'f';
			if (!hex)
			{
				return false;
			}
		}
		return true;
	}

	/// <summary>Хост: GUID уже держит живой (Playing) пир. Две одновременных заявки одного
	/// GUID — как минимум одна чужая: опоздавший получает свежую личность, а не компанию
	/// владельца. Recovering-слот не считается: возвращение его владельца — штатный реконнект.</summary>
	public static bool IsGuidHeldByPlayingPeer(string identityGuid)
	{
		if (string.IsNullOrEmpty(identityGuid))
		{
			return false;
		}
		lock (_gate)
		{
			foreach (var pair in _byPeer)
			{
				if (pair.Value.State == PlayerState.Playing
					&& string.Equals(pair.Value.IdentityGuid, identityGuid, StringComparison.Ordinal))
				{
					return true;
				}
			}
			return false;
		}
	}

	public static void HostSetState(int peerKey, PlayerState state)
	{
		lock (_gate)
		{
			if (_byPeer.TryGetValue(peerKey, out var player))
			{
				player.State = state;
			}
		}
	}

	public static void HostSetPing(int peerKey, int rttMs)
	{
		lock (_gate)
		{
			if (_byPeer.TryGetValue(peerKey, out var player))
			{
				player.PingMs = (rttMs < 0) ? (-1) : rttMs;
			}
		}
	}

	public static void HostRemovePeer(int peerKey)
	{
		lock (_gate)
		{
			_byPeer.Remove(peerKey);
		}
	}

	public static int PeerKeyOf(int playerId)
	{
		lock (_gate)
		{
			foreach (var pair in _byPeer)
			{
				if (pair.Value.PlayerId == playerId)
				{
					return pair.Key;
				}
			}
		}
		return 0;
	}

	public static List<Entry> HostBuildSnapshot()
	{
		var entries = new List<Entry>();
		lock (_gate)
		{
			entries.Add(_self);
			foreach (var pair in _byPeer)
			{
				entries.Add(pair.Value);
			}
			_snapshot = entries;
			// наружу — копия, а не сам _snapshot (как и Players): вызывающий,
			// мутировавший результат, не разрушил бы снапшот читателей
			return new List<Entry>(entries);
		}
	}

	/// <summary>Хост: сообщение PlayersSync для конкретного пира. GUID личности —
	/// креденшал, поэтому настоящий GUID уезжает только получателю (его собственная
	/// запись), все остальные записи — включая личность хоста — идут публичными
	/// wire-ключами (WireKeyOf). Вызывающий обязан слать результат только этому пиру.</summary>
	public static NetMessage HostToMessage(int forPeerKey)
	{
		// снапшот, ownGuid и wire-ключи — под ОДНИМ входом в _gate: при раздельных
		// входах между ними успевал HostRemovePeer(forPeerKey), ownGuid читался null,
		// и собственная запись получателя уезжала с публичным wire-ключом вместо
		// настоящего GUID (клиентские сравнения «это моё» расходились с авторством).
		// Monitor реентерабелен: вложенные вызовы входят в тот же лок
		lock (_gate)
		{
			var entries = HostBuildSnapshot();
			string ownGuid = IdentityGuidOfPeer(forPeerKey);
			var message = new NetMessage
			{
				Type = MsgType.PlayersSync,
				PlayerIds = new int[entries.Count],
				PlayerNames = new string[entries.Count],
				PlayerColors = new string[entries.Count],
				PlayerPings = new int[entries.Count],
				PlayerStates = new byte[entries.Count],
				// имена авторов: клиент сводит автора здания с записью ростера по этому
				// ключу; для своей записи ключ — настоящий GUID (см. резюме метода)
				PlayerIdentityGuids = new string[entries.Count]
			};
			for (int i = 0; i < entries.Count; i++)
			{
				message.PlayerIds[i] = entries[i].PlayerId;
				message.PlayerNames[i] = entries[i].Name ?? "";
				message.PlayerColors[i] = entries[i].ColorHex ?? "";
				message.PlayerPings[i] = entries[i].PingMs;
				message.PlayerStates[i] = (byte)entries[i].State;
				string realGuid = entries[i].PlayerId == HostPlayerId
					? (MpSettings.IdentityGuid ?? "")
					: (entries[i].IdentityGuid ?? "");
				message.PlayerIdentityGuids[i] = !string.IsNullOrEmpty(realGuid) && string.Equals(realGuid, ownGuid, StringComparison.Ordinal)
					? realGuid
					: WireKeyOf(realGuid);
			}
			return message;
		}
	}

	public static List<int> PeerKeys()
	{
		lock (_gate)
		{
			return new List<int>(_byPeer.Keys);
		}
	}

	public static int PlayerIdOfPeer(int peerKey)
	{
		lock (_gate)
		{
			return _byPeer.TryGetValue(peerKey, out var player) ? player.PlayerId : 0;
		}
	}

	public static void ApplyOnClient(NetMessage msg)
	{
		try
		{
			if (msg?.PlayerIds == null)
			{
				return;
			}
			if (msg.PlayerId != 0 && MultiplayerState.MyPlayerId != msg.PlayerId)
			{
				MultiplayerState.MyPlayerId = msg.PlayerId;
				MpLog.Info($"PlayerRegistry: мой PlayerId = {msg.PlayerId}");
			}
			var entries = new List<Entry>(msg.PlayerIds.Length);
			for (int i = 0; i < msg.PlayerIds.Length; i++)
			{
				entries.Add(new Entry
				{
					PlayerId = msg.PlayerIds[i],
					Name = Get(msg.PlayerNames, i) ?? "",
					ColorHex = Get(msg.PlayerColors, i) ?? "",
					IdentityGuid = Get(msg.PlayerIdentityGuids, i) ?? "",
					PingMs = (msg.PlayerPings != null && i < msg.PlayerPings.Length) ? msg.PlayerPings[i] : (-1),
					State = GetState(msg.PlayerStates, i)
				});
			}
			lock (_gate)
			{
				_snapshot = entries;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PlayerRegistry.ApplyOnClient failed: {ex.Message}");
		}
	}

	private static string Get(string[] array, int index)
	{
		if (array == null || index >= array.Length)
		{
			return null;
		}
		return array[index];
	}

	// состояние идёт по сети байтом: значение вне enum (битое сообщение или
	// несовместимый хост) не должно попадать в ростер и участвовать в сравнениях
	// с Playing/Joining/Recovering — нормализуем в Playing, как и при
	// отсутствии массива состояний (аналог bounds-проверки SessionController.State)
	private static PlayerState GetState(byte[] array, int index)
	{
		if (array != null && index < array.Length)
		{
			byte value = array[index];
			if (Enum.IsDefined(typeof(PlayerState), value))
			{
				return (PlayerState)value;
			}
		}
		return PlayerState.Playing;
	}

	public static void Clear()
	{
		lock (_gate)
		{
			_byPeer.Clear();
			_snapshot = new List<Entry>();
			// wire-ключи принадлежат сессии: в новой сессии выдаются заново
			_wireKeys.Clear();
		}
	}
}

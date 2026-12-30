using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Подтверждённые Steam-личности подключённых игроков (только они годятся для белого списка).
// GUID личности заявляет клиент, но присвоить чужой GUID здесь нельзя — см. ResolveGuidLocked
// и ResolvedIdentityGuid: GUID — единственный креденшал личности в non-Steam, и раньше его
// копия из рассылки PlayersSync в свой settings.json давала полный захват компании и
// авторства жертвы без правки DLL. Теперь чужие GUID не публикуются (PlayerRegistry.HostToMessage,
// AuthorshipSync.TranslateForPeer), а Steam-закреплённые переживают рестарт хоста
// (LoadPersisted/PersistedSnapshot + MpMeta, схема 3).
public static class SteamIdentityRegistry
{
	public class IdentityRecord
	{
		public string PlayerIdentityGuid;

		public string PlayerName;

		public DateTime LastSeenUtc;
	}

	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly Dictionary<ulong, IdentityRecord> BySteamId = new();

		public readonly Dictionary<int, ulong> PeerToSteam = new();
	}

	private static readonly WorldData<State> World = new(Gate);

	public static void Bind(int peerKey, ulong steamId, NetMessage hello)
	{
		// тот же Steam-аккаунт уже сидит под другим пиром: это его прежнее (отвалившееся, но ещё не
		// выброшенное по таймауту) соединение — повторный вход. Закрываем старое сразу, иначе в ростере
		// на 10-20 секунд висят «призраки» («SalamandraYT», «SalamandraYT (2)»), а часть сообщений уходит им
		List<int> replaced = null;
		string boundGuid = null;
		lock (Gate)
		{
			foreach (var pair in World.Current.PeerToSteam)
			{
				if (pair.Value == steamId && pair.Key != peerKey)
				{
					replaced ??= new List<int>();
					replaced.Add(pair.Key);
				}
			}
		}
		if (replaced != null)
		{
			foreach (int oldPeer in replaced)
			{
				try
				{
					MpLog.Info($"STEAM identity: peer {oldPeer} replaced by newer connection {peerKey} of steamId {steamId}");
					ForgetPeer(oldPeer);
					// убираем запись пира из реестра хоста ДО закрытия: иначе он числится «готовым и оборвавшимся» —
					// игрок уходит в «Восстановление» на 120 с и хосту показывается вопрос «продолжить без игрока»
					HostPeerRegistry.Remove(oldPeer);
					PlayerRegistry.HostRemovePeer(oldPeer);
					NetSession.DisconnectPeer(oldPeer, "replaced by a newer connection of the same Steam account");
				}
				catch (Exception ex)
				{
					MpLog.Swallowed("SteamIdentityRegistry.Bind: replace old peer", ex);
				}
			}
		}
		lock (Gate)
		{
			if (!World.Current.BySteamId.TryGetValue(steamId, out var record))
			{
				record = new IdentityRecord();
				World.Current.BySteamId[steamId] = record;
			}
			record.PlayerIdentityGuid = ResolveGuidLocked(steamId, peerKey, hello.PlayerIdentityGuid, record);
			boundGuid = record.PlayerIdentityGuid;
			record.PlayerName = hello.PlayerName;
			record.LastSeenUtc = DateTime.UtcNow;
			World.Current.PeerToSteam[peerKey] = steamId;
			MpLog.Info($"STEAM identity bound: peer {peerKey} -> steamId {steamId} ({hello.PlayerName ?? "?"})");
			// закреплённый GUID мог отличаться от заявленного (заявку отклонили выше):
			// ростер этого пира уже мог получить свежую личность до проверки билета —
			// перезаписываем её закреплённой, иначе авторство игрока расходилось бы
			// с привязкой его компании. Пира без PlayerId не трогаем: записи с
			// PlayerId=0 в ростере означали бы самого хоста.
			try
			{
				int playerId = OperationStreams.PlayerIdOf(peerKey);
				if (playerId != 0)
				{
					PlayerRegistry.HostAddPeer(peerKey, playerId, hello.PlayerName, null, record.PlayerIdentityGuid);
				}
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("SteamIdentityRegistry.Bind: roster refresh", ex);
			}
		}
		if (!string.IsNullOrEmpty(boundGuid))
		{
			// До проверки тикета поток мог привязаться к pre-auth claimed GUID;
			// после Bind владелец — подтверждённый SteamId и закреплённый GUID.
			OperationStreams.RebindOwner(peerKey, steamId, boundGuid);
		}
	}

	// Личность — единственный ключ привязки компании и личного авторства, но её GUID
	// присылает сам клиент (settings.json правится блокнотом), поэтому заявка не может
	// перезаписывать чужую личность. Живёт весь срок мира: реестр сбрасывается на
	// загрузку мира/остановку мода, но привязки подтверждённых SteamId восстанавливаются
	// из меты (LoadPersisted, MpMeta схема 3):
	// 1) закрепление: SteamId, однажды получивший GUID, сохраняет его — сброс настроек
	//    не отбирает у игрока его компанию, а «сменить» личность повторным входом нельзя;
	// 2) эксклюзивность: GUID, уже закреплённый за ДРУГИМ подтверждённым SteamId, —
	//    как и GUID ХОСТА (MpSettings.IdentityGuid: хост через Bind никогда не проходит
	//    и записи в BySteamId у него нет) — новому заявителю не выдаётся: он получает
	//    свежий GUID и, как следствие, новую компанию, а не компанию жертвы;
	// 3) суррогаты не принимаются (пункты 4–5 единой политики F031-б, зеркально
	//    ResolvedIdentityGuid): заявка-формы-wire-ключа и GUID живого Playing-пира дают
	//    свежий GUID; Recovering-слот GUID не держит (возврат владельца — штатный случай),
	//    а сам заявитель Playing быть не может — Bind идёт до перевода пира в Playing.
	// Владелец ищется проходом по записям, а не по обратному словарю: личностей не больше
	// числа игроков сессии, а новый static-словарь ронял бы гейт --statics
	private static string ResolveGuidLocked(ulong steamId, int peerKey, string claimed, IdentityRecord record)
	{
		if (!string.IsNullOrEmpty(record.PlayerIdentityGuid))
		{
			if (!string.Equals(record.PlayerIdentityGuid, claimed, StringComparison.Ordinal))
			{
				MpLog.Info(
					$"STEAM identity: steamId {steamId} keeps guid {record.PlayerIdentityGuid}"
					+ $" (peer {peerKey} claimed '{claimed ?? "?"}')");
			}
			return record.PlayerIdentityGuid;
		}
		if (string.IsNullOrEmpty(claimed))
		{
			// личность не заявлена: заводим сразу постоянную (anon-имена в PlayerRegistry
			// одноразовые и не переживают переподключение) — и не пачкаем карту чужим ключом
			claimed = Guid.NewGuid().ToString("N");
		}
		else if (string.Equals(claimed, MpSettings.IdentityGuid, StringComparison.Ordinal))
		{
			// резервирование личности хоста: без этой проверки заявка проходила без
			// конфликта (хоста в BySteamId нет) — ростер получал IdentityGuid хоста,
			// ActorIdentityOfCurrentOp возвращал его же, и host-ветка
			// IsPersonalModifyAllowed (authorHost == actorIdentity) открывала
			// атакующему личные постройки хоста, а его постройки авторизовались на хоста
			MpLog.Info(
				$"STEAM identity: guid {claimed} belongs to the host"
					+ $" — peer {peerKey} (steamId {steamId}) gets a fresh identity");
			claimed = Guid.NewGuid().ToString("N");
		}
		else if (PlayerRegistry.IsWireKeyShape(claimed))
		{
			// wire-ключ — публичный суррогат для провода, своей личностью быть не может:
			// такая заявка означает скопированный с провода чужой ключ
			MpLog.Info(
				$"STEAM identity: claimed guid has wire-key shape"
					+ $" — peer {peerKey} (steamId {steamId}) gets a fresh identity");
			claimed = Guid.NewGuid().ToString("N");
		}
		else if (PlayerRegistry.IsGuidHeldByPlayingPeer(claimed))
		{
			// эксклюзивность в живой сессии: GUID уже держит подключённый Playing-пир,
			// вторая одновременная заявка — как минимум одна чужая; опоздавший получает
			// свежую личность, а не компанию владельца. Recovering-слот не держит GUID:
			// возвращение владельца после обрыва — штатный случай (дедуп снимет слот)
			MpLog.Info(
				$"STEAM identity: guid {claimed} is held by a live peer"
					+ $" — peer {peerKey} (steamId {steamId}) gets a fresh identity");
			claimed = Guid.NewGuid().ToString("N");
		}
		else
		{
			foreach (var pair in World.Current.BySteamId)
			{
				if (pair.Key != steamId && string.Equals(pair.Value.PlayerIdentityGuid, claimed, StringComparison.Ordinal))
				{
					MpLog.Info(
						$"STEAM identity: guid {claimed} already kept by steamId {pair.Key}"
						+ $" — peer {peerKey} (steamId {steamId}) gets a fresh identity");
					claimed = Guid.NewGuid().ToString("N");
					break;
				}
			}
		}
		return claimed;
	}

	// вайтлист обязан читать ТОЛЬКО подтверждённую личность (транспорт/тикет),
	// никогда msg.SteamId напрямую — иначе клиент подделывает Hello.SteamId и проходит мимо списка
	public static ulong SteamIdOf(int peerKey)
	{
		lock (Gate)
		{
			if (World.Current.PeerToSteam.TryGetValue(peerKey, out var steamId))
			{
				return steamId;
			}
		}
		return 0;
	}

	// Личность для ростера/компании. Записи ищутся только по ПОДТВЕРЖДЁННОМУ для этого
	// пира SteamId (PeerToSteam): hello.SteamId — заявленное значение, и поиск по нему
	// отдавал закреплённый GUID жертвы любому, знающему её SteamId, ещё до проверки
	// билета. Проверенной записи нет — работает заявка клиента по правилам ниже.
	public static string ResolvedIdentityGuid(NetMessage hello, int peerKey)
	{
		lock (Gate)
		{
			World.Current.PeerToSteam.TryGetValue(peerKey, out ulong verifiedSteamId);
			if (verifiedSteamId != 0 && World.Current.BySteamId.TryGetValue(verifiedSteamId, out var record))
			{
				return record.PlayerIdentityGuid ?? hello.PlayerIdentityGuid;
			}
			string claimed = hello != null ? hello.PlayerIdentityGuid : null;
			if (string.IsNullOrEmpty(claimed))
			{
				// личность не заявлена: заводим сразу постоянную (anon-имена в PlayerRegistry
				// одноразовые и не переживают переподключение) — и не пачкаем карту чужим ключом
				return Guid.NewGuid().ToString("N");
			}
			if (string.Equals(claimed, MpSettings.IdentityGuid, StringComparison.Ordinal))
			{
				// резервирование личности хоста: без этой проверки заявка проходила без
				// конфликта (хоста в BySteamId нет) — ростер получал IdentityGuid хоста,
				// ActorIdentityOfCurrentOp возвращал его же, и host-ветка
				// IsPersonalModifyAllowed (authorHost == actorIdentity) открывала
				// атакующему личные постройки хоста, а его постройки авторизовались на хоста
				MpLog.Info($"STEAM identity: guid {claimed} belongs to the host — peer {peerKey} gets a fresh identity");
				return Guid.NewGuid().ToString("N");
			}
			if (PlayerRegistry.IsWireKeyShape(claimed))
			{
				// wire-ключ — публичный суррогат для провода, своей личностью быть не может:
				// такая заявка означает скопированный с провода чужой ключ
				MpLog.Info($"STEAM identity: claimed guid has wire-key shape — peer {peerKey} gets a fresh identity");
				return Guid.NewGuid().ToString("N");
			}
			if (PlayerRegistry.IsGuidHeldByPlayingPeer(claimed))
			{
				// эксклюзивность в живой сессии: GUID уже держит подключённый Playing-пир,
				// вторая одновременная заявка — как минимум одна чужая; опоздавший получает
				// свежую личность, а не компанию владельца. Recovering-слот не держит GUID:
				// возвращение владельца после обрыва — штатный случай (дедуп снимет слот)
				MpLog.Info($"STEAM identity: guid {claimed} is held by a live peer — peer {peerKey} gets a fresh identity");
				return Guid.NewGuid().ToString("N");
			}
			// персистентная привязка важнее заявки: GUID, закреплённый за ДРУГИМ SteamId
			// (живым или из меты мира — LoadPersisted), новому заявителю не выдаётся.
			// Ищем проходом по записям: личностей не больше числа игроков сессии, а новый
			// static-словарь ронял бы гейт --statics
			foreach (var pair in World.Current.BySteamId)
			{
				if (pair.Key != verifiedSteamId
					&& string.Equals(pair.Value.PlayerIdentityGuid, claimed, StringComparison.Ordinal))
				{
					MpLog.Info(
						$"STEAM identity: guid {claimed} is kept by steamId {pair.Key}"
							+ $" — peer {peerKey} (verified steamId {verifiedSteamId}) gets a fresh identity");
					return Guid.NewGuid().ToString("N");
				}
			}
			return claimed;
		}
	}

	/// <summary>Хост: восстановить персистентные привязки steamId→guid из меты мира
	/// (MpMeta, схема 3). Прошедшие без записи в BySteamId — как новые: их GUID решит
	/// заявка/закрепление. Живые записи сессии не затираются.</summary>
	public static void LoadPersisted(List<MpMeta.IdentityEntry> entries)
	{
		if (entries == null)
		{
			return;
		}
		int loaded = 0;
		lock (Gate)
		{
			foreach (var entry in entries)
			{
				if (entry == null || entry.SteamId == 0 || string.IsNullOrEmpty(entry.Guid))
				{
					continue;
				}
				if (World.Current.BySteamId.TryGetValue(entry.SteamId, out var live) && !string.IsNullOrEmpty(live.PlayerIdentityGuid))
				{
					continue;
				}
				World.Current.BySteamId[entry.SteamId] = new IdentityRecord
				{
					PlayerIdentityGuid = entry.Guid,
					PlayerName = entry.Name,
					LastSeenUtc = DateTime.UtcNow
				};
				loaded++;
			}
		}
		if (loaded > 0)
		{
			MpLog.Info($"STEAM identity: {loaded} persisted binding(s) restored from world meta");
		}
	}

	/// <summary>Хост: снимок подтверждённых привязок для меты мира. Non-Steam-личности не
	/// входят: их SteamId=0 неотличим от заявителя, персистентность ничего не защищает
	/// (их защита — закрытый провод F031-а и эксклюзивность живой сессии).</summary>
	public static List<MpMeta.IdentityEntry> PersistedSnapshot()
	{
		var entries = new List<MpMeta.IdentityEntry>();
		lock (Gate)
		{
			foreach (var pair in World.Current.BySteamId)
			{
				if (pair.Key != 0 && !string.IsNullOrEmpty(pair.Value.PlayerIdentityGuid))
				{
					entries.Add(new MpMeta.IdentityEntry
					{
						Guid = pair.Value.PlayerIdentityGuid,
						SteamId = pair.Key,
						Name = pair.Value.PlayerName ?? ""
					});
				}
			}
		}
		return entries;
	}

	public static void ForgetPeer(int peerKey)
	{
		lock (Gate)
		{
			World.Current.PeerToSteam.Remove(peerKey);
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			World.Reset();
		}
	}
}

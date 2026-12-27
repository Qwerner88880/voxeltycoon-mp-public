using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace VoxelTycoonMP.Net;

/// <summary>Хост: гости, которым ещё не отправлен мир. Соединение гостя, ждущего ответа хоста или
/// своей очереди, не рвётся: он сообщил о себе один раз и дальше только ждёт, а хост раз в
/// несколько секунд напоминает, что происходит. До допуска такой гость остаётся недопущенным —
/// мира, команд и рассылок он не получает.
/// Состояния раздаёт поток pump (главный поток на время сохранения мира стоит), решения
/// принимает главный поток, поэтому доступ — под замком.</summary>
internal sealed class JoinDoor
{
	internal sealed class Guest
	{
		public int PeerKey;

		// 0 — личность Steam не подтверждена (LAN без Steam)
		public ulong SteamId;

		public string PlayerName;

		public NetMessage Hello;

		public string Phase;

		public double Since;

		public double NextStatusAt;
	}

	internal const int MaxWaiting = 8;

	// чаще, чем гость успевает усомниться: он ждёт известий от хоста не меньше 15 с
	internal const double StatusEverySeconds = 3.0;

	internal const double HostAnswerLimitSeconds = 300.0;

	// тот же предел, что у входа, который держит очередь (CapacityOf)
	internal const double QueueLimitSeconds = 900.0;

	// сохранение и сжатие самого большого виденного мира — около 20 с; дальше гость
	// перестаёт получать «готовлю» и сам решает, что хост завис
	internal const double PreparingLimitSeconds = 600.0;

	// после «Отклонить» новый запрос того же аккаунта хосту не показывается
	internal const double DeclineMemorySeconds = 60.0;

	private readonly object _gate = new();

	private readonly List<Guest> _guests = new();

	private readonly Dictionary<ulong, double> _declinedAt = new();

	// часы подменяются в тестах; Time.* Unity недоступен потоку pump
	internal Func<double> Clock = () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

	/// <summary>Гость ждёт у двери. false — мест для ожидания нет. replacedPeerKey — прежнее
	/// соединение того же аккаунта (0 — не было): его место занял новый запрос.</summary>
	public bool Hold(int peerKey, ulong steamId, string playerName, NetMessage hello, string phase, out int replacedPeerKey)
	{
		replacedPeerKey = 0;
		lock (_gate)
		{
			double now = Clock();
			var same = _guests.Find(g => g.PeerKey == peerKey);
			if (same != null)
			{
				same.Hello = hello ?? same.Hello;
				if (same.Phase != phase)
				{
					same.Phase = phase;
					same.Since = now;
					same.NextStatusAt = now;
				}
				return true;
			}
			if (steamId != 0)
			{
				var previous = _guests.Find(g => g.SteamId == steamId);
				if (previous != null)
				{
					replacedPeerKey = previous.PeerKey;
					_guests.Remove(previous);
				}
			}
			if (phase != JoinPhase.Preparing && WaitingCount() >= MaxWaiting)
			{
				return false;
			}
			_guests.Add(new Guest
			{
				PeerKey = peerKey,
				SteamId = steamId,
				PlayerName = playerName,
				Hello = hello,
				Phase = phase,
				Since = now,
				NextStatusAt = now
			});
			return true;
		}
	}

	private int WaitingCount()
	{
		int count = 0;
		foreach (var guest in _guests)
		{
			if (guest.Phase != JoinPhase.Preparing)
			{
				count++;
			}
		}
		return count;
	}

	/// <summary>Соединение ждёт у двери (ответа хоста или очереди).</summary>
	public bool IsWaiting(int peerKey)
	{
		lock (_gate)
		{
			return _guests.Exists(g => g.PeerKey == peerKey && g.Phase != JoinPhase.Preparing);
		}
	}

	/// <summary>Чего ждёт это соединение; null — у двери его нет.</summary>
	public string PhaseOf(int peerKey)
	{
		lock (_gate)
		{
			return _guests.Find(g => g.PeerKey == peerKey)?.Phase;
		}
	}

	public bool Forget(int peerKey)
	{
		lock (_gate)
		{
			return _guests.RemoveAll(g => g.PeerKey == peerKey) > 0;
		}
	}

	/// <summary>Гости у двери в порядке прихода (снимок).</summary>
	public List<Guest> Waiting()
	{
		lock (_gate)
		{
			return _guests.FindAll(g => g.Phase != JoinPhase.Preparing);
		}
	}

	public Guest WaitingBySteamId(ulong steamId)
	{
		lock (_gate)
		{
			return steamId == 0 ? null : _guests.Find(g => g.SteamId == steamId && g.Phase != JoinPhase.Preparing);
		}
	}

	/// <summary>Хост так и не ответил (или очередь не дошла): таких гостей пора отпустить.</summary>
	public bool IsExpired(Guest guest)
	{
		double limit = guest.Phase == JoinPhase.Queue ? QueueLimitSeconds : HostAnswerLimitSeconds;
		return Clock() - guest.Since >= limit;
	}

	/// <summary>Кому сейчас напомнить, что происходит; срок следующего напоминания сдвинут.</summary>
	public List<KeyValuePair<int, string>> DueStatuses()
	{
		List<KeyValuePair<int, string>> due = null;
		lock (_gate)
		{
			if (_guests.Count == 0)
			{
				return null;
			}
			double now = Clock();
			_guests.RemoveAll(g => g.Phase == JoinPhase.Preparing && now - g.Since >= PreparingLimitSeconds);
			foreach (var guest in _guests)
			{
				if (now < guest.NextStatusAt)
				{
					continue;
				}
				guest.NextStatusAt = now + StatusEverySeconds;
				(due ??= new List<KeyValuePair<int, string>>()).Add(new KeyValuePair<int, string>(guest.PeerKey, guest.Phase));
			}
		}
		return due;
	}

	public void NoteDeclined(ulong steamId)
	{
		lock (_gate)
		{
			_declinedAt[steamId] = Clock();
		}
	}

	public bool RecentlyDeclined(ulong steamId)
	{
		lock (_gate)
		{
			return _declinedAt.TryGetValue(steamId, out double at) && Clock() - at < DeclineMemorySeconds;
		}
	}
}

using System;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Гость в меню: что делать входу, пока мир не начал грузиться, — ждать, подключиться
/// заново или признать неудачу. Раньше вход ждал мир 20 секунд и сдавался, хотя хост сохранял
/// большой мир дольше, а обрыв посреди скачивания не замечал никто. Чистая логика: время и
/// состояние приходят снаружи (patchtest --join).</summary>
internal sealed class JoinWatch
{
	internal enum Step
	{
		Wait,

		/// <summary>Мир начал грузиться либо попытку уже закончил кто-то другой.</summary>
		Done,

		/// <summary>Связь есть, но хост не подаёт известий.</summary>
		HostSilent,

		/// <summary>Связь пропала или мир перестал приходить — подключаться заново.</summary>
		Reconnect,

		/// <summary>Повторы кончились.</summary>
		GiveUp
	}

	internal struct Facts
	{
		public SessionState State;

		public bool LinkUp;

		// с последнего Hello или известия хоста
		public double HostSignalAge;

		// сколько известий хоста пришло: свой Hello движением вперёд не считается
		public int HostSignals;

		// с последней принятой части мира
		public double TransferSilence;

		public long ReceivedBytes;

		public bool AllReceived;

		public bool TransferFailed;
	}

	// Хост сообщает о себе раз в 3 с, пока готовит мир; до первого известия он может сам
	// стоять на автосохранении большого мира (в логах — до 20 с)
	internal const double HostSilenceSeconds = 40.0;

	// Выше терпения хоста: он до минуты ждёт заполненный канал Steam на каждую часть мира, и
	// медленная, но живая передача не должна начинаться заново
	internal const double TransferSilenceSeconds = 75.0;

	// Сколько подключаться заново без единого движения вперёд
	internal const double GiveUpSeconds = 120.0;

	// Мир пришёл целиком, но не прошёл проверку или не записался: ещё две попытки
	internal const int MaxFailedTransfers = 2;

	private double _advancedAt;

	private int _hostSignals = -1;

	private long _receivedBytes;

	private int _failedTransfers;

	private int _attempts;

	private double _nextAttemptAt;

	internal JoinWatch(double now)
	{
		_advancedAt = now;
	}

	internal int Attempts => _attempts;

	internal Step Next(Facts facts, double now)
	{
		if (facts.State != SessionState.Connecting && facts.State != SessionState.ReceivingCheckpoint)
		{
			return Step.Done;
		}
		NoteAdvance(facts, now);
		if (facts.State == SessionState.ReceivingCheckpoint && facts.TransferFailed)
		{
			return ++_failedTransfers > MaxFailedTransfers ? Step.GiveUp : RetryNow(now);
		}
		// всё получено — мир распаковывается и проверяется, связь для этого не нужна
		if (facts.AllReceived)
		{
			return Step.Wait;
		}
		if (!facts.LinkUp)
		{
			if (now - _advancedAt >= GiveUpSeconds)
			{
				return Step.GiveUp;
			}
			return now >= _nextAttemptAt ? RetryNow(now) : Step.Wait;
		}
		if (facts.State == SessionState.Connecting)
		{
			if (facts.HostSignalAge < HostSilenceSeconds)
			{
				return Step.Wait;
			}
			// соединение Steam «поднимается» и к пропавшему хосту: после обрыва молчание — ещё одна
			// неудачная попытка, а не приговор
			return _attempts > 0 && now - _advancedAt < GiveUpSeconds ? RetryNow(now) : Step.HostSilent;
		}
		return facts.TransferSilence >= TransferSilenceSeconds ? RetryNow(now) : Step.Wait;
	}

	// Движение вперёд — новое известие хоста или новые байты мира: от него отсчитываются
	// и терпение, и пауза между попытками
	private void NoteAdvance(Facts facts, double now)
	{
		bool advanced = _hostSignals >= 0 && facts.HostSignals != _hostSignals
			|| facts.ReceivedBytes > _receivedBytes;
		_hostSignals = facts.HostSignals;
		_receivedBytes = facts.ReceivedBytes;
		if (advanced)
		{
			_advancedAt = now;
			_attempts = 0;
			_nextAttemptAt = 0.0;
		}
	}

	private Step RetryNow(double now)
	{
		_attempts++;
		_nextAttemptAt = now + Math.Min(10.0, Math.Pow(2.0, Math.Min(4, _attempts)));
		return Step.Reconnect;
	}
}

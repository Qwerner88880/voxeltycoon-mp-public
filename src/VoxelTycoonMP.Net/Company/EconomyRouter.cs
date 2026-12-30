using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Журнал денежных событий хоста: выдаёт номера и помнит недавние, чтобы одно списание не применилось дважды.
public static class EconomyRouter
{
	public enum Category
	{
		Build,
		DemolishRefund,
		Terrain,
		VehicleBuy,
		VehicleSell,
		Maintenance,
		Trade,
		Loan,
		Research,
		Region,
		Other
	}

	public sealed class LedgerEvent
	{
		public long EventId;

		public string CompanyGuid;

		public Category Category;

		public double Amount;

		public string Source;

		public double WorldSeq;
	}

	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly LinkedList<LedgerEvent> Recent = new();

		// индекс id из Recent: Post не пускает дубли в окно, поэтому множество уникально,
		// и проверка «уже проводили?» — O(1) вместо линейного прохода по списку
		public readonly HashSet<long> RecentIds = new();
	}

	private static readonly PartyData<State> Party = new(Gate);

	private const int Window = 2000;

	// живёт весь процесс: номера вне операций не должны повторяться
	private static long _nextAllocatedId;

	// Краш-реплей доверяет журналу: его операции уже провели деньги на живом хосте, а
	// номера их записей собраны из заявленных клиентом полей. Проверять по ним нечего, а
	// леджер после краша пуст: чужая операция с тем же номером уходила бесплатно, номер,
	// занятый соседом заранее, не давал восстановить легитимную покупку
	private static bool TrustingJournal => ModEntry.ReplayingJournal;

	/// <summary>Выделенный id для вне-операционных списаний (сигналы и т.п.):
	/// диапазон (1&lt;&lt;62)+ не пересекается ни с (player&lt;&lt;40)|opSeq, ни с голым opSeq —
	/// раньше счётчик сигналов занимал общий малый диапазон и дедуп пожирал чужие события.</summary>
	public static long AllocateEventId()
	{
		lock (Gate)
		{
			return (1L << 62) + ++_nextAllocatedId;
		}
	}

	/// <summary>Проверка «уже проводили?» без записи — для дедупа ДО мутации.</summary>
	public static bool Contains(long eventId)
	{
		if (eventId == 0 || TrustingJournal)
		{
			return false;
		}
		lock (Gate)
		{
			return Party.Current.RecentIds.Contains(eventId);
		}
	}

	public static bool Post(long eventId, string companyGuid, Category category, double amount, string source)
	{
		if (eventId == 0 || TrustingJournal)
		{
			return true;
		}
		lock (Gate)
		{
			if (Party.Current.RecentIds.Contains(eventId))
			{
				return false;
			}
			var ledgerEvent = new LedgerEvent
			{
				EventId = eventId,
				CompanyGuid = companyGuid,
				Category = category,
				Amount = amount,
				Source = source,
				WorldSeq = OperationStreams.WorldSeq
			};
			Party.Current.Recent.AddLast(ledgerEvent);
			Party.Current.RecentIds.Add(eventId);
			while (Party.Current.Recent.Count > Window)
			{
				Party.Current.RecentIds.Remove(Party.Current.Recent.First.Value.EventId);
				Party.Current.Recent.RemoveFirst();
			}
			return true;
		}
	}

	public static void Clear()
	{
		Party.Reset();
	}
}

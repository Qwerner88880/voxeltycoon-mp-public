using System;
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

	private static readonly LinkedList<LedgerEvent> Recent = new();

	// индекс id из Recent: Post не пускает дубли в окно, поэтому множество уникально,
	// и проверка «уже проводили?» — O(1) вместо линейного прохода по списку
	private static readonly HashSet<long> RecentIds = new();

	private const int Window = 2000;

	private static long _nextEventId;

	// отдельный счётчик для AllocateEventId: раньше он ++_nextEventId, который Post
	// ещё и подтягивал Math.Max до значения (1<<62)+1 — второй Allocate уже переполнял
	// long и уходил в отрицательные id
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
			return RecentIds.Contains(eventId);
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
			if (RecentIds.Contains(eventId))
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
			Recent.AddLast(ledgerEvent);
			RecentIds.Add(eventId);
			while (Recent.Count > Window)
			{
				RecentIds.Remove(Recent.First.Value.EventId);
				Recent.RemoveFirst();
			}
			_nextEventId = Math.Max(_nextEventId, eventId);
			return true;
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			Recent.Clear();
			RecentIds.Clear();
			_nextEventId = 0;
		}
	}
}

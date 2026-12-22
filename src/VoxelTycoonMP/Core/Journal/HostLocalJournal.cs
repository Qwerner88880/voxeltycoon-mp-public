using System;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Журнал хост-локальных экономических действий (E-04).
/// Такие действия (контракты, займы, фонды, HQ, место на месторождении, наука, регион)
/// идут мимо конвейера операций клиентов и не попадают в CompleteHostOperation.
/// Единая точка: выдать WorldSeq, проставить его в сообщение и записать в OpJournal
/// с доверенным заголовком HostLocal (MainRecord хоста, без nonce). В краш-реплее
/// запись применяется тем же обработчиком интента, поэтому данных сообщения должно
/// хватать для воспроизведения действия.</summary>
internal static class HostLocalJournal
{
	/// <summary>Действие применяет живой хост (в т.ч. без подключённых клиентов:
	/// HasAudience не требуется). false — соло/неактивная сеть (там не журналируются
	/// и остальные host-local действия: постройки, пути, рельеф), активный клиент
	/// (его действие уходит хосту интентом), краш-реплей (журнал уже читается) или
	/// открытая операция (гостевой интент запишет CompleteHostOperation от актора
	/// пира — здесь была бы вторая запись и второй seq).</summary>
	internal static bool Eligible
	{
		get
		{
			if (ModEntry.ReplayingJournal || MpOpContext.CurrentOpSeq != 0)
			{
				return false;
			}
			var net = ModEntry.Net;
			return net != null && net.IsActive && net.IsHost;
		}
	}

	/// <summary>Записать host-local сообщение в OpJournal под новым WorldSeq.
	/// Сообщение получает OpSeq/WorldSeq записи: в реплее BeginReplay выставит по ним
	/// контекст операции, а уникальный OpSeq не даст леджеру схлопнуть две записи.
	/// Возвращает true, если запись сделана (или хотя бы поставлена в очередь писателя).</summary>
	internal static bool Append(NetMessage message, string what)
	{
		if (message == null || !Eligible)
		{
			return false;
		}
		try
		{
			OperationStreams.BumpWorldSeq();
			long seq = OperationStreams.WorldSeq;
			message.OpSeq = seq;
			message.WorldSeq = seq;
			// E-03: host-local действие тоже должно нести момент операции и цену
			// (если обработчик-патч успел её зафиксировать до мутации), иначе
			// crash-реплей пересчитает сроки/стоимость по состоянию сейва.
			double timeDays = -1.0;
			double price = MpOpContext.JournalOpPriceOrNull ?? -1.0;
			double now = ContractRegistry.NowDays();
			if (now >= 0.0 && !double.IsNaN(now) && !double.IsInfinity(now))
			{
				timeDays = now;
			}
			// Заголовок актора — только доверенный HostLocal: MainRecord хоста без nonce.
			// CaptureJournalActor() в этом состоянии дал бы то же самое, но явный снимок
			// не зависит от того, что осталось в контексте после прошлой операции.
			OpJournal.Append(seq, MpJson.Serialize(message),
				new MpOpContext.JournalActor(0, CompanyRegistry.MainRecord?.Guid ?? "", "", hostLocal: true,
					(timeDays, price)));
			MpLog.Dbg($"HOSTLOCAL-JOURNAL {what}: seq={seq} type={message.Type}");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"HostLocalJournal.Append({what}) failed: {ex.Message}");
			return false;
		}
		finally
		{
			MpOpContext.ClearHostLocalJournalMeta();
		}
	}
}

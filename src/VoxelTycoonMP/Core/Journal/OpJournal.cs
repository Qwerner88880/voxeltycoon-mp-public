using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Журнал применённых операций хоста (краш-безопасность).
/// Записи: worldSeq (глобальная версия мира, растёт на каждую применённую op) + json op.
/// На диск — фоновым потоком (авто-флеш по сигналу Append и секундному тику); автосейв усекает журнал до seq сейва.
/// При старте мира записи с seq > BaseWorldSeq сейва реплеятся — потери между автосейвами
/// восстанавливаются. Реконнект клиента журналом не обслуживается (реплей удалён,
/// SaveSync.Send): отставание кэша = полная передача сейва.</summary>
public static class OpJournal
{
	private sealed class Entry
	{
		public long Seq;

		public string Json;

		public bool HasHeader;

		public int ActorPlayerId;

		public string ActorCompanyGuid;

		public string Nonce;

		public bool HostLocal;

		// Метаданные экономической операции (игровые дни и списанная цена): -1 — не записаны
		// (старый журнал или неэкономическая операция).
		public double TimeDays = -1.0;

		public double Price = -1.0;
	}

	/// <summary>Запись краш-реплея вместе с доверенным заголовком актора.
	/// HasHeader=false — журнал старого формата (актора нет, контекст fail-closed).</summary>
	public sealed class ReplayEntry
	{
		public long Seq;

		public string Json;

		public bool HasHeader;

		public int ActorPlayerId;

		public string ActorCompanyGuid;

		public string Nonce;

		public bool HostLocal;

		public double TimeDays = -1.0;

		public double Price = -1.0;
	}

	private static readonly object _gate = new();

	private static readonly List<Entry> _committed = new();

	// Символьная оценка удерживаемых в памяти журнальных JSON (строка .NET ≈ 2 байта/char):
	// MaxEntries ограничивает только число записей; без этого предела команда с большим
	// неиспользуемым полем (до 8 МиБ) × 4096 давала десятки ГиБ.
	private static long _retainedChars;

	private static string _journalPath;

	private static Thread _writer;

	private static int _writerGeneration;

	private static int _running;

	// сигнал немедленного флеша: Append будит писателя вместо ожидания секундного тика —
	// окно потери при краше сжимается с 1с до миллисекунд
	private static readonly AutoResetEvent _flushSignal = new(false);

	private const int MaxEntries = 4096;

	private const long MaxRetainedChars = 32L * 1024 * 1024;

	private const int EntryOverheadChars = 64;

	// Пока журнал не усечён сохранением, мелкие применённые команды могли
	// бесконечно дописываться в .opsjournal (MaxEntries ограничивает только
	// память). Пишем не больше 64 МиБ между сбросами/усечениями.
	private const long MaxJournalFileBytes = 64L * 1024 * 1024;

	// Предел незаписанного на диск хвоста СВЕРХ MaxEntries. Кратковременный сбой
	// диска (антивирус, медленный носитель) writer наверстает ретраями раз в
	// секунду — хвост держим. А вот хронически мёртвый диск: эвикция в Append
	// не вычитает ни одной записи (голова кольца навсегда больше
	// _flushedThroughSeq), и без предела кольцо копило бы память всю сессию (fix F10)
	private const int MaxUnflushedEntries = 16384;

	private static long _flushedThroughSeq;

	// отложенное усечение журнала (автосейв снял мир на seq): перезапись всего
	// файла — дорогой дисковый IO, на главном потоке она фризила кадр тем дольше,
	// чем длиннее журнал — запрос только фиксируется, а исполняет писатель ПОСЛЕ
	// флеша (порядок прежнего синхронного TruncateTo: сначала дописать, потом
	// резать). Чистый выход (Stop) очищает файл журнала целиком (fix F2) —
	// запрос умирает вместе с журналом, следующий StartWorld обнуляет
	// _pendingTruncateSeq
	// Доступ только под _gate
	private static long _pendingTruncateSeq;

	/// <summary>Перезапуск под новый мир: путь журнала рядом со слотом сейва.</summary>
	public static void StartWorld(string saveFilename)
	{
		StartWorld(saveFilename, SaveManager.SavesDirectory);
	}

	// Каталог сейвов параметром — чтобы проводку «сейв → журнал» можно было проверить
	// на отдельной папке без Unity-менеджера настроек.
	internal static void StartWorld(string saveFilename, string savesDirectory)
	{
		// смена мира: прежний writer останавливаем с финальным флешем СТАРОГО
		// журнала — раньше поток переживал смену мира (Stop() никто не вызывал):
		// копились потоки-зомби по одному на мир, а хвост старого журнала
		// не доходил до диска. Поколение гарантирует выход старого writer'а:
		// _running взводится заново для нового мира, и по нему он бы не вышел
		bool wasRunning = Interlocked.Exchange(ref _running, 0) == 1;
		if (wasRunning)
		{
			// Писатель делает дисковый IO вне _gate (fix F5), поэтому ДО своего
			// финального флеша высаживаем его Join'ом: наш флеш не должен
			// столкнуться с его незавершённой записью на том же файле. Сигнал
			// будит writer немедленно — иначе WaitOne(1000) выжигал бюджет Join;
			// бюджет больше тика, чтобы медленный диск успел дописать хвост.
			// При таймауте (застрявший IO) хвост старого журнала дописывает
			// догорающий writer; наш флеш может столкнуться с ним — редкая
			// деградация, дубликаты seq загрузчики отбрасывают
			Thread staleWriter = _writer;
			try
			{
				_flushSignal.Set();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.StartWorld: _flushSignal.Set", swallowed);
			}
			if (staleWriter != null)
			{
				staleWriter.Join(2000);
			}
			// поколение поднимаем ДО финального флеша: не успевший за Join writer
			// исключён и по поколению — его FlushToDisk откажется на сверке после IO
			int finalGeneration = Interlocked.Increment(ref _writerGeneration);
			try
			{
				FlushToDisk(finalGeneration);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.StartWorld: FlushToDisk", swallowed);
			}
		}
		lock (_gate)
		{
			_writer = null;
			_committed.Clear();
			_retainedChars = 0;
			_flushedThroughSeq = 0;
			_pendingTruncateSeq = 0;
			try
			{
				string journalPath = JournalPathOf(saveFilename, savesDirectory);
				_journalPath = journalPath;
				LoadTailFromDiskLocked(journalPath);
				int writerGeneration = Volatile.Read(ref _writerGeneration);
				var writer = new Thread(WriterLoop)
				{
					IsBackground = true,
					Name = "VTMP-OpJournal"
				};
				_writer = writer;
				Interlocked.Exchange(ref _running, 1);
				// поколение передаётся ПАРАМЕТРОМ: чтение в самом потоке ловило TOCTOU
				// (два быстрых StartWorld могли оставить два writer'а одного поколения)
				writer.Start(writerGeneration);
				MpLog.Info($"OPJOURNAL: started for '{Path.GetFileName(journalPath)}'");
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"OpJournal.StartWorld failed: {ex.Message}");
			}
		}
	}

	// ПЕРЕЗАПУСК ХОСТА: дисковый журнал загружается в кольцо — краш-реплей судит
	// по кольцу (ReplayCoversFrom о дырах, LastCommittedSeq о хвосте seq):
	// без загрузки кольцо пусто до первых ops, и рестарт выглядел бы
	// недостоверным журналом — реплей ОТКЛОНЁН, мир откатился бы к сейву.
	// Загруженное не перезаписываем: _flushedThroughSeq = seq последней записи.
	// Вызывать под _gate.
	private static void LoadTailFromDiskLocked(string journalPath)
	{
		try
		{
			if (!File.Exists(journalPath))
			{
				// журнал исчез, а .repair остался — прошлый ремонт дошёл до Delete,
				// но Move упал (AV/IO). Без принятия осиротевшего файла журнал считался
				// бы отсутствующим, и следующий краш-реплей откатил бы мир к более
				// старому сейву
				TryAdoptOrphanedRepair(journalPath);
			}
			if (!File.Exists(journalPath))
			{
				return;
			}
			if (RejectOversizedJournalForLoad(journalPath))
			{
				return;
			}
			if (EndsWithoutNewline(journalPath))
			{
				// Оборванный крашем хвост: отрезаем его по последнему '\n', сохраняя
				// ВСЕ валидные записи файла. Раньше файл переписывался из LRU-кольца,
				// и журнал длиннее 4096 записей / 32 МиБ терял ранние операции после
				// сейва — краш-реплей их уже не находил и отклонялся.
				RepairJournalFile(journalPath);
			}
			// читаем ХВОСТ файла, а не первые 4096 строк: кольцо
			// памяти держит последние записи, а краш-реплей судит по _committed
			// (ReplayCoversFrom — первая запись, LastCommittedSeq — хвост) —
			// первые строки при журнале длиннее кольца давали устаревший
			// хвост seq, и первая реальная op получала seq уже занятый журналом
			// FileShare.ReadWrite (как LoadDiskEntriesAfter, fix F9): переживший
			// Join(2000) застрявший writer ещё держит Write-хэндл AppendAllLines,
			// и StreamReader(path) с FileShare.Read падал sharing violation'ом —
			// кольцо не загружалось, и реплей ложно отклонялся (fix F1)
			using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			var entries = new List<Entry>(MaxEntries);
			long retained = 0;
			int unparsable = 0;
			// seq строго растёт: повтор seq (дубликаты после частичного сбоя записи
			// старых запусков) в кольцо не берём — кольцо хранит строго
			// возрастающий seq, на который опираются порог флеша и усечение
			long lastKeptSeq = 0;
			string line;
			while ((line = reader.ReadLine()) != null)
			{
				if (TryParseSeq(line, out var seq) && TryExtractJson(line, out var json))
				{
					if (seq > lastKeptSeq)
					{
						Entry loaded = LoadEntry(seq, json, line);
						entries.Add(loaded);
						retained += EntryCost(json);
						lastKeptSeq = seq;
						int remove = 0;
						while (remove < entries.Count && (entries.Count - remove > MaxEntries || retained > MaxRetainedChars))
						{
							retained -= EntryCost(entries[remove].Json);
							remove++;
						}
						if (remove > 0)
						{
							entries.RemoveRange(0, remove);
						}
					}
					// иначе дубль seq — строка валидна, повтор в кольце не нужен
				}
				else if (!string.IsNullOrEmpty(line))
				{
					unparsable++;
				}
			}
			// Обрыв последней строки — нормальное следствие краша ПОСЛЕ Append
			// (File.AppendAllLines не атомарен). Реплею это не мешает: хвост до
			// обрыва полон. Но операция, попавшая в обрыв, к клиентам уже ушла,
			// поэтому молчать нельзя — раньше строка просто отбрасывалась, реплей
			// логировался как успешный, а ReplayCoversFrom (смотрит только на
			// _committed[0]) дыру на хвосте не видел вовсе.
			NoteUnparsableLines(unparsable, "OPJOURNAL: disk load");
			for (int i = 0; i < entries.Count; i++)
			{
				_committed.Add(entries[i]);
				_retainedChars += EntryCost(entries[i].Json);
			}
			if (_committed.Count > 0)
			{
				_flushedThroughSeq = _committed[_committed.Count - 1].Seq;
				MpLog.Info(
					$"OPJOURNAL: {_committed.Count} записей загружено с диска (хвост из {entries.Count}, seq<={_flushedThroughSeq}) — "
						+ "краш-реплей доступен сразу");
			}
		}
		catch (Exception exLoad)
		{
			MpLog.Dbg($"OpJournal disk load: {exLoad.Message}");
		}
	}

	// Оборванный крашем хвост (последняя строка без '\n') иначе склеивается со
	// следующей записью AppendAllLines — обе пропадают для реплея. Отрезаем
	// ТОЛЬКО хвост по байту последнего '\n': валидный префикс (в том числе старше
	// 4096 записей / 32 МиБ кольца) остаётся на диске байт-в-байт и читается
	// LoadDiskEntriesAfter. Перезапись файла из усечённого кольца теряла ранние
	// операции после сейва и ложно отклоняла реплей.
	private static void RepairJournalFile(string journalPath)
	{
		try
		{
			using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
			long length = stream.Length;
			if (length == 0)
			{
				return;
			}
			long lastNewline = -1;
			byte[] buffer = new byte[64 * 1024];
			long pos = length;
			while (pos > 0 && lastNewline < 0)
			{
				int chunk = (int)Math.Min(buffer.Length, pos);
				pos -= chunk;
				stream.Seek(pos, SeekOrigin.Begin);
				int read = 0;
				while (read < chunk)
				{
					int n = stream.Read(buffer, read, chunk - read);
					if (n <= 0)
					{
						break;
					}
					read += n;
				}
				for (int i = read - 1; i >= 0; i--)
				{
					if (buffer[i] == (byte)'\n')
					{
						lastNewline = pos + i;
						break;
					}
				}
			}
			long newLength = lastNewline + 1;
			if (newLength >= length)
			{
				return;
			}
			stream.SetLength(newLength);
			stream.Flush();
			MpLog.Info(
				$"OPJOURNAL: оборванный хвост удалён усечением по последнему переводу строки ({length - newLength} байт)");
		}
		catch (Exception exRepair)
		{
			MpLog.Dbg($"OpJournal repair: {exRepair.Message}");
		}
	}

	// Файл журнала оборван, если он непустой и не кончается переводом строки
	// (AppendAllLines терминирует каждую строку). Пустой/отсутствующий — не оборван.
	private static bool EndsWithoutNewline(string journalPath)
	{
		bool torn = false;
		try
		{
			using var probe = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			if (probe.Length == 0)
			{
				return false;
			}
			probe.Seek(-1, SeekOrigin.End);
			torn = probe.ReadByte() != '\n';
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.EndsWithoutNewline", swallowed);
			torn = false;
		}
		return torn;
	}

	// Принятие осиротевшего .repair: WriteAllLines завершается ДО Delete, так что
	// темп полон и уже без оборванного хвоста — он и есть самые свежие целые данные.
	// Общего состояния не трогает — _gate не нужен (вызывается и писателем вне лока).
	private static void TryAdoptOrphanedRepair(string journalPath)
	{
		try
		{
			string tempPath = journalPath + ".repair";
			if (File.Exists(journalPath) || !File.Exists(tempPath))
			{
				return;
			}
			File.Move(tempPath, journalPath);
			MpLog.Info("OPJOURNAL: осиротевший .repair принят как журнал — прошлая замена не завершилась");
		}
		catch (Exception exAdopt)
		{
			MpLog.Dbg($"OpJournal adopt repair: {exAdopt.Message}");
		}
	}

	// Битые строки НЕ запрещают реплей: клиенты уже получили эти операции, и запрет
	// только увеличил бы расхождение. Фиксируем факт, а WorldSeq и так встаёт на
	// последний ДОСТУПНЫЙ seq (SeedWorldSeq(LastCommittedSeq)) — то есть мир
	// согласован с тем, что реально восстановилось.
	private static void NoteUnparsableLines(int count, string where)
	{
		if (count <= 0)
		{
			return;
		}
		MpLog.Error(
			$"{where}: {count} нечитаемых строк журнала — последняя запись могла оборваться крашем "
				+ "после рассылки. Операции после разрыва НЕ восстановятся: мир станет на seq последней "
				+ "целой записи, клиенты уже видели дальше.");
	}

	/// <summary> журнал признан недостоверным (дыра/чужой мир):
	/// мир остаётся на сейве, а файл и кольцо сбрасываются — иначе новые ops с
	/// малыми seq ложились бы поверх старого хвоста файла (дубликаты seq,
	/// FlushToDisk молча пропускал запись: seq <= _flushedThroughSeq).</summary>
	public static void ResetWorld()
	{
		bool wasRunning = Interlocked.Exchange(ref _running, 0) == 1;
		if (wasRunning)
		{
			// высадить дисковый IO писателя ДО сброса: писатель пишет вне _gate
			// (fix F5), и его запись, пережившая Delete, пересоздала бы файл
			// (FileMode.Append) — недостоверный журнал воскрес бы. Поколение
			// поднимаем ДО флеша — застрявший writer исключён и по поколению
			var writer = _writer;
			try
			{
				_flushSignal.Set();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.ResetWorld: _flushSignal.Set", swallowed);
			}
			writer?.Join(2000);
			int finalGeneration = Interlocked.Increment(ref _writerGeneration);
			try
			{
				FlushToDisk(finalGeneration);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.ResetWorld: FlushToDisk", swallowed);
			}
		}
		lock (_gate)
		{
			_committed.Clear();
			_retainedChars = 0;
			_flushedThroughSeq = 0;
			_pendingTruncateSeq = 0;
			try
			{
				if (_journalPath != null && File.Exists(_journalPath))
				{
					File.Delete(_journalPath);
					MpLog.Info($"OPJOURNAL: недостоверный журнал сброшен ({_journalPath})");
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"OPJOURNAL reset: {ex.Message}");
			}
		}
	}

	/// <summary>Чистое выключение журнала (выход из игры). Чистый выход — НЕ краш:
	/// записи после seq последнего сейва умирают вместе с несохранённым миром —
	/// файл журнала очищается. Раньше финальный флеш ДОПИСЫВАЛ хвост, а усечение
	/// до seq сейва (TruncateTo из Deinitialize) оставляло записи ПОСЛЕ этого seq
	/// (они нужны краш-реплею между автосейвами): «выйти без сохранения»
	/// воспроизводило хвост следующей загрузкой — первая запись N+1 проходила
	/// ReplayCoversFrom(N), и LoadDiskEntriesAfter возвращал несохранённые
	/// операции (fix F2). При краше Stop не вызывается — журнал цел для реплея.</summary>
	public static void Stop()
	{
		Interlocked.Exchange(ref _running, 0);
		// будить и высаживать писателя ДО чистки файла: его дисковый IO
		// идёт вне _gate (fix F5) и не должен столкнуться с нашей записью
		var writer = _writer;
		try
		{
			_flushSignal.Set();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.Stop: _flushSignal.Set", swallowed);
		}
		writer?.Join(2000);
		// поколение до чистки: не успевший за Join writer исключён и по поколению —
		// проснётся по тику и выйдет, а сверка поколения в FlushToDisk не даст
		// опоздавшему проходу двинуть отметку (запись застрявшего IO в файл —
		// принятый риск, тот же, что у StartWorld/ResetWorld)
		Interlocked.Increment(ref _writerGeneration);
		// (fix F2) финальный FlushToDisk здесь не нужен: всё до последнего сейва
		// покрыто сейвом, всё после — умирает с несохранённым миром, дописывать
		// нечего. Отложенный TruncateTo из Deinitialize умирает вместе с журналом —
		// следующий StartWorld обнулит _pendingTruncateSeq
		string journalPath = _journalPath;
		try
		{
			if (journalPath != null && File.Exists(journalPath))
			{
				// 0 байт НА МЕСТЕ файла, а не Delete: существующий журнал не даст
				// TryAdoptOrphanedRepair принять осиротевший .repair следующим стартом
				File.WriteAllText(journalPath, string.Empty);
				MpLog.Info("OPJOURNAL: чистый выход — журнал очищен, несохранённый хвост умирает вместе с миром");
			}
			else if (journalPath != null && File.Exists(journalPath + ".repair"))
			{
				// журнал исчез при сорвавшемся ремонте, а осиротевший .repair цел и
				// держит тот же хвост — следующий старт принял бы его как журнал
				File.Delete(journalPath + ".repair");
				MpLog.Info("OPJOURNAL: чистый выход — осиротевший .repair удалён вместе с несохранённым хвостом");
			}
		}
		catch (Exception ex)
		{
			// очистка не удалась — хвост переживёт выход и воскреснет при следующей
			// загрузке (LoadDiskEntriesAfter): молчать об этом нельзя
			MpLog.Error($"OPJOURNAL: чистый выход не смог очистить журнал: {ex.Message} — "
				+ "несохранённые операции воспроизведутся при следующей загрузке");
		}
		_writer = null;
		lock (_gate)
		{
			_committed.Clear();
			_retainedChars = 0;
			_journalPath = null;
		}
	}

	/// <summary>Текст команды для журнала. У покупки он пишется заново: номер машине дал хост.</summary>
	internal static string TextOf(NetMessage message, string received)
	{
		return message.Type == MsgType.VehiclePurchaseIntent ? MpJson.Serialize(message) : received;
	}

	public static void Append(long worldSeq, string json)
	{
		Append(worldSeq, json, MpOpContext.CaptureJournalActor());
	}

	/// <summary>Запись с явным снимком доверенного актора (для путей, где EndOp уже
	/// вызван до Append: обычный CompleteHostOperation и retry отложенной команды).</summary>
	public static void Append(long worldSeq, string json, MpOpContext.JournalActor actor)
	{
		if (worldSeq <= 0 || string.IsNullOrEmpty(json) || Volatile.Read(ref _running) == 0
			|| ModEntry.ReplayingJournal)
		{
			return;
		}
		bool overflowed = false;
		long entryCost = EntryCost(json);
		lock (_gate)
		{
			_committed.Add(new Entry
			{
				Seq = worldSeq,
				Json = json,
				HasHeader = true,
				ActorPlayerId = actor.PlayerId,
				ActorCompanyGuid = actor.CompanyGuid ?? "",
				Nonce = actor.Nonce ?? "",
				HostLocal = actor.HostLocal,
				TimeDays = actor.TimeDays,
				Price = actor.Price
			});
			_retainedChars += entryCost;
			// эвикция — только уже записанного на диск (seq <= _flushedThroughSeq):
			// безусловная при пачке >4096 между флешами (writer не успел/не смог
			// записать — занятый лок, сбойный диск) удаляла незаписанную запись,
			// а следующий флеш поднимал _flushedThroughSeq по хвосту кольца —
			// операция навсегда выпадала из краш-реплея без ошибки. Незаписанный
			// хвост держим в кольце сверх лимита до успешного флеша (writer
			// ретраит каждую секунду и допишет всё с seq > _flushedThroughSeq)
			// Предел удерживаемых символов тоже вытесняет СТАРЫЕ уже сфлешенные
			// записи (не только по числу): раньше превышение MaxRetainedChars
			// вызывало ResetWorld — гость несколькими большими командами навсегда
			// отключал краш-журнал и удалял уже накопленный хвост. Соблюдаем
			// непрерывность seq: вытесняется только голова <= _flushedThroughSeq.
			while (_committed.Count > 0
				&& _committed[0].Seq <= _flushedThroughSeq
				&& (_committed.Count > MaxEntries || _retainedChars > MaxRetainedChars))
			{
				_retainedChars -= EntryCost(_committed[0].Json);
				_committed.RemoveAt(0);
			}
			// fix F10: при постоянном сбое диска отметка не двигается и эвикция
			// выше не работает — рост ограничиваем MaxUnflushedEntries. Выбрасывать
			// СТАРУЮ незаписанную запись нельзя: оживший диск дописал бы хвост с
			// дырой в seq, и краш-реплей применил бы операции с пропуском
			// (ReplayCoversFrom дыру в середине не видит). Превышение предела =
			// журнал недостоверен — тот же сброс, что и при дыре против сейва
			// (ResetWorld): мир продолжает с последнего сейва, потерю фиксируем громко
			overflowed = _committed.Count > MaxEntries + MaxUnflushedEntries
				|| _retainedChars > MaxRetainedChars;
		}
		if (overflowed)
		{
			MpLog.Error(
				"OPJOURNAL: хвост превысил предел записей/байт — журнал сброшен, "
					+ "дальнейшие операции не журналируются (мир продолжает с последнего сейва): операции "
					+ "после последнего сейва при краше не восстановятся.");
			ResetWorld();
			return;
		}
		try
		{
			_flushSignal.Set();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.Append: _flushSignal.Set", swallowed);
		}
	}

	/// <summary>Автосейв снят на seq: журнал до этого seq больше не нужен.
	/// Перезапись файла — дорогой дисковый IO (перечитать и переписать весь
	/// журнал), поэтому запрос только фиксируется, а исполняет его фоновый
	/// писатель ПОСЛЕ флеша: на главном потоке усечение фризило кадр тем
	/// дольше, чем длиннее журнал (fix F5). Задержка безопасна: при краше до
	/// усечения хвост с seq <= worldSeq корректно пропускается при загрузке
	/// (порог seq > savedSeq); чистый выход (Stop) очищает журнал целиком —
	/// запрос усечения умирает вместе с журналом (fix F2).</summary>
	public static void TruncateTo(long worldSeq)
	{
		lock (_gate)
		{
			if (Volatile.Read(ref _running) == 0)
			{
				return;
			}
			// Math.Max: усечение до БОЛЬШЕГО seq поглощает предыдущее (усечь
			// «до меньшего» по уже вырезанному файлу — no-op), автосейвы идут
			// по возрастанию — сохраняем сильнейший запрос
			_pendingTruncateSeq = Math.Max(_pendingTruncateSeq, worldSeq);
		}
		try
		{
			_flushSignal.Set();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.TruncateTo: _flushSignal.Set", swallowed);
		}
	}

	private static long EntryCost(string json)
	{
		return string.IsNullOrEmpty(json) ? 0 : (long)json.Length + EntryOverheadChars;
	}

	// Унаследованный раздутый .opsjournal или файл после сбоя удаления
	// нельзя читать в replay целиком: отбрасываем его до открытия, чтобы
	// LoadDiskEntriesAfter не накопил произвольный хвост в памяти.
	private static bool RejectOversizedJournalForLoad(string journalPath)
	{
		try
		{
			var file = new FileInfo(journalPath);
			if (!file.Exists || file.Length <= MaxJournalFileBytes)
			{
				return false;
			}
			MpLog.Error(
				$"OPJOURNAL: файл {file.Length} байт > {MaxJournalFileBytes} — legacy/раздутый журнал отброшен, replay недоступен");
			try
			{
				file.Delete();
			}
			catch (Exception deleteError)
			{
				MpLog.Error($"OPJOURNAL: не удалось удалить oversized журнал: {deleteError.Message}");
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"OPJOURNAL: проверка размера журнала не удалась: {ex.Message}");
			return false;
		}
	}

	// Перезапись файла журнала: остаются ИСХОДНЫЕ строки с seq > worldSeq
	// (не пере-кодированные — байт-в-байт). Чистый дисковый IO без общего
	// состояния: писателем вызывается вне _gate, lifecycle-точками — после
	// высадки писателя. Параллельный доступ возможен лишь с застрявшим за
	// бюджет Join writer'ом — чтение с FileShare.ReadWrite (fix F1)
	private static void TruncateFileTo(string journalPath, long worldSeq)
	{
		try
		{
			if (journalPath == null || !File.Exists(journalPath))
			{
				return;
			}
			var retainedLines = new List<string>();
			int unparsable = 0;
			using (var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			using (var reader = new StreamReader(stream, Encoding.UTF8))
			{
				string line;
				while ((line = reader.ReadLine()) != null)
				{
					if (TryParseSeq(line, out var seq))
					{
						// seq <= worldSeq: операция уже покрыта сейвом — это не потеря
						if (seq > worldSeq)
						{
							retainedLines.Add(line);
						}
					}
					else if (!string.IsNullOrEmpty(line))
					{
						// seq нечитаем: строка выбрасывается ЭТОЙ перезаписью навсегда,
						// была ли она охвачена сейвом — неизвестно. Строки с читаемым
						// seq, но битым json сюда не попадают: при seq > worldSeq они
						// остаются в файле как есть — их продиагностируют загрузчики
						unparsable++;
					}
				}
			}
			// fix F8: нечитаемая строка исчезала из журнала молча, хотя её операция
			// могла уже уйти клиентам — фиксируем громко, как оба загрузчика
			NoteUnparsableLines(unparsable, "OPJOURNAL: truncate");
			File.WriteAllLines(journalPath, retainedLines, Encoding.UTF8);
			MpLog.Info($"OPJOURNAL: усечён до seq {worldSeq} (автосейв), осталось {retainedLines.Count} записей");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OpJournal truncate: {ex.Message}");
		}
	}

	/// <summary>Целостность краш-реплея: первая закоммиченная запись продолжает seq
	/// сейва БЕЗ дыры (seq=0 допустим: пустой сейв + хвост с 1 — полный набор).
	/// Пустое кольцо — не дыра: записей после seq сейва нет, реплей тривиально
	/// непрерывен. Дыра (усечение чужим автосейвом) = реплей запрещён.</summary>
	public static bool ReplayCoversFrom(long seq)
	{
		long ringFirst = 0;
		lock (_gate)
		{
			// пустое кольцо — ШТАТНЫЙ случай, а не дыра (fix F3): «сохранился и вышел»
			// оставляет файл пустым (TruncateTo на каждом сейве, Stop чистит целиком),
			// сейв до MP — вообще без .opsjournal. Раньше пустота безусловно считалась
			// недостоверной: ложный «реплей ОТКЛОНЁН» + ResetWorld гасили writer'а до
			// следующего StartWorld — сессия жила без краш-журнала при полном
			// отсутствии потери. Реплей по пустому кольцу безопасен и безвреден:
			// LoadDiskEntriesAfter вернёт 0 записей
			if (_committed.Count == 0)
			{
				return true;
			}
			ringFirst = _committed[0].Seq;
		}
		// чтение файла — вне общего лока, как у остальных читателей журнала
		// Кольцо в памяти усечено (по MaxEntries ИЛИ по MaxRetainedChars), а реплей
		// читает ФАЙЛ целиком (LoadDiskEntriesAfter). Судить о дыре только по первой
		// записи кольца — значит объявить дырой журнал длиннее кольца и удалить
		// ResetWorld'ом целый файл. Всегда сверяемся и с первой записью файла.
		return Math.Min(ringFirst, ReadFirstDiskSeq()) <= seq + 1;
	}

	// seq первой записи в ФАЙЛЕ журнала; нет файла или читаемых записей — long.MaxValue
	// (раньше кольца ничего нет). Чтение с FileShare.ReadWrite — как у остальных читателей
	private static long ReadFirstDiskSeq()
	{
		try
		{
			string journalPath = _journalPath;
			if (journalPath == null || !File.Exists(journalPath))
			{
				return long.MaxValue;
			}
			using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			string line;
			while ((line = reader.ReadLine()) != null)
			{
				if (TryParseSeq(line, out long seq))
				{
					return seq;
				}
			}
		}
		catch (Exception swallowed)
		{
			// не прочитать начало файла — не дыра: остаёмся на первой записи кольца
			MpLog.Swallowed("OpJournal.ReadFirstDiskSeq", swallowed);
		}
		return long.MaxValue;
	}

	/// <summary>seq первой закоммиченной записи (0 — журнал пуст) — для диагностики дыр.</summary>
	public static long FirstCommittedSeq
	{
		get
		{
			lock (_gate)
			{
				return _committed.Count != 0 ? _committed[0].Seq : 0;
			}
		}
	}

	/// <summary>Принадлежит ли журнал этому сейв-файлу? Усечение журнала слота чужим
	/// автосейвом/«сохранить как» оставляло дыру — реплей применял хвост без середины.</summary>
	public static bool IsForSave(string saveFilename)
	{
		return IsForSave(saveFilename, SaveManager.SavesDirectory);
	}

	internal static bool IsForSave(string saveFilename, string savesDirectory)
	{
		lock (_gate)
		{
			if (string.IsNullOrEmpty(_journalPath) || string.IsNullOrEmpty(saveFilename))
			{
				return false;
			}
			try
			{
				string journalPath = JournalPathOf(saveFilename, savesDirectory);
				return string.Equals(journalPath, _journalPath, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.IsForSave", swallowed);
				return false;
			}
		}
	}

	/// <summary>Вызывается после успешного сохранения мира: журнал принадлежит последнему
	/// сейву. Сейв в файл журнала — хвост до точки сохранения вырезается (как раньше);
	/// сейв в другой файл («сохранить как», первое сохранение новой игры, автосейв) —
	/// журнал переводится на этот файл и начинается с точки сохранения, а журнал прежнего
	/// файла удаляется. Иначе реплей по новому сейву не выполнялся, а хвост старого журнала
	/// применялся при загрузке прежнего слота</summary>
	public static void AfterSave(string saveFilename)
	{
		AfterSave(saveFilename, SaveManager.SavesDirectory);
	}

	internal static void AfterSave(string saveFilename, string savesDirectory)
	{
		if (IsForSave(saveFilename, savesDirectory))
		{
			TruncateTo(MultiplayerState.LastSavedWorldSeq);
			return;
		}
		FollowSave(saveFilename, savesDirectory);
	}

	// Журнал переводится на файл нового сейва. Журнал этого файла от прежних сессий
	// недостоверен (другая история мира) и удаляется до старта; прежний файл теряет
	// журнал после старта — к этому моменту прежний писатель высажен (StartWorld) и не
	// пересоздаст файл своей запоздалой записью
	private static void FollowSave(string saveFilename, string savesDirectory)
	{
		try
		{
			string previousPath = _journalPath;
			DeleteJournal(JournalPathOf(saveFilename, savesDirectory));
			StartWorld(saveFilename, savesDirectory);
			if (!string.Equals(previousPath, _journalPath, StringComparison.OrdinalIgnoreCase))
			{
				DeleteJournal(previousPath);
			}
			MpLog.Info($"OPJOURNAL: журнал перевязан на сейв '{saveFilename}' — последнее сохранение мира");
		}
		catch (Exception ex)
		{
			MpLog.Error($"OpJournal.FollowSave failed: {ex.Message}");
		}
	}

	private static string JournalPathOf(string saveFilename, string savesDirectory)
	{
		return Path.Combine(savesDirectory,
			$"{Path.GetFileNameWithoutExtension(saveFilename)}.opsjournal");
	}

	// нет файла — ничего; ошибка удаления — в журнал лога, удаление не обязано удаваться
	private static void DeleteJournal(string journalPath)
	{
		try
		{
			if (journalPath != null && File.Exists(journalPath))
			{
				File.Delete(journalPath);
				MpLog.Info($"OPJOURNAL: журнал прежнего сейва удалён ({Path.GetFileName(journalPath)})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OPJOURNAL: журнал прежнего сейва не удалён: {ex.Message}");
		}
	}

	/// <summary>seq последней закоммиченной операции (0 — журнал пуст) — чтобы
	/// краш-реплей мог поднять WorldSeq до хвоста журнала.</summary>
	public static long LastCommittedSeq
	{
		get
		{
			lock (_gate)
			{
				return _committed.Count != 0 ? _committed[_committed.Count - 1].Seq : 0;
			}
		}
	}

	/// <summary>Краш-восстановление хоста: записи с seq > savedSeq из ФАЙЛА журнала
	/// (память пуста после рестарта). Вызывается при старте мира до подъёма листенера.</summary>
	public static List<string> LoadDiskEntriesAfter(long savedSeq)
	{
		var replay = LoadDiskReplayEntriesAfter(savedSeq);
		var operations = new List<string>(replay.Count);
		for (int i = 0; i < replay.Count; i++)
		{
			operations.Add(replay[i].Json);
		}
		return operations;
	}

	/// <summary>То же, но с доверенным заголовком актора каждой записи. Записи старого
	/// формата возвращаются с HasHeader=false (контекст актора будет fail-closed).</summary>
	public static List<ReplayEntry> LoadDiskReplayEntriesAfter(long savedSeq)
	{
		var operations = new List<ReplayEntry>();
		try
		{
			string journalPath = _journalPath;
			if (journalPath == null || !File.Exists(journalPath))
			{
				return operations;
			}
			if (RejectOversizedJournalForLoad(journalPath))
			{
				return operations;
			}
			// fix F9: StreamReader(path) открывает файл с FileShare.Read — коллизия с
			// пишущим writer'ом (File.AppendAllLines держит Write-доступ) даёт sharing
			// violation, и catch ниже вернул бы частичный/пустой реплей при гонке.
			// Лок не спасает: с fix F5 дисковый IO писателя идёт вне _gate. Читаем с
			// FileShare.ReadWrite: конкурентный append виден как оборванная последняя
			// строка — тот же путь, что и обрыв крашем, NoteUnparsableLines его фиксирует
			using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			int unparsable = 0;
			// seq в файле строго растёт: порог > lastKeptSeq отсекает и строки,
			// уже покрытые сейвом, и дубликаты seq (частичный сбой записи раньше
			// повторно дописывал пакет) — ни те ни другие не «нечитаемые»
			long lastKeptSeq = savedSeq;
			string line;
			while ((line = reader.ReadLine()) != null)
			{
				if (TryParseSeq(line, out var seq) && TryExtractJson(line, out var json))
				{
					// при краше между автосейвом и TruncateTo хвост с seq <= savedSeq
					// целиком валиден — раньше такие строки проваливались в else
					// и давали ложный ERROR «операции НЕ восстановятся»
					if (seq > lastKeptSeq)
					{
						operations.Add(ToReplayEntry(seq, json, line));
						lastKeptSeq = seq;
					}
				}
				else if (!string.IsNullOrEmpty(line))
				{
					unparsable++;
				}
			}
			NoteUnparsableLines(unparsable, "OPJOURNAL: crash replay");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OpJournal load: {ex.Message}");
		}
		return operations;
	}

	private static void WriterLoop(object state)
	{
		// поколение writer'а: общий _running взводится заново для нового мира, и
		// старый поток по нему не вышел бы. Поколение приходит параметром от StartWorld
		int myGeneration = (int)state;
		while (Volatile.Read(ref _running) == 1 && myGeneration == Volatile.Read(ref _writerGeneration))
		{
			// ждём сигнал от Append ИЛИ секундный тик (холостой флеш-проверка)
			_flushSignal.WaitOne(1000);
			if (myGeneration != Volatile.Read(ref _writerGeneration))
			{
				break;
			}
			try
			{
				// дисковый IO внутри FlushToDisk идёт ВНЕ _gate (fix F5):
				// хостовый Append на главном потоке не ждёт запись при
				// медленном диске/антивирусе
				FlushToDisk(myGeneration);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OpJournal.WriterLoop", swallowed);
			}
		}
	}

	// Один проход записи на диск: снимок ссылок под _gate, Encode и дисковый IO —
	// ВНЕ _gate, продвижение _flushedThroughSeq — снова под _gate со сверкой поколения.
	// Раньше писатель держал лок на время File.AppendAllLines, и хостовый
	// Append (главный поток, на каждую применённую op) блокировался на запись
	// при медленном диске/антивирусе — fix F5. Сверка поколения после IO
	// защищает отметку: за время записи мир мог смениться (lifecycle не
	// дождался Join), и хвост старого мира не должен подтягивать отметку
	// нового. lifecycle-точки (StartWorld/ResetWorld/Stop) зовут это ПОСЛЕ
	// остановки писателя и подъёма поколения — их флеш финальный: Append
	// отсечён running==0, новых записей не будет
	private static void FlushToDisk(int myGeneration)
	{
		string journalPath;
		// Снимок под _gate — только ссылки на Entry: после публикации в _committed
		// поля Entry не мутируют (присваиваются лишь при создании), поэтому Encode
		// достраивается ВНЕ лока — на больших пакетах интерполяция+Replace держали
		// _gate десятками мс, и Append главного потока ждал уже не диск, а CPU
		// писателя (fix F5) — стенд это показывал пиком ~79 мс на записи ~24 МБ
		var snapshotEntries = new List<Entry>();
		long tailSeq = 0;
		long truncateTo = 0;
		lock (_gate)
		{
			journalPath = _journalPath;
			if (journalPath == null || myGeneration != Volatile.Read(ref _writerGeneration))
			{
				return;
			}
			// записи после последнего флеша = committed с seq > flushedThrough
			for (int i = 0; i < _committed.Count; i++)
			{
				if (_committed[i].Seq > _flushedThroughSeq)
				{
					snapshotEntries.Add(_committed[i]);
				}
			}
			if (_committed.Count > 0)
			{
				tailSeq = _committed[_committed.Count - 1].Seq;
			}
			// подбираем отложенное усечение — исполняется ПОСЛЕ записи, в порядке
			// прежнего синхронного TruncateTo (сначала дописать всё, потом резать)
			truncateTo = _pendingTruncateSeq;
			_pendingTruncateSeq = 0;
		}
		// Encode вне _gate: строится по иммутабельным Entry без общего состояния,
		// поэтому _gate не занимается CPU-работой писателя
		var encodedEntries = new List<string>(snapshotEntries.Count);
		for (int i = 0; i < snapshotEntries.Count; i++)
		{
			encodedEntries.Add(Encode(snapshotEntries[i]));
		}
		if (encodedEntries.Count > 0)
		{
			try
			{
				// журнал мог исчезнуть при сорвавшемся ремонте хвоста (Delete прошёл,
				// оба Move упали): AppendAllLines создал бы файл только с новыми ops,
				// история осталась бы в осиротевшем .repair — краш-реплей после
				// рестарта увидел бы дыру и откатил мир к старому сейву. Сначала
				// принимаем сироту (в нём вся история до сбоя), затем дописываем хвост
				if (!File.Exists(journalPath))
				{
					TryAdoptOrphanedRepair(journalPath);
				}
				File.AppendAllLines(journalPath, encodedEntries, Encoding.UTF8);
				if (new FileInfo(journalPath).Length > MaxJournalFileBytes)
				{
					InvalidateOversizedJournal(myGeneration, journalPath);
					return;
				}
				lock (_gate)
				{
					if (myGeneration == Volatile.Read(ref _writerGeneration))
					{
						// отметка — по хвосту взятого в снимок пакета, а не текущего
						// кольца: за время записи Append мог добавить записи мимо
						// пакета, и тогда они были бы списаны как записанные — потеря
						// для краш-реплея (см. эвикцию в Append)
						_flushedThroughSeq = tailSeq;
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"OpJournal flush: {ex.Message}");
				try
				{
					AdvanceFlushedThroughFromDisk(journalPath, myGeneration);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("OpJournal.FlushToDisk: AdvanceFlushedThroughFromDisk", swallowed);
				}
			}
		}
		if (truncateTo > 0)
		{
			// усечение — тот же дисковый IO вне _gate: на главном потоке
			// (автосейв) перезапись всего файла фризила кадр тем дольше,
			// чем длиннее журнал
			TruncateFileTo(journalPath, truncateTo);
		}
	}

	// Writer вызывает это из своего потока, поэтому здесь нельзя звать
	// ResetWorld(): он сделал бы Join самому себе. Под тем же _gate очищаем
	// память, удаляем слишком выросший файл и снимаем running — writer выйдет,
	// а следующие Append не будут журналироваться до нового StartWorld.
	private static void InvalidateOversizedJournal(int myGeneration, string journalPath)
	{
		bool invalidated = false;
		lock (_gate)
		{
			if (myGeneration != Volatile.Read(ref _writerGeneration))
			{
				return;
			}
			_committed.Clear();
			_retainedChars = 0;
			_flushedThroughSeq = 0;
			_pendingTruncateSeq = 0;
			try
			{
				if (File.Exists(journalPath))
				{
					File.Delete(journalPath);
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"OPJOURNAL: не удалось удалить превысивший лимит журнал: {ex.Message}");
			}
			Interlocked.Increment(ref _writerGeneration);
			Interlocked.Exchange(ref _running, 0);
			invalidated = true;
		}
		if (invalidated)
		{
			MpLog.Error(
				$"OPJOURNAL: файл журнала превысил {MaxJournalFileBytes} байт — журнал сброшен; "
					+ "операции после последнего сейва при краше не восстановятся.");
		}
	}

	// Частичный сбой AppendAllLines оставляет на диске НЕИЗВЕСТНЫЙ префикс пакета,
	// а _flushedThroughSeq не двигается — повторный флеш через секунду дописал бы
	// пакет ЦЕЛИКОМ, и в журнале появились бы дубликаты seq (краш-реплей применил
	// бы операцию дважды). Поднимаем отметку до последней ЦЕЛОЙ записи в файле:
	// следующий флеш допишет только недостающий хвост (оборванные записи остаются
	// в кольце и перепишутся с seq > отметки). Оборванный хвост при этом ЧИНИМ
	// тем же ремонтом, что и при загрузке (RepairJournalFile): AppendAllLines
	// не вставляет разделитель, и без ремонта следующая запись приклеилась бы
	// к обрывку — обе пропали бы для краш-реплея. Дисковый IO — вне _gate (fix F5),
	// продвижение отметки — под _gate со сверкой поколения, как в FlushToDisk
	private static void AdvanceFlushedThroughFromDisk(string journalPath, int myGeneration)
	{
		if (journalPath == null || !File.Exists(journalPath))
		{
			return;
		}
		// последняя строка без перевода строки — оборванная (AppendAllLines
		// терминирует каждую строку): её seq не засчитываем
		bool endsWithNewline = true;
		try
		{
			// FileShare.ReadWrite: застрявший writer может держать Write-хэндл —
		// с FileShare.Read и этот пробер, и читатель ниже падали sharing
		// violation'ом (fix F1, см. LoadDiskEntriesAfter)
		using var tailProbe = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			if (tailProbe.Length > 0)
			{
				tailProbe.Seek(-1, SeekOrigin.End);
				endsWithNewline = tailProbe.ReadByte() == '\n';
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.AdvanceFlushedThroughFromDisk: tail probe", swallowed);
		}
		long advanceTo = 0;
		long pending = 0;
		bool pendingValid = false;
		// подтверждается запись, как и её seq, только СЛЕДУЮЩЕЙ строкой (или
		// терминатором в конце файла) — оборванный хвост, даже если разбирается,
		// не засчитывается и отрезается RepairJournalFile
		using (var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
		using (var reader = new StreamReader(stream, Encoding.UTF8))
		{
			string line;
			while ((line = reader.ReadLine()) != null)
			{
				// раз прочитана СЛЕДУЮЩАЯ строка, предыдущая завершена целиком
				if (pendingValid && pending > advanceTo)
				{
					advanceTo = pending;
				}
				pendingValid = TryParseSeq(line, out long seq);
				pending = seq;
			}
		}
		if (pendingValid && endsWithNewline && pending > advanceTo)
		{
			advanceTo = pending;
		}
		lock (_gate)
		{
			if (myGeneration == Volatile.Read(ref _writerGeneration) && advanceTo > _flushedThroughSeq)
			{
				MpLog.Dbg($"OpJournal: после сбоя записи _flushedThroughSeq {_flushedThroughSeq} -> {advanceTo} по факту на диске");
				_flushedThroughSeq = advanceTo;
			}
		}
		if (!endsWithNewline)
		{
			RepairJournalFile(journalPath);
		}
	}

	private static string EscapeField(string value)
	{
		return (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
	}

	private static string Encode(Entry entry)
	{
		string json = EscapeField(entry.Json);
		if (!entry.HasHeader)
		{
			return $"{{\"s\":{entry.Seq},\"j\":\"{json}\"}}";
		}
		string companyGuid = EscapeField(entry.ActorCompanyGuid);
		string nonce = EscapeField(entry.Nonce);
		string timeDays = FormatHeaderNumber(entry.TimeDays);
		string price = FormatHeaderNumber(entry.Price);
		return $"{{\"s\":{entry.Seq},\"a\":{entry.ActorPlayerId},\"c\":\"{companyGuid}\",\"n\":\"{nonce}\","
			+ $"\"t\":{timeDays},\"p\":{price},\"h\":{(entry.HostLocal ? 1 : 0)},\"j\":\"{json}\"}}";
	}

	private static string FormatHeaderNumber(double value)
	{
		if (value < 0.0 || double.IsNaN(value) || double.IsInfinity(value))
		{
			return "-1";
		}
		return value.ToString("R", CultureInfo.InvariantCulture);
	}

	private static Entry LoadEntry(long seq, string json, string line)
	{
		var entry = new Entry
		{
			Seq = seq,
			Json = json
		};
		if (TryExtractHeader(line, out int actorPlayerId, out string companyGuid, out string nonce, out bool hostLocal))
		{
			entry.HasHeader = true;
			entry.ActorPlayerId = actorPlayerId;
			entry.ActorCompanyGuid = companyGuid;
			entry.Nonce = nonce;
			entry.HostLocal = hostLocal;
			TryExtractHeaderNumbers(line, out entry.TimeDays, out entry.Price);
		}
		return entry;
	}

	private static ReplayEntry ToReplayEntry(long seq, string json, string line)
	{
		Entry loaded = LoadEntry(seq, json, line);
		return new ReplayEntry
		{
			Seq = loaded.Seq,
			Json = loaded.Json,
			HasHeader = loaded.HasHeader,
			ActorPlayerId = loaded.ActorPlayerId,
			ActorCompanyGuid = loaded.ActorCompanyGuid,
			Nonce = loaded.Nonce,
			HostLocal = loaded.HostLocal,
			TimeDays = loaded.TimeDays,
			Price = loaded.Price
		};
	}

	// Необязательные метаданные заголовка: старые записи их не имеют (остаются -1),
	// битое/отрицательное значение трактуется как отсутствие, а не ломает запись.
	private static void TryExtractHeaderNumbers(string line, out double timeDays, out double price)
	{
		timeDays = -1.0;
		price = -1.0;
		if (TryReadHeaderNumber(line, "\"t\":", out double parsedTime))
		{
			timeDays = parsedTime;
		}
		if (TryReadHeaderNumber(line, "\"p\":", out double parsedPrice))
		{
			price = parsedPrice;
		}
	}

	private static bool TryReadHeaderNumber(string line, string prefix, out double value)
	{
		value = -1.0;
		int key = line.IndexOf(prefix, StringComparison.Ordinal);
		if (key < 0)
		{
			return false;
		}
		int start = key + prefix.Length;
		int end = line.IndexOf(',', start);
		if (end < 0)
		{
			end = line.IndexOf('}', start);
		}
		if (end <= start || !double.TryParse(line.Substring(start, end - start),
				NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
		{
			return false;
		}
		if (parsed < 0.0 || double.IsNaN(parsed) || double.IsInfinity(parsed))
		{
			return false;
		}
		value = parsed;
		return true;
	}

	private static bool TryExtractHeader(string line, out int actorPlayerId, out string companyGuid,
		out string nonce, out bool hostLocal)
	{
		actorPlayerId = 0;
		companyGuid = "";
		nonce = "";
		hostLocal = false;
		if (string.IsNullOrEmpty(line))
		{
			return false;
		}
		int aKey = line.IndexOf("\"a\":", StringComparison.Ordinal);
		int hKey = line.IndexOf("\"h\":", StringComparison.Ordinal);
		if (aKey < 0 || hKey < 0)
		{
			return false;
		}
		int aStart = aKey + 4;
		int aEnd = line.IndexOf(',', aStart);
		if (aEnd < 0 || !int.TryParse(line.Substring(aStart, aEnd - aStart), out actorPlayerId))
		{
			return false;
		}
		int hStart = hKey + 4;
		int hEnd = line.IndexOf(',', hStart);
		if (hEnd < 0)
		{
			return false;
		}
		string hValue = line.Substring(hStart, hEnd - hStart);
		if (hValue != "0" && hValue != "1")
		{
			return false;
		}
		hostLocal = hValue == "1";
		if (!TryReadHeaderString(line, "\"c\":\"", out companyGuid)
			|| !TryReadHeaderString(line, "\"n\":\"", out nonce))
		{
			return false;
		}
		return companyGuid.Length <= 64 && nonce.Length <= 128;
	}

	private static bool TryReadHeaderString(string line, string prefix, out string value)
	{
		value = "";
		int key = line.IndexOf(prefix, StringComparison.Ordinal);
		if (key < 0)
		{
			return false;
		}
		int start = key + prefix.Length;
		int end = line.IndexOf('"', start);
		if (end < start)
		{
			return false;
		}
		value = UnescapeJson(line.Substring(start, end - start));
		return true;
	}

	private static bool TryParseSeq(string line, out long seq)
	{
		seq = 0;
		try
		{
			int keyIndex = line.IndexOf("\"s\":");
			if (keyIndex < 0)
			{
				return false;
			}
			int valueStart = keyIndex + 4;
			int valueEnd = line.IndexOf(',', valueStart);
			if (valueEnd < 0)
			{
				valueEnd = line.IndexOf('}', valueStart);
			}
			return long.TryParse(line.Substring(valueStart, valueEnd - valueStart), out seq);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.TryParseSeq", swallowed);
			return false;
		}
	}

	private static bool TryExtractJson(string line, out string json)
	{
		json = null;
		try
		{
			int keyIndex = line.IndexOf("\"j\":\"");
			if (keyIndex < 0)
			{
				return false;
			}
			int valueStart = keyIndex + 5;
			int valueEnd = line.LastIndexOf('"');
			if (valueEnd <= valueStart)
			{
				return false;
			}
			json = UnescapeJson(line.Substring(valueStart, valueEnd - valueStart));
			return json.Length > 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OpJournal.TryExtractJson", swallowed);
			return false;
		}
	}

	/// <summary>Однопроходный unescape. Цепочка Replace("\\n"...) перед "\\\\" ломала
	/// последовательности «бэкслеш + n/r» (пути Windows в JSON): "\\n" превращалось
	/// в бэкслеш + перевод строки. Здесь escape-пары разбираются слева направо.</summary>
	private static string UnescapeJson(string s)
	{
		if (s == null || s.IndexOf('\\') < 0)
		{
			return s;
		}
		var sb = new StringBuilder(s.Length);
		for (int i = 0; i < s.Length; i++)
		{
			if (s[i] != '\\' || i + 1 >= s.Length)
			{
				sb.Append(s[i]);
				continue;
			}
			i++;
			switch (s[i])
			{
				case 'n':
					sb.Append('\n');
					break;
				case 'r':
					sb.Append('\r');
					break;
				case '"':
					sb.Append('"');
					break;
				case '\\':
					sb.Append('\\');
					break;
				default:
					sb.Append('\\').Append(s[i]);
					break;
			}
		}
		return sb.ToString();
	}
}

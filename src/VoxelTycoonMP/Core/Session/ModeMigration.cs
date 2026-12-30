using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Serialization;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;
using System.Reflection;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP;

// Смена режима партии на ходу (общая компания ↔ раздельные): пауза, контрольный сейв, перенос имущества, откат при сбое.
public static class ModeMigration
{
	public enum MigrationState
	{
		Idle,
		Preparing,
		Checkpointing,
		Transforming,
		Validating,
		Activating,
		Done,
		Failed
	}

	public class MigrationPlan
	{
		public string MigrationId;

		public string FromMode;

		public string ToMode;

		public DateTime CreatedUtc;

		public MigrationState State;

		public string FailureReason;

		public string CheckpointPath;

		// домиграционное состояние паузы: RestorePause() возвращает именно его,
		// а не безусловный false (иначе снимаем чужую паузу, миграцией не поставленную)
		public bool PauseWasForced;

		public string CandidatePath;

		public List<string> MergeCompanyGuids = new();

		public Dictionary<string, string> AssetAssignments = new();
	}

	private static MigrationPlan _current;

	private static bool _mutationsBlocked;

	/// <summary>Мир остался наполовину преобразованным после отката: перезагрузка из чекпоинта
	/// запрошена или не состоялась, а план миграции уже сброшен. Сохранять такой мир нельзя.</summary>
	internal static bool RollbackPending => _mutationsBlocked && _current == null;

	public static bool IsRunning
	{
		get
		{
			if (_current != null && _current.State != MigrationState.Done)
			{
				return _current.State != MigrationState.Failed;
			}
			return false;
		}
	}

	public static bool MutationsBlocked => _mutationsBlocked;

	public static MigrationPlan Current => _current;

	// Смена режима (coop <-> separate). Возвращает null при успехе, иначе код причины отказа.
	// Стадии: Preparing -> Checkpointing -> Transforming -> Validating -> Activating -> Done.
	// До Transforming отказ чистый (мир не тронут); после — только Rollback к чекпоинту.
	public static string Begin(string toMode)
	{
		try
		{
			var net = ModEntry.Net;
			string refusal = RefusalToBegin(net, toMode);
			if (refusal != null)
			{
				return refusal;
			}
			string mode = CompanyRegistry.Mode;
			string prepError = PrepareStage(net, mode, toMode);
			if (prepError != null)
			{
				return prepError;
			}
			_current.State = MigrationState.Checkpointing;
			string checkpointError = SaveCheckpoint();
			if (checkpointError != null)
			{
				return FailBeforeTransform(checkpointError);
			}
			_current.State = MigrationState.Transforming;
			string migrationError = toMode == "coop" ? MergeToCoop() : SplitToSeparate();
			if (migrationError != null)
			{
				MpLog.Error($"MIGRATION transform failed: {migrationError} — rolling back");
				return FailWithRollback(migrationError);
			}
			_current.State = MigrationState.Validating;
			string invariantsError = ValidateInvariants();
			if (invariantsError != null)
			{
				return FailWithRollback(invariantsError);
			}
			// отдельной «холодной» загрузки (перезапуск мира из чекпоинта «на пробу»)
			// в v1 нет: мир проверяется в памяти — ValidateInvariants выше. Фиктивную
			// стадию не выставляем: наблюдатели Current должны видеть только реальные
			_current.State = MigrationState.Activating;
			// самая опасная точка — деньги/активы/research уже слиты; сбой активации
			// обязан уйти в Rollback, а не репортить успех с полуприменённым состоянием
			try
			{
				CompanyRegistry.LoadFrom(BuildPostMigrationCompanies(), BuildPostMigrationBindings(), toMode);
				// контракты компаний, которых после смены режима нет, аннулируются без неустойки
				ContractRegistry.AnnulForVanishedCompanies();
				RouteOwnership.InheritVanished();
			}
			catch (Exception exActivation)
			{
				return FailWithRollback($"activate_failed: {exActivation.Message}");
			}
			try
			{
				MpMeta.Current.Mode = toMode;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModeMigration.Begin failed: {ex.Message}");
			}
			string migrationSlot;
			try
			{
				migrationSlot = SaveMigrationResult();
			}
			catch (Exception ex)
			{
				// провал сохранения = МИГРАЦИЯ НЕ УСПЕШНА: checkpoint
				// НЕ удаляем (прежний мир доступен), Done не ставим, мутации
				// остаются заблокированными — откат единственный безопасный путь.
				MpLog.Error($"MIGRATION: SAVE FAILED — rolling back, checkpoint preserved, mutations stay blocked. {ex.Message}");
				return FailWithRollback($"save_failed: {ex.Message}");
			}
			_current.State = MigrationState.Done;
			// Журнал перевязываем ДО снятия блока мутаций: новая op не должна успеть лечь в
			// прежний общий mp.opsjournal. Для нового слота (его завёл SaveMigrationResult)
			// FollowSave переведёт журнал на <slot>.opsjournal; иначе краш-реплей читает
			// пустой журнал нового слота и теряет все операции после миграции.
			RebindJournalAfterMigration(migrationSlot);
			_mutationsBlocked = false;
			// результат сохранён в основной сейв — чекпоинт больше не нужен (иначе утечка на диск)
			TryDeleteCheckpoint();
			RestorePause();
			MpLog.Info($"MIGRATION {_current.MigrationId}: {mode} -> {toMode} COMPLETED");
			return null;
		}
		catch (Exception ex)
		{
			return HandleBeginException(ex);
		}
	}

	// План миграции, блокировка мутаций, пауза и ворота «никого и никаких незакрытых
	// владельцев». null = можно идти к чекпоинту; иначе код отказа (мир ещё не тронут,
	// FailBeforeTransform уже выполнен).
	private static string PrepareStage(NetSession net, string mode, string toMode)
	{
		_current = new MigrationPlan
		{
			MigrationId = Guid.NewGuid().ToString("N"),
			FromMode = mode,
			ToMode = toMode,
			CreatedUtc = DateTime.UtcNow,
			State = MigrationState.Preparing
		};
		if (toMode == "coop")
		{
			foreach (var company in CompanyRegistry.Companies)
			{
				if (!company.IsMain)
				{
					_current.MergeCompanyGuids.Add(company.Guid);
				}
			}
		}
		_mutationsBlocked = true;
		_current.PauseWasForced = ForcePause();
		MpLog.Info($"MIGRATION {_current.MigrationId}: {mode} -> {toMode} (preparing)");
		int pendingCount = OperationStreams.PendingCommandCount();
		if (pendingCount > 0)
		{
			// реального дрейна в v1 нет: PendingCommandCount — бухгалтерия операций
			// пиров (Outcome == 0), а не очередь применения к миру; миграция идёт
			// без клиентов, поэтому продолжаем, честно логируя остаток
			MpLog.Info($"MIGRATION: {pendingCount} pending command(s) NOT drained (v1: continue)");
		}
		if (net.HasAudience())
		{
			return FailBeforeTransform("client_connected_during_prep");
		}
		if (OwnershipPolicy.HasUnresolvedOwners())
		{
			return FailBeforeTransform("unresolved_owners");
		}
		return null;
	}

	// Отказ Begin по исключению. До Transforming мир не тронут — чистый отказ
	// с разблокировкой; после — Rollback с СОХРАНЁННОЙ блокировкой мутаций.
	private static string HandleBeginException(Exception ex)
	{
		MpLog.Error($"ModeMigration.Begin failed: {ex.Message}");
		if (_current != null)
		{
			// стадию ловим ДО перезаписи в Failed: до Transforming мир не тронут —
			// чистый отказ (разблокировать); после — мир мог быть наполовину слит,
			// единственный безопасный путь Rollback с СОХРАНЁННОЙ блокировкой
			// (раньше catch безусловно разблокировал мутации)
			var stage = _current.State;
			_current.State = MigrationState.Failed;
			_current.FailureReason = ex.Message;
			if (stage is MigrationState.Preparing or MigrationState.Checkpointing)
			{
				_mutationsBlocked = false;
				RestorePause();
			}
			else
			{
				Rollback();
			}
		}
		else
		{
			_mutationsBlocked = false;
			RestorePause();
		}
		return $"exception: {ex.Message}";
	}

	// Можно ли вообще начинать миграцию; null = можно.
	private static string RefusalToBegin(NetSession net, string toMode)
	{
		if (net == null || !net.IsActive || !net.IsHost)
		{
			return "not_host";
		}
		if (net.HasAudience())
		{
			return "clients_connected";
		}
		if (IsRunning)
		{
			return "migration_already_running";
		}
		// после Rollback мутации остаются заблокированными до загрузки
		// чекпоинта (снимает Reset при старте нового мира) — в этом окне новая
		// миграция обязана быть запрещена (особенно путь save_failed, где
		// _current уже обнулён, а перезагрузка ещё идёт)
		if (_mutationsBlocked)
		{
			return "migration_rollback_pending";
		}
		// белый список toMode: значение когда-то приходило и по сети (удалённый
		// HandleCase_ModeMigrationIntent передавал msg.MigrationTargetMode как есть,
		// тип 89 — LegacyDead в таблице) — раньше любая строка, отличная
		// от текущего режима, уходила в ветку SplitToSeparate и персистилась как режим
		// партии (реестр, MpMeta, сейв). Сравнение ТОЧНОЕ, не IgnoreCase: диспетчер
		// ниже по конвейеру (toMode == "coop" в Begin/PrepareStage) регистрозависим —
		// «COOP» должен быть отвергнут здесь, а не слит по separate-ветке
		if (toMode != "coop" && toMode != "separate")
		{
			return "invalid_mode";
		}
		if (string.Equals(CompanyRegistry.Mode, toMode, StringComparison.OrdinalIgnoreCase))
		{
			return "already_in_mode";
		}
		return null;
	}

	// Ставит игру на принудительную паузу; возвращает, стояла ли она уже (для RestorePause).
	private static bool ForcePause()
	{
		bool pauseWasForced = false;
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			pauseWasForced = timeManager.ForcedPause;
			if (!pauseWasForced)
			{
				timeManager.ForcedPause = true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModeMigration.ForcePause failed: {ex.Message}");
		}
		return pauseWasForced;
	}

	// Отказ до преобразования: мир не тронут, мутации разблокируются.
	private static string FailBeforeTransform(string reason)
	{
		_current.State = MigrationState.Failed;
		_current.FailureReason = reason;
		_mutationsBlocked = false;
		RestorePause();
		return reason;
	}

	// Отказ после начала преобразования: возврат к чекпоинту.
	private static string FailWithRollback(string reason)
	{
		_current.State = MigrationState.Failed;
		_current.FailureReason = reason;
		Rollback();
		return reason;
	}

	// Записывает результат миграции в текущий слот. Исключение = миграция не удалась.
	// Возвращает имя слота, в который лёг результат.
	private static string SaveMigrationResult()
	{
		string currentSlotFilename = MpWorldSave.CurrentSlotFilename;
		if (string.IsNullOrEmpty(currentSlotFilename))
		{
			// Новый мир до первого сохранения ещё не имеет слота: раньше здесь бросали
			// исключение, и переключение режима откатывалось + перезагружало мир.
			// Просим единый писатель слотов завести его (MpWorldSave.Save делает это
			// по WorldInstanceId) и сразу пишем в него уже преобразованный мир.
			MpLog.Info("MIGRATION: у мира ещё нет слота — создаём слот для результата миграции");
			var created = MpWorldSave.Save("Multiplayer");
			currentSlotFilename = MpWorldSave.CurrentSlotFilename;
			if (string.IsNullOrEmpty(currentSlotFilename))
			{
				throw new InvalidOperationException("migration save produced no slot filename");
			}
			MultiplayerState.LastVerifiedSave = (created?.Filename) ?? currentSlotFilename;
		}
		else
		{
			var metadata = SaveManager.Save(currentSlotFilename, currentSlotFilename);
			MultiplayerState.LastVerifiedSave = (metadata?.Filename)
				?? currentSlotFilename;
		}
		if (MpMeta.SaveCurrentRules(currentSlotFilename))
		{
			MpLog.Info($"MIGRATION: результат сохранён на диск ({currentSlotFilename})");
		}
		else
		{
			// мир в слоте сохранён, но правила партии (в т.ч. новый Mode) в мета-файл не
			// записаны — после перезапуска хоста мир вернётся к прежнему режиму; миграцию
			// не откатываем (мир уже сохранён), но хост обязан увидеть сбой записи
			MpLog.Error($"MIGRATION: мир сохранён ({currentSlotFilename}), но правила партии в мета-файл не записаны");
			ModEntry.ShowNotification(MpStrings.Get("mp_rules_save_failed"));
		}
		return currentSlotFilename;
	}

	// Журнал результата миграции перевязываем только на стадии Done: сейв чекпоинта
	// (Checkpointing) и промежуточные стадии — не точка продолжения мира. Вызывается из
	// Begin сразу после Done и до снятия блока мутаций.
	internal static bool ShouldRebindJournalAfterMigration(MigrationState stage)
	{
		return stage == MigrationState.Done;
	}

	// Сбой перевязки не откатывает уже сохранённую миграцию (мир в слоте), но обязан быть
	// громким: без журнала краш после миграции потеряет все операции после неё.
	private static void RebindJournalAfterMigration(string slotFilename)
	{
		if (!ShouldRebindJournalAfterMigration(_current.State))
		{
			return;
		}
		try
		{
			OpJournal.AfterSave(slotFilename);
		}
		catch (Exception ex)
		{
			MpLog.Error($"MIGRATION: результат сохранён ({slotFilename}), но журнал операций не перевязан на слот: {ex.Message}");
		}
	}

	private const string CheckpointPrefix = "vtmp-migration-checkpoint-";

	/// <summary>Чекпоинт смены режима: гостям он не отправляется и скоро удаляется.</summary>
	internal static bool IsCheckpoint(string filename)
	{
		return filename != null && Path.GetFileName(filename).StartsWith(CheckpointPrefix, StringComparison.OrdinalIgnoreCase);
	}

	private static string SaveCheckpoint()
	{
		try
		{
			// SaveManager.Save прогоняет filename через GetFullPath (SavesDirectory + "/" + filename):
			// передавать можно ТОЛЬКО голое имя. Полный путь давал задвоенный путь, исключение
			// в SaveSerializer.Write и вечный "checkpoint_failed" на каждом Begin() (регрессия).
			string filename = $"{CheckpointPrefix}{_current.MigrationId}.sav";
			SaveManager.Save(filename, filename);
			_current.CheckpointPath = Path.Combine(SaveManager.SavesDirectory, filename);
			MpLog.Info($"MIGRATION: checkpoint saved to {_current.CheckpointPath}");
			return null;
		}
		catch (Exception ex)
		{
			return $"checkpoint_failed: {ex.Message}";
		}
	}

	private static void TryDeleteCheckpoint()
	{
		string checkpointPath = _current?.CheckpointPath;
		if (string.IsNullOrEmpty(checkpointPath))
		{
			return;
		}
		try
		{
			bool deleted = false;
			foreach (string path in new[] { checkpointPath, checkpointPath + ".mpmeta.json" })
			{
				if (File.Exists(path))
				{
					File.Delete(path);
					deleted = true;
				}
			}
			if (deleted)
			{
				MpLog.Info($"MIGRATION: checkpoint deleted ({Path.GetFileName(checkpointPath)} + meta)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Info($"MIGRATION: the temporary save {Path.GetFileName(checkpointPath)} was not deleted: {ex.Message}");
		}
	}

	internal static void CleanupOrphanCheckpointMetadata()
	{
		string savesDirectory = SaveManager.SavesDirectory;
		if (string.IsNullOrEmpty(savesDirectory) || !Directory.Exists(savesDirectory))
		{
			return;
		}
		int removed = 0;
		foreach (string metaPath in Directory.GetFiles(savesDirectory, "vtmp-migration-checkpoint-*.sav.mpmeta.json"))
		{
			string savePath = metaPath.Substring(0, metaPath.Length - ".mpmeta.json".Length);
			if (File.Exists(savePath))
			{
				continue;
			}
			File.Delete(metaPath);
			removed++;
		}
		if (removed > 0)
		{
			MpLog.Info($"MIGRATION: очищено осиротевших метаданных чекпоинта: {removed}");
		}
	}

	private static void RestorePause()
	{
		// только если паузу поставила миграция; чужую (игрок/сессия) не трогаем
		if (_current == null || _current.PauseWasForced)
		{
			return;
		}
		try
		{
			LazyManager<TimeManager>.Current.ForcedPause = false;
		}
		catch (Exception ex)
		{
			// снятие служебной паузы после миграции: если не снялась — игрок снимет вручную, мир не меняется
			MpLog.Swallowed("ModeMigration.RestorePause", ex);
		}
	}

	// Раздельные компании -> общая: активы, деньги и кредиты компаний из плана миграции
	// переходят главной, затем сводятся наука и регионы. null = успех, иначе код ошибки.
	private static string MergeToCoop()
	{
		try
		{
			var companies = Manager<CompanyManager>.Current.GetAll();
			var mainCompany = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
			if (mainCompany == null)
			{
				return "main_company_not_found";
			}
			string strayError = AdoptStrayAssets(mainCompany);
			if (strayError != null)
			{
				return strayError;
			}
			double totalMoney = mainCompany.Money;
			var mergeGuids = new HashSet<string>(_current.MergeCompanyGuids);
			for (int i = 0; i < companies.Count; i++)
			{
				var donor = companies[i];
				if (donor == mainCompany)
				{
					continue;
				}
				var donorRecord = CompanyRegistry.ByGameId(donor.Id);
				if (donorRecord != null && donorRecord.IsMain)
				{
					continue;
				}
				string donorGuid = donorRecord?.Guid;
				if (donorGuid == null || !mergeGuids.Contains(donorGuid))
				{
					continue;
				}
				totalMoney += donor.Money;
				string donorError = MergeDonorInto(mainCompany, donor);
				if (donorError != null)
				{
					return donorError;
				}
			}
			try
			{
				// ∞ в любой части: дельта даёт NaN — абсолютная установка
				if (double.IsInfinity(totalMoney) || double.IsInfinity(mainCompany.Money))
				{
					MoneySync.SetMoneyAbsolute(mainCompany, totalMoney);
				}
				else
				{
					mainCompany.AddMoney(totalMoney - mainCompany.Money, 0, false);
				}
			}
			catch (Exception ex)
			{
				// провал слияния денег — это провал миграции, а не «глухой» Dbg:
				// иначе репортим успех с несведённым балансом
				return $"merge_addmoney_failed: {ex.Message}";
			}
			// у общей компании теперь несколько штаб-квартир: главной становится старшая по уровню
			HeadquartersOwnership.Refresh();
			MpLog.Info($"MIGRATION merge: уровень общей штаб-квартиры = {mainCompany.Headquarters?.Level ?? 0}");
			string mergeResearchError = MergeResearch();
			if (mergeResearchError != null)
			{
				return mergeResearchError;
			}
			string mergeRegionsError = MergeRegions();
			if (mergeRegionsError != null)
			{
				return mergeRegionsError;
			}
			MpLog.Info($"MIGRATION merge: total money after = {totalMoney:F0}");
			return null;
		}
		catch (Exception ex)
		{
			return $"merge_failed: {ex.Message}";
		}
	}

	// Одна вливаемая компания: активы и кредиты — главной, собственный баланс обнуляется
	// (сами деньги добавляет вызывающий, общей суммой). null = успех.
	private static string MergeDonorInto(Company mainCompany, Company donor)
	{
		int transferFailures = TransferAllAssets(donor, mainCompany);
		if (transferFailures > 0)
		{
			// непереведённые активы = рассинхрон: валидатор их не видит,
			// миграция обязана упасть и откатиться
			return $"asset_transfer_failed: {transferFailures} unit(s) of {donor.Name}";
		}
		MpLog.Info($"MIGRATION merge: company {donor.Name} (id={donor.Id}) merged into main, +{donor.Money:F0}");
		// кредиты донора переносятся в main — раньше LoanCount
		// терялся и долг «исчезал» при слиянии
		try
		{
			if (donor.LoanCount > 0)
			{
				// фиксируем ДО переноса: лог ниже когда-то читал уже
				// обнулённый LoanCount донора и всегда печатал «+0»
				int donorLoans = donor.LoanCount;
				var loanSetter = typeof(Company).GetProperty("LoanCount", BindingFlags.Instance
					| BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
				if (loanSetter == null)
				{
					// долг донора при «успешной» миграции просто исчезал (баланс
					// обнулялся ниже, донор выпадал из реестра) — честный провал
					return $"loan_transfer_failed: {donor.Name}: LoanCount setter unavailable ({donorLoans} loan(s))";
				}
				int mergedLoans = mainCompany.LoanCount + donorLoans;
				if (mergedLoans > mainCompany.MaxLoanCount)
				{
					// сумма кредитов выше MaxLoanCount: ваниль держит инвариант
					// «LoanCount <= MaxLoanCount» только гейтом CanBorrow (Company.cs:136),
					// сеттер его обходит — слитая компания оставалась бы «выше максимума»,
					// и UI займа уходил в минус (BudgetSummaryWindow.GetBorrowCount).
					// «Сбросить» лишний долг нельзя — исказим принципал; вместо этого
					// поднимаем потолок публичным InitializeLoan (ставит и LoanCount, и
					// _maxLoanCount = loanCount + extraLoanCount). Все компании создаются
					// одинаковым InitializeLoan (CompanyRegistry.cs:238), а ExpensesInflation
					// всегда >= 1 (InflationManager.GetInflation), поэтому при переполнении
					// mergedLoans выше и старого raw-потолка — потолок только растёт
					int maxBefore = mainCompany.MaxLoanCount;
					mainCompany.InitializeLoan(mergedLoans, 0, mainCompany.LoanStep, mainCompany.LoanInterest);
					MpLog.Info($"MIGRATION merge: LoanCount +{donorLoans} от {donor.Name}, лимит займов поднят {maxBefore} -> {mainCompany.MaxLoanCount}");
				}
				else
				{
					loanSetter.Invoke(mainCompany, new object[] { mergedLoans });
					MpLog.Info($"MIGRATION merge: LoanCount +{donorLoans} от {donor.Name}");
				}
				// донора обнулить — иначе долг удваивается
				loanSetter.Invoke(donor, new object[] { 0 });
			}
		}
		catch (Exception exLoans)
		{
			return $"loan_transfer_failed: {donor.Name}: {exLoans.Message}";
		}
		// баланс донора перенесён в main: донор обязан быть обнулён —
		// компания остаётся в CompanyManager, и необнулённый баланс
		// дублирует мировые деньги после миграции
		try
		{
			// ∞-баланс: AddMoney(-∞) = NaN (ломает UI
			// и MoneySync) — обнуляем абсолютной установкой
			if (double.IsInfinity(donor.Money))
			{
				MoneySync.SetMoneyAbsolute(donor, 0.0);
			}
			else
			{
				donor.AddMoney(-donor.Money, 0, false);
			}
		}
		catch (Exception exDonor)
		{
			return $"donor_zero_failed: {donor.Name}: {exDonor.Message}";
		}
		return null;
	}

	// возвращает число НЕпереведённых активов (0 = всё чисто): сбой переноса — рассинхрон,
	// который ValidateInvariants не видит, поэтому вызывающий обязан провалить миграцию
	private static int TransferAllAssets(Company from, Company to)
	{
		int failures = 0;
		try
		{
			// снимок, а не живой список: смена владельца убирает элемент из списка и ставит на
			// его место последний — перебор по живому пропускал его, и часть имущества
			// оставалась у прежней компании
			var buildings = LazyManager<BuildingManager>.Current.GetAll(from).ToList();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building != null && building.Company == from)
				{
					try
					{
						building.Company = to;
					}
					catch (Exception ex)
					{
						failures++;
						MpLog.Dbg($"ModeMigration.TransferAllAssets failed (#2): {ex.Message}");
					}
				}
			}
			var trackUnits = LazyManager<TrackUnitManager>.Current.GetAll(from).ToList();
			for (int i = 0; i < trackUnits.Count; i++)
			{
				var unit = trackUnits[i];
				if (unit != null && unit.Company == from)
				{
					try
					{
						unit.Company = to;
					}
					catch (Exception ex)
					{
						failures++;
						MpLog.Dbg($"ModeMigration.TransferAllAssets failed: {ex.Message}");
					}
				}
			}
		}
		catch (Exception ex)
		{
			failures++;
			MpLog.Dbg($"TransferAllAssets: {ex.Message}");
		}
		RelabelBuildings();
		return failures;
	}

	// подписи над зданиями носят название и цвет владельца, а он только что сменился
	private static void RelabelBuildings()
	{
		foreach (var label in UnityEngine.Resources.FindObjectsOfTypeAll<LabelIndicator>())
		{
			if (label is HeadquartersIndicator || label is LabIndicator)
			{
				label.MarkContentDirty();
			}
		}
	}

	// Имущество компаний, которых в реестре уже нет, — главной. Оно осталось в мирах, которые
	// до исправления TransferAllAssets перевели из раздельного режима в общий: записи слитых
	// компаний убраны, а часть построек и машин всё ещё числится за ними. null = успех
	private static string AdoptStrayAssets(Company mainCompany)
	{
		var companies = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			var company = companies[i];
			if (company == mainCompany || CompanyRegistry.ByGameId(company.Id) != null)
			{
				continue;
			}
			int strayCount = LazyManager<BuildingManager>.Current.GetAll(company).Count
				+ LazyManager<TrackUnitManager>.Current.GetAll(company).Count;
			if (strayCount == 0)
			{
				continue;
			}
			int failures = TransferAllAssets(company, mainCompany);
			if (failures > 0)
			{
				return $"asset_transfer_failed: {failures} unit(s) of {company.Name}";
			}
			MpLog.Info($"MIGRATION: имущество компании без записи '{company.Name}' (id={company.Id}) передано главной: {strayCount}");
		}
		HeadquartersOwnership.Refresh();
		return null;
	}

	private static string MergeResearch()
	{
		try
		{
			var unlockedByCompany = CompanyResearch.Snapshot();
			var allUnlocked = new HashSet<int>();
			foreach (var companyUnlocks in unlockedByCompany)
			{
				allUnlocked.UnionWith(companyUnlocks.Value);
			}
			var progressByCompany = CompanyResearch.ProgressSnapshot();
			var bestProgress = new Dictionary<int, int>();
			foreach (var companyProgress in progressByCompany)
			{
				foreach (var techProgress in companyProgress.Value)
				{
					bestProgress.TryGetValue(techProgress.Key, out var knownProgress);
					if (techProgress.Value > knownProgress)
					{
						bestProgress[techProgress.Key] = techProgress.Value;
					}
				}
			}
			var inheritanceBase = CompanyResearch.InheritanceBase ?? new HashSet<int>();
			CompanyResearch.LoadFrom(new Dictionary<string, List<int>> {
			{
				CompanyResearch.CoopMainKey,
				new List<int>(allUnlocked)
			} }, inheritanceBase, ToProgressDict(bestProgress));
			// ванильный ResearchManager ОБЯЗАН получить объединение —
			// в coop-режиме ВСЕ потребители читают ваниль, а не CompanyResearch.
			// Без этого наука обеих компаний исчезает после слияния.
			// Эффекты (unlock-события) подавлены флагом Applying — повторной выдачи нет.
			int vanilla = 0;
			int progressSynced = 0;
			ResearchManager_Complete_Patch.Applying = true;
			try
			{
				// Смотрим на науку глобально: режим ещё separate, а записей компаний после
				// LoadFrom нет — «компания» отвечала бы «не изучено» даже на давно завершённое,
				// Complete перевыполнял бы каждое, а подписчик вернул бы в записи реальный ключ
				// компании. С таким ключом следующий переход в separate не пересеивал науку
				CompanyResearch.WithGlobalResearchView(
					() => vanilla = CompleteMissingInVanilla(allUnlocked, bestProgress, out progressSynced));
				if (vanilla > 0)
				{
					MpLog.Info(
						$"MIGRATION/MergeResearch: {vanilla} исследований перенесено в ванильный ResearchManager (эффекты подавлены)");
				}
				MpLog.Info(
					$"MIGRATION/MergeResearch: прогресс {progressSynced} исследований перенесён в ванильные CompletedDays");
			}
			finally
			{
				ResearchManager_Complete_Patch.Applying = false;
			}
			//coop-эра: следующий сплит обязан пересеять науку заново (ваниль уже
			// содержит объединение). Без сброса SeedFromGlobalOnSeparation уходил в
			// ранний return по факту "__coop_main__"-записи — и вся наука терялась
			// в separate после раунд-трипа
			CompanyResearch.ResetSeparationState();
			return null;
		}
		catch (Exception ex)
		{
			// ошибка слияния research видна вызывающему — миграция падает и откатывается
			return $"merge_research_failed: {ex.Message}";
		}
	}

	// Дополняет ванильный ResearchManager до объединения: завершает только то, что в нём ещё
	// не завершено, и переносит прогресс separate-эры в ванильные CompletedDays: completed => Days,
	// частичные => bestProgress (без регрессии уже накопленного). Вызывать под глобальным
	// взглядом (CompanyResearch.WithGlobalResearchView). Возвращает число перенесённых исследований
	private static int CompleteMissingInVanilla(HashSet<int> allUnlocked, Dictionary<int, int> bestProgress,
		out int progressSynced)
	{
		var rm = LazyManager<ResearchManager>.Current;
		var researches = Manager<AssetLibrary>.Current.GetAll<Research>();
		int vanilla = 0;
		foreach (var research in researches)
		{
			if (research != null && allUnlocked.Contains(research.AssetId) && !rm.IsCompleted(research))
			{
				rm.Complete(research);
				vanilla++;
			}
		}
		progressSynced = SyncVanillaProgress(rm, researches, allUnlocked, bestProgress);
		return vanilla;
	}

	// Переносит прогресс в ванильные CompletedDays после завершения недостающих тем:
	// - completed (в separate хотя бы у одной компании или уже в ванили) => Days:
	//   Complete() не выставляет CompletedDays, а старый MergeResearch мог оставить
	//   Completed=true/CompletedDays=0 — ванильный GetRemainingDays после возврата
	//   в coop снова запускал такую тему и жёг PricePerDay;
	// - частичные темы => bestProgress (чтобы coop не заставлял оплачивать пройденные дни).
	// Возвращает число исследований, для которых запись в _states удалась.
	internal static int SyncVanillaProgress(ResearchManager rm, List<Research> researches,
		HashSet<int> allUnlocked, Dictionary<int, int> bestProgress)
	{
		int synced = 0;
		foreach (var research in researches)
		{
			if (research == null)
			{
				continue;
			}
			bool completed = allUnlocked.Contains(research.AssetId) || rm.IsCompleted(research);
			int targetDays;
			if (completed)
			{
				targetDays = ResearchProgressTransfer.NormalizeCompletedDays(research, completed: true, 0);
			}
			else if (bestProgress != null && bestProgress.TryGetValue(research.AssetId, out int partialDays))
			{
				targetDays = ResearchProgressTransfer.NormalizeCompletedDays(research, completed: false, partialDays);
			}
			else
			{
				continue;
			}
			if (ResearchProgressTransfer.SetCompletedDays(rm, research, targetDays))
			{
				synced++;
			}
			else
			{
				MpLog.Dbg($"MIGRATION/SyncVanillaProgress: не удалось записать ванильные CompletedDays research {research.AssetId}");
			}
		}
		return synced;
	}

	private static Dictionary<string, Dictionary<int, int>> ToProgressDict(Dictionary<int, int> flat)
	{
		var progress = new Dictionary<string, Dictionary<int, int>>();
		if (flat.Count > 0)
		{
			progress[CompanyResearch.CoopMainKey] = flat;
		}
		return progress;
	}

	private static string MergeRegions()
	{
		// регионы глобальны — сливать нечего; сигнатура string для единообразия с MergeResearch
		MpLog.Dbg("MergeRegions: regions are global, nothing to merge");
		return null;
	}

	// Хост и соло, загрузка мира: исправляет миры, слитые в общую игру до этой проверки, —
	// иначе часть построек, машин и маршрутов так и числилась бы за исчезнувшей компанией
	internal static void RepairMergedWorldOnLoad()
	{
		var mainCompany = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
		if (CompanyRegistry.IsSeparate || mainCompany == null)
		{
			return;
		}
		string error = AdoptStrayAssets(mainCompany);
		if (error != null)
		{
			MpLog.Error($"MIGRATION repair on load: {error}");
		}
		RouteOwnership.InheritVanished();
	}

	private static string SplitToSeparate()
	{
		try
		{
			var mainCompany = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
			if (mainCompany == null)
			{
				return "main_company_not_found";
			}
			string strayError = AdoptStrayAssets(mainCompany);
			if (strayError != null)
			{
				return strayError;
			}
			CompanyResearch.SeedFromGlobalOnSeparation();
			// как в UI-пути (MpSettingsWindow) и WorldExtension: без сидинга лицензий
			// миграция в separate оставляла Licenses пустыми и AreaLicensed резал
			// ВСЁ строительство до ручной покупки лицензий заново
			CompanyRegions.SeedFromUnlocked();
			MpLog.Info("MIGRATION split: research seeded from global, region licenses seeded");
			return null;
		}
		catch (Exception ex)
		{
			return $"split_failed: {ex.Message}";
		}
	}

	/// <summary> UI-тумблер separate->coop: сводка науки главной
	/// компании из CompanyResearch в ваниль (MergeResearch) + сброс состояния
	/// разделения — без этого наука за separate-период терялась.</summary>
	public static string MergeResearchForUiToggle()
	{
		try
		{
			string error = MergeResearch();
			if (error == null)
			{
				CompanyResearch.ResetSeparationState();
			}
			return error;
		}
		catch (Exception ex)
		{
			return $"ui_merge_failed: {ex.Message}";
		}
	}

	// Сирота — построенное здание без компании и без города. Деревья и декорации не в счёт:
	// генератор мира и инструмент посадки строят их ничьими, они есть в каждом обычном
	// мире, и с ними проверка отклоняла любую смену режима
	internal static bool IsOrphanAfterMigration(Building building)
	{
		return building != null && building.IsBuilt && building.Company == null && building.City == null
			&& !(building is Plant) && !(building is Decoration);
	}

	private static string ValidateInvariants()
	{
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			int violationCount = 0;
			for (int i = 0; i < buildings.Count; i++)
			{
				if (IsOrphanAfterMigration(buildings[i]))
				{
					violationCount++;
					// без имён отказ «orphan_buildings: 9» нечем разбирать: хост не знает, что чинить
					if (violationCount <= 20)
					{
						var orphan = buildings[i];
						MpLog.Info($"MIGRATION orphan: {orphan.GetType().Name} {orphan.AssetId}@{orphan.Position.X},{orphan.Position.Y},{orphan.Position.Z}"
							+ $" parent={orphan.Parent?.GetType().Name ?? "-"} parentCompany={orphan.Parent?.Company?.Id ?? 0}");
					}
				}
			}
			if (violationCount > 0)
			{
				return $"orphan_buildings: {violationCount}";
			}
			if (OwnershipPolicy.HasDamaged())
			{
				return "damaged_ownership";
			}
			if (CompanyRegistry.MainRecord == null)
			{
				return "main_company_missing";
			}
			// NaN-баланс любой компании — порча сейва на входе:
			// миграция обязана отказаться, а не закреплять NaN в объединённом балансе
			for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
			{
				var company = CompanyRegistry.GameCompany(CompanyRegistry.Companies[i]);
				if (company != null && double.IsNaN(company.Money))
				{
					return $"nan_money: {company.Name}";
				}
			}
			return null;
		}
		catch (Exception ex)
		{
			return $"validate_exception: {ex.Message}";
		}
	}

	private static void Rollback()
	{
		try
		{
			// Инвариант: мутации ОСТАЮТСЯ
			// заблокированными до подтверждённой загрузки чекпоинта. Раньше false
			// снималось первой строкой: при неудачной перезагрузке (нет файла / пак
			// не разрешился / исключение чтения) хост оставался в наполовину
			// слитом мире с ОТКРЫТЫМИ мутациями. Разблокировка приходит только со
			// стартом нового мира (Deinitialize -> ModeMigration.Reset).
			// Паузу тоже не снимаем: старый мир непригоден.
			string checkpointPath = _current?.CheckpointPath;
			// _current обнуляем ДО перезагрузки: иначе Deinitialize старого мира
			// вызовет Reset -> TryDeleteCheckpoint и удалит файл, из которого
			// ещё идёт загрузка (лог ниже называет его ручным резервом)
			_current = null;
			if (string.IsNullOrEmpty(checkpointPath) || !File.Exists(checkpointPath))
			{
				MpLog.Error(
					$"MIGRATION rollback: чекпоинт недоступен ({checkpointPath ?? "<null>"}) — мир ОСТАЁТСЯ НА ПАУЗЕ с заблокированными "
						+ "мутациями; перезагрузи сейв вручную");
				ForcePauseForBrokenWorld();
				return;
			}
			// откат по-настоящему использует чекпоинт — перезагружаем мир из
			// домиграционного состояния (раньше файл писался, но никто его не читал)
			MpLog.Info(
				$"MIGRATION rollback: перезагружаем мир из чекпоинта {checkpointPath} (мутации заблокированы до завершения загрузки)");
			string capturedPath = checkpointPath;
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					var metadata = SaveSerializer.ReadMetadata<ExtendedSaveMetadata>(capturedPath);
					EditSaveMetadataWindow.GetPacksForSave(metadata, out var packs, out var missingPacks);
					if (!ActivePackResolver.ApplyToSave(packs, missingPacks))
					{
						MpLog.Error(
							"MIGRATION rollback: мультиплеер-пак не разрешился — мир ОСТАЁТСЯ НА ПАУЗЕ с "
								+ $"заблокированными мутациями; файл чекпоинта цел: {capturedPath}");
						ForcePauseForBrokenWorld();
						return;
					}
					// Чекпоинта при разборе хостинга эта загрузка не делает: уходящий мир наполовину
					// преобразован, и чекпоинт перезаписал бы им домиграционный слот партии
					// (EndHosting смотрит на RollbackPending)
					LoadGameHelper.Load(metadata, packs);
					MpLog.Info($"MIGRATION rollback: мир перезагружается из чекпоинта (файл сохранён как ручной резерв: {capturedPath})");
				}
				catch (Exception ex)
				{
					MpLog.Error(
						$"MIGRATION rollback load failed: {ex.Message} — мир ОСТАЁТСЯ НА ПАУЗЕ с "
							+ $"заблокированными мутациями; восстанови сейв вручную: {capturedPath}");
					ForcePauseForBrokenWorld();
				}
			});
		}
		catch (Exception ex)
		{
			MpLog.WorldFault("ModeMigration.Rollback", ex);
			ForcePauseForBrokenWorld();
		}
	}

	/// <summary>Аварийный режим неудавшегося отката: мир принудительно на паузе,
	/// мутации заблокированы. Выход — только загрузка другого сейва.</summary>
	private static void ForcePauseForBrokenWorld()
	{
		try
		{
			if (LazyManager<TimeManager>.IsInitialized)
			{
				LazyManager<TimeManager>.Current.ForcedPause = true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModeMigration.ForcePauseForBrokenWorld failed: {ex.Message}");
		}
	}

	private static List<CompanyRecord> BuildPostMigrationCompanies()
	{
		var companyRecords = new List<CompanyRecord>();
		if (_current.ToMode == "coop")
		{
			var mainRecord = CompanyRegistry.MainRecord;
			if (mainRecord != null)
			{
				companyRecords.Add(new CompanyRecord
				{
					Guid = mainRecord.Guid,
					CompanyId = mainRecord.CompanyId,
					Name = mainRecord.Name,
					ColorHex = mainRecord.ColorHex,
					IsMain = true,
					StartupGranted = true
				});
			}
		}
		else
		{
			foreach (var company in CompanyRegistry.Companies)
			{
				companyRecords.Add(new CompanyRecord
				{
					Guid = company.Guid,
					CompanyId = company.CompanyId,
					Name = company.Name,
					ColorHex = company.ColorHex,
					IsMain = company.IsMain,
					StartupGranted = company.StartupGranted
				});
			}
		}
		return companyRecords;
	}

	private static List<PlayerBinding> BuildPostMigrationBindings()
	{
		var playerBindings = new List<PlayerBinding>();
		var bindings = CompanyRegistry.Bindings;
		if (bindings != null)
		{
			// в coop привязки всех игроков указывают на главную; перенести такую в
			// separate — AssignOrProvision молча вернёт вернувшегося игрока в живую
			// компанию хоста, и «раздельный» режим для игроков coop-эры останется
			// фиктивным. Привязки к главной сбрасываем: без записи игрок при
			// следующем входе идёт путём новичка (IsSeparate -> Provision) и
			// получает СВОЮ компанию. Хост не затронут: он через Bind никогда не
			// проходит и играет главной без записи. Привязки к не-главным
			// компаниям копируются дословно — их живость по-прежнему решает
			// AssignOrProvision на входе игрока
			string mainGuid = _current.ToMode == "separate" ? CompanyRegistry.MainRecord?.Guid : null;
			foreach (var binding in bindings)
			{
				if (mainGuid != null && string.Equals(binding.CompanyGuid, mainGuid, StringComparison.Ordinal))
				{
					string who = string.IsNullOrEmpty(binding.LastDisplayName) ? binding.PlayerGuid : binding.LastDisplayName;
					MpLog.Info($"MIGRATION split: привязка {who} к главной сброшена — при входе получит собственную компанию");
					continue;
				}
				playerBindings.Add(new PlayerBinding
				{
					PlayerGuid = binding.PlayerGuid,
					CompanyGuid = binding.CompanyGuid
				});
			}
		}
		return playerBindings;
	}

	public static void Reset()
	{
		// паузу снимаем только если её поставила миграция (а не безусловно —
		// чужая пауза игрока/сессии не наше дело); чекпоинт удаляем — сессия кончилась
		RestorePause();
		TryDeleteCheckpoint();
		_current = null;
		_mutationsBlocked = false;
	}
}

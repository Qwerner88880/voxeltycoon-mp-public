using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP.Net;

// Исследования по компаниям (режим раздельных компаний): что завершено и сколько дней накоплено.
public static class CompanyResearch
{
	private static readonly object Gate = new();

	private static readonly Dictionary<string, HashSet<int>> Completed = new();

	private static HashSet<int> _inheritanceBase;

	private static readonly Dictionary<string, Dictionary<int, int>> Progress = new();

	// Чтение ГЛОБАЛЬНОГО списка игры в момент перехода в separate: к этому времени Mode
	// уже "separate", и патчи IsCompleted/IsUnlocked отвечали бы из ещё пустого набора
	// компании — база наследования получала 0 исследований, и всё строительство было
	// заперто («нечего строить»). Пока флаг поднят, патчи не вмешиваются.
	[ThreadStatic]
	private static bool _readingGlobal;

	public static bool IsSeparateActive => CompanyRegistry.IsSeparate && !_readingGlobal;

	public static HashSet<int> InheritanceBase
	{
		get
		{
			lock (Gate)
			{
				// копия: мутабельная ссылка из-под лока позволяла менять базу извне без синхронизации
				return _inheritanceBase == null ? null : new HashSet<int>(_inheritanceBase);
			}
		}
	}

	public static bool IsCompleted(string companyGuid, int researchAssetId)
	{
		if (!IsSeparateActive)
		{
			try
			{
				var researchManager = LazyManager<ResearchManager>.Current;
				var researches = researchManager.GetAll();
				for (int i = 0; i < researches.Count; i++)
				{
					if (researches[i].AssetId == researchAssetId)
					{
						return researchManager.IsCompleted(researches[i]);
					}
				}
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"CompanyResearch.IsCompleted failed: {exNet.Message}");
			}
			return false;
		}
		if (string.IsNullOrEmpty(companyGuid))
		{
			// fail-closed: отдельный режим + неразрешённый актор раньше падал в
			// глобальную ветку — объединение наук ВСЕХ компаний партии; неразрешённый
			// актор не должен видеть чужую науку (паттерн deny из CompanyRegions)
			return false;
		}
		lock (Gate)
		{
			return Completed.TryGetValue(companyGuid, out var completedIds) && completedIds.Contains(researchAssetId);
		}
	}

	public static void Complete(string companyGuid, int researchAssetId)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		lock (Gate)
		{
			if (!Completed.TryGetValue(companyGuid, out var completedIds))
			{
				completedIds = new HashSet<int>();
				Completed[companyGuid] = completedIds;
			}
			completedIds.Add(researchAssetId);
		}
	}

	public static void SeedCompany(string companyGuid)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		lock (Gate)
		{
			if (!Completed.TryGetValue(companyGuid, out var completedIds) || completedIds.Count <= 0)
			{
				var baseIds = _inheritanceBase ?? CaptureGlobalCompleted();
				Completed[companyGuid] = new HashSet<int>(baseIds);
				MpLog.Info(
					$"RESEARCH seeded company {companyGuid.Substring(0, Math.Min(8, companyGuid.Length))} with {baseIds.Count} completed");
			}
		}
	}

	private static HashSet<int> CaptureGlobalCompleted()
	{
		var completedIds = new HashSet<int>();
		bool previous = _readingGlobal;
		_readingGlobal = true;
		try
		{
			var researchManager = LazyManager<ResearchManager>.Current;
			var researches = researchManager.GetAll();
			for (int i = 0; i < researches.Count; i++)
			{
				try
				{
					if (researchManager.IsCompleted(researches[i]))
					{
						completedIds.Add(researches[i].AssetId);
					}
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"CompanyResearch.CaptureGlobalCompleted failed (#2): {exNet.Message}");
				}
			}
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"CompanyResearch.CaptureGlobalCompleted failed: {exNet.Message}");
		}
		finally
		{
			_readingGlobal = previous;
		}
		return completedIds;
	}

	/// <summary>Выполнить действие с глобальным взглядом на науку: пока флаг поднят, патчи
	/// науки отвечают по ванильному ResearchManager и ничего не пишут в записи компаний.
	/// Нужно там, где записи компаний только что заменены (слияние компаний): иначе
	/// «компания» отвечает «не изучено» даже на давно завершённое исследование.</summary>
	internal static void WithGlobalResearchView(Action action)
	{
		bool previous = _readingGlobal;
		_readingGlobal = true;
		try
		{
			action();
		}
		finally
		{
			_readingGlobal = previous;
		}
	}

	public static Dictionary<string, List<int>> Snapshot()
	{
		lock (Gate)
		{
			var snapshot = new Dictionary<string, List<int>>();
			foreach (var companyResearch in Completed)
			{
				var researchIds = new List<int>(companyResearch.Value);
				researchIds.Sort();
				snapshot[companyResearch.Key] = researchIds;
			}
			return snapshot;
		}
	}

	public static void LoadFrom(Dictionary<string, List<int>> data, HashSet<int> inheritanceBase,
		Dictionary<string, Dictionary<int, int>> progress = null)
	{
		lock (Gate)
		{
			// validate-then-swap: сначала полностью строим НОВЫЕ словари, текущее состояние
			// заменяем только при успехе. Раньше Clear() шёл первым — исключение на битой
			// записи (null-значение) посреди цикла необратимо стирало исследования всех компаний
			var loaded = new Dictionary<string, HashSet<int>>();
			if (data != null)
			{
				foreach (var datum in data)
				{
					loaded[datum.Key] = new HashSet<int>(datum.Value ?? new List<int>());
				}
			}
			var progressCopy = new Dictionary<string, Dictionary<int, int>>();
			if (progress != null)
			{
				foreach (var companyProgress in progress)
				{
					progressCopy[companyProgress.Key] = new Dictionary<int, int>(companyProgress.Value ?? new Dictionary<int, int>());
				}
			}
			Completed.Clear();
			foreach (var completedEntry in loaded)
			{
				Completed[completedEntry.Key] = completedEntry.Value;
			}
			Progress.Clear();
			foreach (var progressEntry in progressCopy)
			{
				Progress[progressEntry.Key] = progressEntry.Value;
			}
			_inheritanceBase = inheritanceBase;
		}
	}

	public static Dictionary<string, Dictionary<int, int>> ProgressSnapshot()
	{
		lock (Gate)
		{
			var snapshot = new Dictionary<string, Dictionary<int, int>>();
			foreach (var entry in Progress)
			{
				snapshot[entry.Key] = new Dictionary<int, int>(entry.Value);
			}
			return snapshot;
		}
	}

	// псевдо-ключ, под которым MergeResearch хранит объединённую науку в coop-эре
	internal static readonly string CoopMainKey = "__coop_main__";

	private static bool _seededForSeparate;

	public static void SeedFromGlobalOnSeparation()
	{
		lock (Gate)
		{
			if (_seededForSeparate)
			{
				return;
			}
			// старый гейт «Completed.Count > 0» глух и после merge: в состоянии
			// оставалась только запись __coop_main__, и повторный сплит не сеял
			// НИЧЕГО — вся наука пропадала в separate. Реальное
			// персистентное состояние (загрузка сейва) по-прежнему не трогаем.
			bool hasRealCompanyState = _inheritanceBase != null;
			if (!hasRealCompanyState)
			{
				foreach (string companyGuid in Completed.Keys)
				{
					if (!string.Equals(companyGuid, CoopMainKey, StringComparison.Ordinal))
					{
						hasRealCompanyState = true;
						break;
					}
				}
			}
			if (hasRealCompanyState)
			{
				return;
			}
			var completedIds = CaptureGlobalCompleted();
			_inheritanceBase = completedIds;
			foreach (var company in CompanyRegistry.Companies)
			{
				Completed[company.Guid] = new HashSet<int>(completedIds);
			}
			_seededForSeparate = true;
			MpLog.Info(
				$"RESEARCH separated: inheritance base seeded ({completedIds.Count} "
					+ $"completed) to {CompanyRegistry.Companies.Count} company(ies)");
		}
	}

	/// <summary>Сброс маркеров сплита (вызывается из MergeResearch после слияния):
	/// следующий переход в separate обязан пересеять науку заново.</summary>
	public static void ResetSeparationState()
	{
		lock (Gate)
		{
			_seededForSeparate = false;
			_inheritanceBase = null;
		}
	}

	public static void IncrementProgress(string companyGuid, int researchAssetId)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		lock (Gate)
		{
			if (!Progress.TryGetValue(companyGuid, out var daysByResearch))
			{
				daysByResearch = new Dictionary<int, int>();
				Progress[companyGuid] = daysByResearch;
			}
			daysByResearch.TryGetValue(researchAssetId, out var days);
			daysByResearch[researchAssetId] = days + 1;
		}
	}

	public static int GetProgressDays(string companyGuid, int researchAssetId)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return 0;
		}
		lock (Gate)
		{
			if (Progress.TryGetValue(companyGuid, out var daysByResearch) && daysByResearch.TryGetValue(researchAssetId, out var days))
			{
				return days;
			}
			return 0;
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			Completed.Clear();
			Progress.Clear();
			_inheritanceBase = null;
			// флаг переживал Clear (Deinitialize на каждой выгрузке мира):
			// повторное включение separate в процессе игры не засеивало науку — пусто у ВСЕХ
			_seededForSeparate = false;
		}
	}
}

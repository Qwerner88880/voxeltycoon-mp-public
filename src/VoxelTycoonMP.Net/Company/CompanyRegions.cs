using System;
using System.Collections.Generic;
using VoxelTycoon;

namespace VoxelTycoonMP.Net;

// Лицензии компаний на регионы (режим раздельных компаний): кто какой регион купил.
public static class CompanyRegions
{
	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly Dictionary<string, HashSet<int>> Licenses = new();
	}

	private static readonly PartyData<State> Party = new(Gate);

	public static bool IsSeparateActive => CompanyRegistry.IsSeparate;

	public static bool HasLicense(string companyGuid, int regionId)
	{
		if (!IsSeparateActive)
		{
			return true;
		}
		// в separate НЕразрешённый актор не получает «всё лицензировано»:
		// пустой guid раньше fail-open'ил любую проверку лицензии
		if (string.IsNullOrEmpty(companyGuid))
		{
			MpLog.Dbg("CompanyRegions.HasLicense: unresolved actor — deny");
			return false;
		}
		lock (Gate)
		{
			return Party.Current.Licenses.TryGetValue(companyGuid, out var regionIds) && regionIds.Contains(regionId);
		}
	}

	public static void Grant(string companyGuid, int regionId)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		lock (Gate)
		{
			if (!Party.Current.Licenses.TryGetValue(companyGuid, out var regionIds))
			{
				regionIds = new HashSet<int>();
				Party.Current.Licenses[companyGuid] = regionIds;
			}
			regionIds.Add(regionId);
		}
	}

	/// <summary>Есть ли у компании запись о лицензиях; пустая запись — тоже запись</summary>
	public static bool HasRecord(string companyGuid)
	{
		lock (Gate)
		{
			return Party.Current.Licenses.ContainsKey(companyGuid);
		}
	}

	public static Dictionary<string, List<int>> Snapshot()
	{
		lock (Gate)
		{
			var snapshot = new Dictionary<string, List<int>>();
			foreach (var license in Party.Current.Licenses)
			{
				var regionIds = new List<int>(license.Value);
				regionIds.Sort();
				snapshot[license.Key] = regionIds;
			}
			return snapshot;
		}
	}

	public static void LoadFrom(Dictionary<string, List<int>> data)
	{
		lock (Gate)
		{
			// validate-then-swap: строим новый словарь полностью, текущее состояние
			// заменяем только при успехе (6-й случай паттерна Clear-до-валидации)
			var loaded = new Dictionary<string, HashSet<int>>();
			if (data != null)
			{
				foreach (var datum in data)
				{
					loaded[datum.Key] = new HashSet<int>(datum.Value ?? new List<int>());
				}
			}
			Party.Current.Licenses.Clear();
			foreach (var companyRegions in loaded)
			{
				Party.Current.Licenses[companyRegions.Key] = companyRegions.Value;
			}
		}
	}

	public static bool HasAnyLicense()
	{
		lock (Gate)
		{
			foreach (var license in Party.Current.Licenses)
			{
				if (license.Value.Count > 0)
				{
					return true;
				}
			}
			return false;
		}
	}

	public static void Clear()
	{
		Party.Reset();
	}

	/// <summary>Стартовые лицензии новой компании (игрок вошёл в separate-мир). Раньше
	/// SeedFromUnlocked отрабатывал только при переключении режима для УЖЕ существующих
	/// компаний: новая получала науку (SeedCompany), но ни одного региона — хост отклонял
	/// любую её постройку и путь («REGION-LICENSE-DENIED: build at … without license»).
	/// Основа — регионы, лицензированные главной компанией (её стартовый набор), иначе все
	/// открытые в мире.</summary>
	public static void SeedCompany(string companyGuid)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		try
		{
			var baseIds = new HashSet<int>();
			lock (Gate)
			{
				var main = CompanyRegistry.MainRecord;
				if (main != null && main.Guid != companyGuid && Party.Current.Licenses.TryGetValue(main.Guid, out var mainIds))
				{
					baseIds.UnionWith(mainIds);
				}
			}
			if (baseIds.Count == 0)
			{
				var regions = Manager<RegionManager>.Current.Regions;
				for (int i = 0; i < regions.Count; i++)
				{
					if (regions[i].State == RegionState.Unlocked)
					{
						baseIds.Add(regions[i].Id);
					}
				}
			}
			lock (Gate)
			{
				if (!Party.Current.Licenses.TryGetValue(companyGuid, out var own))
				{
					own = new HashSet<int>();
					Party.Current.Licenses[companyGuid] = own;
				}
				own.UnionWith(baseIds);
			}
			MpLog.Info(
				$"REGIONS starter licenses: {baseIds.Count} region(s) to company {companyGuid.Substring(0, Math.Min(8, companyGuid.Length))}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyRegions.SeedCompany failed: {ex.Message}");
		}
	}

	public static void SeedFromUnlocked()
	{
		try
		{
			var regions = Manager<RegionManager>.Current.Regions;
			var unlockedIds = new List<int>();
			for (int i = 0; i < regions.Count; i++)
			{
				if (regions[i].State == RegionState.Unlocked)
				{
					unlockedIds.Add(regions[i].Id);
				}
			}
			lock (Gate)
			{
				foreach (var company in CompanyRegistry.Companies)
				{
					if (!Party.Current.Licenses.TryGetValue(company.Guid, out var regionIds))
					{
						regionIds = new HashSet<int>();
						Party.Current.Licenses[company.Guid] = regionIds;
					}
					foreach (int regionId in unlockedIds)
					{
						regionIds.Add(regionId);
					}
				}
			}
			MpLog.Info(
				$"REGIONS seeded: {unlockedIds.Count} unlocked region(s) licensed to {CompanyRegistry.Companies.Count} company(ies)");
		}
		catch (Exception ex)
		{
			MpLog.Error($"SeedFromUnlocked failed: {ex.Message}");
		}
	}
}

using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Per-company политика автозамены. Пороги
/// игры глобальны (VehicleReplacementManager.Defaults/settings на весь мир);
/// для separate-режима каждый игрок задаёт СВОИ пороги: wear — ужесточает решение
/// «пора менять» для машин своей компании, money — свой множитель цены замены.
/// Хранение сессионное (глобальные дефолты по-прежнему живут в сейве игры);
/// синхронизация — ReplacementSettingsSync с CompanyGuid.</summary>
public static class ReplacementPolicy
{
	public sealed class CompanyPolicy
	{
		/// <summary>NaN — политика не задана, используется глобальный порог.</summary>
		public float WearThreshold = float.NaN;

		public bool WearToggled;

		/// <summary>МНОЖИТЕЛЬ цены замены, а не порог (аналог ванильного
		/// VehicleReplacementManager.MoneyThreshold, который тоже множитель:
		/// цена = базовая × значение). NaN — политика не задана, действует
		/// глобальное значение игры.</summary>
		public float MoneyMultiplier = float.NaN;
	}

	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly Dictionary<string, CompanyPolicy> ByCompany = new();
	}

	private static readonly WorldData<State> World = new(Gate);

	private const int MaxPolicyKeyLength = 128;

	private const int MaxPolicies = 512;

	public static void Reset()
	{
		lock (Gate)
		{
			World.Reset();
		}
	}

	public static CompanyPolicy Of(string companyGuid)
	{
		if (string.IsNullOrEmpty(companyGuid) || companyGuid.Length > MaxPolicyKeyLength)
		{
			return null;
		}
		lock (Gate)
		{
			return World.Current.ByCompany.TryGetValue(companyGuid, out var policy) ? policy : null;
		}
	}

	public static CompanyPolicy GetOrCreate(string companyGuid)
	{
		// гейт как в Of: невалидный guid — «политики нет», а не ArgumentNullException из словаря
		if (string.IsNullOrEmpty(companyGuid) || companyGuid.Length > MaxPolicyKeyLength)
		{
			return null;
		}
		lock (Gate)
		{
			if (!World.Current.ByCompany.TryGetValue(companyGuid, out var policy))
			{
				if (World.Current.ByCompany.Count >= MaxPolicies)
				{
					return null;
				}
				policy = new CompanyPolicy();
				World.Current.ByCompany[companyGuid] = policy;
			}
			return policy;
		}
	}

	/// <summary>Порог износа компании-владельца машины (NaN — нет политики).</summary>
	public static float WearThresholdOf(Vehicle vehicle)
	{
		return ThresholdOf(vehicle)?.WearThreshold ?? float.NaN;
	}

	public static bool WearToggledOf(Vehicle vehicle)
	{
		return ThresholdOf(vehicle)?.WearToggled ?? false;
	}

	/// <summary>Достаточно ли износа по ПОЛИТИКЕ компании (true — политики нет).</summary>
	public static bool WearReachedByPolicy(Vehicle vehicle)
	{
		float threshold = WearThresholdOf(vehicle);
		if (float.IsNaN(threshold))
		{
			return true;
		}
		try
		{
			var units = vehicle.Units;
			for (int i = 0; i < units.Count; i++)
			{
				var unit = units[i];
				if (unit != null && unit.Wear >= threshold)
				{
					return true;
				}
			}
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ReplacementPolicy.WearReachedByPolicy", swallowed);
			return true;
		}
	}

	/// <summary>Множитель цены замены компании-владельца (NaN — нет политики).</summary>
	public static float MoneyMultiplierOf(Vehicle vehicle)
	{
		return ThresholdOf(vehicle)?.MoneyMultiplier ?? float.NaN;
	}

	// ── Персистентность (roadmap: политика переживает перезапуск хоста) ──────

	public sealed class PolicyDto
	{
		public string CompanyGuid;

		public float WearThreshold;

		public bool WearToggled;

		// JSON-ключ оставлен прежним («MoneyThreshold») — таким именем мета сейва
		// уже писалась; C#-имя при этом честно отражает семантику (множитель, не порог)
		[JsonProperty("MoneyThreshold")]
		public float MoneyMultiplier;
	}

	/// <summary>Снимок политик (копии DTO под Gate): хост рассылает их перезашедшим
	/// клиентам в SendPostReadyState — без этого своя политика приезжала только после
	/// первого собственного интента (UI-значок/цены до этого — по глобальным порогам).</summary>
	public static List<PolicyDto> Policies()
	{
		lock (Gate)
		{
			var policies = new List<PolicyDto>(World.Current.ByCompany.Count);
			foreach (var pair in World.Current.ByCompany)
			{
				policies.Add(new PolicyDto
				{
					CompanyGuid = pair.Key,
					WearThreshold = pair.Value.WearThreshold,
					WearToggled = pair.Value.WearToggled,
					MoneyMultiplier = pair.Value.MoneyMultiplier
				});
			}
			return policies;
		}
	}

	public static string SnapshotJson()
	{
		try
		{
			lock (Gate)
			{
				var policies = new List<PolicyDto>(World.Current.ByCompany.Count);
				foreach (var pair in World.Current.ByCompany)
				{
					policies.Add(new PolicyDto
					{
						CompanyGuid = pair.Key,
						WearThreshold = pair.Value.WearThreshold,
						WearToggled = pair.Value.WearToggled,
						MoneyMultiplier = pair.Value.MoneyMultiplier
					});
				}
				return policies.Count != 0 ? MpJson.Serialize(policies) : "";
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ReplacementPolicy.SnapshotJson", swallowed);
			return "";
		}
	}

	public static void LoadFromJson(string json)
	{
		try
		{
			if (string.IsNullOrEmpty(json))
			{
				return;
			}
			var policies = MpJson.Deserialize<List<PolicyDto>>(json);
			if (policies == null)
			{
				return;
			}
			lock (Gate)
			{
				foreach (var policy in policies)
				{
					if (policy == null || string.IsNullOrEmpty(policy.CompanyGuid)
						|| policy.CompanyGuid.Length > MaxPolicyKeyLength || World.Current.ByCompany.Count >= MaxPolicies)
					{
						continue;
					}
					World.Current.ByCompany[policy.CompanyGuid] = new CompanyPolicy
					{
						WearThreshold = policy.WearThreshold,
						WearToggled = policy.WearToggled,
						MoneyMultiplier = policy.MoneyMultiplier
					};
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ReplacementPolicy.LoadFromJson: {ex.Message}");
		}
	}

	private static CompanyPolicy ThresholdOf(Vehicle vehicle)
	{
		try
		{
			var company = vehicle.OrNull()?.Company;
			if (company == null)
			{
				return null;
			}
			var record = CompanyRegistry.ByGameId(company.Id);
			return record == null ? null : Of(record.Guid);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ReplacementPolicy.ThresholdOf", swallowed);
			return null;
		}
	}
}

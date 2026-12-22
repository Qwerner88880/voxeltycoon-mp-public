using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Деньги компаний: хост — источник истины, рассылает баланс изменившихся компаний, клиент записывает.
public static class MoneySync
{
	// гранулярность по компаниям — рассылка только изменившихся, а не всех разом
	// (раньше единый глобальный _moneyDirty триггерил broadcast всех компаний)
	private sealed class CompanyHook
	{
		public Company Company;

		public Action Handler;
	}

	private static readonly Dictionary<byte, CompanyHook> _companyHooks = new();

	private static readonly HashSet<byte> _dirtyCompanies = new();

	private static float _lastMoneySync;

	private const float MoneySyncInterval = 0.5f;

	private static float _lastCompanyHook;

	private static Company _hostedCompany;

	private static Action _hostedHandler;

	// абсолютная установка для бесконечного режима (арефметика дельт с ∞ даёт NaN)
	private static MethodInfo _setMoneyMethod;

	static MoneySync()
	{
		_setMoneyMethod = typeof(Company).GetMethod("SetMoney", BindingFlags.Instance | BindingFlags.NonPublic);
	}

	private static bool HostActive => ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;

	private static void MarkDirty(byte companyId)
	{
		lock (_dirtyCompanies)
		{
			_dirtyCompanies.Add(companyId);
		}
	}

	public static void Initialize(Company hostedCompany)
	{
		// отписка — ДО переприсваивания поля: иначе снимали бы хендлер с новой
		// компании, а подписка старого мира оставалась висеть навсегда
		if (_hostedCompany != null && _hostedHandler != null)
		{
			try
			{
				_hostedCompany.MoneyChanged -= _hostedHandler;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MoneySync.Initialize unsubscribe failed: {ex.Message}");
			}
		}
		_hostedCompany = hostedCompany;
		_hostedHandler = null;
		if (hostedCompany != null)
		{
			byte hostedId = hostedCompany.Id;
			_hostedHandler = () =>
			{
				if (HostActive)
				{
					MarkDirty(hostedId);
				}
			};
			hostedCompany.MoneyChanged += _hostedHandler;
		}
		HookAllCompanyMoney();
	}

	public static void Deinitialize()
	{
		// каждая отписка изолирована — одна битая не обрывает остальные
		if (_hostedCompany != null && _hostedHandler != null)
		{
			try
			{
				_hostedCompany.MoneyChanged -= _hostedHandler;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MoneySync.Deinitialize failed (#2): {ex.Message}");
			}
		}
		foreach (var companyHook in _companyHooks)
		{
			try
			{
				if (companyHook.Value.Company != null && companyHook.Value.Handler != null)
				{
					companyHook.Value.Company.MoneyChanged -= companyHook.Value.Handler;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MoneySync.Deinitialize failed: {ex.Message}");
			}
		}
		_companyHooks.Clear();
		_hostedCompany = null;
		_hostedHandler = null;
		lock (_dirtyCompanies)
		{
			_dirtyCompanies.Clear();
		}
		_lastMoneySync = 0f;
		_lastCompanyHook = 0f;
	}

	public static void HookAllCompanyMoney()
	{
		if (!HostActive)
		{
			return;
		}
		// отписываем исчезнувшие компании (слитые через ModeMigration.MergeToCoop и т.п.)
		// — объект храним в хуке, отписка работает даже после удаления из менеджера
		HashSet<byte> hookedIds = null;
		for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
		{
			var gameCompany = CompanyRegistry.GameCompany(CompanyRegistry.Companies[i]);
			if (gameCompany == null)
			{
				continue;
			}
			hookedIds ??= new HashSet<byte>();
			hookedIds.Add(gameCompany.Id);
		}
		List<byte> staleIds = null;
		foreach (var hookEntry in _companyHooks)
		{
			if (hookedIds == null || !hookedIds.Contains(hookEntry.Key))
			{
				(staleIds ??= new List<byte>()).Add(hookEntry.Key);
			}
		}
		if (staleIds != null)
		{
			for (int i = 0; i < staleIds.Count; i++)
			{
				var staleHook = _companyHooks[staleIds[i]];
				_companyHooks.Remove(staleIds[i]);
				try
				{
					if (staleHook.Company != null && staleHook.Handler != null)
					{
						staleHook.Company.MoneyChanged -= staleHook.Handler;
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"MoneySync.HookAllCompanyMoney failed: {ex.Message}");
				}
			}
		}
		for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
		{
			var company = CompanyRegistry.GameCompany(CompanyRegistry.Companies[i]);
			if (company == null || company == _hostedCompany || _companyHooks.ContainsKey(company.Id))
			{
				continue;
			}
			try
			{
				var captured = company;
				byte capturedId = company.Id;
				var newHook = new CompanyHook
				{
					Company = captured,
					Handler = () =>
					{
						if (HostActive)
						{
							MarkDirty(capturedId);
						}
					}
				};
				captured.MoneyChanged += newHook.Handler;
				_companyHooks[capturedId] = newHook;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MoneySync.HookAllCompanyMoney failed near MarkDirty: {ex.Message}");
			}
		}
	}

	public static void TickCompanyHooks()
	{
		if (Time.unscaledTime - _lastCompanyHook > 5f)
		{
			_lastCompanyHook = Time.unscaledTime;
			HookAllCompanyMoney();
		}
	}

	// Все компании мира и компания хоста — в dirty: на паузе только так баланс гостя
	// уходит клиентам и перерисовывается в его HUD
	private static void MarkAllCompaniesDirty()
	{
		for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
		{
			MarkDirty(CompanyRegistry.Companies[i].CompanyId);
		}
		if (_hostedCompany != null)
		{
			MarkDirty(_hostedCompany.Id);
		}
	}

	public static void FlushMoneySync()
	{
		var net = ModEntry.Net;
		// На паузе игра не сообщает об обычных изменениях баланса (Company.OnLateUpdate
		// вызывает MoneyChanged только для «важных» изменений или раз в игровой интервал,
		// а на паузе игровое время стоит), и «dirty» никто не ставит. Все списания мода —
		// обычные, поэтому на паузе компании помечаются сами, раз в интервал рассылки
		if (net != null && net.IsActive && net.HasAudience() && PausedAndSyncDue())
		{
			MarkAllCompaniesDirty();
		}
		bool anyDirty;
		lock (_dirtyCompanies)
		{
			anyDirty = _dirtyCompanies.Count > 0;
		}
		if (net == null
			|| !net.IsActive
			|| !anyDirty
			|| _hostedCompany == null
			|| !net.HasAudience()
			|| SyncIntervalPending())
		{
			return;
		}
		_lastMoneySync = UnscaledNow();
		List<byte> dirtyIds;
		lock (_dirtyCompanies)
		{
			dirtyIds = new List<byte>(_dirtyCompanies);
			_dirtyCompanies.Clear();
		}
		foreach (byte companyId in dirtyIds)
		{
			try
			{
				var company = CompanyResolver.Resolve(companyId);
				if (company != null)
				{
					// MpJson: NullValueHandling.Ignore — денежные broadcast'ы не толще остального протокола
					net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.MoneySync,
						LoanCount = company.LoanCount,
						CompanyId = company.Id,
						Money = company.Money
					}));
				}
			}
			catch (Exception ex)
			{
				// сбой одной компании не должен обрывать рассылку остальных и терять её
				// баланс до следующего MoneyChanged — возвращаем в dirty
				lock (_dirtyCompanies)
				{
					_dirtyCompanies.Add(companyId);
				}
				MpLog.Error($"FlushMoneySync failed (company {companyId}): {ex.Message}");
			}
		}
	}

	// Unity Time — ECall: JIT метода с прямым обращением к нему в plain dotnet падает
	// SecurityException даже на недостижимой ветке. Поэтому часы вынесены в
	// NoInlining-хелперы: headless-тесты (patchtest --loan) зовут HandleLoanIntent →
	// FlushMoneySync при ModEntry.Net == null и до Time не доходят.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool PausedAndSyncDue()
	{
		return Time.timeScale <= 0f && Time.unscaledTime - _lastMoneySync >= MoneySyncInterval;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool SyncIntervalPending()
	{
		return Time.unscaledTime - _lastMoneySync < MoneySyncInterval;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static float UnscaledNow()
	{
		return Time.unscaledTime;
	}

	/// <summary>Абсолютная установка баланса (∞-режим: дельты с ∞ дают NaN —
	/// режим уже документирован в ApplyAuthoritativeMoney). Для миграции компаний.</summary>
	public static void SetMoneyAbsolute(Company company, double value)
	{
		if (company == null)
		{
			return;
		}
		try
		{
			if (_setMoneyMethod != null)
			{
				_setMoneyMethod.Invoke(company, new object[] { value, false });
			}
			else
			{
				company.AddMoney(value - company.Money, 0, false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetMoneyAbsolute failed: {ex.Message}");
		}
	}

	public static void ApplyAuthoritativeMoney(NetMessage msg)
	{
		var company = CompanyResolver.Resolve(msg.CompanyId);
		if (company == null)
		{
			return;
		}
		// no-op — только по нулевой дельте: |msg.Money| — модуль ЦЕЛЕГО баланса, околонулевой
		// баланс хоста легитимен, дропать его коррекцию нельзя (клиент навсегда оставался бы неправ)
		double delta = msg.Money - company.Money;
		// ∞−∞ = NaN: NaN проходит все <=-сравнения (false) и AddMoney(NaN) уводил бюджет
		// клиента в NaN → ArithmeticException в UI-форматировании → краш-репорт
		if (double.IsNaN(delta))
		{
			return;
		}
		if (Math.Abs(delta) <= 0.005)
		{
			return;
		}
		try
		{
			// Важное изменение: игра на паузе поднимает Company.MoneyChanged только для
			// важных, а строка денег и окно бюджета подписаны на него — иначе авторитарная
			// коррекция на паузе не перерисовывалась
			if (double.IsInfinity(msg.Money) || double.IsInfinity(company.Money))
			{
				// бесконечный режим: дельты с ∞ дают ±∞/NaN — ставим абсолют напрямую
				if (_setMoneyMethod != null)
				{
					_setMoneyMethod.Invoke(company, new object[] { msg.Money, true });
				}
				else
				{
					company.AddMoney(delta, 0, true);
				}
				return;
			}
			// обычный режим: AddMoney обновляет CurrentBudgetPeriod/BudgetChanged как у хоста
			company.AddMoney(delta, 0, true);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyAuthoritativeMoney failed: {ex.Message}");
		}
	}
}

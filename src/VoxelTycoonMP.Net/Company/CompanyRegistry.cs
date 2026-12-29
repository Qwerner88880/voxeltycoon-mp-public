using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Net;

// Реестр компаний партии и привязок «игрок — компания»; режим партии (общая компания или раздельные).
public static class CompanyRegistry
{
	public class Snapshot
	{
		public string Mode;

		public List<CompanyRecord> Companies;

		public List<PlayerBinding> Bindings;
	}

	private static MethodInfo _setMoneyMethod;

	// публичные списки мутируются из сетевых хендлеров и читаются из мира: все методы
	// реестра синхронизируют доступ к Companies/Bindings/Mode через общий лок Gate.
	// Прямой перебор списков извне и обращения к игровому миру — только главный поток.
	// Под Gate не вызываем чужие реестры (наука/регионы): у них свои локи, а
	// CompanyRegions.SeedCompany сам читает MainRecord — вложение локов deadlock'ит
	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly List<CompanyRecord> Companies = new();

		public readonly List<PlayerBinding> Bindings = new();

		public string Mode = "coop";
	}

	private static readonly PartyData<State> Party = new(Gate);

	public static List<CompanyRecord> Companies => Party.Current.Companies;

	public static List<PlayerBinding> Bindings => Party.Current.Bindings;

	public static string Mode
	{
		get => Party.Current.Mode;
		set => Party.Current.Mode = value;
	}

	public static bool IsSeparate => string.Equals(Mode, "separate", StringComparison.OrdinalIgnoreCase);

	public static CompanyRecord MainRecord
	{
		get
		{
			lock (Gate)
			{
				for (int i = 0; i < Companies.Count; i++)
				{
					if (Companies[i].IsMain)
					{
						return Companies[i];
					}
				}
				if (Companies.Count <= 0)
				{
					return null;
				}
				return Companies[0];
			}
		}
	}

	public static void Clear()
	{
		Party.Reset();
	}

	public static void LoadFrom(List<CompanyRecord> companies, List<PlayerBinding> bindings, string mode)
	{
		lock (Gate)
		{
			// Clear() берёт тот же лок (Monitor реентерабелен): очистка и заполнение —
			// одна критическая секция, читатель не видит наполовину загруженный реестр
			Clear();
			if (companies != null)
			{
				Companies.AddRange(companies);
			}
			if (bindings != null)
			{
				Bindings.AddRange(bindings);
			}
			Mode = string.IsNullOrEmpty(mode) ? "coop" : mode;
			MpLog.Info($"COMPANY registry loaded: {Companies.Count} company(ies), {Bindings.Count} binding(s), mode={Mode}");
		}
	}

	public static CompanyRecord ByGuid(string guid)
	{
		lock (Gate)
		{
			for (int i = 0; i < Companies.Count; i++)
			{
				if (string.Equals(Companies[i].Guid, guid, StringComparison.Ordinal))
				{
					return Companies[i];
				}
			}
			return null;
		}
	}

	public static CompanyRecord ByGameId(byte id)
	{
		CompanyRecord record = null;
		lock (Gate)
		{
			for (int i = 0; i < Companies.Count; i++)
			{
				if (Companies[i].CompanyId == id)
				{
					record = Companies[i];
					break;
				}
			}
		}
		if (record == null)
		{
			return null;
		}
		// записи никогда не удаляются individually, а byte-Id движок может переиспользовать:
		// устаревшая запись (игровой компании с этим Id больше нет) не должна резолвиться.
		// В меню (Manager нет) вернём запись как есть — мир ещё не загружен.
		// CompanyManager.Get в игре бросает KeyNotFoundException для отсутствующего Id —
		// живость проверяем через CompanyResolver (null, если такой компании нет)
		if (Manager<CompanyManager>.Current != null && CompanyResolver.Resolve(id) == null)
		{
			MpLog.Dbg($"CompanyRegistry.ByGameId: record for dead company id={id} skipped");
			return null;
		}
		return record;
	}

	public static Company GameCompany(CompanyRecord record)
	{
		if (record == null || Manager<CompanyManager>.Current == null)
		{
			return null;
		}
		// Get бросает KeyNotFoundException для мёртвого Id — Resolve возвращает null
		// вместо исключения (единый контракт с остальными вызовами мода)
		return CompanyResolver.Resolve(record.CompanyId);
	}

	public static PlayerBinding BindingOf(string playerGuid)
	{
		if (string.IsNullOrEmpty(playerGuid))
		{
			return null;
		}
		lock (Gate)
		{
			for (int i = 0; i < Bindings.Count; i++)
			{
				if (string.Equals(Bindings[i].PlayerGuid, playerGuid, StringComparison.Ordinal))
				{
					return Bindings[i];
				}
			}
			return null;
		}
	}

	public static CompanyRecord EnsureMain()
	{
		if (Manager<CompanyManager>.Current == null)
		{
			return null;
		}
		var currentCompany = Manager<CompanyManager>.Current.CurrentCompany;
		if (currentCompany == null)
		{
			return null;
		}
		CompanyRecord main = null;
		lock (Gate)
		{
			for (int i = 0; i < Companies.Count; i++)
			{
				if (Companies[i].CompanyId == currentCompany.Id)
				{
					// ровно одна главная: устаревшие IsMain с других записей снимаем,
					// иначе MainRecord мог вернуть не главную (первую по списку)
					for (int j = 0; j < Companies.Count; j++)
					{
						if (Companies[j].CompanyId != currentCompany.Id)
						{
							Companies[j].IsMain = false;
						}
					}
					Companies[i].IsMain = true;
					main = Companies[i];
					break;
				}
			}
			if (main == null)
			{
				main = new CompanyRecord
				{
					Guid = Guid.NewGuid().ToString("N"),
					CompanyId = currentCompany.Id,
					Name = currentCompany.Name,
					ColorHex = ColorUtility.ToHtmlStringRGB(currentCompany.Color),
					IsMain = true,
					StartupGranted = true
				};
				Companies.Add(main);
				MpLog.Info($"COMPANY main registered: id={main.CompanyId} '{main.Name}' {main.Guid.Substring(0, 8)}");
			}
		}
		// посев — и существующей записи: созданная без посевов (мир, сохранённый до них)
		// иначе навсегда оставалась без науки и лицензий
		SeedIfSeparate(main);
		return main;
	}

	// В separate-режиме главная компания получает науку и лицензии — те же посевы, что и
	// выданная гостю (Provision). Главная регистрируется позже переключения режима (мир
	// начал в соло): посев на переключении не находил ни одной компании, и хост оставался
	// в separate без единой технологии и лицензии. Посевы досыпают только недостающее:
	// наука — компании без завершённых исследований, лицензии — компании без записи о них
	private static void SeedIfSeparate(CompanyRecord record)
	{
		if (!IsSeparate)
		{
			return;
		}
		// вне лока реестра — по той же причине, что и в Provision
		CompanyResearch.SeedCompany(record.Guid);
		// имеющийся набор лицензий не досеиваем: посев добавил бы главной компании
		// регионы, открытые другими
		if (!CompanyRegions.HasRecord(record.Guid))
		{
			CompanyRegions.SeedCompany(record.Guid);
		}
	}

	public static CompanyRecord Provision(string name, string colorHex)
	{
		if (Manager<CompanyManager>.Current == null)
		{
			return null;
		}
		// выдача не ограничена числом существующих компаний: каждая компания когда-то
		// была выдана модом при входе (StartupGranted), живые выданные не блокируют
		// выдачу новых (раньше «одна выданная» сажала третьего и далее игроков в компанию хоста)
		var companyManager = Manager<CompanyManager>.Current;
		byte companyId = companyManager.GenerateId();
		var company = new Company
		{
			Id = companyId,
			Name = string.IsNullOrEmpty(name) ? $"Company {companyId}" : name,
			Color = ColorHelper.FromHexString(string.IsNullOrEmpty(colorHex) ? "66AAFF" : colorHex)
		};
		var settings = WorldSettings.Current;
		// имена — как в ванильном старте новой игры (GameController: startupLoanCount =
		// уже взятый стартовый кредит, extraLoanCount = запас сверху; максимум = их сумма)
		int startupLoanCount = Mathf.RoundToInt(30f * settings.StartupCapitalMultiplier);
		int extraLoanCount = Mathf.RoundToInt(10f * settings.LoanMultiplier);
		double loanInterest = 0.01 * (double)settings.LoanInterestMultiplier;
		company.InitializeLoan(startupLoanCount, extraLoanCount, 25000.0, loanInterest);
		double startMoney = settings.InfiniteMoney ? double.PositiveInfinity : company.Loan;
		companyManager.Register(company);
		try
		{
			_setMoneyMethod ??= typeof(Company).GetMethod("SetMoney", BindingFlags.Instance | BindingFlags.NonPublic);
			_setMoneyMethod?.Invoke(company, new object[] { startMoney, false });
		}
		catch (Exception ex)
		{
			MpLog.Error($"COMPANY SetMoney failed: {ex.Message}");
		}
		var record = new CompanyRecord
		{
			Guid = Guid.NewGuid().ToString("N"),
			CompanyId = companyId,
			Name = company.Name,
			ColorHex = ColorUtility.ToHtmlStringRGB(company.Color),
			IsMain = false,
			StartupGranted = true
		};
		// посевы и добавление записи — вне общего лока реестра: SeedCompany'ы работают
		// под локами своих реестров, а CompanyRegions.SeedCompany сам читает MainRecord
		// (берёт Gate) — держать здесь Gate значило бы вложить локи в обе стороны
		CompanyResearch.SeedCompany(record.Guid);
		lock (Gate)
		{
			Companies.Add(record);
		}
		CompanyRegions.SeedCompany(record.Guid);
		string shortGuid = record.Guid.Substring(0, 8);
		MpLog.Info($"COMPANY provisioned: id={companyId} '{company.Name}' startupLoans={startupLoanCount} money={company.Money:F0} {shortGuid}");
		return record;
	}

	public static CompanyRecord AssignOrProvision(string playerGuid, string displayName, out bool created)
	{
		created = false;
		var record = EnsureMain();
		if (record == null)
		{
			return null;
		}
		var binding = BindingOf(playerGuid);
		if (binding != null)
		{
			var bound = ByGuid(binding.CompanyGuid);
			var gameCompany = bound != null ? GameCompany(bound) : null;
			if (gameCompany != null && IsSameCompany(bound, gameCompany))
			{
				// обновление привязки — через Bind: прямые мутации Bindings только под Gate
				Bind(playerGuid, binding.CompanyGuid, displayName);
				return bound;
			}
			if (gameCompany != null)
			{
				// byte-Id записи разделён с чужой записью (оборот byte-счётчика
				// GenerateId), и имена разошлись: живой Get(CompanyId) ещё не значит
				// «та же компания» — запись указывает на ЧУЖУЮ компанию (клиент в
				// CompanyClient делает ту же сверку и отказывается переключаться —
				// иначе стороны расходились в компании актора)
				MpLog.Info(
					$"COMPANY binding stale: record '{bound.Name}' points at '{gameCompany.Name}' (id reuse) — rebinding");
			}
			if (IsSeparate)
			{
				// отдельный режим: вернувшийся игрок с мёртвой/чужой компанией получает
				// СВОЮ новую (как новый игрок), а не молча садится в компанию хоста —
				// раньше перепривязка на главную отправляла все его операции от
				// компании хоста
				var revived = Provision($"Company {displayName ?? binding.LastDisplayName ?? "Player"}", null);
				if (revived != null)
				{
					// новая компания — как у новичка: без флага она не объявляется гостям,
					// вошедшим раньше, и живёт только у хоста
					created = true;
					Bind(playerGuid, revived.Guid, displayName);
					return revived;
				}
				// Provision не смогся — тот же фолбэк, что у нового игрока (главная)
				MpLog.Info("COMPANY: re-provision failed — falling back to main company");
			}
			// null в Bind — «имя не трогать» (null-коалесценция внутри)
			Bind(playerGuid, record.Guid, null);
			return record;
		}
		if (!IsSeparate)
		{
			Bind(playerGuid, record.Guid, displayName);
			return record;
		}
		var provisioned = Provision($"Company {displayName ?? "Player"}", null);
		if (provisioned == null)
		{
			// провал выдачи — фолбэк на главную, но привязку фиксируем и здесь
			// (зеркально пути вернувшегося игрока выше): без Bind возвращённая запись
			// расходится с BindingOf (null) и не попадает ни в снапшот join'а, ни
			// в сейв (WorldExtension) — после перезагрузки игрок получил бы новую
			// компанию вместо сохранённого фолбэка
			MpLog.Info("COMPANY: provision failed — falling back to main company");
			Bind(playerGuid, record.Guid, displayName);
			return record;
		}
		created = true;
		Bind(playerGuid, provisioned.Guid, displayName);
		return provisioned;
	}

	// Живая компания с byte-Id записи — та же или чужая (переиспользование Id)?
	// Id реально переходит другой компании только после оборота byte-счётчика
	// GenerateId, и тогда в реестре появляется ВТОРАЯ запись с этим Id — лишь в этом
	// случае различаем по имени (fail-closed, как раньше). Если запись с Id одна,
	// живая компания — та же: имя могло измениться в ванильном UI (Company.Name
	// присваивается из окна компании, мод переименование не синхронизирует), поэтому
	// подтягиваем текущее имя в запись — прежняя жёсткая сверка браковала
	// переименованную компанию как «id reuse», и вернувшийся игрок в отдельном
	// режиме получал новую компанию, а прежняя оставалась осиротевшей
	private static bool IsSameCompany(CompanyRecord record, Company gameCompany)
	{
		lock (Gate)
		{
			for (int i = 0; i < Companies.Count; i++)
			{
				if (Companies[i] != record && Companies[i].CompanyId == record.CompanyId)
				{
					return string.Equals(gameCompany.Name, record.Name, StringComparison.Ordinal);
				}
			}
			record.Name = gameCompany.Name;
			return true;
		}
	}

	public static void Bind(string playerGuid, string companyGuid, string displayName)
	{
		lock (Gate)
		{
			// BindingOf берёт тот же лок — Monitor реентерабелен
			var binding = BindingOf(playerGuid);
			if (binding == null)
			{
				binding = new PlayerBinding
				{
					PlayerGuid = playerGuid
				};
				Bindings.Add(binding);
			}
			binding.CompanyGuid = companyGuid;
			binding.LastDisplayName = displayName ?? binding.LastDisplayName;
		}
	}

	public static CompanyRecord OwnerOf(Building building)
	{
		try
		{
			if (building == null || building.Company == null)
			{
				return null;
			}
			return ByGameId(building.Company.Id);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("CompanyRegistry.OwnerOf near ByGameId", swallowed);
			return null;
		}
	}

	public static CompanyRecord OwnerOf(TrackUnit unit)
	{
		try
		{
			if (unit == null || unit.Company == null)
			{
				return null;
			}
			return ByGameId(unit.Company.Id);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("CompanyRegistry.OwnerOf near ByGameId (#2)", swallowed);
			return null;
		}
	}

	public static string SerializeSnapshot()
	{
		lock (Gate)
		{
			// MpJson, а не голый JsonConvert: снапшот летит клиенту в CompaniesJson
			// и парсится обратно только MpJson.Deserialize (CompanyClient, фильтрация
			// чужих привязок в SaveSync.Pump) — один тип один сериализатор на всём пути
			return MpJson.Serialize(new Snapshot
			{
				Mode = Mode,
				Companies = Companies,
				Bindings = Bindings
			});
		}
	}

	// Снимок без привязок «игрок — компания» — для общей рассылки (CompanySync):
	// каждый гость получает только свою привязку при входе (AssignCompanyOnJoin)
	public static string SerializeCompanies()
	{
		lock (Gate)
		{
			return MpJson.Serialize(new Snapshot
			{
				Mode = Mode,
				Companies = Companies,
				Bindings = new List<PlayerBinding>()
			});
		}
	}
}

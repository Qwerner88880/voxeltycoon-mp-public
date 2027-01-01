using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Клиент: какая компания назначена этому игроку и переключение игры на неё.
public static class CompanyClient
{
	private sealed class State
	{
		public bool Pending;

		public string MyCompanyGuid;

		public string MyIdentityGuid;

		public CompanyRegistry.Snapshot Snapshot;
	}

	private static readonly SessionData<State> Session = new();

	private static bool _pending
	{
		get => Session.Current.Pending;
		set => Session.Current.Pending = value;
	}

	public static string MyCompanyGuid
	{
		get => Session.Current.MyCompanyGuid;
		private set => Session.Current.MyCompanyGuid = value;
	}

	// Личность, которую хост подтвердил и закрепил за этим клиентом (PlayerIdentityGuid
	// из CompanyAssignment — он же PlayerGuid собственной привязки в снимке компаний).
	// Локальная заявка MpSettings.IdentityGuid могла быть переназначена хостом (Steam-
	// закрепление), поэтому фильтры сейва/снапшота сравнивают именно с этой личностью.
	public static string MyIdentityGuid
	{
		get => Session.Current.MyIdentityGuid;
		private set => Session.Current.MyIdentityGuid = value;
	}

	public static CompanyRegistry.Snapshot Snapshot
	{
		get => Session.Current.Snapshot;
		private set => Session.Current.Snapshot = value;
	}

	public static void Reset() => Session.Reset();

	/// <summary>Гость переподключился из мира: назначение пришло ещё в старый мир, а хост второй раз
	/// его не пришлёт. Оно переживает выгрузку и применится, когда загрузится новый мир.</summary>
	public static void KeepForNextWorld()
	{
		_pending = Snapshot != null;
	}

	public static void ApplyAssignment(NetMessage msg)
	{
		try
		{
			// сначала парсим и применяем в реестр, свои поля мутируем только при успехе:
			// раньше MyCompanyGuid присваивался до ParseSnapshot — битый JSON оставлял
			// наполовину применённое состояние (guid есть, снапшота нет)
			var snapshot = ParseSnapshot(msg.CompaniesJson);
			if (snapshot == null)
			{
				// пустой/битый JSON: реестр не загружен, и половинное применение (guid без
				// снапшота) оставляло бы всех читателей MyCompanyGuid (наука, контракты,
				// авторство, окна) с guid, которого нет в CompanyRegistry. Хост шлёт
				// CompaniesJson всегда непустым (SaveSync.AssignCompanyOnJoin сериализует
				// снапшот с гарантированной главной компанией) — путь чисто аварийный,
				// прежнее состояние не трогаем и не затираем хороший прошлый снапшот
				MpLog.Error("COMPANY assignment ignored: CompaniesJson is empty or unparsable");
				return;
			}
			// VT205-01: в назначении допустима только собственная привязка (хост уже
			// фильтрует снимок; это защита от старого/чужого хоста и от лишних записей).
			// Свою личность берём из самого назначения — хост мог переназначить заявку.
			if (snapshot.Bindings != null)
			{
				string ownIdentity = msg.PlayerIdentityGuid;
				snapshot.Bindings.RemoveAll(pb => pb == null || string.IsNullOrEmpty(ownIdentity)
					|| !string.Equals(pb.PlayerGuid, ownIdentity, StringComparison.Ordinal));
			}
			CompanyRegistry.LoadFrom(snapshot.Companies, snapshot.Bindings, snapshot.Mode);
			MyCompanyGuid = msg.AssignedCompanyGuid;
			if (!string.IsNullOrEmpty(msg.PlayerIdentityGuid))
			{
				MyIdentityGuid = msg.PlayerIdentityGuid;
			}
			Snapshot = snapshot;
			MpLog.Info(
				$"COMPANY assignment received: my={MyCompanyGuid ?? "<null>"} companies={(Snapshot?.Companies?.Count).GetValueOrDefault()} "
					+ $"mode={Snapshot?.Mode ?? "?"}");
			if (Manager<CompanyManager>.Current != null)
			{
				ApplyCurrentCompany();
				return;
			}
			// мир ещё грузится: загрузка сейва перезапишет реестр (WorldExtension),
			// поэтому OnWorldReady вернёт этот снапшот в реестр после готовности мира
			_pending = true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyClient.ApplyAssignment failed: {ex.Message}");
		}
	}

	public static void OnWorldReady()
	{
		try
		{
			// назначение могло прийти до готовности мира: загрузка сейва уже перезаписала
			// реестр (WorldExtension.ApplyOnGameStarted), а сейв бывает старее снапшота
			// назначения — компании, выданной после сейва, в нём нет, и без возврата
			// снапшота ApplyCurrentCompany упадёт в «my record not found».
			// Инвариант: _pending == true ⇒ Snapshot != null (ApplyAssignment, KeepForNextWorld, Reset)
			if (_pending)
			{
				CompanyRegistry.LoadFrom(Snapshot.Companies, Snapshot.Bindings, Snapshot.Mode);
			}
			_pending = false;
			ApplyCurrentCompany();
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyClient.OnWorldReady failed: {ex.Message}");
		}
	}

	/// <summary>Гость: состав компаний на хосте изменился (новый игрок получил свою).
	/// Записи заменяются, своя привязка сохраняется, недостающие игровые компании
	/// заводятся в менеджере игры — иначе постройки и машины нового игрока не
	/// применялись: его компания была неизвестна</summary>
	public static void ApplySnapshot(NetMessage msg)
	{
		try
		{
			var snapshot = ParseSnapshot(msg.CompaniesJson);
			if (snapshot == null || snapshot.Companies == null)
			{
				MpLog.Error("COMPANY snapshot ignored: CompaniesJson is empty or unparsable");
				return;
			}
			// в общей рассылке привязок нет: своя остаётся от назначения при входе
			var ownBindings = new List<PlayerBinding>(CompanyRegistry.Bindings);
			CompanyRegistry.LoadFrom(snapshot.Companies, ownBindings, snapshot.Mode);
			if (Snapshot != null)
			{
				// сохранённый снимок играет после готовности мира: компании в нём — свежие
				Snapshot.Companies = snapshot.Companies;
				Snapshot.Mode = snapshot.Mode;
			}
			if (Manager<CompanyManager>.Current != null)
			{
				CreateMissingGameCompanies(snapshot.Companies);
			}
			MpLog.Info($"COMPANY snapshot applied: {snapshot.Companies.Count} company(ies), mode={snapshot.Mode}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyClient.ApplySnapshot failed: {ex.Message}");
		}
	}

	// Игровая компания на клиенте есть, только если она была в сейве или её создала игра:
	// компания, выданная после входа этого клиента, в его менеджере отсутствовала, и
	// CompanyResolver её не находил. Заводим её с тем же номером, именем и цветом, что у
	// хоста; деньги придут своей синхронизацией
	private static void CreateMissingGameCompanies(List<CompanyRecord> records)
	{
		var companyManager = Manager<CompanyManager>.Current;
		for (int i = 0; i < records.Count; i++)
		{
			var record = records[i];
			if (record.CompanyId != 0 && !HasGameCompany(companyManager, record.CompanyId))
			{
				companyManager.Register(new Company
				{
					Id = record.CompanyId,
					Name = record.Name,
					Color = ColorHelper.FromHexString(string.IsNullOrEmpty(record.ColorHex) ? "66AAFF" : record.ColorHex)
				});
				MpLog.Info($"COMPANY created from snapshot: id={record.CompanyId} '{record.Name}'");
			}
		}
	}

	// Get менеджера бросает KeyNotFoundException для отсутствующего номера
	private static bool HasGameCompany(CompanyManager companyManager, byte companyId)
	{
		var all = companyManager.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i].Id == companyId)
			{
				return true;
			}
		}
		return false;
	}

	private static CompanyRegistry.Snapshot ParseSnapshot(string json)
	{
		if (string.IsNullOrEmpty(json))
		{
			return null;
		}
		try
		{
			return MpJson.Deserialize<CompanyRegistry.Snapshot>(json);
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyClient snapshot parse failed: {ex.Message}");
			return null;
		}
	}

	private static void ApplyCurrentCompany()
	{
		if (string.IsNullOrEmpty(MyCompanyGuid))
		{
			return;
		}
		var companyManager = Manager<CompanyManager>.Current;
		if (companyManager == null)
		{
			return;
		}
		var record = CompanyRegistry.ByGuid(MyCompanyGuid);
		if (record == null)
		{
			MpLog.Error($"COMPANY my record not found in snapshot: {MyCompanyGuid}");
			return;
		}
		var company = companyManager.Get(record.CompanyId);
		if (company == null)
		{
			MpLog.Error($"COMPANY my company id={record.CompanyId} missing in world — keeping current");
			return;
		}
		// записи реестра не удаляются individually, а byte-Id движок может переиспользовать:
		// расхождение имени = устаревшая запись указывает на ЧУЖУЮ компанию — не переключаем
		if (!string.Equals(record.Name, company.Name, StringComparison.Ordinal))
		{
			MpLog.Error(
				$"COMPANY id={record.CompanyId} reused by '{company.Name}' (record says '{record.Name}') — keeping current, NOT switching");
			return;
		}
		if (companyManager.CurrentCompany != company)
		{
			companyManager.SetCurrentCompany(company);
			MpLog.Info($"COMPANY current company set: '{company.Name}' (id={company.Id})");
		}
	}
}

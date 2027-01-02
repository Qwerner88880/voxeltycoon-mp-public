using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Сеть контрактов: хост рассылает реестр клиентам (при входе и по изменению),
/// клиенты шлют хосту намерения (подписать, продлить, расторгнуть).</summary>
public static class ContractSync
{
	public const int ActionSign = 1;

	public const int ActionTerminate = 2;

	public const int ActionRenew = 3;

	private static float _nextFlushAt;

	private sealed class State
	{
		public readonly System.Collections.Generic.Dictionary<int, bool> SeenActive = new();

		public bool SeenInitialized;

		// поколение сети, под которым заполнена SeenActive: потеря хоста мира не закрывает
		public int SeenGeneration = -1;
	}

	private static readonly PartyData<State> Party = new();

	// строка причины конца контракта для тоста сторонам
	private static string EndKeyOf(string endReason)
	{
		switch (endReason)
		{
			case "unsatisfied":
				return "mp_ct_end_unsatisfied";
			case "expired":
				return "mp_ct_end_expired";
			case "annulled":
				return "mp_ct_end_annulled";
			default:
				return "mp_ct_end_manual";
		}
	}

	/// <summary>Тост сторонам контракта: подписан / расторгнут. Сравнение с прошлым снимком, одинаково
	/// на хосте и у клиента; первый вызов только запоминает состояние (без тостов).</summary>
	public static void NotifyChanges()
	{
		try
		{
			// id контрактов начинаются с 1 у любого хоста: карта _seenActive не должна
			// переживать смену сессии/мира — тосты сравнивали бы новый мир с чужими Id
			// прошлой сессии. Поколение сети растёт на каждом Stop (потеря хоста,
			// EndHosting, повторный вход) — привязываем карту к нему
			int generation = NetSession.CurrentGeneration;
			if (generation != Party.Current.SeenGeneration)
			{
				Party.Current.SeenGeneration = generation;
				Party.Current.SeenActive.Clear();
				Party.Current.SeenInitialized = false;
			}
			string myGuid = CompanyClient.MyCompanyGuid ?? CompanyRegistry.MainRecord?.Guid;
			var contracts = ContractRegistry.Snapshot();
			foreach (var contract in contracts)
			{
				bool involved = !string.IsNullOrEmpty(myGuid)
					&& (contract.SupplierGuid == myGuid || contract.CustomerGuid == myGuid);
				bool known = Party.Current.SeenActive.TryGetValue(contract.Id, out bool wasActive);
				if (Party.Current.SeenInitialized && involved)
				{
					string supplier = CompanyRegistry.ByGuid(contract.SupplierGuid)?.Name ?? "?";
					string customer = CompanyRegistry.ByGuid(contract.CustomerGuid)?.Name ?? "?";
					if (!known && contract.Active)
					{
						ModEntry.ShowNotification(MpStrings.Get("mp_ct_toast_signed", supplier, customer));
					}
					else if (known && wasActive && !contract.Active)
					{
						string endKey = EndKeyOf(contract.EndReason);
						ModEntry.ShowNotification(MpStrings.Get("mp_ct_toast_ended", supplier, customer, MpStrings.Get(endKey)));
					}
				}
				Party.Current.SeenActive[contract.Id] = contract.Active;
			}
			Party.Current.SeenInitialized = true;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ContractSync.NotifyChanges failed: {ex.Message}");
		}
	}

	public static void ResetNotifier()
	{
		Party.Reset();
	}

	public static void SendFull(int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ContractSync,
				ContractsJson = ContractRegistry.SnapshotJson()
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"ContractSync.SendFull failed: {ex.Message}");
		}
	}

	public static void FlushIfDirty()
	{
		try
		{
			if (UnityEngine.Time.unscaledTime < _nextFlushAt)
			{
				return;
			}
			_nextFlushAt = UnityEngine.Time.unscaledTime + 2f;
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			NotifyChanges();
			if (!ContractRegistry.TakeDirty())
			{
				return;
			}
			if (net.HasAudience())
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ContractSync,
					ContractsJson = ContractRegistry.SnapshotJson()
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ContractSync.FlushIfDirty failed: {ex.Message}");
		}
	}

	public static void Apply(NetMessage msg)
	{
		if (msg.ContractsJson != null)
		{
			ContractRegistry.LoadFromJson(msg.ContractsJson);
			NotifyChanges();
		}
	}

	/// <summary>Действие игрока (из окна): хост применяет сам от своей компании, клиент
	/// отправляет намерение.</summary>
	public static void Request(int action, int contractId, int itemId, string customerGuid)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			var message = new NetMessage
			{
				Type = MsgType.ContractIntent,
				ContractAction = action,
				ContractId = contractId,
				ContractItemId = itemId,
				ContractCustomerGuid = customerGuid,
				ContractActorGuid = DepositRules.GuidOf(Company.Current)
			};
			if (!Permissions.Check(Permissions.Finance, "mp_act_contract"))
			{
				return;
			}
			try
			{
				net.SendToHost(MpJson.Serialize(message));
			}
			catch (Exception ex)
			{
				MpLog.Error($"ContractSync.Request failed: {ex.Message}");
			}
			return;
		}
		string actorGuid = DepositRules.GuidOf(Company.Current);
		string reason = Execute(action, contractId, itemId, customerGuid, actorGuid);
		// Хост (активная сессия): действие из окна применено напрямую, мимо конвейера операций.
		// Пишем в OpJournal (E-04), иначе краш-реплей терял подпись/продление/расторжение
		// и зависимые от них гостевые операции. Гость ушёл выше веткой интента; реплей
		// и открытая операция отсекаются Eligible. Неудачное действие (reason != null)
		// мир не меняло — в журнал не идёт.
		if (reason == null && HostLocalJournal.Eligible)
		{
			HostLocalJournal.Append(new NetMessage
			{
				Type = MsgType.ContractIntent,
				ContractAction = action,
				ContractId = contractId,
				ContractItemId = itemId,
				ContractCustomerGuid = customerGuid,
				ContractActorGuid = actorGuid
			}, "contract action");
		}
		if (reason != null)
		{
			ModEntry.ShowNotification(MpStrings.Reason(reason));
		}
	}

	/// <summary>Хост: намерение клиента.</summary>
	public static void ApplyIntent(NetMessage msg)
	{
		if (!ModEntry.HostApplySide)
		{
			return;
		}
		// Актор — только из доверенного контекста операции (живой пир / заголовок
		// журнальной записи). ContractActorGuid из клиентского JSON не источник.
		var actorRecord = MpOpContext.ActorCompany();
		var company = CompanyRegistry.GameCompany(actorRecord);
		string guid = company == null ? null : DepositRules.GuidOf(company);
		if (string.IsNullOrEmpty(guid))
		{
			MpOpContext.Reject("no_company_assignment");
			return;
		}
		// отката у контрактов нет; отказ до изменений эта пометка не затрагивает
		MutationJournal.NoteUncovered("contract; not invertible");
		string reason = Execute(msg.ContractAction, msg.ContractId, msg.ContractItemId, msg.ContractCustomerGuid, guid);
		if (reason != null)
		{
			MpOpContext.Reject(reason);
		}
	}

	// null = выполнено; иначе id причины отказа
	private static string Execute(int action, int contractId, int itemId, string customerGuid, string actorGuid)
	{
		if (!ContractRegistry.Active)
		{
			return "no_company_assignment";
		}
		if (string.IsNullOrEmpty(actorGuid))
		{
			return "no_company_assignment";
		}
		string reason;
		bool ok;
		switch (action)
		{
			case ActionSign:
				ok = ContractRegistry.TrySign(actorGuid, customerGuid, itemId, out reason);
				break;
			case ActionTerminate:
				ok = ContractRegistry.TryTerminate(contractId, actorGuid, out reason);
				break;
			case ActionRenew:
				ok = ContractRegistry.TryRenew(contractId, actorGuid, out reason);
				break;
			default:
				// неизвестный код действия приходит только по сети от изменённого/сломанного
				// клиента (окно шлёт константы Action*): честная причина — общая «ошибка
				// применения» с кодом действия в детали, а не вводящий в заблуждение
				// «контракт не найден»
				return $"apply_error: unknown contract action {action}";
		}
		if (ok)
		{
			MpLog.Info($"CONTRACT action={action} id={contractId} item={itemId} by {actorGuid.Substring(0, Math.Min(8, actorGuid.Length))}");
			return null;
		}
		return reason ?? "contract_not_found";
	}
}

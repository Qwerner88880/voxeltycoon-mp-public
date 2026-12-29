using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Кто может менять объект: проверка «своя ли компания» и личного авторства.
public static class OwnershipPolicy
{
	private const float AwaitingDataTimeoutSeconds = 10f;

	private sealed class State
	{
		public readonly Dictionary<int, float> AwaitingSince = new();

		public readonly HashSet<int> Damaged = new();
	}

	private static readonly WorldData<State> World = new();

	public static OwnershipState Resolve(Building building, out CompanyRecord owner)
	{
		owner = null;
		try
		{
			if (building == null)
			{
				return OwnershipState.DataUnavailable;
			}
			int instanceId = building.GetInstanceID();
			if (World.Current.Damaged.Contains(instanceId))
			{
				return OwnershipState.Damaged;
			}
			var company = building.Company;
			if (company == null)
			{
				return OwnershipState.Public;
			}
			owner = CompanyRegistry.ByGameId(company.Id);
			if (owner != null)
			{
				// владелец найден — ожидание закончено; без чистки протухшая запись
				// держала бы HasUnresolvedOwners=true уже разрешённым объектом
				World.Current.AwaitingSince.Remove(instanceId);
				return OwnershipState.Owner;
			}
			if (!World.Current.AwaitingSince.TryGetValue(instanceId, out var since))
			{
				World.Current.AwaitingSince[instanceId] = Time.unscaledTime;
				return OwnershipState.AwaitingData;
			}
			if (Time.unscaledTime - since < AwaitingDataTimeoutSeconds)
			{
				return OwnershipState.AwaitingData;
			}
			return OwnershipState.DataUnavailable;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.Resolve near building.GetInstanceID", swallowed);
			return OwnershipState.DataUnavailable;
		}
	}

	public static OwnershipState Resolve(TrackUnit unit, out CompanyRecord owner)
	{
		owner = null;
		try
		{
			if (unit == null)
			{
				return OwnershipState.DataUnavailable;
			}
			int instanceId = unit.GetInstanceID();
			if (World.Current.Damaged.Contains(instanceId))
			{
				return OwnershipState.Damaged;
			}
			var company = unit.Company;
			if (company == null)
			{
				return OwnershipState.Public;
			}
			owner = CompanyRegistry.ByGameId(company.Id);
			if (owner != null)
			{
				World.Current.AwaitingSince.Remove(instanceId);
				return OwnershipState.Owner;
			}
			if (!World.Current.AwaitingSince.TryGetValue(instanceId, out var since))
			{
				World.Current.AwaitingSince[instanceId] = Time.unscaledTime;
				return OwnershipState.AwaitingData;
			}
			if (Time.unscaledTime - since < AwaitingDataTimeoutSeconds)
			{
				return OwnershipState.AwaitingData;
			}
			return OwnershipState.DataUnavailable;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.Resolve near unit.GetInstanceID", swallowed);
			return OwnershipState.DataUnavailable;
		}
	}

	// MarkDamaged — СОЗНАТЕЛЬНО не подключён к вызывающим (состояние Damaged достижимо
	// только этим вызовом): точка подсоединения — NOTeApplyMismatch-поток ProductionSync,
	// до живой проверки влияния на CanModify ветка считается заглушкой будущего цикла
	public static void MarkDamaged(Building building, string reason)
	{
		try
		{
			if (building != null)
			{
				World.Current.Damaged.Add(building.GetInstanceID());
				World.Current.AwaitingSince.Remove(building.GetInstanceID());
				MpLog.Error($"OWNERSHIP-DAMAGED: {building.AssetId}@{building.Position.X},{building.Position.Z} — {reason}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnershipPolicy.MarkDamaged failed: {ex.Message}");
		}
	}

	public static void ResolveAwaiting(Building building)
	{
		try
		{
			if (building != null)
			{
				World.Current.AwaitingSince.Remove(building.GetInstanceID());
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnershipPolicy.ResolveAwaiting failed: {ex.Message}");
		}
	}

	public static void ResetAll()
	{
		World.Reset();
	}

	/// <summary>Снос здания: его Awaiting/Damaged-состояние больше не нужно —
	/// раньше записи копились навсегда (по одной на каждый когда-либо проверенный объект).</summary>
	public static void Forget(Building building)
	{
		if (building != null)
		{
			int instanceId = building.GetInstanceID();
			World.Current.AwaitingSince.Remove(instanceId);
			World.Current.Damaged.Remove(instanceId);
		}
	}

	public static bool CanModify(CompanyRecord actor, Building building)
	{
		// краш-реплей доверяет журналу — владение прошло до краха, актора в
		// реестре нет (ActorCompany()==null), и без байпаса проверки HostApplySide
		// молча отвергали бы записи устройств/сигналов в separate
		if (ModEntry.ReplayingJournal)
		{
			return true;
		}
		// режимы владения действуют и в coop. OwnCompanyOnly — сверка компании
		// с актором (в coop одна компания: живые пиры привязаны к ней и проходят,
		// ушедший пир или чужая запись — отказ). PersonalAuthorshipOnly — реестр
		// авторства: null-автор = старый объект, запрещён всем кроме хоста.
		if (Permissions.PersonalAuthorshipOnly && !IsPersonalModifyAllowed(actor, building))
		{
			return false;
		}
		if (!CompanyRegistry.IsSeparate && !Permissions.OwnCompanyOnly)
		{
			return true;
		}
		// coop+OwnCompanyOnly идёт в общий switch ниже, как и separate: владелец
		// сверяется с актором (ушедший пир при fail-closed ActorCompany и запись
		// чужой компании не проходят), публичные объекты остаются публичными
		switch (Resolve(building, out var owner))
		{
			case OwnershipState.Public:
				return true;
			case OwnershipState.Owner:
				if (actor != null)
				{
					return string.Equals(owner.Guid, actor.Guid, StringComparison.Ordinal);
				}
				return false;
			default:
				return false;
		}
	}

	public static bool CanModify(CompanyRecord actor, TrackUnit unit)
	{
		// реплей-байпас (см. CanModify(Building))
		if (ModEntry.ReplayingJournal)
		{
			return true;
		}
		// как у зданий: PersonalAuthorshipOnly ограничивает личным авторством. Авторство
		// машин записывается по ключу "veh:<id>" (стабилен — EnsureIdAbove); машина из
		// старого сейва без записи — правило main-only (см. IsPersonalModifyAllowed ниже)
		if (Permissions.PersonalAuthorshipOnly && !IsPersonalModifyAllowed(actor, unit))
		{
			return false;
		}
		if (!CompanyRegistry.IsSeparate && !Permissions.OwnCompanyOnly)
		{
			return true;
		}
		// coop+OwnCompanyOnly — в общий switch, как у зданий (CanModify(Building)):
		// владелец сверяется с актором, публичные машины остаются публичными
		switch (Resolve(unit, out var owner))
		{
			case OwnershipState.Public:
				return true;
			case OwnershipState.Owner:
				if (actor != null)
				{
					return string.Equals(owner.Guid, actor.Guid, StringComparison.Ordinal);
				}
				return false;
			default:
				return false;
		}
	}

	public static bool ForeignBuildingCovers(int x, int z, CompanyRecord actor)
	{
		if (!CompanyRegistry.IsSeparate || actor == null)
		{
			return false;
		}
		try
		{
			// пространственный индекс вместо линейного скана всех зданий мира;
			// конвенция покрытия AABB — прежняя
			var candidates = BuildingSpatialIndex.Query(x, z);
			if (candidates != null)
			{
				for (int i = 0; i < candidates.Count; i++)
				{
					var building = candidates[i];
					if (building != null)
					{
						var position = building.Position;
						var size = building.Size;
						if (x >= position.X
							&& x < position.X + size.X
							&& z >= position.Z
							&& z < position.Z + size.Z
							&& !CanModify(actor, building))
						{
							return true;
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			// fail-closed: «не смогли проверить» ≠ «чужих зданий нет» — раньше пустой
			// catch возвращал false так же, как и легитимное «ничего не нашли»
			MpLog.Dbg($"OwnershipPolicy.ForeignBuildingCovers failed: {ex.Message} — трактуем как «чужое покрытие есть»");
			return true;
		}
		return false;
	}

	private static bool IsPersonalModifyAllowed(CompanyRecord actor, Building building)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost)
			{
				// проверку на хосте проходит ИНТЕНТ КЛИЕНТА: в личном режиме автора здания
				// сравниваем с личностью АКТОРА, а не «эта машина — хост» (иначе гейт
				// всегда открыт — тот же класс бага, что уже чинили для вагонов ниже)
				string actorIdentity = ActorIdentityOfCurrentOp();
				string authorHost = AuthorshipRegistry.AuthorOf(building);
				if (authorHost == AuthorshipRegistry.PublicAuthor)
				{
					return true;
				}
				if (string.IsNullOrEmpty(authorHost))
				{
					// объект без автора (старый мир): в личном режиме запрещён (решение плана)
					return false;
				}
				return string.Equals(authorHost, actorIdentity, StringComparison.Ordinal);
			}
			string author = AuthorshipRegistry.AuthorOf(building);
			if (author == AuthorshipRegistry.PublicAuthor)
			{
				return true;
			}
			if (string.IsNullOrEmpty(author))
			{
				// объект без автора (старый мир): в личном режиме запрещён (решение плана)
				return false;
			}
			return string.Equals(author, MpSettings.IdentityGuid, StringComparison.Ordinal);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.IsPersonalModifyAllowed near ActorIdentityOfCurrentOp", swallowed);
			return false;
		}
	}

	/// <summary>Личность актора текущей операции. Хост (актор 0) — своя личность; клиент —
	/// из реестра игроков; клиент без записи/личности — null (ни с кем не совпадает).
	/// Раньше клиент без личности получал личность ХОСТА: его постройки записывались как
	/// хостовые, а в режиме «лично мои постройки» он мог менять постройки хоста.
	/// Единая точка для авторства и проверок (было 4 копии с тем же изъяном).</summary>
	internal static string ActorIdentityOfCurrentOp()
	{
		try
		{
			int actorPlayerId = MpOpContext.ActorPlayerId;
			if (actorPlayerId != 0)
			{
				var player = PlayerRegistry.Find(actorPlayerId);
				return (player != null && !string.IsNullOrEmpty(player.IdentityGuid)) ? player.IdentityGuid : null;
			}
			return MpSettings.IdentityGuid;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.ActorIdentityOfCurrentOp", swallowed);
			return null;
		}
	}

	private static bool IsPersonalModifyAllowed(CompanyRecord actor, TrackUnit unit)
	{
		try
		{
			// Авторство машин: id хоста монотонный и не
			// переиспользуется — ключ "veh:<id>" стабилен в пределах мира. Автор
			// известен → сравниваем с личностью актора (как у зданий); неизвестен
			// (машина из старого сейва) → прежнее консервативное правило main-only.
			string vehicleAuthor = AuthorshipRegistry.AuthorOfVehicle(unit.Id);
			if (!string.IsNullOrEmpty(vehicleAuthor))
			{
				string actorIdentity = ActorIdentityOfCurrentOp();
				return string.Equals(vehicleAuthor, actorIdentity, StringComparison.Ordinal);
			}
			// проверку вызывает ХОСТ, валидируя интент КЛИЕНТА: «только хост» должно
			// означать актора-хоста, а не «эта машина — хост» (иначе гейт всегда открыт).
			var main = CompanyRegistry.MainRecord;
			return actor != null && main != null && string.Equals(actor.Guid, main.Guid, StringComparison.Ordinal);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.IsPersonalModifyAllowed near AuthorshipRegistry.AuthorOfVehicle", swallowed);
			return false;
		}
	}

	public static bool EnsureCanModifyBuilding(CompanyRecord actor, Building building, string what)
	{
		if (CanModify(actor, building))
		{
			return true;
		}
		var state = Resolve(building, out var ownership);
		MpLog.Info(
			$"OWNERSHIP-DENIED {what} [{state}]: belongs to '{ownership?.Name ?? "<none>"}', actor '{actor?.Name ?? "<unresolved>"}'");
		MpOpContext.Reject(ReasonForState(state, actor, DenyReason(actor, building)));
		return false;
	}

	public static bool EnsureCanModifyUnit(CompanyRecord actor, TrackUnit unit, string what)
	{
		if (CanModify(actor, unit))
		{
			return true;
		}
		var state = Resolve(unit, out var ownership);
		MpLog.Info(
			$"OWNERSHIP-DENIED {what} [{state}]: belongs to '{ownership?.Name ?? "<none>"}', actor '{actor?.Name ?? "<unresolved>"}'");
		MpOpContext.Reject(ReasonForState(state, actor, DenyReason(actor, unit)));
		return false;
	}

	/// <summary>Почему CanModify отказал: по личному авторству компания своя, и ответ «принадлежит
	/// другой компании» обманывал — дерево или городскую дорогу не строил никто из игроков.</summary>
	public static string DenyReason(CompanyRecord actor, Building building)
	{
		return Permissions.PersonalAuthorshipOnly && !IsPersonalModifyAllowed(actor, building)
			? "not_your_build"
			: "no_rights_other_company";
	}

	public static string DenyReason(CompanyRecord actor, TrackUnit unit)
	{
		return Permissions.PersonalAuthorshipOnly && !IsPersonalModifyAllowed(actor, unit)
			? "not_your_build"
			: "no_rights_other_company";
	}

	/// <summary>То же для группы объектов (взрыв, пара складов): в общей компании чужой компании нет,
	/// значит отказало личное авторство.</summary>
	public static string DenyReasonForGroup()
	{
		return Permissions.PersonalAuthorshipOnly && !CompanyRegistry.IsSeparate ? "not_your_build" : "no_rights_other_company";
	}

	private static string ReasonForState(OwnershipState state, CompanyRecord actor, string denied)
	{
		switch (state)
		{
			case OwnershipState.AwaitingData:
			case OwnershipState.DataUnavailable:
				return "owner_pending";
			case OwnershipState.Damaged:
				return "owner_damaged";
			case OwnershipState.Owner:
				if (actor != null)
				{
					return denied;
				}
				return "no_company_assignment";
			default:
				return denied;
		}
	}

	public static bool HasDamaged()
	{
		try
		{
			return World.Current.Damaged.Count > 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.HasDamaged", swallowed);
			return false;
		}
	}

	public static bool HasUnresolvedOwners()
	{
		try
		{
			// протухшие AwaitingData больше не считаются «неразрешёнными» и вычищаются:
			// Resolve по ним и так отвечает DataUnavailable, а висящие навсегда записи
			// (в т.ч. от TrackUnit, для которого нет Forget) навечно блокировали
			// ModeMigration кнопкой unresolved_owners
			float now = Time.unscaledTime;
			List<int> expired = null;
			foreach (var pair in World.Current.AwaitingSince)
			{
				if (now - pair.Value > AwaitingDataTimeoutSeconds + 5f)
				{
					expired ??= new List<int>();
					expired.Add(pair.Key);
				}
			}
			if (expired != null)
			{
				for (int i = 0; i < expired.Count; i++)
				{
					World.Current.AwaitingSince.Remove(expired[i]);
				}
			}
			return World.Current.AwaitingSince.Count > 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnershipPolicy.HasUnresolvedOwners", swallowed);
			return false;
		}
	}
}

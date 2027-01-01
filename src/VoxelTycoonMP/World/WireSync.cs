using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Electricity;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Провода между опорами: постройка и снос через хост.
public static class WireSync
{
	private static bool Applying;

	public static bool ApplyPrefix(ref Wire wire, ref bool send)
	{
		send = false;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || Applying)
		{
			return true;
		}
		try
		{
			if (wire.Pole1 == null || wire.Pole2 == null)
			{
				return true;
			}
			var poleA = BuildCapture.RefOf(wire.Pole1);
			var poleB = BuildCapture.RefOf(wire.Pole2);
			if (poleA == null || poleB == null)
			{
				// клиент: провод без адресов опор ушёл бы мимо хоста — не тянем локально
				return net.IsHost || BlockClientWire(ref wire, "no pole ref");
			}
			if (net.IsHost)
			{
				send = true;
				return true;
			}
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return BlockClientWire(ref wire, "commands blocked");
			}
			if (Permissions.Check(Permissions.Electrification, "mp_act_wires"))
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.WireSyncMsg,
					WireA = new BuildingRefDto[] { poleA },
					WireB = new BuildingRefDto[] { poleB }
				}));
			}
			try
			{
				var renderer = wire.Renderer;
				if (renderer != null)
				{
					Extensions.DestroyGameObject(renderer, false);
				}
			}
			catch (Exception ex)
			{
				// уборка визуала уже созданного провода: связь построена, отключение рендерера косметично
				MpLog.Swallowed("WireSync.ApplyPrefix: renderer cleanup", ex);
			}
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"WireSync.ApplyPrefix failed: {ex.Message}");
			return net.IsHost || BlockClientWire(ref wire, "exception");
		}
	}

	private static bool BlockClientWire(ref Wire wire, string why)
	{
		MpLog.Info($"WireSync: client wire blocked ({why})");
		try
		{
			var renderer = wire.Renderer;
			if (renderer != null)
			{
				Extensions.DestroyGameObject(renderer, false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WireSync.BlockClientWire failed: {ex.Message}");
		}
		return false;
	}

	public static void ApplyPostfix(ref Wire wire, bool send)
	{
		if (!send || wire.Pole1 == null || wire.Pole2 == null)
		{
			return;
		}
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost)
			{
				var poleA = BuildCapture.RefOf(wire.Pole1);
				var poleB = BuildCapture.RefOf(wire.Pole2);
				if (poleA != null && poleB != null)
				{
					// хост-владелец не проходит через Apply(msg) (тот обслуживает только входящие
					// сообщения) — летопись фиксируем здесь же, иначе провода хоста в неё не попадают
					Chronicle.RecordHost(Chronicle.Verb.Electrified, "wire", 1, poleA.X, poleA.Z, MpOpContext.CurrentOpSeq, partial: false);
					TerrainSync.ChronicleBroadcast();
					if (net.HasAudience())
					{
						net.Broadcast(MpJson.Serialize(new NetMessage
						{
							Type = MsgType.WireSyncMsg,
							WireA = new BuildingRefDto[] { poleA },
							WireB = new BuildingRefDto[] { poleB }
						}));
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"WireSync.ApplyPostfix failed: {ex.Message}");
		}
	}

	internal enum WireBatchDecision
	{
		Apply,
		Defer,
		Reject,
	}

	// VT205-16: чистое предполётное решение по батчу проводов. Ни одна пара не
	// мутируется, пока не разрешились и не прошли ownership ВСЕ пары.
	internal static WireBatchDecision DecideWireBatch(int pairCount, int unresolved, bool ownershipDenied)
	{
		if (ownershipDenied)
		{
			return WireBatchDecision.Reject;
		}
		if (pairCount <= 0 || unresolved > 0)
		{
			return WireBatchDecision.Defer;
		}
		return WireBatchDecision.Apply;
	}

	public static void Apply(NetMessage msg)
	{
		try
		{
			var net = ModEntry.Net;
			bool isHost = net != null && net.IsActive && net.IsHost;
			if (msg.WireA == null || msg.WireB == null || msg.WireA.Length == 0 || msg.WireB.Length == 0)
			{
				// пустой или односторонний батч: тихий выход резолвил операцию Applied
				// с ack Ok «без единого провода» (локальный провод отправителя уже снесён
				// ApplyPrefix) — WireB пустой проверкой не покрывался. Хост честно отказывает
				// (id из RejectReasonCodes — новый вводить нельзя: коды застолблены эталоном
				// протокола); клиент (broadcast несёт только применённые пары) и реплей
				// (Net==null → isHost=false, журналу доверяем) просто выходят без пометки
				if (isHost)
				{
					MpOpContext.RejectApply("wire_poles_unresolved");
				}
				return;
			}
			if (msg.WireA.Length != msg.WireB.Length)
			{
				// VT205-16: рассинхрон длин — не батч пар; не применяем ни одной.
				if (isHost)
				{
					MpOpContext.Reject("wire_poles_unresolved");
				}
				return;
			}
			// провода — Electrification, не Buildings
			if (isHost && !Permissions.Electrification)
			{
				MpLog.Info("PERM-DENIED WireSyncMsg (Permissions.Electrification=false)");
				// тип командный — отказ уходит штатным ack; в реплее Net==null →
				// flag=false → проверка не срабатывает (журналу доверяем)
				MpOpContext.Reject("no_rights_electrification");
				return;
			}
			// опоры всего сообщения — одним обходом мира на массив: на каждую пару
			// приходилось два линейных поиска по всем зданиям, а снимок проводов при
			// входе гостя (SendAll) несёт все провода мира
			Building[] polesA = BuildCapture.FindByRefs(msg.WireA);
			Building[] polesB = BuildCapture.FindByRefs(msg.WireB);
			int pairCount = msg.WireA.Length;
			// VT205-16: ПРЕДПОЛЁТНАЯ проверка ВСЕХ пар ДО первой мутации. Раньше
			// [свой полюс, чужой полюс] создавал первый провод и только потом падал
			// в Rejected: провод оставался только у хоста, rollback не запускался.
			// Теперь чужой полюс → Rejected без единого провода, неразрешённый →
			// DeferApply всего батча (ничего не применено, повторим по TTL).
			int unresolved = 0;
			bool ownershipDenied = false;
			string ownershipReason = null;
			for (int i = 0; i < pairCount; i++)
			{
				var poleA = polesA[i] as Pole;
				var poleB = polesB[i] as Pole;
				if (poleA == null || poleB == null || poleA == poleB)
				{
					unresolved++;
					continue;
				}
				if (isHost && !WirePairOwnershipAllowed(poleA, poleB, out ownershipReason))
				{
					ownershipDenied = true;
					break;
				}
			}
			if (isHost)
			{
				switch (DecideWireBatch(pairCount, unresolved, ownershipDenied))
				{
					case WireBatchDecision.Reject:
						MpOpContext.Reject(ownershipReason ?? "no_rights_other_company");
						return;
					case WireBatchDecision.Defer:
						MpOpContext.DeferApply("wire poles not found yet");
						return;
				}
			}
			int applied = 0;
			List<BuildingRefDto> appliedA = null;
			List<BuildingRefDto> appliedB = null;
			for (int i = 0; i < pairCount; i++)
			{
				if (ApplyOne(polesA[i], polesB[i]))
				{
					applied++;
					appliedA ??= new List<BuildingRefDto>();
					appliedB ??= new List<BuildingRefDto>();
					appliedA.Add(msg.WireA[i]);
					appliedB.Add(msg.WireB[i]);
				}
			}
			if (isHost && applied < pairCount)
			{
				// после предполётной проверки это лишь гонка/сбой без исключения:
				// частично применённый батч не должен уходить клиентам как Ok.
				MpOpContext.NotePartialApply("wire_poles_unresolved");
			}
			if (isHost && applied > 0)
			{
				var firstRef = msg.WireA[0];
				Chronicle.RecordHost(Chronicle.Verb.Electrified, "wire", applied, firstRef?.X ?? int.MinValue,
					firstRef?.Z ?? int.MinValue, MpOpContext.CurrentOpSeq, applied < msg.WireA.Length);
				TerrainSync.ChronicleBroadcast();
				if (net.HasAudience())
				{
					// ребродкаст только ПРИМЕНЁННЫЕ пары: раньше уходило исходное
					// сообщение целиком — клиенты (вкл. отправителя) строили и
					// отклонённые хостом проводы, которых у хоста нет
					var relayed = msg;
					if (appliedA != null && appliedA.Count < msg.WireA.Length)
					{
						relayed = new NetMessage
						{
							Type = msg.Type,
							WireA = appliedA.ToArray(),
							WireB = appliedB.ToArray(),
							WorldInstanceId = msg.WorldInstanceId
						};
					}
					net.Broadcast(MpJson.Serialize(relayed));
				}
			}
		}
		catch (Exception ex)
		{
			// как TerrainSync.ApplyIntentOnHost / SignalSync.Apply: к моменту исключения
			// провода могли не построиться (или построиться частично), а локальный провод
			// отправителя уже снесён ApplyPrefix — тихий успех оставлял ack Ok без провода
			MpOpContext.Fail("apply_error", "WireSync.Apply", ex);
		}
	}

	// VT205-16: ownership всех пар проверяется ДО мутаций (ApplyOne больше не решает
	// судьбу батча по одной паре).
	private static bool WirePairOwnershipAllowed(Pole poleA, Pole poleB, out string reason)
	{
		reason = null;
		try
		{
			var actor = MpOpContext.ActorCompany();
			if (!OwnershipPolicy.CanModify(actor, poleA) || !OwnershipPolicy.CanModify(actor, poleB))
			{
				MpLog.Info($"OWNERSHIP-DENIED wire: pole of another company (actor '{actor?.Name ?? "<unresolved>"}')");
				reason = OwnershipPolicy.DenyReasonForGroup();
				return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"WireSync ownership check failed — DENY: {ex.Message}");
			reason = "wire_ownership_check_failed";
			return false;
		}
		return true;
	}

	// buildingA и buildingB — постройки, уже разрешённые и проверенные preflight'ом.
	private static bool ApplyOne(Building buildingA, Building buildingB)
	{
		var poleA = buildingA as Pole;
		var poleB = buildingB as Pole;
		if (poleA == null || poleB == null || poleA == poleB)
		{
			return false;
		}
		if (Joined(poleA, poleB))
		{
			return true;
		}
		// VT205-16: провод необратим — помечаем журнал ДО ConnectTo/Apply, чтобы
		// исключение в середине создания не «откатилось» вакуумным журналом.
		MutationJournal.NoteUncovered("wire; not invertible");
		Connect(poleA, poleB);
		return true;
	}

	// провод записан у каждой опоры отдельно; известный только одной — не соединение
	internal static bool Joined(Pole poleA, Pole poleB)
	{
		return FindWire(poleA, poleB).HasValue && FindWire(poleB, poleA).HasValue;
	}

	/// <summary>Натянуть провод без рассылки; уже натянутый не удваивается, а записанный лишь у одной опоры
	/// дописывается второй.</summary>
	internal static void Connect(Pole poleA, Pole poleB)
	{
		if (Joined(poleA, poleB))
		{
			return;
		}
		bool applying = Applying;
		Applying = true;
		try
		{
			var wire = FindWire(poleA, poleB) ?? FindWire(poleB, poleA) ?? poleA.ConnectTo(poleB);
			AddWire(poleA, wire);
			AddWire(poleB, wire);
			poleA.UpdateAnglesAndWires(true);
		}
		finally
		{
			Applying = applying;
		}
	}

	// Значок «опора ни с чем не соединена» игра снимает при первом проводе, а забывает о нём только в конце
	// кадра: второй провод в том же кадре снимал бы его ещё раз и падал.
	private static void AddWire(Pole pole, Wire wire)
	{
		if (pole._wires.Contains(wire))
		{
			return;
		}
		if (pole._wires.Count > 0)
		{
			pole._wires.Add(wire);
			return;
		}
		try
		{
			pole.ApplyWire(wire);
		}
		catch (InvalidOperationException ex) when (pole._wires.Contains(wire))
		{
			// игра упала после записи провода, на значке; любой другой сбой летит дальше
			MpLog.Swallowed("WireSync.AddWire: значок уже снят", ex);
		}
	}

	/// <summary>Гость: убрать провод, которого у хоста нет. В игре отдельного сноса провода нет — он уходит
	/// вместе с опорой, поэтому повторяем то, что делает Pole.OnRemoving.</summary>
	internal static void RemoveLocal(BuildingRefDto from, BuildingRefDto to)
	{
		var first = BuildCapture.FindByRef(from) as Pole;
		var second = BuildCapture.FindByRef(to) as Pole;
		if (first == null || second == null)
		{
			return;
		}
		while (FindWire(first, second) is { } wire)
		{
			first._wires.Remove(wire);
			second._wires.Remove(wire);
			if (wire.Renderer != null)
			{
				Extensions.DestroyGameObject(wire.Renderer, false);
			}
		}
		// значок «опора ни с чем не соединена» игра обновит при следующем проводе
		first.UpdateAnglesAndWires(true);
		second.UpdateAnglesAndWires(true);
	}

	private static Wire? FindWire(Pole p1, Pole p2)
	{
		foreach (var wire in p1._wires)
		{
			var current = wire;
			if (current.GetOtherPole(p1) == p2)
			{
				return current;
			}
		}
		return null;
	}

	public static void SendAll(NetSession net)
	{
		try
		{
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			List<BuildingRefDto> wiresA = null;
			List<BuildingRefDto> wiresB = null;
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				var pole = building as Pole;
				if (pole == null || !pole.IsBuilt)
				{
					continue;
				}
				foreach (var wire in pole._wires)
				{
					var current = wire;
					var otherPole = current.GetOtherPole(pole);
					if (otherPole != null && !(otherPole == pole) && pole.GetInstanceID() <= otherPole.GetInstanceID())
					{
						var poleRef = BuildCapture.RefOf(pole);
						var otherPoleRef = BuildCapture.RefOf(otherPole);
						if (poleRef != null && otherPoleRef != null)
						{
							wiresA ??= new List<BuildingRefDto>();
							wiresB ??= new List<BuildingRefDto>();
							wiresA.Add(poleRef);
							wiresB.Add(otherPoleRef);
						}
					}
				}
			}
			if (wiresA != null)
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.WireSyncMsg,
					WireA = wiresA.ToArray(),
					WireB = wiresB.ToArray()
				}));
				MpLog.Info($"WireSync: full snapshot sent ({wiresA.Count} wire(s))");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"WireSync.SendAll failed: {ex.Message}");
		}
	}
}

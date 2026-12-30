using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Снос зданий: клиент сообщает, хост проверяет владение и последствия, сносит и рассылает всем.
public class DemolitionSync
{
	public static bool SuppressSend;

	private static long _demolishOpCounter;

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		public readonly HashSet<long> AppliedDemolishOps = new();

		// порядок добавления для точечной эвикции: Clear() целиком открывал окно
		// повторного применения всех последних сносов разом
		public readonly Queue<long> AppliedDemolishOpsOrder = new();
	}

	private static readonly SessionData<State> Session = new();

	private const int MaxTrackedOps = 500;

	private static bool IsLiveHost => ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;

	internal static void ResetSessionState()
	{
		Session.Reset();
		RailElectrification.ResetSessionState();
	}
	public void OnBuildingRemoved(Building building)
	{
		// Forget ДО SuppressSend-guard — host-сносы (SuppressSend=true)
		// тоже обязаны чистить OwnershipPolicy, иначе Unity instanceID переиспользуется
		// и новое здание наследует Damaged/Awaiting от снесённого.
		if (building != null)
		{
			ForgetRemovedBuilding(building);
		}
		if (SuppressSend || building == null)
		{
			return;
		}
		if (RegionOpening.NoteRemoved(building))
		{
			return;
		}
		TraceRemovedBuilding(building);
		BroadcastRemoval(BuildCapture.RefOf(building));
	}

	// Чистка реестров по снесённому зданию: OwnershipPolicy — всегда (переиспользованный
	// instanceID не должен наследовать Damaged/Awaiting), авторство — только хост
	// (источник истины; клиентское зеркало переживает отклонённый оптимистичный снос)
	private static void ForgetRemovedBuilding(Building building)
	{
		try
		{
			OwnershipPolicy.Forget(building);
		}
		catch (Exception exForget)
		{
			MpLog.Dbg($"DemolitionSync.OnBuildingRemoved: OwnershipPolicy.Forget failed: {exForget.Message}");
		}
		// Авторство снесённого здания чистит только хост (источник истины): запись
		// уходит из реестра, надгробие улетит клиентам дельтой AuthorshipSync.
		// Клиент своё зеркало не трогает — его оптимистичный снос могут отклонить,
		// здание вернётся ресинком, и авторство должно пережить этот откат.
		if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost)
		{
			AuthorshipRegistry.Forget(building);
		}
	}

	// Трассировка сноса в журнал (тип пути — road_t/rail_t в тексте): сбой трассировки
	// не должен ронять отправку сноса
	private static void TraceRemovedBuilding(Building building)
	{
		try
		{
			var sb = new StringBuilder();
			var road = building as Road;
			if (road != null)
			{
				sb.Append(" road_t").Append((int)road.Type);
			}
			else
			{
				var rail = building as Rail;
				if (rail != null)
				{
					sb.Append(" rail_t").Append((int)rail.Type);
				}
			}
			MpLog.Info(
				$"VEHTRACE demolish broadcast: {building.AssetId}@{building.Position.X},{building.Position.Y},{building.Position.Z} "
					+ $"r{(int)building.Rotation}{sb?.ToString()} "
					+ $"parent={(building.Parent != null ? building.Parent.GetType().Name : "none")}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DemolitionSync.OnBuildingRemoved failed: {ex.Message}");
		}
	}

	// Отправка сноса: хост пишет журнал/летопись и рассылает всем, клиент шлёт хосту
	internal static void BroadcastRemoval(BuildingRefDto removed)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				var message = new NetMessage
				{
					Type = MsgType.DemolishConfirmed,
					Obstacles = new BuildingRefDto[] { removed },
					// player << 40 | counter: 24 бита раньше переполнялись после ~16,7М операций
					// (uint)-каст обрезал старшие биты; 40 бит счётчика не кончаются за сессию
					OperationId = ((long)MultiplayerState.MyPlayerId << 40) | Interlocked.Increment(ref _demolishOpCounter)
				};
				string json = MpJson.Serialize(message);
				if (net.IsHost)
				{
					// то же для сноса: собственные демолишены хоста — в журнал
					OperationStreams.BumpWorldSeq();
					OpJournal.Append(OperationStreams.WorldSeq, json);
					if (!RegionOpening.Active)
					{
						Chronicle.RecordHost(Chronicle.Verb.Removed, DescribeObstacle(message), message.Obstacles?.Length ?? 0,
							message.Obstacles?[0].X ?? int.MinValue, message.Obstacles?[0].Z ?? int.MinValue, message.OperationId,
							partial: false);
						ChronicleBroadcast();
					}
					net.Broadcast(json);
				}
				else
				{
					net.SendToHost(json);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"DemolitionSync send failed: {ex.Message}");
		}
	}

	/// <summary>true = операция применена (или это дубль уже применённой — ретрансмит),
	/// false = хост отверг операцию. Вызывающий рассылает подтверждение ТОЛЬКО при true:
	/// раньше void-Apply позволял бродкастить снос, который хост сам же отклонил.</summary>
	public bool Apply(NetMessage msg)
	{
		long operationId = msg.OperationId;
		bool legacyContentKey = operationId == 0;
		if (legacyContentKey)
		{
			// legacy-сообщение без id: детерминированный контент-ключ, иначе дубль
			// применяется повторно (id==0 полностью обходил dedup)
			operationId = StableContentId(msg);
		}
		// Номер клиент собирает как «игрок << 40 | счётчик», и по нему идёт дедупликация.
		// Живому хосту номер обязан принадлежать отправителю: иначе гость заранее
		// регистрировал номера будущих сносов соседа, и хост «применял» их, не снося,
		// и рассылал всем
		if (!legacyContentKey && IsLiveHost && operationId >> 40 != MpOpContext.ActorPlayerId)
		{
			MpLog.Info($"DEMOLISH-DENIED: operation id {operationId} is not issued by the sender (player {MpOpContext.ActorPlayerId})");
			MpOpContext.Reject("apply_error: operation id of another player");
			return false;
		}
		if (!Session.Current.AppliedDemolishOps.Add(operationId))
		{
			// настоящий id: повтор = ретрансмит применённой операции. Контент-ключ
			// легаси-сообщения — хеш набора препятствий: «снёс → отстроил → снёс»
			// даёт тот же ключ двум РАЗНЫМ сносам, и второй подавлялся навсегда
			// (в реплее — расхождение миров). Дублем считаем, только если цель
			// действительно уже снесена; id в очереди уже стоит — не дублируем
			if (!legacyContentKey || ObstaclesAbsent(msg))
			{
				return true;
			}
		}
		else
		{
			Session.Current.AppliedDemolishOpsOrder.Enqueue(operationId);
			while (Session.Current.AppliedDemolishOps.Count > MaxTrackedOps)
			{
				Session.Current.AppliedDemolishOps.Remove(Session.Current.AppliedDemolishOpsOrder.Dequeue());
			}
		}
		if (msg.Obstacles == null || msg.Obstacles.Length == 0)
		{
			return true;
		}
		if (!HostAdmitsOrResolve(msg, out var refundTargets))
		{
			ForgetAppliedOp(operationId);
			return false;
		}
		// Хост и краш-реплей: возврат за снос считается до удаления, пока постройки живы
		var refunds = DemolitionRefund.Of(refundTargets);
		var cityPops = TraceCityPops(msg);
		bool removed = RemoveObstacles(msg);
		TraceCityPopsAfter(cityPops);
		DemolitionRefund.Pay(refunds);
		if (!removed)
		{
			MpOpContext.NotePartialApply("demolish_partial");
		}
		if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && !ModEntry.ReplayingJournal)
		{
			// клиентский снос идёт сюда (SendMessage -> хост -> Apply), а не через локальный
			// хук выше — SuppressSend его как раз подавляет на время ApplyObstacles. Без этой
			// записи летопись видела только снос, выполненный ЛОКАЛЬНО хостом.
			// ReplayingJournal: та же мина, что и в TrackSync — не дублировать при краш-реплее.
			Chronicle.RecordHost(Chronicle.Verb.Removed, DescribeObstacle(msg), msg.Obstacles?.Length ?? 0,
				msg.Obstacles?[0].X ?? int.MinValue, msg.Obstacles?[0].Z ?? int.MinValue, operationId, !removed);
			ChronicleBroadcast();
		}
		return true;
	}

	// Живому хосту: разрешить ссылки и проверить владельца и право сноса; false = отказ.
	// Краш-реплею ссылки нужны только для расчёта возврата, гостю не нужны вовсе.
	// Резолв — ОДНИМ батч-проходом на обе проверки: каждый FindByRef — линейный скан всех
	// зданий мира, и гейты били его дважды (третий проход — внутри ApplyObstacles, там
	// резолв идёт вместе со сносом)
	private static bool HostAdmitsOrResolve(NetMessage msg, out Building[] resolved)
	{
		resolved = null;
		if (!(ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost))
		{
			if (ModEntry.ReplayingJournal)
			{
				resolved = BuildCapture.FindByRefs(msg.Obstacles);
			}
			return true;
		}
		resolved = BuildCapture.FindByRefs(msg.Obstacles);
		return HostOwnershipAllows(resolved) && HostRemovalAllowed(resolved);
	}

	// Раздельные компании: сносить можно только своё. false = отказ (операция уже отклонена).
	// obstacles — препятствия сообщения, заранее резолвнутые батчем FindByRefs (null = в мире не найдено).
	private static bool HostOwnershipAllows(Building[] obstacles)
	{
		if (!CompanyRegistry.IsSeparate)
		{
			return true;
		}
		var actor = MpOpContext.ActorCompany();
		for (int i = 0; i < obstacles.Length; i++)
		{
			var obstacle = obstacles[i];
			if (obstacle != null)
			{
				var owner = CompanyRegistry.OwnerOf(obstacle);
				if (owner != null && (actor == null || !string.Equals(owner.Guid, actor.Guid, StringComparison.Ordinal)))
				{
					MpLog.Info($"OWNERSHIP-DENIED demolish: '{owner.Name}' object, actor '{actor?.Name ?? "?"}'");
					MpOpContext.Reject("no_rights_other_company");
					return false;
				}
			}
		}
		return true;
	}

	// Последствия сноса: занятый путь, закрытый блок-участок и т.п. запрещают операцию.
	// obstacles — заранее резолвнутые батчем FindByRefs препятствия (null = в мире не найдено).
	private static bool HostRemovalAllowed(Building[] obstacles)
	{
		var buildings = new List<Building>(obstacles.Length);
		for (int i = 0; i < obstacles.Length; i++)
		{
			if (obstacles[i] != null)
			{
				buildings.Add(obstacles[i]);
			}
		}
		var report = OperationImpact.ValidateRemoval(buildings, MpOpContext.ActorCompany());
		if (report.IsForbidden)
		{
			MpLog.Info($"DEMOLISH-DENIED: {string.Join("; ", report.ForbiddenReasons.ToArray())}");
			MpOpContext.Reject(OperationImpact.RejectCodeOf(report));
			return false;
		}
		if (report.HasConsequences)
		{
			MpLog.Info($"DEMOLISH-IMPACT: {report.Describe()}");
		}
		return true;
	}

	// Сам снос (без рассылки локальным хуком) и уведомление зависимостей о пропавших владельцах.
	// true = снесено всё.
	private static bool RemoveObstacles(NetMessage msg)
	{
		// save/restore, а не безусловный false: вызов внутри чужой suppress-области
		// не должен снимать её подавление своим выходом (паттерн остальных suppress-областей мода)
		bool suppressSend = SuppressSend;
		SuppressSend = true;
		List<(string, int)> owners;
		bool removed;
		try
		{
			owners = DependencyWakeups.CollectObstacleOwners(msg.Obstacles);
			// раздельные компании: клиент локально не сносил и замен не ставил — хост сносит пути
			// перестройщиком игры (заглушки/повороты разошлёт TrackRebuildSync), остальное — как раньше.
			// Попутный снос инструмента стройки сюда не идёт: гость уже прислал готовый итог, и замена
			// соседа поверх него рвала стык
			if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && CompanyRegistry.IsSeparate
				&& !ModEntry.ReplayingJournal && RemovalFlow.IsPlanOperation(msg.OperationId))
			{
				VoxelTycoonMP.Patches.TrackRebuildSync.RemoveTracksWithRebuild(msg.Obstacles);
			}
			removed = BuildCapture.ApplyObstacles(msg.Obstacles);
		}
		catch (Exception ex)
		{
			MpLog.Error($"DemolitionSync apply failed: {ex.Message}");
			owners = null;
			removed = false;
		}
		finally
		{
			SuppressSend = suppressSend;
		}
		try
		{
			// уведомление владельцев обязательно и при частичном сбое, и при исключении —
			// раньше исключение в ApplyObstacles пропускало его целиком
			ModEntry.NotifyOwnersRemovedInstance(owners);
		}
		catch (Exception ex)
		{
			// уведомление владельцев о сносе: сам снос уже применён, повторная рассылка не нужна
			MpLog.Swallowed("DemolitionSync.RemoveObstacles: notify owners", ex);
		}
		return removed;
	}

	/// <summary>Отклонённая операция не должна числиться применённой: повторная доставка
	/// того же id возвращала бы true («дубль применённой») и рассылала снос, которого не было.</summary>
	private static void ForgetAppliedOp(long operationId)
	{
		if (!Session.Current.AppliedDemolishOps.Remove(operationId))
		{
			return;
		}
		int count = Session.Current.AppliedDemolishOpsOrder.Count;
		for (int i = 0; i < count; i++)
		{
			long queuedOp = Session.Current.AppliedDemolishOpsOrder.Dequeue();
			if (queuedOp != operationId)
			{
				Session.Current.AppliedDemolishOpsOrder.Enqueue(queuedOp);
			}
		}
	}

	private static string DescribeObstacle(NetMessage msg)
	{
		try
		{
			return (msg.Obstacles != null && msg.Obstacles.Length != 0) ? $"object:{msg.Obstacles[0].AssetId}" : "objects";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("DemolitionSync.DescribeObstacle", swallowed);
			return "objects";
		}
	}

	private static void ChronicleBroadcast()
	{
		try
		{
			long lastEventId = Chronicle.LastEventId;
			string eventJson = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(eventJson))
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = eventJson
				}));
			}
		}
		catch (Exception exChron)
		{
			MpLog.Dbg($"DemolitionSync.ChronicleBroadcast failed: {exChron.Message}");
		}
	}

	/// <summary>Все ли препятствия сообщения уже отсутствуют в мире. Для легаси-дедупа:
	/// повторный контент-ключ при отсутствующих целях — ретрансмит применённого сноса,
	/// при существующих — новый снос того же объекта после отстройки.</summary>
	private static bool ObstaclesAbsent(NetMessage msg)
	{
		if (msg.Obstacles == null)
		{
			return true;
		}
		// одним батч-проходом: на каждый элемент приходился поиск по всем зданиям мира,
		// а длину массива задаёт отправитель
		Building[] found = BuildCapture.FindByRefs(msg.Obstacles);
		for (int i = 0; i < found.Length; i++)
		{
			if (found[i] != null)
			{
				return false;
			}
		}
		return true;
	}

	private static long StableContentId(NetMessage msg)
	{
		// FNV-1a по препятствиям: одинаковые наборы препятствий → одинаковый id
		ulong hash = 14695981039346656037;
		if (msg.Obstacles != null)
		{
			foreach (var obstacle in msg.Obstacles)
			{
				string refKey = obstacle != null
					? $"{obstacle.AssetId}:{obstacle.X},{obstacle.Y},{obstacle.Z},{obstacle.Rotation}"
					: "";
				foreach (char c in refKey)
				{
					hash ^= c;
					hash *= 1099511628211;
				}
				hash ^= 124;
				hash *= 1099511628211;
			}
		}
		return (long)(hash & 0x3FFFFFFFFFFFFFFFUL);
	}

	// LiveTest-диагностика: население городов, которые затронет снос, до удаления; города —
	// в нумерации хоста (CityIdMap.ToHost), чтобы строки сопоставлялись с CITYSYNC-SEND/APPLY.
	// Пустой список — диагностика выключена, снос на хосте или препятствия вне городов.
	// Резолв препятствий — скан по ссылкам, поэтому только под LiveTest (LIVETEST_PLAN, пункт 12)
	private static List<(int hostCityId, int pop)> TraceCityPops(NetMessage msg)
	{
		var result = new List<(int hostCityId, int pop)>();
		if (!LiveTest.Active || IsLiveHost || msg.Obstacles == null)
		{
			return result;
		}
		foreach (var obstacle in BuildCapture.FindByRefs(msg.Obstacles))
		{
			var city = obstacle?.City;
			if (city != null)
			{
				result.Add((CityIdMap.ToHost(city.Id), city.Population));
			}
		}
		return result;
	}

	// LiveTest-диагностика: население тех же городов после сноса — пересчёт делает игра
	// в City.Release при удалении постройки
	private static void TraceCityPopsAfter(List<(int hostCityId, int pop)> before)
	{
		for (int i = 0; i < before.Count; i++)
		{
			var city = CityIdMap.Find(before[i].hostCityId);
			int popAfter = city != null ? city.Population : -1;
			MpLog.Info($"CITY-DEMO-POP: city={before[i].hostCityId} pop={before[i].pop}->{popAfter}");
		}
	}
}

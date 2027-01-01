using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Одиночные команды: взрыв TNT, электрификация рельсов, разворот конвейера.
public static class MiscIntents
{
	public static void ApplyTnt(NetMessage msg)
	{
		try
		{
			// радиус — КЛАМП: клиентское поле BuildPrice раньше
			// шло в Explode как есть (переполнение int>46340 = чужие компании одним
			// зарядом; гигантский радиус = выбор всей карты)
			int radius = Math.Max(1, Math.Min(48, (int)msg.BuildPrice));
			var center = new Xyz(msg.X, msg.Y, msg.Z);
			bool netActive = ModEntry.Net != null && ModEntry.Net.IsActive;
			bool hostLive = netActive && ModEntry.Net.IsHost;
			bool clientLive = netActive && !ModEntry.Net.IsHost;
			// 0.90.0.1: TNT инструмента платный и сначала сносит дополнительные дороги
			// переездов. ResearchId=1 — маркер именно инструмента; прямые взрывы
			// (DangerousDecoration/Vehicle) остаются бесплатными и без доп. дорог.
			bool paidTool = msg.ResearchId == 1;
			if (hostLive)
			{
				var actor = MpOpContext.ActorCompany();
				if (CompanyRegistry.IsSeparate && actor == null)
				{
					// fail-closed: неразрешённый актор раньше пропускал проверку чужих объектов
					MpOpContext.Reject("no_company_assignment");
					return;
				}
				TntPlan plan = null;
				if (paidTool)
				{
					plan = TntPlan.Compute(center, radius);
					if (!TntPriceMatches(msg.Money, plan.Price))
					{
						MpLog.Info($"TNT-DENIED: price mismatch client={msg.Money:F2} host={plan.Price:F2}");
						MpOpContext.Reject("apply_error");
						return;
					}
					var clientRoads = TntPlan.ResolveRoads(msg.Obstacles);
					if (!TntRoadsMatch(clientRoads, plan.AdditionalRoads))
					{
						MpLog.Info("TNT-DENIED: crossing roads mismatch");
						MpOpContext.Reject("apply_error");
						return;
					}
				}
				if (ForeignObjectNearTnt(msg, actor))
				{
					MpLog.Info("OWNERSHIP-DENIED tnt: foreign object in blast radius");
					MpOpContext.Reject(OwnershipPolicy.DenyReasonForGroup());
					return;
				}
				if (plan != null && AnyForeignRoad(plan.AdditionalRoads, actor))
				{
					MpLog.Info("OWNERSHIP-DENIED tnt: foreign crossing road in plan");
					MpOpContext.Reject(OwnershipPolicy.DenyReasonForGroup());
					return;
				}
				if (plan != null && plan.Price > 0.0)
				{
					var payer = CompanyRegistry.GameCompany(actor) ?? Company.Current;
					if (payer == null || !payer.HasEnoughMoney(plan.Price))
					{
						MpOpContext.Reject("not_enough_money");
						return;
					}
					MutationJournal.NoteMoney(plan.Price, payer.Id, (byte)BudgetItem.Buildings);
					payer.AddMoney(0.0 - plan.Price, BudgetItem.Buildings, false);
				}
				if (plan != null)
				{
					// Ссылки — ДО сноса: после Remove() BuildCapture.RefOf уже не
					// найдёт дороги/их поля для канонического broadcast/журнала.
					var roadRefs = TntPlan.RefsOf(plan.AdditionalRoads);
					RemoveRoads(plan.AdditionalRoads);
					msg.BuildPrice = radius;
					msg.Money = plan.Price;
					msg.Obstacles = roadRefs;
				}
				ExplodeTntAt(msg.X, msg.Y, msg.Z, radius);
				// летопись: флаг Applying выше глушит и TNT_Explode_Patch.Postfix —
				// единственную точку записи TNT, и взрывы клиентов не попадали в ленту
				// (в отличие от Demolition/Track/Terrain/Wire). Реплей сюда не заходит
				// (Net==null до BeginHosting) — дубля с восстановленным из меты хвостом нет
				Chronicle.RecordHost(Chronicle.Verb.Terrain, "tnt", radius, msg.X, msg.Z,
					MpOpContext.CurrentOpSeq, partial: false);
				try
				{
					long lastEventId = Chronicle.LastEventId;
					string json = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
					if (!string.IsNullOrEmpty(json) && ModEntry.Net.HasAudience())
					{
						ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
						{
							Type = MsgType.ChronicleEvent,
							Reason = json
						}));
					}
				}
				catch (Exception exChron)
				{
					// рассылка летописи ПОСЛЕ состоявшегося взрыва: мир уже изменён,
					// событие доедет следующим снимком — сбой не роняет операцию в partial
					MpLog.Swallowed("MiscIntents.ApplyTnt: chronicle broadcast", exChron);
				}
				ModEntry.Net.Broadcast(MpJson.Serialize(msg));
				return;
			}
			if (clientLive)
			{
				if (paidTool)
				{
					// Гость не должен порождать DemolishConfirmed/очередь сноса:
					// дороги переезда снимаем под тем же SuppressSend, что откат/город.
					RemoveRoadsOnGuest(TntPlan.ResolveRoads(msg.Obstacles));
				}
				ExplodeTntAt(msg.X, msg.Y, msg.Z, radius);
				return;
			}
			// Краш-реплей (и solo-путь, если сюда попал): для новых записей инструмента
			// TNT цена/дороги уже в заголовке (хост проверил их до broadcast/журнала).
			if (paidTool)
			{
				var payer = CompanyRegistry.GameCompany(MpOpContext.ActorCompany()) ?? Company.Current;
				double price = double.IsNaN(msg.Money) || double.IsInfinity(msg.Money) ? 0.0 : Math.Max(0.0, msg.Money);
				if (payer != null && price > 0.0)
				{
					MutationJournal.NoteMoney(price, payer.Id, (byte)BudgetItem.Buildings);
					payer.AddMoney(0.0 - price, BudgetItem.Buildings, false);
				}
				RemoveRoads(TntPlan.ResolveRoads(msg.Obstacles));
			}
			ExplodeTntAt(msg.X, msg.Y, msg.Z, radius);
		}
		catch (Exception ex)
		{
			// исключение больше не «применено» молча: partial-apply
			// честно маркирует операцию (аккуратный ack вместо тишины)
			MpLog.Error($"ApplyTnt failed: {ex.Message}");
			MpOpContext.NotePartialApply("apply_error");
		}
	}

	private static bool TntPriceMatches(double clientPrice, double hostPrice)
	{
		return !double.IsNaN(clientPrice) && !double.IsInfinity(clientPrice)
			&& Math.Abs(clientPrice - hostPrice) <= 0.005;
	}

	private static bool TntRoadsMatch(List<Road> client, List<Road> host)
	{
		if (client == null || host == null || client.Count != host.Count)
		{
			return false;
		}
		for (int i = 0; i < host.Count; i++)
		{
			if (!client.Contains(host[i]))
			{
				return false;
			}
		}
		return true;
	}

	private static bool AnyForeignRoad(List<Road> roads, CompanyRecord actor)
	{
		if (roads == null)
		{
			return false;
		}
		for (int i = 0; i < roads.Count; i++)
		{
			if (roads[i] != null && !OwnershipPolicy.CanModify(actor, roads[i]))
			{
				return true;
			}
		}
		return false;
	}

	internal static void RemoveRoads(List<Road> roads)
	{
		if (roads == null)
		{
			return;
		}
		for (int i = 0; i < roads.Count; i++)
		{
			if (roads[i] != null)
			{
				roads[i].Remove();
			}
		}
	}

	private static void RemoveRoadsOnGuest(List<Road> roads)
	{
		bool previous = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			RemoveRoads(roads);
		}
		finally
		{
			DemolitionSync.SuppressSend = previous;
		}
	}

	internal static void ExplodeTntAt(int x, int y, int z, int radius)
	{
		MutationJournal.NoteUncovered("tnt explosion; not invertible");
		TNT_Explode_Patch.Applying = true;
		UnityEngine.Random.State randomBefore = default;
		bool seeded = ModEntry.Net != null && ModEntry.Net.IsActive;
		try
		{
			if (seeded)
			{
				randomBefore = SeedTntRandom(x, y, z, radius);
			}
			LazyManager<TNT>.Current.Explode(new Xyz(x, y, z), radius, true);
		}
		finally
		{
			if (seeded)
			{
				UnityEngine.Random.state = randomBefore;
			}
			TNT_Explode_Patch.Applying = false;
		}
	}

	// 0.90 TNT.Explode генерирует разлёт обломков (EmitEjecta) и при падении меняет рельеф
	// (DepositEjecta) через UnityEngine.Random. Только в активной сетевой сессии хост и
	// гость получают одинаковое состояние до взрыва; вызывающий обязан вернуть
	// предыдущее состояние Random.state после взрыва (или при исключении).
	internal static UnityEngine.Random.State SeedTntRandom(int x, int y, int z, int radius)
	{
		UnityEngine.Random.State previous = UnityEngine.Random.state;
		unchecked
		{
			int seed = x * 73856093 ^ y * 19349663 ^ z * 83492791
				^ (int)((uint)radius * 2654435761u);
			UnityEngine.Random.InitState(seed);
		}
		return previous;
	}

	private static bool ForeignObjectNearTnt(NetMessage msg, CompanyRecord actor)
	{
		// coop тоже проверяет (PersonalAuthorshipOnly/OwnCompanyOnly
		// раньше не действовали на TNT вовсе). actor==null скан НЕ пропускает:
		// в coop CanModify различает режимы по личности актора, а не по его компании
		// (PersonalAuthorshipOnly сверяет авторство с ActorIdentityOfCurrentOp),
		// а separate null-актора уже отверг вызывающий
		try
		{
			int radius = Math.Max(1, Math.Min(48, (int)msg.BuildPrice));
			int x = msg.X;
			int z = msg.Z;
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building != null && building.IsBuilt)
				{
					var position = building.Position;
					var size = building.Size;
					int closestX = Math.Max(position.X, Math.Min(x, position.X + size.X - 1));
					int closestZ = Math.Max(position.Z, Math.Min(z, position.Z + size.Z - 1));
					long dx = x - closestX;
					long dz = z - closestZ;
					long radiusLong = radius;
					if (dx * dx + dz * dz <= radiusLong * radiusLong && !OwnershipPolicy.CanModify(actor, building))
					{
						return true;
					}
				}
			}
			// вагоны: Explode ломает и их (ApplyExplosionToVehicles →
			// NotifyNearExplosion → Vehicle.Wreck), а VehicleUnit — не Building,
			// и скан зданий чужих составов не видел: взрыв у чужого здания
			// отвергался, а у чужого поезда — нет. CanWreck/Invulnerable — точное
			// условие wreak'а из NotifyNearExplosion: уже разбитый или неактивный
			// (в депо, IsAttached==false) состав взрыв не меняет и не блокирует
			var vehicles = LazyManager<VehicleManager>.Current.GetAll();
			float radiusSquared = radius * radius;
			for (int v = 0; v < vehicles.Count; v++)
			{
				var vehicle = vehicles[v];
				if (vehicle == null || vehicle.Invulnerable || !vehicle.CanWreck)
				{
					continue;
				}
				var units = vehicle.Units;
				for (int u = 0; u < units.Count; u++)
				{
					// ближайшая точка мирового AABB вагона — та же конвенция
					// «прямоугольник + круг», что у зданий выше; дистанция
					// горизонтальная (Y игнорируется — перестраховка в безопасную
					// сторону). Юнит без коллайдера и физикой взрыва не накрывается
					var collider = units[u]?.BoxCollider;
					if (collider == null)
					{
						continue;
					}
					var bounds = collider.bounds;
					float closestX = Mathf.Max(bounds.min.x, Mathf.Min(x, bounds.max.x));
					float closestZ = Mathf.Max(bounds.min.z, Mathf.Min(z, bounds.max.z));
					float dx = x - closestX;
					float dz = z - closestZ;
					if (dx * dx + dz * dz <= radiusSquared && !OwnershipPolicy.CanModify(actor, vehicle))
					{
						return true;
					}
				}
			}
		}
		catch (Exception ex)
		{
			// fail-closed: «не смогли проверить» ≠ «чужих нет» — раньше пустой catch
			// разрешал взрыв без единой ownership-проверки (прецедент —
			// OwnershipPolicy.ForeignBuildingCovers)
			MpLog.Dbg($"MiscIntents.ForeignObjectNearTnt failed: {ex.Message} — трактуем как «чужой объект рядом»");
			return true;
		}
		return false;
	}

	// Рельсы пакета, которым нужен новый режим, каждый один раз: повторная ссылка списывала бы его цену дважды.
	// false = какого-то рельса в мире нет.
	internal static bool TryPickRails(Building[] found, RailElectrificationMode mode, out List<Rail> rails)
	{
		rails = new List<Rail>();
		var seen = new HashSet<Building>();
		foreach (var building in found)
		{
			var rail = building as Rail;
			if (rail == null)
			{
				return false;
			}
			if (seen.Add(rail) && rail.ElectrificationMode != mode)
			{
				rails.Add(rail);
			}
		}
		return true;
	}

	public static void ApplyRailElectrification(NetMessage msg)
	{
		try
		{
			// HostApplySide: живой хост ИЛИ краш-реплей (реплей идёт до BeginHosting
			// и обязан списывать деньги; бродкасты в реплее гасятся ниже)
			bool hostSide = ModEntry.HostApplySide;
			// электрификация — отдельное от Tracks право (раньше хост не мог разрешить
			// строить пути, но запретить только электрификацию, или наоборот — один флаг на оба)
			if (hostSide && !ModEntry.ReplayingJournal && !Permissions.Electrification)
			{
				MpLog.Info("PERM-DENIED RailElectrification (Permissions.Electrification=false)");
				MpOpContext.Reject("no_rights_electrification");
				return;
			}
			// режим — enum из сети, валидны только None/Right/Left: модифицированный
			// клиент мог прислать любой int, и невалидное значение писалось в рельс
			// (сеттер игры не валидирует), электрифицировало его (Electrified => mode != None),
			// списывало деньги и расходилось журналом/сейвом/бродкастом. Проверка ДО
			// поиска рельса: мусорный режим бессмысленно откладывать в defer до TTL
			if ((uint)msg.ElectrificationMode > (uint)RailElectrificationMode.Left)
			{
				MpLog.Info($"ELECTRIFICATION-DENIED: invalid mode {msg.ElectrificationMode}");
				MpOpContext.Reject("invalid_electrification_mode");
				return;
			}
			// пакет RailRefs (клик инструмента шлёт всё выделение разом — см.
			// Rail_SetElectrificationMode_Patch) или одиночный RailRef (записи
			// журнала, сделанные до пакетирования)
			BuildingRefDto[] railRefs = msg.RailRefs;
			if (railRefs == null || railRefs.Length == 0)
			{
				if (msg.RailRef == null)
				{
					// ни пакетного RailRefs, ни одиночного RailRef — мусорное сообщение:
					// честный отказ через defer (TTL), как у протухшего ref ниже
					MpOpContext.DeferApply("rail not found");
					return;
				}
				railRefs = new[] { msg.RailRef };
			}
			var mode = (RailElectrificationMode)msg.ElectrificationMode;
			// ПРЕГЕЙТ (по образцу ApplyConveyorFlip): резолвим ВСЕ рельсы ДО мутаций —
			// частичное применение пакета оставляло бы мир хоста впереди клиентов,
			// а DeferApply выбрасывал бы буфер бродкаста целиком. Но-опы (уже в целевом
			// режиме) выкидываем из пакета сразу — одиночный путь пропускал их тем же
			// образом: без владения и без списания
			// одним батчем: одиночный поиск на рельс — это полный проход по миру на каждый
			if (!TryPickRails(BuildCapture.FindByRefs(railRefs), mode, out var rails))
			{
				// протухший RailRef раньше завершался молчаливым return — конвейер
				// резолвил операцию как Applied, и клиент получал ack Ok по ничему
				// не сделавшему действию без причины и повтора. Откладываем (как
				// конвейер с несуществующим путём): рельс может ещё прийти, а по
				// истечении TTL операция честно завершится отказом
				MpOpContext.DeferApply("rail not found");
				return;
			}
			if (rails.Count == 0)
			{
				return;
			}
			if (hostSide && !ModEntry.ReplayingJournal)
			{
				foreach (var rail in rails)
				{
					if (!OwnershipPolicy.EnsureCanModifyBuilding(MpOpContext.ActorCompany(), rail, "rail electrification"))
					{
						// отказ права ДО мутаций (EnsureCanModifyBuilding уже поставил
						// Reject): разрешённая часть пакета не применяется — её бродкаст
						// выбрасывался бы вместе с Rejected-буфером (как в ApplyConveyorFlip)
						return;
					}
				}
			}
			if (hostSide && !ModEntry.ReplayingJournal)
			{
				// доступность денег ДО мутации: раньше баланс уходил в минус. Сумма —
				// ПО КОМПАНИИ на весь пакет: проверка каждого рельса в отдельности
				// против неизменённого баланса пропускала пакет из N рельсов, дешёвых
				// поодиночке, но дороже баланса в сумме — он целиком применялся и
				// списывался (бейзлайн из N отдельных операций резал по мере списания).
				// Один гейт на сумму пакета — как totalPrice в TerrainSync/TrackSync
				var totals = new Dictionary<Company, double>();
				foreach (var rail in rails)
				{
					if (mode != 0 && rail.Company != null && rail.ElectrificationPrice > 0.0)
					{
						totals.TryGetValue(rail.Company, out double sum);
						totals[rail.Company] = sum + rail.ElectrificationPrice;
					}
				}
				foreach (var total in totals)
				{
					if (!total.Key.HasEnoughMoney(total.Value))
					{
						MpLog.Info($"ELECTRIFICATION-DENIED: package price {total.Value:F0} unaffordable for '{total.Key.Name}'");
						MpOpContext.Reject("not_enough_money");
						return;
					}
				}
			}
			// VT205-10: смена режима электрификации не имеет инверсии (NoteMoney
			// покрывает только деньги). До первой записи — incomplete-пометка:
			// исключение в сеттере/деньгах/рассылке после неё → MpTaint.
			MutationJournal.NoteUncovered("rail electrification; not invertible");
			Rail_SetElectrificationMode_Patch.Applying = true;
			try
			{
				for (int i = 0; i < rails.Count; i++)
				{
					rails[i].ElectrificationMode = mode;
				}
			}
			finally
			{
				Rail_SetElectrificationMode_Patch.Applying = false;
			}
			if (hostSide)
			{
				foreach (var rail in rails)
				{
					var company = rail.Company;
					if (company != null && mode != 0 && rail.ElectrificationPrice > 0.0)
					{
						// полный eventId + журнал инверсий: леджер и Rollback теперь
						// видят электрификацию. eventId — из AllocateEventId: в пакете
						// N рельсов одной операции, и (player<<40)|opSeq был бы один на
						// все — дедуп EconomyRouter съедал бы списания 2..N; и у хост-
						// локальных/реплейных вызовов OpSeq==0 и ActorPlayerId==0 —
						// синтетический id схлопывался в 0 (Post его молча пропускает)
						// либо в один id на все seq-0 операции игрока (образец —
						// SignalSync.ApplySignalMoney; повторная доставка не списывает
						// дважды: списание привязано к фактической мутации выше)
						EconomyRouter.Post(EconomyRouter.AllocateEventId(),
							CompanyRegistry.ByGameId(company.Id)?.Guid, EconomyRouter.Category.Build, 0.0 - rail.ElectrificationPrice,
							"rail electrification");
						MutationJournal.NoteMoney(rail.ElectrificationPrice, company.Id, 1);
						company.AddMoney(0.0 - rail.ElectrificationPrice, BudgetItem.Buildings, false);
					}
				}
				if (!ModEntry.ReplayingJournal)
				{
					// журнал ТОЛЬКО для хост-локального вызова (вне конвейера):
					// клиентскую команду журалит конвейер после Complete — applier
					// добавлял вторую запись и второй BumpWorldSeq
					if (MpOpContext.CurrentOpSeq == 0)
					{
						// журнал только для хост-локального вызова — клиентскую команду
						// журалит конвейер (двойной seq)
						OperationStreams.BumpWorldSeq();
						OpJournal.Append(OperationStreams.WorldSeq, MpJson.Serialize(msg));
					}
					// электрификация РЕЛЬСА (переключение режима) отдельна от проводов WireSync —
					// летопись её не видела, пока не добавили это событие; пакет —
					// одно событие на всё выделение
					Chronicle.RecordHost(Chronicle.Verb.Electrified, "rail", rails.Count, railRefs[0]?.X ?? int.MinValue,
						railRefs[0]?.Z ?? int.MinValue, msg.OperationId, partial: false);
					try
					{
						long lastEventId = Chronicle.LastEventId;
						string json = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
						if (!string.IsNullOrEmpty(json) && ModEntry.Net != null && ModEntry.Net.HasAudience())
						{
							ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
							{
									Type = MsgType.ChronicleEvent,
									Reason = json
							}));
						}
					}
					catch (Exception exChron)
					{
						// рассылка летописи ПОСЛЕ применённой электрификации: мир уже изменён, событие доедет следующим снимком
						MpLog.Swallowed("MiscIntents.ApplyRailElectrification: chronicle broadcast", exChron);
					}
					// ОДИН бродкаст на пакет — раньше каждый рельс выделения
					// рассылался отдельным сообщением
					if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
					{
						ModEntry.Net.Broadcast(MpJson.Serialize(msg));
					}
				}
			}
		}
		catch (Exception ex)
		{
			// окно частичного применения реально (режим ставится ДО AddMoney):
			// голый catch фиксировал недоприменённое как Applied, и оно попадало
			// в журнал — реплей воспроизводил бы недоначисленное состояние
			MpOpContext.Fail("apply_error", "ApplyRailElectrification", ex);
		}
	}

	// Записи пакета, у которых есть ссылка и состояния путей, и их постройки — одним
	// обходом мира: на каждую запись приходился линейный поиск по всем зданиям, а длину
	// массива задаёт отправитель. Записи без ссылки или без состояний пропускаются
	private static List<(FlipStateDto Flip, Building Building)> ResolveFlips(FlipStateDto[] flipStates)
	{
		var flips = new List<FlipStateDto>(flipStates.Length);
		var references = new List<BuildingRefDto>(flipStates.Length);
		foreach (var flip in flipStates)
		{
			if (flip?.Ref != null && flip.PathFlips != null)
			{
				flips.Add(flip);
				references.Add(flip.Ref);
			}
		}
		Building[] buildings = BuildCapture.FindByRefs(references);
		var resolved = new List<(FlipStateDto Flip, Building Building)>(flips.Count);
		for (int i = 0; i < flips.Count; i++)
		{
			resolved.Add((flips[i], buildings[i]));
		}
		return resolved;
	}

	public static void ApplyConveyorFlip(NetMessage msg)
	{
		try
		{
			bool isHost = ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;
			if (isHost && !Permissions.Tracks)
			{
				MpLog.Info("PERM-DENIED ConveyorFlip (Permissions.Tracks=false)");
				MpOpContext.Reject("no_rights_tracks");
			}
			else
			{
				if (msg.FlipStates == null)
				{
					// null-пакет — мусорное сообщение (легитимный инструмент при пустом
					// наборе не шлёт ничего): раньше молчаливый return резолвился
					// как Applied, и клиент получал ack Ok по ничему не сделанному действию.
					// Честный отказ через defer (TTL) — тот же анти-паттерн и то же лечение,
					// что у ветки рельса и пропавшего ref ниже; до мутаций ничего не дошло
					MpOpContext.DeferApply("conveyor track not found");
					return;
				}
				// ПРЕГЕЙТ: резолвим ВСЕ конвейеры ДО мутаций. Смешанный пакет раньше
				// применял часть флипов, ставил broadcast в op-буфер, а DeferApply
				// выбрасывал буфер целиком — флипы оставались применёнными ТОЛЬКО
				// у хоста до истечения TTL (нарушение «отказы ДО мутаций»)
				var conveyors = new List<Conveyor>();
				var pathFlips = new List<bool[]>();
				bool anyMissing = false;
				foreach (var (flip, building) in ResolveFlips(msg.FlipStates))
				{
					var conveyor = building as Conveyor;
					if (conveyor == null)
					{
						anyMissing = true;
						MpLog.Info("CONVEYOR-FLIP: track not found — deferring");
						continue;
					}
					if (isHost && !OwnershipPolicy.EnsureCanModifyBuilding(MpOpContext.ActorCompany(), conveyor, "conveyor flip"))
					{
						// отказ права ДО мутаций (EnsureCanModifyBuilding уже поставил
						// Reject): разрешённая часть пакета не флипается — её broadcast
						// выбрасывался бы вместе с Rejected-буфером (flush:false)
						return;
					}
					conveyors.Add(conveyor);
					pathFlips.Add(flip.PathFlips);
				}
				if (anyMissing)
				{
					// смешанный пакет НИКОГДА не применяется частично: разрешённая
					// часть флипалась, broadcast падал в op-буфер, а NotePartialApply
					// (=> Failed) выбрасывала буфер — флипы оставались только у хоста,
					// пустой MutationJournal «откатывал» пустоту (вакуумный Rollback
					// врал тостом отката), и терялся отложенный ретрай. DeferApply ДО
					// мутаций: ничего не применено; ретрай применит пакет ЦЕЛИКОМ,
					// когда пропавший ref появится, по TTL — честный отказ
					MpOpContext.DeferApply("conveyor track not found");
					return;
				}
				bool anyFlipped = false;
				for (int c = 0; c < conveyors.Count; c++)
				{
					try
					{
						var conveyor = conveyors[c];
						var flips = pathFlips[c];
						int pathCount = conveyor.PathCount;
						bool conveyorChanged = false;
						for (int i = 0; i < pathCount && i < flips.Length; i++)
						{
							bool targetFlip = flips[i];
							bool currentFlip = false;
							try
							{
								var path = conveyor.GetPath(i);
								currentFlip = path != null && path.IsFlipped;
							}
							catch (Exception ex)
							{
								// чтение текущего разворота пути: при неудаче считаем его false — возможный повторный переворот идемпотентен
								MpLog.Swallowed("MiscIntents.ApplyConveyorFlip: flip probe", ex);
							}
							if (currentFlip != targetFlip)
							{
								// null-гард симметричен зонду выше: исчезнувший путь (null от GetPath)
								// раньше давал NRE, и inner-catch переводил ВЕСЬ пакет в
								// partial — сбойный путь просто пропускаем
								var writePath = conveyor.GetPath(i);
								if (writePath != null)
								{
									writePath.IsFlipped = targetFlip;
									conveyor.OnPathFlipped();
									conveyorChanged = true;
								}
							}
						}
						if (conveyorChanged)
						{
							anyFlipped = true;
						}
					}
					catch (Exception ex)
					{
						MpLog.Error($"ApplyConveyorFlip one failed: {ex.Message}");
						MpOpContext.NotePartialApply("conveyor_flip_failed");
					}
				}
				if (anyFlipped)
				{
					// флип путей не имеет инверсии в журнале: без этой пометки сбой
					// ПОСЛЕ состоявшихся флипов «откатывался» вакуумно (Rollback по
					// пустому журналу возвращал true и врал «операция откачена»).
					// NoteUncovered => Rollback честно вернёт false => MpTaint
					MutationJournal.NoteUncovered("conveyor flip not invertible");
				}
				// ОДИН бродкаст по итогам цикла — раньше каждый перевёрнутый
				// конвейер рассылал сообщение ЦЕЛИКОМ (N конвейеров = N одинаковых
				// broadcast'ов)
				if (anyFlipped && isHost && ModEntry.Net != null && ModEntry.Net.HasAudience())
				{
					ModEntry.Net.Broadcast(MpJson.Serialize(msg));
				}
			}
		}
		catch (Exception ex)
		{
			// сюда падает и сбой рассылки ПОСЛЕ состояшихся флипов — молчаливый
			// успех прятал частичность так же, как в ApplyRailElectrification
			MpOpContext.Fail("apply_error", "ApplyConveyorFlip", ex);
		}
	}
}

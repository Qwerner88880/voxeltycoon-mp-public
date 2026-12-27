using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Применение операции стройки путей: проверки хоста, снос, постройка, оплата, рассылка.
public static partial class TrackSync
{
	private static readonly HashSet<long> _appliedTrackOps = new();

	// порядок вставки для точечной эвикции старейших id
	private static readonly Queue<long> _appliedTrackOpsOrder = new();

	// как MaxTrackedOps в DemolitionSync: ограниченная память дедупа
	private const int MaxTrackedTrackOps = 1000;

	private static readonly HashSet<VehicleDepot> _repairFailLogged = new();

	internal static void ResetSessionState()
	{
		_appliedTrackOps.Clear();
		_appliedTrackOpsOrder.Clear();
		_repairFailLogged.Clear();
		_auditTotalPieces = 0;
		_auditAnomalyStreak = 0;
	}

	private static string AuthorOfCurrentOp()
	{
		return OwnershipPolicy.ActorIdentityOfCurrentOp();
	}

	private static bool IsLiveHost => ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;

	// Порядок: дедуп операции -> проверки хоста (снос, опоры мостов, лицензия региона, деньги,
	// связи кусков) -> снос старого -> выравнивание -> сегменты и мосты -> точная цена и
	// списание -> связи -> летопись/авторство/рассылка.
	public static void Apply(NetMessage msg, Company company)
	{
		try
		{
			// VT205-17: эхо TrackBuildConfirmed уходит всем пирам; клиентский WorldSeq
			// (в т.ч. из вложенного RemovalFlow-payload'а) не должен туда попасть.
			// Живой хост обнуляет его, EndOpBuffer проставит назначенный appliedWorldSeq.
			if (IsLiveHost && !ModEntry.ReplayingJournal && msg != null)
			{
				MpOpContext.ClearClientWorldSeq(msg);
			}
			if (!RegisterTrackOp(msg.OperationId))
			{
				// повтор уже применённой операции или номер не отправителя — причина в журнале хоста
				MpLog.Info($"TrackSync: operation {msg.OperationId} skipped (duplicate or not issued by the sender)");
				return;
			}
			if (company == null && msg.CompanyId != 0)
			{
				MpOpContext.DeferApply($"company {msg.CompanyId} unknown yet");
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			// без CompanyRegistry.IsSeparate: RemovalAllowed/BridgePiersAllowed внутри зовут
			// OwnershipPolicy.CanModify, а тот сначала проверяет PersonalAuthorshipOnly —
			// гард отключал личный режим авторства для путей в coop. При выключенном
			// PersonalAuthorshipOnly поведение не меняется: CanModify для coop true.
			// Каждый отказ ниже — ДО мутаций: отклонённая операция не должна числиться
			// применённой (конвенция DemolitionSync.ForgetAppliedOp) — повторная доставка
			// того же id не должна молча съедаться дедупом
			if (IsLiveHost && msg.RemovedSegments != null && !RemovalAllowed(msg, company))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			if (IsLiveHost && msg.Bridges != null && !BridgePiersAllowed(msg, company))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			// Выравнивание в составе постройки пути — тот же терраформ, что и отдельный
			// интент: без хостовых проверок гость с правом Tracks (но без Terrain)
			// терраформил через TrackBuildConfirmed произвольные клетки карты
			if (IsLiveHost && !FlattenTargetsAllowed(msg))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			if (IsLiveHost && DepositClaims.Active)
			{
				// полный футпринт каждого куска операции (сегменты И мосты), а не только
				// анкор-клетки сегментов: кусок с анкором вне зоны, но краем футпринта
				// внутри, и мост над зоной раньше проходили гейт
				var depositCells = FootprintCellsOf(msg);
				string depositReason = DepositRules.CheckTrackCells(msg.TrackKind, depositCells);
				if (depositReason != null)
				{
					MpLog.Info($"DEPOSIT-RULE-DENIED: track in deposit zone ({depositCells.Count} cells)");
					MpOpContext.Reject(depositReason);
					ForgetAppliedTrackOp(msg.OperationId);
					return;
				}
			}
			if (IsLiveHost && CompanyRegions.IsSeparateActive && !RegionLicensed(msg))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			// Куски, которые новые сегменты клиента накрывают, но которых нет в его списке
			// сноса (клиент перекладывает по своему, отставшему миру; старые куски у него
			// уходят отдельными Demolish). Раньше они оставались и рельсы лежали друг на друге.
			// Отказ здесь ломал обычную перекладку (десятки track_occupied в логе), поэтому
			// хост заменяет их: новый кусок — истина, как при перестройке в самой игре.
			List<Building> stackedPieces = null;
			if (IsLiveHost)
			{
				stackedPieces = CollectStackedTracks(msg);
				if (stackedPieces.Count > 0)
				{
					var stackedActor = company != null ? CompanyRegistry.ByGameId(company.Id) : CompanyRegistry.MainRecord;
					var stackedReport = OperationImpact.ValidateRemoval(stackedPieces, stackedActor);
					if (stackedReport.IsForbidden)
					{
						MpLog.Info($"TRACK-REPLACE-DENIED: {string.Join("; ", stackedReport.ForbiddenReasons.ToArray())}");
						MpOpContext.Reject(OperationImpact.RejectCodeOf(stackedReport));
						ForgetAppliedTrackOp(msg.OperationId);
						return;
					}
					// Кусок с родителем (выезд депо, элемент моста) заменить нельзя: RemoveSegments
					// такие молча пропускает (skipping parented piece), а Place/Build игры занятость
					// клетки не проверяют — новый кусок лёг бы ПОВЕРХ при «успешной» операции и
					// TRACK-REPLACE-логе, обещающем замену. Отказ до мутаций, как и IsForbidden
					// выше: клиент получит отказ и перезапросит снимок (увидит стоящий депо/мост).
					// Причина — тот же бакет «занято», что у RejectCodeOf для не-чужих кусков.
					var parentedPiece = stackedPieces.Find(piece => piece.Parent != null);
					if (parentedPiece != null)
					{
						MpLog.Info(
							$"TRACK-REPLACE-DENIED: parented piece (depot/bridge child) asset={parentedPiece.AssetId} @ {parentedPiece.Position} "
								+ "cannot be replaced");
						MpOpContext.Reject("track_occupied");
						ForgetAppliedTrackOp(msg.OperationId);
						return;
					}
				}
			}
			// куски, которые операция ставит в мир: считают ворота связей, читает применение связей
			List<BuildingRefDto> newPieces = null;
			if (IsLiveHost && msg.ParentLinks != null && !ParentLinksAllowed(msg, company, out newPieces))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			// стоящие куски, не совпавшие с DTO TrackSegments, BuildSegments пересоберёт
			// (снесёт и построит заново). Это такие же цели сноса, как RemovedSegments:
			// до мутаций проверяем владение/занятость/родителя, иначе гость с Tracks
			// сносил чужой или встроенный кусок, подсунув другой DTO по тому же ref.
			if (IsLiveHost && !MismatchedSegmentsAllowed(msg, company))
			{
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			double removedCost = RemovedSegmentsCost(msg.RemovedSegments, company);
			// Цена flatten — по исходным высотам ДО применения: после ApplyFlattenOnly
			// клетка уже стоит на целевой высоте и GetFlattenPrice(x, target, target)
			// возвращает ~0 — терраформ вместе с путём был бы бесплатным.
			// removedCost считается по той же базе (до мутаций) — как и клиентский тул.
			double flattenCost = FlattenCost(msg.FlattenTargets);
			// прегейт по заявленной клиентом цене (точная считается пост-фактум по
			// факту постройки): раньше хост списывал без проверки и баланс уходил
			// в минус. Только хост-сторона — клиентское применение
			// чужих денег не проверяет.
			// заявка 0/отрицательная больше не обходит гейт: берём
			// максимум из заявки и хост-оценки компонент, известных ДО мутаций; точная
			// цена перепроверяется после сборки (пост-гейт ниже).
			double gatePrice = msg.BuildPrice;
			if (gatePrice < flattenCost + removedCost)
			{
				gatePrice = flattenCost + removedCost;
			}
			// живому хосту: краш-реплей доверяет журналу (оплаченное после сейва не
			// отбрасывается по балансу сейва)
			if (IsLiveHost && company != null && gatePrice > 0.0 && !company.HasEnoughMoney(gatePrice * 0.9))
			{
				MpLog.Info($"TRACK-DENIED: price {gatePrice:F0} unaffordable for '{company.Name}'");
				MpOpContext.Reject("not_enough_money");
				ForgetAppliedTrackOp(msg.OperationId);
				return;
			}
			RemoveSegments(msg.RemovedSegments);
			if (stackedPieces != null && stackedPieces.Count > 0)
			{
				MpLog.Info($"TRACK-REPLACE: {stackedPieces.Count} standing piece(s) outside the removal list replaced by the new segments");
				RemoveSegments(SegmentDtosOf(stackedPieces));
			}
			if (!BuildCapture.ApplyFlattenOnly(msg.FlattenTargets))
			{
				// журнал уже покрыт инверсиями целиком (NoteRemovedTrack каждого снесённого
				// куска, NoteTerrain каждой клетки до выравнивания): NotePartialApply ниже
				// завершается чистым откатом в CompleteHostOperation — рельеф вернётся,
				// снесённое отстроится по полному снимку. Метка NoteResearchOrRegion здесь
				// запрещала откат и превращала этот путь в тайнт всей сессии. Ручной
				// возврат — только вне журнала (клиентский echo, локальные перестройки):
				// там отката не существует вовсе
				if (!MutationJournal.Usable)
				{
					RestoreRemovedSegmentsAfterFailedFlatten(msg, company);
				}
				MpOpContext.NotePartialApply("terrain_flatten_incomplete");
				return;
			}
			double totalPrice = BuildSegments(msg.TrackSegments, msg.TrackKind, company, replacements: IsRebuilderReport(msg));
			totalPrice += BuildBridges(msg.Bridges, msg.TrackKind, company);
			totalPrice += flattenCost;
			totalPrice += removedCost;
			if (IsLiveHost && company != null && totalPrice > 0.0 && !company.HasEnoughMoney(totalPrice))
			{
				// точная цена не по карману: в кредит не строим —
				// частичное применение, откат журналом (NoteBuiltTrack есть у каждого
				// построенного куска, деньги ещё не списаны)
				MpLog.Error($"TRACK-DENIED post-build: real price {totalPrice:F0} unaffordable for '{company.Name}' — откат");
				MpOpContext.NotePartialApply("not_enough_money");
				return;
			}
			ChargeHost(company, totalPrice);
			ApplyParentLinks(msg, newPieces);
			MpLog.Info(
				$"Track apply: {msg.TrackKind} built={msg.TrackSegments?.Length ?? 0} removed={msg.RemovedSegments?.Length ?? 0} "
					+ $"bridges={msg.Bridges?.Length ?? 0}");
			// VerifyApplied ДО починки депо: клиентская достройка отсутствующих кусков может
			// поставить тот самый сегмент у выезда — починка после неё перепривяжет spawn к
			// нему по ref, а не к случайному заменителю или ложной записи в _repairFailLogged.
			// На живом хосте VerifyApplied пуст (IsLiveHost) — порядок для хоста не меняется.
			VerifyApplied(msg, company);
			RepairDepotJunctions();
			AuditJoints(msg, IsLiveHost ? "host" : "client");
			// ReplayingJournal: та же мина, что нашли в для электрификации — хвост
			// (летопись+бродкаст) не должен исполняться повторно при краш-реплее операции.
			// PartialApply: RemoveSegments/BuildSegments могли уже пометить частичный сбой
			// (segment_remove_failed/segment_build_failed/connector_*) ДО этой точки — запись
			// «полностью применено» была бы неверной
			if (IsLiveHost && !ModEntry.ReplayingJournal)
			{
				PublishHostTrackApply(msg);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackSync.Apply failed: {ex}");
			// RemoveSegments/BuildSegments/ChargeHost могли уже исполниться к моменту
			// исключения: чистый Reject оставил бы хост с построенным и списанным при
			// откатившемся клиенте. Как в RouteEditSync — честный PartialApply:
			// клиенту уходит ack об ошибке, журнал откатит что сможет
			MpOpContext.NotePartialApply($"track_apply_error: {ex.Message}");
		}
	}

	// Замены, которые после сноса поставил перестройщик игры (TrackBuildSync.ReportRebuild), а не
	// инструмент: у инструмента есть цена, у перекладки — ещё и список снесённого
	private static bool IsRebuilderReport(NetMessage msg)
	{
		return msg.BuildPrice == 0.0 && (msg.RemovedSegments == null || msg.RemovedSegments.Length == 0);
	}

	// Путь клиента строится поверх чужого куска, которого нет в его списке сноса: клиент
	// считал перестройку по СВОЕМУ миру (неполно восстановленному или отставшему), а у
	// хоста в той же клетке стоит другой кусок того же вида. Без этой проверки хост
	// молча ставил новый кусок сверху — рельсы друг на друге, как в обычной игре стоять
	// не могут. Отказ до любых мутаций: клиент получит отказ и перезапросит снимок.
	private static List<Building> CollectStackedTracks(NetMessage msg)
	{
		var result = new List<Building>();
		try
		{
			if (msg.TrackSegments == null || msg.TrackSegments.Length == 0)
			{
				return result;
			}
			// оба резолва — по одному батчу FindByRefs: одиночный FindByRef на каждый
			// сегмент делал GetAll() — полную копию списка зданий мира, на большой
			// перекладке N+M копий одним кадром (GC-спайк в момент постройки)
			var removedFound = msg.RemovedSegments != null
				? BuildCapture.FindByRefs(RefsOfSegments(msg.RemovedSegments))
				: null;
			var removed = new HashSet<Building>();
			if (removedFound != null)
			{
				for (int i = 0; i < removedFound.Length; i++)
				{
					if (removedFound[i] != null)
					{
						removed.Add(removedFound[i]);
					}
				}
			}
			var seen = new HashSet<Building>();
			// индексы found параллельны TrackSegments (null-элемент — дыра = null)
			var standingFound = BuildCapture.FindByRefs(RefsOfSegments(msg.TrackSegments));
			for (int s = 0; s < msg.TrackSegments.Length; s++)
			{
				var segment = msg.TrackSegments[s];
				if (segment == null)
				{
					continue;
				}
				var standing = standingFound[s];
				foreach (var stacked in FindStackedUnderSegment(msg.TrackKind, segment, removed, standing))
				{
					if (seen.Add(stacked))
					{
						result.Add(stacked);
					}
				}
			}
		}
		catch (Exception swallowed)
		{
			// сбой самой проверки не должен запирать стройку: применяем как раньше
			MpLog.Swallowed("TrackSync.CollectStackedTracks", swallowed);
		}
		return result;
	}

	private static TrackSegmentDto[] SegmentDtosOf(List<Building> buildings)
	{
		var dtos = new TrackSegmentDto[buildings.Count];
		for (int i = 0; i < buildings.Count; i++)
		{
			var position = buildings[i].Position;
			dtos[i] = new TrackSegmentDto
			{
				AssetId = buildings[i].AssetId,
				X = position.X,
				Y = position.Y,
				Z = position.Z,
				Rotation = (int)buildings[i].Rotation
			};
		}
		return dtos;
	}

	// Куски того же вида под всем габаритом сегмента, а не только под опорной клеткой:
	// многоцелльный сегмент, накрытый краем чужого куска вне анкора, ложился поверх него.
	// Клетки — те же, что у проверки лицензий (AddPieceFootprintCells). Кусок больше
	// клетки попадает под несколько из них: каждый берётся один раз
	private static List<Building> FindStackedUnderSegment(TrackKind kind, TrackSegmentDto segment, HashSet<Building> removed,
		Building standing)
	{
		var seen = new HashSet<Building>();
		var stacked = new List<Building>();
		var cells = new List<Xyz>();
		AddPieceFootprintCells(cells, kind, segment.TrackType, -1, isTunnel: false, segment.AssetId,
			segment.X, segment.Y, segment.Z, segment.Rotation);
		for (int i = 0; i < cells.Count; i++)
		{
			foreach (var piece in FindStackedTracks(cells[i], kind, segment.TrackType, removed, standing))
			{
				if (seen.Add(piece))
				{
					stacked.Add(piece);
				}
			}
		}
		return stacked;
	}

	// Куски того же вида, уже стоящие в клетке сегмента (кроме сносимых и самого «стоящего»).
	private static List<Building> FindStackedTracks(Xyz position, TrackKind kind, int trackType, HashSet<Building> removed,
		Building standing)
	{
		var stacked = new List<Building>();
		object atCell = Manager<WorldManager>.Current.GetBuildings(position);
		if (atCell == null)
		{
			return stacked;
		}
		if (atCell is Building single)
		{
			if (IsTrackConflict(single, kind, trackType, removed, standing))
			{
				stacked.Add(single);
			}
		}
		else if (atCell is List<Building> list)
		{
			for (int i = 0; i < list.Count; i++)
			{
				if (IsTrackConflict(list[i], kind, trackType, removed, standing))
				{
					stacked.Add(list[i]);
				}
			}
		}
		return stacked;
	}

	private static BuildingRefDto RefOfSegment(TrackSegmentDto segment)
	{
		return new BuildingRefDto
		{
			AssetId = segment.AssetId,
			X = segment.X,
			Y = segment.Y,
			Z = segment.Z,
			Rotation = segment.Rotation
		};
	}

	// Конфликтен любой построенный кусок того же вида, зарегистрированный в клетке
	// сегмента. Словарь мира содержит здание в КАЖДОЙ клетке его футпринта
	// [Position, Position+Size) (Building.TakeXyzPositions + AddToBuildingList), поэтому
	// мультицелльный кусок с ДРУГИМ анкором (рельсовые развязки до 6×6), накрывающий
	// клетку нового сегмента краем, — такой же конфликт. Равенство анкоров (было здесь)
	// такие куски пропускало: новый сегмент ложился поверх чужого края — «рельсы друг
	// на друге». Ре-проверки анкора по словарю не делает и сама игра при укладке
	// (BuildingHelper.GetBuilding<T>, TrackBuilderTool.CanBuild).
	private static bool IsTrackConflict(Building candidate, TrackKind kind, int trackType, HashSet<Building> removed,
		Building standing)
	{
		if (candidate == null || !candidate.IsBuilt || candidate == standing || removed.Contains(candidate))
		{
			return false;
		}
		switch (kind)
		{
			case TrackKind.Road:
				return candidate is Road;
			case TrackKind.Rail:
				// пересечение рельсов — не наложение: игра разрешает одним типам рельсов
				// строиться поверх таких же (развязки и переезды)
				return candidate is Rail rail && !(CanOverlap((RailType)trackType) && CanOverlap(rail.Type));
			case TrackKind.Conveyor:
				return candidate is Conveyor;
			case TrackKind.Pipe:
				return candidate is Pipe;
			default:
				return false;
		}
	}

	// Рельсы, которые игра разрешает строить поверх таких же (RailBuilderTool.CanOverlap).
	// trackType нового куска приходит из сети: незнакомое значение пересечением не считается
	private static bool CanOverlap(RailType type)
	{
		return type == RailType.Straight || type == RailType.StraightCap || type == RailType.Diagonal
			|| type == RailType.DiagonalCap || type == RailType.TurnRight || type == RailType.TurnLeft;
	}

	// false = операция с таким id уже применялась (тихий пропуск) либо номер выдан не
	// отправителем (отказ уже назван). Id 0 (без дедупа) проходит всегда.
	private static bool RegisterTrackOp(long operationId)
	{
		if (operationId == 0)
		{
			return true;
		}
		// Номер клиент собирает как «игрок << 40 | счётчик», и по нему идёт дедупликация.
		// Живому хосту номер обязан принадлежать отправителю: иначе гость заранее
		// регистрировал номера будущих операций соседа, и хост пропускал их как уже
		// применённые — с ack Ok и записью в журнал
		if (IsLiveHost && operationId >> 40 != MpOpContext.ActorPlayerId)
		{
			MpLog.Info($"TRACK-DENIED: operation id {operationId} is not issued by the sender (player {MpOpContext.ActorPlayerId})");
			MpOpContext.Reject("apply_error: operation id of another player");
			return false;
		}
		if (!_appliedTrackOps.Add(operationId))
		{
			return false;
		}
		// ТОЧЕЧНАЯ ЭВИКЦИЯ вместо Clear(): полный
		// сброс на 1001-й операции открывал окно повторного применения «всей
		// последней тысячи разом» — двойной Remove/Build/flatten. В DemolitionSync
		// аналогичное давно решено очередью с эвикцией старейших
		_appliedTrackOpsOrder.Enqueue(operationId);
		while (_appliedTrackOps.Count > MaxTrackedTrackOps && _appliedTrackOpsOrder.Count > 0)
		{
			_appliedTrackOps.Remove(_appliedTrackOpsOrder.Dequeue());
		}
		return true;
	}

	// Отложенная операция не должна числиться применённой: id вернётся пампом, и Remove
	// без вычистки очереди оставил бы протухшую копию — при повторной регистрации id
	// вставился бы в очередь дважды, и старая копия выжгла бы свежую из set раньше
	// времени (в DemolitionSync.ForgetAppliedOp та же перевалка очереди).
	private static void ForgetAppliedTrackOp(long operationId)
	{
		if (!_appliedTrackOps.Remove(operationId))
		{
			return;
		}
		int count = _appliedTrackOpsOrder.Count;
		for (int i = 0; i < count; i++)
		{
			long queuedOp = _appliedTrackOpsOrder.Dequeue();
			if (queuedOp != operationId)
			{
				_appliedTrackOpsOrder.Enqueue(queuedOp);
			}
		}
	}

	// Раздельные компании: сносимые при перестройке сегменты не должны быть чужими или занятыми.
	private static bool RemovalAllowed(NetMessage msg, Company company)
	{
		// батч-резолв вместо FindByRef на каждый сегмент (полная копия списка
		// зданий мира на вызов): индексы found параллельны RemovedSegments
		var found = BuildCapture.FindByRefs(RefsOfSegments(msg.RemovedSegments));
		// каждая постройка — один раз: повтор в списке не удваивает ни проверки, ни возврат
		var removedBuildings = new List<Building>();
		var seen = new HashSet<Building>();
		for (int i = 0; i < found.Length; i++)
		{
			// null — дыра null-элемента (Newtonsoft допускает) или куска, которого
			// нет в мире: раньше null-элемент ронял проверку NRE — вся операция
			// падала внутренней ошибкой вместо осмысленного отказа
			if (found[i] != null && seen.Add(found[i]))
			{
				removedBuildings.Add(found[i]);
			}
		}
		if (removedBuildings.Count == 0)
		{
			return true;
		}
		var actorRecord = company != null ? CompanyRegistry.ByGameId(company.Id) : CompanyRegistry.MainRecord;
		// Кусок с родителем (выезд депо, элемент моста) снос при перестройке не снимает:
		// он молча пропускался, а возврат за него начислялся, и новый кусок ложился поверх.
		// Такого куска в списке сноса быть не может — отказ до мутаций
		for (int i = 0; i < removedBuildings.Count; i++)
		{
			if (removedBuildings[i].Parent != null)
			{
				MpLog.Info(
					$"REBUILD-DENIED: parented piece in the removal list asset={removedBuildings[i].AssetId} @ {removedBuildings[i].Position}");
				MpOpContext.Reject("track_occupied");
				return false;
			}
		}
		var report = OperationImpact.ValidateRemoval(removedBuildings, actorRecord);
		if (report.IsForbidden)
		{
			MpLog.Info($"REBUILD-DENIED: {string.Join("; ", report.ForbiddenReasons.ToArray())}");
			MpOpContext.Reject(OperationImpact.RejectCodeOf(report));
			return false;
		}
		if (report.HasConsequences)
		{
			MpLog.Info($"REBUILD-IMPACT: {report.Describe()}");
		}
		return true;
	}

	// Стоящие куски по ref'ам msg.TrackSegments, которые SegmentMatches не признаёт
	// совпавшими (и потому BuildSegmentsInner снесёт их через RemoveMismatchedSegment):
	// тот же набор проверок, что у RemovalAllowed — Parent запрещён, владение/занятость
	// через OperationImpact.ValidateRemoval. Вызывается до любых мутаций операции.
	// false = операция отклонена (MpOpContext.Reject уже выставлен).
	private static bool MismatchedSegmentsAllowed(NetMessage msg, Company company)
	{
		if (msg.TrackSegments == null || msg.TrackSegments.Length == 0)
		{
			return true;
		}
		var found = BuildCapture.FindByRefs(RefsOfSegments(msg.TrackSegments));
		var mismatched = new List<Building>();
		var seen = new HashSet<Building>();
		for (int i = 0; i < found.Length; i++)
		{
			var standing = found[i];
			var segment = msg.TrackSegments[i];
			if (standing == null || segment == null || SegmentMatches(standing, segment))
			{
				continue;
			}
			// FindByRefs, как и FindByRef, может вернуть один кусок на две одинаковые ссылки
			if (seen.Add(standing))
			{
				mismatched.Add(standing);
			}
		}
		if (mismatched.Count == 0)
		{
			return true;
		}
		// Кусок с родителем (выезд депо, элемент моста) не заменяется: Remove его
		// молча пропускает, а новый лёг бы поверх. Тот же отказ, что в RemovalAllowed.
		for (int i = 0; i < mismatched.Count; i++)
		{
			if (mismatched[i].Parent != null)
			{
				MpLog.Info(
					$"REBUILD-DENIED: parented mismatch piece asset={mismatched[i].AssetId} @ {mismatched[i].Position} cannot be replaced");
				MpOpContext.Reject("track_occupied");
				return false;
			}
		}
		var actorRecord = company != null ? CompanyRegistry.ByGameId(company.Id) : CompanyRegistry.MainRecord;
		var report = OperationImpact.ValidateRemoval(mismatched, actorRecord);
		if (report.IsForbidden)
		{
			MpLog.Info($"REBUILD-DENIED: mismatch piece(s): {string.Join("; ", report.ForbiddenReasons.ToArray())}");
			MpOpContext.Reject(OperationImpact.RejectCodeOf(report));
			return false;
		}
		if (report.HasConsequences)
		{
			MpLog.Info($"REBUILD-IMPACT: mismatch piece(s): {report.Describe()}");
		}
		return true;
	}

	// Раздельные компании: опора моста (TrackBridgeType.Pier) не может встать на чужую постройку.
	private static bool BridgePiersAllowed(NetMessage msg, Company company)
	{
		var actor = company != null ? CompanyRegistry.ByGameId(company.Id) : CompanyRegistry.MainRecord;
		for (int bridgeIndex = 0; bridgeIndex < msg.Bridges.Length; bridgeIndex++)
		{
			var bridge = msg.Bridges[bridgeIndex];
			if (bridge != null
				&& !bridge.IsTunnel
				&& bridge.BridgeType == (int)TrackBridgeType.Pier
				&& OwnershipPolicy.ForeignBuildingCovers(bridge.X, bridge.Z, actor))
			{
				MpLog.Info($"OWNERSHIP-DENIED bridge pier @ {bridge.X},{bridge.Z} — foreign footprint");
				MpOpContext.Reject("bridge_foreign_support");
				return false;
			}
		}
		return true;
	}

	// Клетки полного футпринта всех кусков операции (сегменты и мосты/туннели) — общий
	// набор для deposit-гейта и лицензии региона: анкор-клетки сегментов пропускали
	// кусок, стоящий краем многоклеточного футпринта в зоне/нелицензированном регионе,
	// мосты не проверялись вовсе. Критерий тот же, что у клиентского тула
	// (DepositRules.FootprintOf каждого куска плана) и строительного пути зданий
	// (RemoteBuildFootprint, ValidateBuildSite).
	private static List<Xyz> FootprintCellsOf(NetMessage msg)
	{
		var cells = new List<Xyz>();
		if (msg.TrackSegments != null)
		{
			foreach (var segment in msg.TrackSegments)
			{
				if (segment != null)
				{
					AddPieceFootprintCells(cells, msg.TrackKind, segment.TrackType, -1, isTunnel: false, segment.AssetId,
						segment.X, segment.Y, segment.Z, segment.Rotation);
				}
			}
		}
		if (msg.Bridges != null)
		{
			foreach (var bridge in msg.Bridges)
			{
				if (bridge != null)
				{
					AddPieceFootprintCells(cells, msg.TrackKind, bridge.TrackType, bridge.BridgeType, bridge.IsTunnel, bridge.AssetId,
						bridge.X, bridge.Y, bridge.Z, bridge.Rotation);
				}
			}
		}
		return cells;
	}

	// Клетки [X, X+width) × [Z, Z+depth) одного куска после поворота — размер как у
	// строящегося здания (SharedData.SetType): сегмент и мостовой Body — таблицы
	// менеджеров, Pier и тоннель — (W,1), Span — реальная длина пролёта из SharedData
	// ассета. НЕ потолок MaxBridgeSpanBound и без dilate, как у TrackPieceFootBox:
	// там бокс шире реального безопасен (allowed-набор), здесь обратное направление —
	// расширенный бокс отвергал бы легальную стройку у самой зоны/границы региона.
	// Неизвестный ассет пролёта — потолок (fail-closed: кусок с кривым ассетом и не
	// построится); сбой расчёта размера — 1×1, клетка анкора: проверка не должна
	// запирать стройку.
	private static void AddPieceFootprintCells(List<Xyz> cells, TrackKind kind, int trackType, int bridgeType, bool isTunnel, int assetId,
		int x, int y, int z, int rotation)
	{
		int width;
		int depth;
		try
		{
			// ширина поперёк пути: дорога 3, рельс 2, конвейер/труба 1 (TrackBridgeSharedData наследников)
			int crossWidth = kind == TrackKind.Road ? 3 : (kind == TrackKind.Rail ? 2 : 1);
			if (isTunnel || bridgeType == (int)TrackBridgeType.Pier)
			{
				width = crossWidth;
				depth = 1;
			}
			else if (bridgeType == (int)TrackBridgeType.Span)
			{
				width = crossWidth;
				depth = MaxBridgeSpanBound;
				if (Manager<AssetLibrary>.Current.TryGet(assetId, out TrackBridge bridgeAsset) && bridgeAsset.SharedData != null)
				{
					depth = Math.Max(1, bridgeAsset.SharedData.SpanLength);
				}
			}
			else
			{
				Xyz size = GroundTrackSize(kind, trackType);
				width = Math.Max(1, size.X);
				depth = Math.Max(1, size.Z);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.AddPieceFootprintCells", swallowed);
			width = 1;
			depth = 1;
		}
		// Стороны меняют только буквальные 1 и 3: Xyz.Rotate — switch БЕЗ default и
		// вращает ровно BuildingRotation 1/2/3; прочие сырые значения поворота сегмента
		// (5, −1, …) проходят в Road/RailManager.GetAssetInternal (TrackManager.Take)
		// нетронутыми и НЕ вращают Size строящегося куска (валидация поворота, как
		// BridgeDtoProblem у мостов, для сегментов нигде нет). Своп по нечётности
		// разошёлся бы с реальным футпринтом на мусорных нечётных — окно мимо гейта.
		if (rotation == 1 || rotation == 3)
		{
			(width, depth) = (depth, width);
		}
		for (int cellX = x; cellX < x + width; cellX++)
		{
			for (int cellZ = z; cellZ < z + depth; cellZ++)
			{
				cells.Add(new Xyz(cellX, y, cellZ));
			}
		}
	}

	// Хост: клетки выравнивания (тройки x, целевая высота, z) в составе постройки пути.
	// Право Terrain здесь НЕ требуется: авто-выравнивание под путь — законная часть
	// стройки при праве Tracks (игровой инструмент выравнивает сам, захват пишет
	// WorldManager_FlattenHeight_Patch), жёсткий гейт ломал бы стройку гостям с
	// Tracks=вкл/Terrain=выкл. Вместо него клетки обязаны принадлежать геометрии
	// самой стройки — полные футпринты кусков операции (куски многосеточные:
	// дороги 3+ клеток, рельсы до 6×6) и футпринты УЖЕ СТОЯЩИХ кусков возле жеста
	// (инструмент выравнивает и совпадения AlreadyBuilt, которых нет в сообщении);
	// это же неявно ограничивает количество клеток размером самой стройки.
	// Лицензия региона, чужие постройки и зона месторождения — только по клеткам,
	// РЕАЛЬНО меняющим рельеф (цель != текущая высота): no-op записи под стоящими
	// путями — унаследованный рельеф, до правки они не проверялись и не должны
	// начинать отвергаться (мигрированные миры с путями в ставших запретными зонах).
	// FlattenHeight с хоста идёт напрямую, минуя FlattenHelper.Clamp игры (под
	// чужой постройкой игра сама не выравнивает) — меняющие высоту клетки проверяются.
	private static bool FlattenTargetsAllowed(NetMessage msg)
	{
		var targets = msg.FlattenTargets;
		if (targets == null || targets.Length < 3)
		{
			return true;
		}
		var cells = new List<Xyz>();
		for (int i = 0; i + 2 < targets.Length; i += 3)
		{
			cells.Add(new Xyz(targets[i], targets[i + 1], targets[i + 2]));
		}
		if (!BuildCapture.FlattenHeightsInRange(targets))
		{
			MpLog.Info($"TRACK-DENIED: flatten target height out of range ({targets.Length / 3} cells)");
			MpOpContext.Reject("terrain_height_out_of_range");
			return false;
		}
		if (!FlattenNearBuild(msg, cells))
		{
			return false;
		}
		// только клетки с реальным изменением рельефа (см. комментарий над методом);
		// HeightAt не бросает: сбой чтения даёт сентинел int.MinValue ≠ любой цели
		var changes = new List<Xyz>();
		for (int i = 0; i < cells.Count; i++)
		{
			if (cells[i].Y != WorldManagerHeightHelper.HeightAt(cells[i].X, cells[i].Z))
			{
				changes.Add(cells[i]);
			}
		}
		if (changes.Count == 0)
		{
			return true;
		}
		var actor = MpOpContext.ActorCompany();
		if (CompanyRegions.IsSeparateActive && !RegionLicensePolicy.AreaLicensed(changes, actor?.Guid))
		{
			MpLog.Info($"REGION-LICENSE-DENIED: track flatten without license ({changes.Count} cells)");
			MpOpContext.Reject("region_no_license");
			return false;
		}
		if (CompanyRegistry.IsSeparate)
		{
			for (int i = 0; i < changes.Count; i++)
			{
				if (OwnershipPolicy.ForeignBuildingCovers(changes[i].X, changes[i].Z, actor))
				{
					MpLog.Info($"OWNERSHIP-DENIED track flatten: cell under foreign footprint @ {changes[i].X},{changes[i].Z}");
					MpOpContext.Reject("terrain_foreign_support");
					return false;
				}
			}
		}
		if (DepositClaims.Active)
		{
			string depositReason = DepositRules.CheckTrackCells(msg.TrackKind, changes);
			if (depositReason != null)
			{
				MpLog.Info($"DEPOSIT-RULE-DENIED: flatten in deposit zone ({changes.Count} cells)");
				MpOpContext.Reject(depositReason);
				return false;
			}
		}
		return true;
	}

	// Бокс клеток на плоскости XZ (полуинтервалы), dilate — расширение во все стороны.
	private readonly struct FootBox
	{
		public readonly int MinX;
		public readonly int MinZ;
		public readonly int MaxX;
		public readonly int MaxZ;

		public FootBox(int x, int z, int width, int depth, int dilate)
		{
			MinX = x - dilate;
			MinZ = z - dilate;
			MaxX = x + width + dilate;
			MaxZ = z + depth + dilate;
		}
	}

	// Насколько стоящий кусок может отстоять от новой стройки, чтобы его футпринт
	// ещё попадал в захват выравнивания инструмента (эмпирика по реальным сессиям
	// из mp_logs: максимум расстояния клетка-выравнивания/якорь нового куска = 9).
	private const int StandingTrackSearchRange = 9;

	// Потолок длины мостового пролёта для бокса allowed-набора (реальная длина —
	// данные пака; бокс шире реального безопасен для ложных отказов).
	private const int MaxBridgeSpanBound = 16;

	// Каждая клетка выравнивания обязана лежать в футпринте куска этой же операции
	// или стоящего рядом пути. Футпринт куска = [Position, Position+RotatedSize):
	// BuildingHelper.GetTranslation центрирует смещения неотрицательно, mesh-позиции
	// рельсов (CalcExplicitPositions) лежат внутри бокса своего размера. Клетка
	// «за пределами стройки» = подделка (или рассинхрон версий) — весь отказ, тихо
	// выкинуть клетки нельзя: клиент уже применил их оптимистично и получил бы
	// рассинхрон рельефа.
	private static bool FlattenNearBuild(NetMessage msg, List<Xyz> cells)
	{
		var newBoxes = new List<FootBox>();
		if (msg.TrackSegments != null)
		{
			foreach (var segment in msg.TrackSegments)
			{
				if (segment != null)
				{
					TrackPieceFootBox(msg.TrackKind, segment.TrackType, -1, segment.X, segment.Z, segment.Rotation, out var box);
					newBoxes.Add(box);
				}
			}
		}
		if (msg.Bridges != null)
		{
			foreach (var bridge in msg.Bridges)
			{
				if (bridge != null)
				{
					TrackPieceFootBox(msg.TrackKind, bridge.TrackType, bridge.BridgeType, bridge.X, bridge.Z, bridge.Rotation, out var box);
					newBoxes.Add(box);
				}
			}
		}
		// Уже стоящие пути возле стройки: инструмент выравнивает и футпринты
		// совпадений AlreadyBuilt (TrackBuilderTool выравнивает всё до дедупа),
		// а их DTO в сообщении нет — ищем в мире хоста. Только рядом с НОВЫМИ
		// боксами (не транзитивно), иначе в allowed уехала бы вся сеть путей.
		var allowed = new List<FootBox>(newBoxes);
		if (newBoxes.Count > 0)
		{
			try
			{
				var buildings = LazyManager<BuildingManager>.Current.GetAll();
				for (int i = 0; i < buildings.Count; i++)
				{
					if (buildings[i] is not Track standing || !standing.IsBuilt)
					{
						continue;
					}
					var candidate = new FootBox(
						standing.Position.X, standing.Position.Z,
						Math.Max(1, standing.Size.X), Math.Max(1, standing.Size.Z), 1);
					for (int j = 0; j < newBoxes.Count; j++)
					{
						if (BoxGap(candidate, newBoxes[j]) <= StandingTrackSearchRange)
						{
							allowed.Add(candidate);
							break;
						}
					}
				}
			}
			catch (Exception swallowed)
			{
				// мир недоступен — гейт работает по футпринтам самой операции
				MpLog.Swallowed("TrackSync.FlattenNearBuild: standing tracks", swallowed);
			}
		}
		for (int i = 0; i < cells.Count; i++)
		{
			bool inside = false;
			for (int j = 0; j < allowed.Count; j++)
			{
				if (cells[i].X >= allowed[j].MinX && cells[i].X < allowed[j].MaxX
					&& cells[i].Z >= allowed[j].MinZ && cells[i].Z < allowed[j].MaxZ)
				{
					inside = true;
					break;
				}
			}
			if (!inside)
			{
				MpLog.Info($"TRACK-DENIED: flatten cell {cells[i].X},{cells[i].Z} outside build footprint — hostile or stale client?");
				MpOpContext.Reject($"apply_error: flatten cell {cells[i].X},{cells[i].Z} outside build footprint");
				return false;
			}
		}
		return true;
	}

	// Чебышев-зазор между боксами (0 — касаются или пересекаются).
	private static int BoxGap(in FootBox a, in FootBox b)
	{
		int dx = Math.Max(Math.Max(b.MinX - a.MaxX, a.MinX - b.MaxX), 0);
		int dz = Math.Max(Math.Max(b.MinZ - a.MaxZ, a.MinZ - b.MaxZ), 0);
		return Math.Max(dx, dz);
	}

	// Размер наземного куска (сегмент/мостовой Body) из таблиц менеджеров; сбой или
	// неизвестный тип — 1×1: постройка дальше всё равно упадёт в TryPlaceTrack,
	// гейт это не запирает.
	private static Xyz GroundTrackSize(TrackKind kind, int trackType)
	{
		try
		{
			switch (kind)
			{
				case TrackKind.Road:
					return LazyManager<RoadManager>.Current.GetSize((RoadType)trackType);
				case TrackKind.Rail:
					return LazyManager<RailManager>.Current.GetSize((RailType)trackType);
				case TrackKind.Conveyor:
					return LazyManager<ConveyorManager>.Current.GetSize((ConveyorType)trackType);
				case TrackKind.Pipe:
					return LazyManager<PipeManager>.Current.GetSize((PipeType)trackType);
				default:
					return new Xyz(1, 1, 1);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.GroundTrackSize", swallowed);
			return new Xyz(1, 1, 1);
		}
	}

	// Бокс футпринта куска по виду пути, типу, повороту (и типу мостового куска).
	// Размеры — из таблиц менеджеров игры (RailManager/RoadManager/…); повороты
	// 90/270 меняют ширину и глубину местами. Мостовые куски (TrackBridgeType):
	// Body — размер наземного типа, Pier — (W,1), Span — (W, длина пролёта);
	// длина пролёта — данные пака, на гейте берём щедрый потолок: бокс шире
	// реального не даёт ложных отказов, окно атаки остаётся у самой стройки.
	private static void TrackPieceFootBox(TrackKind kind, int trackType, int bridgeType, int x, int z, int rotation,
		out FootBox box)
	{
		int width;
		int depth;
		if (bridgeType == (int)TrackBridgeType.Span)
		{
			// дорога 3, рельс 2, конвейер/труба 1 (TrackBridgeSharedData наследников)
			width = kind == TrackKind.Road ? 3 : (kind == TrackKind.Rail ? 2 : 1);
			depth = MaxBridgeSpanBound;
		}
		else if (bridgeType == (int)TrackBridgeType.Pier)
		{
			width = kind == TrackKind.Road ? 3 : (kind == TrackKind.Rail ? 2 : 1);
			depth = 1;
		}
		else
		{
			Xyz size = GroundTrackSize(kind, trackType);
			width = Math.Max(1, size.X);
			depth = Math.Max(1, size.Z);
		}
		if ((rotation & 1) == 1)
		{
			(width, depth) = (depth, width);
		}
		box = new FootBox(x, z, width, depth, 1);
	}

	// Раздельные компании: лицензия региона на постройку — по полному футпринту
	// каждого куска (тот же набор клеток, что у deposit-гейта), а не только по
	// анкор-клеткам: кусок анкором в лицензированном регионе и краем футпринта в
	// нелицензированном раньше проходил гейт. Строительный путь зданий проверяет
	// так же — RemoteBuildFootprint + ValidateBuildSite.
	private static bool RegionLicensed(NetMessage msg)
	{
		var licensedCells = FootprintCellsOf(msg);
		string actorGuid = MpOpContext.ActorCompany()?.Guid;
		if (!RegionLicensePolicy.AreaLicensed(licensedCells, actorGuid))
		{
			MpLog.Info($"REGION-LICENSE-DENIED: track build without license ({licensedCells.Count} cells)");
			MpOpContext.Reject("region_no_license");
			return false;
		}
		return true;
	}

	// Старые сегменты уже снесены к этому моменту. Возврат — только для контекстов БЕЗ
	// журнала мутаций (клиентский echo, локальные перестройки): отката там не существует,
	// без восстановления мир оставался без пути. Внутри хост-операции не зовётся —
	// Rollback отстраивает снесённое сам, по полному снимку и с исходной компанией.
	// Best-effort, бесплатно.
	private static void RestoreRemovedSegmentsAfterFailedFlatten(NetMessage msg, Company company)
	{
		if (msg.RemovedSegments == null || msg.RemovedSegments.Length == 0)
		{
			return;
		}
		try
		{
			BuildSegments(msg.RemovedSegments, msg.TrackKind, company, charge: false);
			MpLog.Info($"TRACK flatten failed — removed segments restored ({msg.RemovedSegments.Length})");
		}
		catch (Exception exRestore)
		{
			MpLog.Error($"TRACK flatten failed AND restore failed: {exRestore.Message}");
		}
	}

	// Хост, после применения: летопись, авторство сегментов, рассылка события и самой постройки.
	private static void PublishHostTrackApply(NetMessage msg)
	{
		// клиентская постройка идёт сюда (TrackBuildConfirmed -> хост -> Apply), а не через
		// локальный хук TrackBuildSync.Finish — тот пишет летопись только при ЛОКАЛЬНОЙ
		// постройке хоста
		int builtCount = msg.TrackSegments?.Length ?? 0;
		int removedCount = msg.RemovedSegments?.Length ?? 0;
		var firstSegment = (msg.TrackSegments != null && msg.TrackSegments.Length > 0)
			? msg.TrackSegments[0]
			: ((msg.RemovedSegments != null && msg.RemovedSegments.Length > 0) ? msg.RemovedSegments[0] : null);
		// действие и количество — по фактическому результату, не по одной длине входного
		// массива: чистый снос сегментов (builtCount==0) раньше тоже фиксировался как Built
		var verb = builtCount > 0 ? Chronicle.Verb.Built : Chronicle.Verb.Removed;
		int count = builtCount > 0 ? builtCount : removedCount;
		Chronicle.RecordHost(verb, msg.TrackKind.ToString(), count, firstSegment?.X ?? int.MinValue, firstSegment?.Z ?? int.MinValue,
			msg.OperationId, MpOpContext.PartialApply);
		// авторство: кто построил — по стабильному PlayerGuid актора
		try
		{
			string authorGuid = AuthorOfCurrentOp();
			if (!string.IsNullOrEmpty(authorGuid) && msg.TrackSegments != null)
			{
				// батч-резолв вместо FindByRef на каждый сегмент (полная копия списка
				// зданий мира на вызов): индексы found параллельны TrackSegments
				var found = BuildCapture.FindByRefs(RefsOfSegments(msg.TrackSegments));
				for (int segIdx = 0; segIdx < msg.TrackSegments.Length; segIdx++)
				{
					var segment = msg.TrackSegments[segIdx];
					if (segment == null)
					{
						// null-элемент (Newtonsoft допускает) раньше ронял NRE общий try —
						// авторство всего хвоста сегментов после него тихо терялось
						continue;
					}
					AuthorshipRegistry.Record(found[segIdx], authorGuid);
				}
			}
		}
		catch (Exception exAuth)
		{
			MpLog.Dbg($"TrackSync.PublishHostTrackApply failed near AuthorOfCurrentOp: {exAuth.Message}");
		}
		try
		{
			long lastEventId = Chronicle.LastEventId;
			string json = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(json))
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = json
				}));
			}
		}
		catch (Exception exChronicle)
		{
			MpLog.Dbg($"TrackSync.PublishHostTrackApply failed near Chronicle.SnapshotJsonAfter: {exChronicle.Message}");
		}
		// эхо уходит и автору: по нему его запись в PendingCommands становится Applied
		// (при PeerCount > 1 один клиент не получал подтверждения и ловил «исход неизвестен»)
		if (ModEntry.Net.HasAudience())
		{
			ModEntry.Net.Broadcast(MpJson.Serialize(msg));
		}
	}

	// Сбой клетки (чтение высоты/цены) не выкидывает её цену молча — сбойная клетка
	// выравнивалась бы бесплатно и в прегейте, и в точном списании: честный apply_error,
	// как в RemovedSegmentsCost. Высота читается именно бросающим GetHeight, а не
	// не бросающим WorldManagerHeightHelper.HeightAt: его сентинел int.MinValue ушёл бы
	// в GetFlattenPrice, циклящий от текущей высоты клетки до цели (~2·10⁹ итераций —
	// то самое замораживание хоста, от которого TerrainSync отсекает y≈±2·10⁹ до цены).
	private static double FlattenCost(int[] flattenTargets)
	{
		if (flattenTargets == null || flattenTargets.Length < 3)
		{
			return 0.0;
		}
		double totalPrice = 0.0;
		for (int i = 0; i + 2 < flattenTargets.Length; i += 3)
		{
			try
			{
				int x = flattenTargets[i];
				int targetHeight = flattenTargets[i + 1];
				int z = flattenTargets[i + 2];
				int height = Manager<WorldManager>.Current.GetHeight(new Xz(x, z), false);
				totalPrice += ToolHelper.GetFlattenPrice(new Xyz(x, height, z), targetHeight);
			}
			catch (Exception ex)
			{
				MpOpContext.Fail("apply_error", "TrackSync.FlattenCost", ex);
			}
		}
		return totalPrice;
	}

	// Цена сносимых сегментов по той же базе, что клиентский тул (до мутаций) — компонент
	// прегейта и точного списания. Цена сноса в игре зависит от Company.Current (своё —
	// возврат, чужое — полная цена), а Current на хосте — компания ХОСТА: без scope в
	// separate-режиме снос гостем СВОИХ кусков при перестройке тарифицировался полной
	// ценой вместо возврата (переплата и ложные not_enough_money на легитимных
	// перекладках). Клиентский тул считает со своим Current (PriceCounter тула), хост
	// повторяет его через ScopedCompany — тот же приём, что HostPriceOfRemoteBuild.
	private static double RemovedSegmentsCost(TrackSegmentDto[] segments, Company actor)
	{
		if (segments == null || segments.Length == 0)
		{
			return 0.0;
		}
		// резолв одним батчем до scope: резолвер не читает Company.Current, а
		// одиночный FindByRef на каждый сегмент делал полную копию списка зданий
		// мира (GetAll). Сбой батча — тот же честный apply_error, что у цены ниже
		Building[] found;
		try
		{
			found = BuildCapture.FindByRefs(RefsOfSegments(segments));
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "TrackSync.RemovedSegmentsCost", ex);
			return 0.0;
		}
		double totalPrice = 0.0;
		// С 25.12 переезд (LevelCrossing) имеет отдельную надбавку к цене дороги;
		// RemoveHelper.AddCrossingRefund возвращает её той же формулой, что и игра.
		var crossingRefund = new PriceCounter();
		// возврат — по каждой постройке один раз: повтор ссылки в списке не удваивал бы его
		var seen = new HashSet<Building>();
		using (ScopedCompany.Push(actor))
		{
			for (int i = 0; i < found.Length; i++)
			{
				if (segments[i] == null)
				{
					// null-элемент (Newtonsoft допускает) раньше ловился как apply_error
					// и fail-ил операцию до мутаций — пропускаем, как соседние циклы
					continue;
				}
				try
				{
					if (found[i] != null && seen.Add(found[i]))
					{
						totalPrice += RemoveHelper.GetRemovePrice(found[i].Company, found[i].BuildTime, found[i].Price);
						if (found[i] is Track track)
						{
							LevelCrossings.AddCrossingRefund?.Invoke(crossingRefund, track);
						}
					}
				}
				catch (Exception ex)
				{
					MpOpContext.Fail("apply_error", "TrackSync.RemovedSegmentsCost", ex);
				}
			}
			totalPrice += crossingRefund.Value;
		}
		return totalPrice;
	}

	// Связь «ребёнок → родитель» игра ставит без проверок, а рассылка и краш-реплей
	// применяют сообщение как есть. Поэтому на хосте сообщение с недопустимой связью
	// отвергается целиком и до мутаций: дошедшее до журнала и до рассылки целиком
	// состоит из допустимых связей. Допустимы только связи инструмента путей:
	// ребёнок — сегмент или опора, поставленные этой операцией; родитель — тело, пролёт
	// или тоннель этой же операции либо здание, доступное актору и не путь. Роли
	// исключают цикл (опора и сегмент родителем быть не могут), а «поставленный этой
	// операцией» значит, что на месте ссылки до операции не было постройки: уже стоящий
	// кусок, вписанный в сообщение, не строится и ребёнком стать не может.
	// Иначе любое здание мира перепривязывалось чужим сообщением: снос каскадом,
	// а цикл родителей вешал Root. Прежние проверки шли по одной связи и уже после
	// мутаций: опора моста едет в Bridges, а не в TrackSegments, и её легитимная связь
	// отбрасывалась; хвост списка сверх числа сегментов не читался; отбраковка не
	// доходила ни до рассылки, ни до журнала
	private static bool ParentLinksAllowed(NetMessage msg, Company company, out List<BuildingRefDto> newPieces)
	{
		newPieces = PiecesBuiltByThisOperation(msg);
		var links = msg.ParentLinks;
		var newKeys = KeysOf(newPieces);
		var segmentKeys = KeysOf(SegmentRefsOf(msg.TrackSegments));
		var piers = BridgePieceMapOf(msg.Bridges);
		if (links.Length > newPieces.Count)
		{
			return ParentLinkDenied("more links than pieces of the build");
		}
		// родитель — существующее здание: все такие ссылки резолвятся одним батчем ниже
		var standingParents = new List<BuildingRefDto>();
		var standingIndexes = new List<int>();
		for (int i = 0; i < links.Length; i++)
		{
			var child = links[i]?.Child;
			var parent = links[i]?.Parent;
			if (child == null || parent == null || !IsNewChild(child, newKeys, segmentKeys, piers))
			{
				return ParentLinkDenied($"link {i}: child is not a segment or a pier put up by this build");
			}
			if (!IsNewBridgeParent(parent, newKeys, piers))
			{
				if (piers.ContainsKey(BuildRefKey.Of(parent)))
				{
					return ParentLinkDenied($"link {i}: a pier or a piece that was standing before cannot be a parent");
				}
				standingParents.Add(parent);
				standingIndexes.Add(i);
			}
		}
		Building[] foundParents = BuildCapture.FindByRefs(standingParents);
		var actorRecord = company != null ? CompanyRegistry.ByGameId(company.Id) : CompanyRegistry.MainRecord;
		for (int i = 0; i < foundParents.Length; i++)
		{
			var parent = foundParents[i];
			if (parent == null || parent is Track || !OwnershipPolicy.CanModify(actorRecord, parent))
			{
				return ParentLinkDenied($"link {standingIndexes[i]}: parent is not a building the actor can modify");
			}
		}
		return true;
	}

	private static bool ParentLinkDenied(string why)
	{
		MpLog.Info($"TRACK-PARENTLINK-DENIED: {why} — the whole build is rejected");
		MpOpContext.Reject($"apply_error: parent link {why}");
		return false;
	}

	// Куски, которые операция реально ставит в мир: на месте ссылки нет постройки —
	// или она стоит и клиент сносит её этой же операцией. На месте занятом стоящим
	// куском ничего не строится: такой кусок чужой, связывать его нельзя
	private static List<BuildingRefDto> PiecesBuiltByThisOperation(NetMessage msg)
	{
		var pieceRefs = PieceRefsOf(msg);
		Building[] standing = BuildCapture.FindByRefs(pieceRefs);
		var toRemove = new HashSet<Building>(BuildCapture.FindByRefs(SegmentRefsOf(msg.RemovedSegments)));
		var built = new List<BuildingRefDto>();
		for (int i = 0; i < pieceRefs.Count; i++)
		{
			if (pieceRefs[i] != null && (standing[i] == null || toRemove.Contains(standing[i])))
			{
				built.Add(pieceRefs[i]);
			}
		}
		return built;
	}

	// ссылки сегментов (пустой список вместо null)
	private static BuildingRefDto[] SegmentRefsOf(TrackSegmentDto[] segments)
	{
		return segments != null ? RefsOfSegments(segments) : new BuildingRefDto[0];
	}

	// все куски мостов и тоннелей операции по ключу ссылки (true — опора)
	private static SortedDictionary<BuildRefKey, bool> BridgePieceMapOf(BridgeSegmentDto[] bridges)
	{
		var map = new SortedDictionary<BuildRefKey, bool>();
		if (bridges == null)
		{
			return map;
		}
		var references = BridgeRefsOf(bridges);
		for (int i = 0; i < bridges.Length; i++)
		{
			var bridge = bridges[i];
			if (references[i] != null)
			{
				map[BuildRefKey.Of(references[i])] = !bridge.IsTunnel && (TrackBridgeType)bridge.BridgeType == TrackBridgeType.Pier;
			}
		}
		return map;
	}

	// ребёнок: новый кусок операции — сегмент или опора
	private static bool IsNewChild(BuildingRefDto child, SortedSet<BuildRefKey> newKeys, SortedSet<BuildRefKey> segmentKeys,
		SortedDictionary<BuildRefKey, bool> bridges)
	{
		var key = BuildRefKey.Of(child);
		return newKeys.Contains(key) && (segmentKeys.Contains(key) || (bridges.TryGetValue(key, out bool isPier) && isPier));
	}

	// родитель-кусок: новый кусок операции, не опора — тело, пролёт или тоннель
	private static bool IsNewBridgeParent(BuildingRefDto parent, SortedSet<BuildRefKey> newKeys, SortedDictionary<BuildRefKey, bool> bridges)
	{
		var key = BuildRefKey.Of(parent);
		return newKeys.Contains(key) && bridges.TryGetValue(key, out bool isPier) && !isPier;
	}

	// Ссылки всех кусков операции: сегменты и мосты/тоннели
	private static List<BuildingRefDto> PieceRefsOf(NetMessage msg)
	{
		var references = new List<BuildingRefDto>();
		references.AddRange(SegmentRefsOf(msg.TrackSegments));
		references.AddRange(BridgeRefsOf(msg.Bridges));
		return references;
	}

	// Ссылки мостов и тоннелей операции в том же виде, что ссылка постройки
	private static BuildingRefDto[] BridgeRefsOf(BridgeSegmentDto[] bridges)
	{
		if (bridges == null)
		{
			return new BuildingRefDto[0];
		}
		var references = new BuildingRefDto[bridges.Length];
		for (int i = 0; i < bridges.Length; i++)
		{
			var bridge = bridges[i];
			if (bridge != null)
			{
				references[i] = new BuildingRefDto
				{
					AssetId = bridge.AssetId,
					X = bridge.X,
					Y = bridge.Y,
					Z = bridge.Z,
					Rotation = bridge.Rotation
				};
			}
		}
		return references;
	}

	// Ключи ссылок (актив, клетка, высота): проверка связи ищет кусок за логарифм,
	// а не перебором всех кусков операции
	private static SortedSet<BuildRefKey> KeysOf(IList<BuildingRefDto> references)
	{
		var keys = new SortedSet<BuildRefKey>();
		for (int i = 0; i < references.Count; i++)
		{
			if (references[i] != null)
			{
				keys.Add(BuildRefKey.Of(references[i]));
			}
		}
		return keys;
	}

	// Ставит связи после стройки. Живому хосту хватает ворот: связь ставится, только
	// когда ребёнок разрешся в кусок, поставленный этой операцией. Клиент и краш-реплей
	// применяют сообщение как есть — до них доходят только сообщения, прошедшие ворота хоста
	private static void ApplyParentLinks(NetMessage msg, List<BuildingRefDto> newPieces)
	{
		var links = msg.ParentLinks;
		if (links == null || links.Length == 0)
		{
			return;
		}
		var count = links.Length;
		var children = new BuildingRefDto[count];
		var parents = new BuildingRefDto[count];
		for (int i = 0; i < count; i++)
		{
			children[i] = links[i]?.Child;
			parents[i] = links[i]?.Parent;
		}
		var foundChildren = BuildCapture.FindByRefs(children);
		var foundParents = BuildCapture.FindByRefs(parents);
		var builtPieces = IsLiveHost && newPieces != null ? new HashSet<Building>(BuildCapture.FindByRefs(newPieces)) : null;
		for (int i = 0; i < count; i++)
		{
			var child = foundChildren[i];
			if (child != null && foundParents[i] != null && (builtPieces == null || builtPieces.Contains(child)))
			{
				child.Parent = foundParents[i];
			}
		}
	}

	// Разворот путей куска (IsFlipped) — шаг между Place и Build: собственного catch
	// НЕТ — исключение уходит в per-segment catch BuildSegmentsInner, который возвращает
	// кусок в пул и помечает операцию частично применённой (segment_build_failed).
	// Локальный catch с одним логом оставлял кусок с разворотом от остатков пула
	// при «полностью применённой» операции.
	private static void ApplyFlipped(Building building, bool[] flipped)
	{
		var track = building as Track;
		if (track == null || flipped == null || flipped.Length == 0)
		{
			return;
		}
		int pathCount = Math.Min(flipped.Length, track.PathCount);
		for (int i = 0; i < pathCount; i++)
		{
			track.GetPath(i).IsFlipped = flipped[i];
		}
	}

	private static void ChargeHost(Company company, double price)
	{
		// HostApplySide (не Net.IsHost): краш-реплей идёт до BeginHosting и
		// обязан списывать деньги как хост
		// Отрицательный итог — операция вернула больше, чем стоила (укорачивание линии:
		// снос своих кусков дороже построенного): та же сумма идёт компании, как в
		// одиночной игре. Раньше такой итог отбрасывался — снос применялся, возврата не было
		if (company == null || double.IsNaN(price) || double.IsInfinity(price) || price == 0.0 || !ModEntry.HostApplySide)
		{
			return;
		}
		try
		{
			long eventId = ((long)ModEntry.NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq;
			// null-гард company уже отработал выше: здесь компания обязана быть
			string companyGuid = CompanyRegistry.ByGameId(company.Id)?.Guid;
			if (!EconomyRouter.Post(eventId, companyGuid, EconomyRouter.Category.Build, 0.0 - price, "track opseq"))
			{
				MpLog.Info($"LEDGER dup suppressed: track charge opseq={eventId}");
				return;
			}
			MutationJournal.NoteMoney(price, company.Id);
			company.AddMoney(0.0 - price, BudgetItem.Buildings, false);
			if (LiveTest.Active)
			{
				MpLog.Info(FormattableString.Invariant($"LIVETEST-TRACK-CHARGE host_price={price:F2} balance_after={company.Money:F2}"));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackSync charge failed: {ex.Message}");
		}
	}
}

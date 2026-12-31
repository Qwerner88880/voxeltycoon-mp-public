using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;

namespace VoxelTycoonMP;

/// <summary>Чем кончился откат. Partial — мир цел, но часть содержимого построек не вернулась.</summary>
internal enum RollbackOutcome
{
	Failed,
	Partial,
	Full
}

// Журнал изменений мира внутри одной операции хоста: если операция падает на середине, всё сделанное откатывается.
public static class MutationJournal
{
	// Виды обратных действий (Inverse.Kind)
	private const byte KindRebuildSegment = 0;

	private const byte KindRemoveTrack = 1;

	private const byte KindRestoreHeight = 2;

	private const byte KindRefundMoney = 3;

	private const byte KindRemoveBuilding = 4;

	private const byte KindRestoreBuilding = 5;

	private const byte KindRebuildSignal = 6;

	private const byte KindRemoveCreatedVehicle = 7;

	private sealed class Inverse
	{
		public byte Kind;

		public byte MoneyCompanyId;

		public TrackSegmentDto Segment;

		public byte TrackCompanyId;

		public BuildingRefDto Building;

		public int X;

		public int Z;

		public int OldHeight;

		public double Money;

		// статья бюджета исходного списания: возврат должен попадать в ту же
		// статью, иначе периодический бюджет расходился с хостовым
		public byte MoneyBudgetItem = 1;

		// kind=5 — восстановление снесённого здания: целиком; без этой записи — оболочка + extra
		public RemovedBuilding Removed;

		public BuildingExtraDto RemovedExtra;

		// kind=6 — восстановление снесённого рельсового сигнала (соединение + ассет)
		public TrackRefDto Signal;

		public int SignalAssetId;

		public int VehicleId;
	}

	// разрыв сессии посреди операции: записи отката не должны переживать в следующую
	private sealed class State
	{
		public readonly List<Inverse> Entries = new();

		public bool IsOpen;

		public bool IsIncomplete;

		public string IncompleteReason;

		public RollbackOutcome Outcome;

		public readonly List<string> Losses = new();
	}

	private static readonly SessionData<State> Session = new();

	private static List<Inverse> _entries => Session.Current.Entries;

	private static bool _open
	{
		get => Session.Current.IsOpen;
		set => Session.Current.IsOpen = value;
	}

	private static bool _incomplete
	{
		get => Session.Current.IsIncomplete;
		set => Session.Current.IsIncomplete = value;
	}

	private static string _incompleteReason
	{
		get => Session.Current.IncompleteReason;
		set => Session.Current.IncompleteReason = value;
	}

	/// <summary>Итог последнего Rollback этой операции.</summary>
	internal static RollbackOutcome Outcome => Session.Current.Outcome;

	/// <summary>Сколько построек вернулось без части содержимого.</summary>
	internal static int LossCount => Session.Current.Losses.Count;

	/// <summary>Что сказать хозяину мира после отката: «отменено» — только если вернулось всё.</summary>
	internal static string Notice => Outcome == RollbackOutcome.Partial
		? MpStrings.Get("mp_action_rolled_back_partly", LossCount)
		: MpStrings.Get("mp_action_failed_rolled_back");

	public static bool Usable
	{
		get
		{
			if (_open)
			{
				return !_incomplete;
			}
			return false;
		}
	}

	public static void Open()
	{
		_open = true;
		_incomplete = false;
		_incompleteReason = null;
		_entries.Clear();
		Session.Current.Outcome = RollbackOutcome.Failed;
		Session.Current.Losses.Clear();
	}

	public static void Close()
	{
		_open = false;
		_incomplete = false;
		_incompleteReason = null;
		_entries.Clear();
	}

	public static void Reset() => Session.Reset();

	public static void MarkIncomplete(string reason)
	{
		if (_open)
		{
			_incomplete = true;
			_incompleteReason = reason;
			MpLog.Info($"MUTATION-JOURNAL incomplete: {reason}");
		}
	}

	public static void NoteRemovedTrack(TrackSegmentDto segment, TrackKind kind, byte companyId)
	{
		if (_open)
		{
			segment.TrackKindForRebuild = kind;
			// сигналы сносимого рельса не переживают его Remove (Destroy дочернего
			// объекта) и не восстанавливаются RebuildSegment'ом — снимаем их ДО
			// мутации отдельными записями, РАНЬШЕ сегмента: обратный проход Rollback
			// отстроит сегмент первым и только затем вернёт на него сигналы
			if (kind == TrackKind.Rail)
			{
				NoteRemovedRailSignals(BuildCapture.FindByRef(segment.ToBuildingRef()) as Rail);
			}
			_entries.Add(new Inverse
			{
				Kind = KindRebuildSegment,
				Segment = segment,
				TrackCompanyId = companyId
			});
		}
	}

	// Сигнал — RailSignal, не Building: через kind5 он не проходит вовсе, а
	// RebuildSegment/RestoreBuilding отстраивают только путь. Один снимок для обоих
	// маршрутов журналирования рельсов: kind0 (NoteRemovedTrack — рельс ищется по ref
	// сегмента, вызов ДО мутации) и kind5-рельс (NoteRemovedBuilding — демолиш идёт
	// через RemoveObstacles/ApplyObstacles, не через NoteRemovedTrack). Записи идут
	// ДО записи самого рельса — обратный проход Rollback восстановит рельс первым
	// и только затем вернёт на него сигналы. Рельс null (не найден/уже снесён)
	// или сигналов нет — тихо выходим.
	private static void NoteRemovedRailSignals(Rail liveRail)
	{
		try
		{
			if (liveRail == null || liveRail.SignalCount == 0)
			{
				return;
			}
			var trackRef = BuildCapture.RefOf(liveRail);
			for (int i = 0; i < liveRail.ConnectionCount; i++)
			{
				var signal = liveRail.GetConnection(i)?.Signal;
				if (signal == null || !signal.IsBuilt)
				{
					continue;
				}
				_entries.Add(new Inverse
				{
					Kind = KindRebuildSignal,
					Signal = new TrackRefDto
					{
						AssetId = trackRef.AssetId,
						X = trackRef.X,
						Y = trackRef.Y,
						Z = trackRef.Z,
						Rotation = trackRef.Rotation,
						Shape = trackRef.Shape,
						ConnectionIndex = i
					},
					SignalAssetId = signal.SharedData.AssetId
				});
			}
		}
		catch (Exception ex)
		{
			// снимок сигналов сорвался — восстановить их при откате мы не сможем
			MarkIncomplete($"track signal snapshot failed: {ex.Message}");
		}
	}

	public static void NoteBuiltTrack(BuildingRefDto built)
	{
		if (_open)
		{
			_entries.Add(new Inverse
			{
				Kind = KindRemoveTrack,
				Building = built
			});
		}
	}

	public static void NoteBuiltVehicle(int vehicleId)
	{
		if (_open)
		{
			_entries.Add(new Inverse
			{
				Kind = KindRemoveCreatedVehicle,
				VehicleId = vehicleId
			});
		}
	}

	public static void NoteTerrain(int x, int z, int oldHeight)
	{
		if (_open)
		{
			_entries.Add(new Inverse
			{
				Kind = KindRestoreHeight,
				X = x,
				Z = z,
				OldHeight = oldHeight
			});
		}
	}

	// алиас Note*-семейства для внешних вызывающих кодов («эта мутация не имеет
	// инверсии»): единственная реализация — MarkIncomplete
	public static void NoteUncovered(string reason)
	{
		MarkIncomplete(reason);
	}

	// T-7 seam: одна заведомо инвертируемая запись без обращения к Unity-миру.
	// Нужна только для детерминированного теста ветки Rollback()==true.
	internal static void NoteInvertibleTestProbe()
	{
		if (_open)
		{
			_entries.Add(new Inverse { Kind = byte.MaxValue });
		}
	}

	public static void NoteMoney(double delta, byte companyId, byte budgetItem = 1)
	{
		if (_open && delta != 0.0)
		{
			_entries.Add(new Inverse
			{
				Kind = KindRefundMoney,
				Money = delta,
				MoneyCompanyId = companyId,
				MoneyBudgetItem = budgetItem
			});
		}
	}

	public static void NoteBuiltBuilding(BuildingRefDto building, TrackSegmentDto[] embeddedTracks = null)
	{
		if (!_open)
		{
			return;
		}
		// ПОРЯДОК ВАЖЕН: треки раньше здания — тогда обратный проход Rollback сносит
		// ЗДАНИЕ первым, каскад самостоятельно забирает встроенные треки; обратный
		// порядок (здание первым в журнале) заставлял RemoveTrackAtRef дёргать
		// припаркованные к родителю треки до его сноса — ложный «tainted»
		if (embeddedTracks != null)
		{
			foreach (var embedded in embeddedTracks)
			{
				if (embedded != null)
				{
					_entries.Add(new Inverse
					{
						Kind = KindRemoveTrack,
						Building = embedded.ToBuildingRef()
					});
				}
			}
		}
		_entries.Add(new Inverse
		{
			Kind = KindRemoveBuilding,
			Building = building
		});
	}

	public static void NoteResearchOrRegion(string what)
	{
		if (_open)
		{
			MarkIncomplete($"{what}: not covered by inverses");
		}
	}

	public static void NoteRemovedBuilding(BuildingRefDto building, Building liveBuilding = null)
	{
		if (!_open)
		{
			return;
		}
		// снимок ДО мутации — обратная операция возвращает постройку целиком, с содержимым.
		// Если записать её не удалось, вернётся оболочка, а потеря попадёт в итог отката.
		// MarkIncomplete — только когда живого объекта нет (снимок невозможен)
		if (liveBuilding == null)
		{
			MarkIncomplete($"building remove: no live snapshot (asset {building.AssetId})");
			return;
		}
		var removed = CaptureWhole(liveBuilding);
		if (removed != null)
		{
			_entries.Add(new Inverse
			{
				Kind = KindRestoreBuilding,
				Building = building,
				Removed = removed
			});
			return;
		}
		try
		{
			// дети-пути журналируем как удалённые сегменты (восстановятся отдельными
			// записями; обратный порядок отстроит здание раньше путей)
			for (int i = 0; i < liveBuilding.ChildrenCount; i++)
			{
				var child = liveBuilding.GetChild(i);
				if (child is Track track && track.IsBuilt)
				{
					var seg = TrackSync.SegmentDtoOf(track);
					if (seg != null)
					{
						NoteRemovedTrack(seg, seg.TrackKindForRebuild,
							(byte)(liveBuilding.Company != null ? liveBuilding.Company.Id : 0));
					}
				}
			}
			// сам сносимый рельс (демолиш-маршрут: RemoveObstacles/ApplyObstacles
			// журналируют рельсы через kind5, а не через NoteRemovedTrack) — снимаем
			// его сигналы тем же снимком ДО kind5-записи: обратный проход восстановит
			// рельс первым и только затем вернёт на него сигналы
			if (liveBuilding is Rail removedRail)
			{
				NoteRemovedRailSignals(removedRail);
			}
			_entries.Add(new Inverse
			{
				Kind = KindRestoreBuilding,
				Building = building,
				MoneyCompanyId = (byte)(liveBuilding.Company != null ? liveBuilding.Company.Id : 0),
				RemovedExtra = BuildingExtraSync.Capture(liveBuilding)
			});
		}
		catch (Exception ex)
		{
			MarkIncomplete($"building remove snapshot failed: {ex.Message}");
		}
	}

	private static RemovedBuilding CaptureWhole(Building building)
	{
		try
		{
			return RemovedBuilding.Capture(building);
		}
		catch (Exception ex)
		{
			MpLog.Error($"MUTATION-JOURNAL: contents of {RemovedBuilding.Describe(building)} not recorded: {(ex.InnerException ?? ex).Message}");
			return null;
		}
	}

	// Откат операции: обратные действия применяются от последнего к первому, деньги возвращаются
	// в конце и только если все остальные действия удались. false = мир мог остаться изменённым.
	public static bool Rollback()
	{
		if (!_open || _incomplete)
		{
			MpLog.Info($"MUTATION-JOURNAL rollback impossible: {(_incomplete ? _incompleteReason : "not open")}");
			return false;
		}
		try
		{
			// ключ (companyId<<8)|budgetItem: возврат в той же статье бюджета
			var refunds = new Dictionary<int, double>();
			int skipped = 0;
			var entries = _entries;
			var removed = new List<RemovedBuilding>();
			for (int index = entries.Count - 1; index >= 0; index--)
			{
				var inverse = entries[index];
				if (inverse.Removed != null)
				{
					removed.Add(inverse.Removed);
					continue;
				}
				if (inverse.Kind != KindRefundMoney)
				{
					skipped += RestoreRemoved(removed);
				}
				try
				{
					MpLog.Info($"MUTATION-JOURNAL inverse {inverse.Kind} #{index}");
					if (!ApplyInverse(inverse, refunds))
					{
						skipped++;
					}
				}
				catch (Exception ex)
				{
					skipped++;
					MpLog.Error($"MUTATION-JOURNAL rollback inverse {inverse.Kind} failed: {ex.Message}");
				}
			}
			skipped += RestoreRemoved(removed);
			if (skipped > 0)
			{
				MpLog.Error($"MUTATION-JOURNAL rollback INCOMPLETE: {skipped}/{entries.Count} inverses failed — tainted");
				return false;
			}
			foreach (var refund in refunds)
			{
				if (refund.Value != 0.0)
				{
					var moneyCompany = CompanyResolver.Resolve((byte)(refund.Key >> 8));
					if (moneyCompany == null)
					{
						MpLog.Error($"MUTATION-JOURNAL refund: company {refund.Key >> 8} not found — {refund.Value:F0} lost");
						return false;
					}
					moneyCompany.AddMoney(refund.Value, (BudgetItem)(refund.Key & 0xFF), false);
				}
			}
			var losses = Session.Current.Losses;
			Session.Current.Outcome = losses.Count == 0 ? RollbackOutcome.Full : RollbackOutcome.Partial;
			MpLog.Info($"MUTATION-JOURNAL rollback OK: {entries.Count} inverse(s) applied");
			if (losses.Count > 0)
			{
				MpLog.Error($"MUTATION-JOURNAL rollback PARTIAL, not returned: {string.Join("; ", losses)}");
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MUTATION-JOURNAL rollback failed: {ex.Message} — tainted");
			return false;
		}
	}

	// Снесённое подряд возвращается вместе. Возвращает, сколько построек вернуть не удалось.
	private static int RestoreRemoved(List<RemovedBuilding> removed)
	{
		if (removed.Count == 0)
		{
			return 0;
		}
		int count = removed.Count;
		try
		{
			RemovedBuilding.Restore(removed);
			foreach (var building in removed)
			{
				Session.Current.Losses.AddRange(building.Losses);
			}
			return 0;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MUTATION-JOURNAL rollback: {count} removed building(s) not restored: {ex.InnerException ?? ex}");
			return count;
		}
		finally
		{
			removed.Clear();
		}
	}

	// false = действие не удалось без исключения (считается пропущенным). Деньги не возвращаются
	// сразу, а копятся в refunds.
	private static bool ApplyInverse(Inverse inverse, Dictionary<int, double> refunds)
	{
		switch (inverse.Kind)
		{
			case KindRebuildSegment:
				return RebuildRemovedSegment(inverse);
			case KindRebuildSignal:
				// исключение = сигнал не восстановлен → skipped → tainted (как у kind5)
				SignalSync.RestoreRemovedSignal(inverse.Signal, inverse.SignalAssetId);
				return true;
			case KindRemoveTrack:
				// нет на месте — трек уже снесён каскадом вместе со зданием (KindRemoveBuilding), это успех
				if (BuildCapture.FindByRef(inverse.Building) != null)
				{
					TrackSync.RemoveTrackAtRef(inverse.Building);
				}
				return true;
			case KindRestoreBuilding:
				RestoreRemovedBuilding(inverse);
				return true;
			case KindRemoveBuilding:
				RemoveBuiltBuilding(inverse);
				return true;
			case KindRestoreHeight:
				WorldManagerHeightHelper.Restore(inverse.X, inverse.Z, inverse.OldHeight);
				return true;
			case KindRefundMoney:
				{
					int moneyKey = (inverse.MoneyCompanyId << 8) | inverse.MoneyBudgetItem;
					refunds.TryGetValue(moneyKey, out var refund);
					refunds[moneyKey] = refund + inverse.Money;
					return true;
				}
			case KindRemoveCreatedVehicle:
				{
					var vehicle = VehicleSync.FindByIdSafe(inverse.VehicleId);
					if (vehicle == null)
					{
						return true;
					}
					if (vehicle.Depot != null)
					{
						vehicle.Depot.RemoveVehicle(vehicle);
					}
					vehicle.Remove();
					return true;
				}
			default:
				return true;
		}
	}

	// Снесённый сегмент строится заново и возвращается прежней компании.
	private static bool RebuildRemovedSegment(Inverse inverse)
	{
		TrackSync.RebuildSingleSegment(inverse.Segment, inverse.Segment.TrackKindForRebuild);
		var builtTrack = BuildCapture.FindByRef(inverse.Segment.ToBuildingRef());
		if (builtTrack == null)
		{
			MpLog.Error($"MUTATION-JOURNAL rollback: segment NOT rebuilt @ {inverse.Segment.X},{inverse.Segment.Z}");
			return false;
		}
		if (inverse.TrackCompanyId == 0)
		{
			return true;
		}
		var trackCompany = CompanyResolver.Resolve(inverse.TrackCompanyId);
		if (trackCompany == null)
		{
			MpLog.Error($"MUTATION-JOURNAL rollback: owner company {inverse.TrackCompanyId} not found — ownership LOST");
			return false;
		}
		if (builtTrack.Company != trackCompany)
		{
			try
			{
				builtTrack.Company = trackCompany;
				MpLog.Info($"MUTATION-JOURNAL rollback: segment company restored to '{trackCompany.Name}'");
			}
			catch (Exception ex)
			{
				MpLog.Error($"MUTATION-JOURNAL rollback: company assignment failed: {ex.Message}");
				return false;
			}
		}
		return true;
	}

	// восстановление оболочки снесённого здания. Уже стоит
	// (частичный откат выше) — успех. Рецепт по extra (габариты станций)
	private static void RestoreRemovedBuilding(Inverse inverse)
	{
		var already = BuildCapture.FindByRef(inverse.Building);
		if (already != null)
		{
			return;
		}
		var recipe = BuildingExtraSync.ResolveRecipe(inverse.Building.AssetId, inverse.RemovedExtra, out var problem);
		if (recipe == null || recipe.Building == null)
		{
			throw new Exception($"kind5 inverse: recipe refused (asset {inverse.Building.AssetId}, {problem ?? "?"})");
		}
		var restored = recipe.Instantiate();
		restored.SetRotation((BuildingRotation)inverse.Building.Rotation);
		var restoredCompany = CompanyResolver.Resolve(inverse.MoneyCompanyId);
		if (restoredCompany != null)
		{
			restored.Company = restoredCompany;
		}
		restored.Place(new Xyz(inverse.Building.X, inverse.Building.Y, inverse.Building.Z), true);
		restored.Build(new Xyz(inverse.Building.X, inverse.Building.Y, inverse.Building.Z), null);
		if (BuildCapture.FindByRef(inverse.Building) == null)
		{
			throw new Exception($"kind5 inverse: building NOT restored @ {inverse.Building.X},{inverse.Building.Z}");
		}
		Session.Current.Losses.Add($"contents of {RemovedBuilding.Describe(restored)}");
	}

	// Построенное операцией здание сносится вместе с потомками, без рассылки сноса.
	private static void RemoveBuiltBuilding(Inverse inverse)
	{
		var builtBuilding = BuildCapture.FindByRef(inverse.Building);
		if (builtBuilding == null || BuildCapture.IsRemovalComplete(builtBuilding))
		{
			return;
		}
		var descendants = BuildCapture.SnapshotDescendants(builtBuilding);
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			builtBuilding.Remove(true);
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
		if (!BuildCapture.IsCascadeRemovalComplete(builtBuilding, descendants))
		{
			throw new Exception($"kind4 inverse: removal INCOMPLETE (left over: {BuildCapture.DescribeIncompleteDescendants(descendants)}) "
				+ $"@ {builtBuilding.Position.X},{builtBuilding.Position.Z}");
		}
	}
}

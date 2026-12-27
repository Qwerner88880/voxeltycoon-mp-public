using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Рельсы, уложенные сразу с электрификацией: build_wired_rail кладёт прямую линию так, как это делает
// инструмент игры (торцы ставит перестройщик, режим получают все куски), cut_wired_rail сносит её
// первый кусок (соседа перестройщик меняет на торец), demolish_wired_rail — всё, что осталось.
// Ожидаемые деньги считаются формулами игры на стороне действия, списывает и возвращает хост
public sealed partial class LiveTestScript
{
	private const float WiredRailInterval = 5f;

	// Клетки последней линии этой стороны
	private readonly List<Xyz> _wiredCells = new();

	private string _wiredRails;

	private float _wiredRailsDueAt;

	// Все рельсы с электрификацией: клетка, форма и режим каждого обязаны совпасть у сторон
	private void TickWiredRails(float elapsed)
	{
		if (elapsed < _wiredRailsDueAt)
		{
			return;
		}
		_wiredRailsDueAt = elapsed + WiredRailInterval;
		var rails = new List<string>();
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] is Rail { IsBuilt: true, Electrified: true } rail)
			{
				rails.Add($"{rail.Position.X},{rail.Position.Y},{rail.Position.Z}/{(int)rail.Rotation}/{rail.Type}/{(int)rail.ElectrificationMode}");
			}
		}
		rails.Sort(StringComparer.Ordinal);
		string state = $"count={rails.Count} hash={StableHash(rails)}";
		if (state != _wiredRails)
		{
			_wiredRails = state;
			MpLog.Info($"LIVETEST-WIRED-CHANGED t={elapsed:0} role={LiveTest.Role} {state} last={(rails.Count == 0 ? "-" : string.Join(";", rails.GetRange(0, Math.Min(6, rails.Count))))}");
		}
		MpLog.Info($"LIVETEST-WIRED t={elapsed:0} role={LiveTest.Role} {state}");
	}

	private static string StableHash(List<string> lines)
	{
		uint hash = 2166136261;
		foreach (string line in lines)
		{
			foreach (char symbol in line)
			{
				hash = unchecked((hash ^ symbol) * 16777619);
			}
			hash = unchecked((hash ^ '\n') * 16777619);
		}
		return hash.ToString("x8");
	}

	private bool BuildWiredRail(ScriptAction action, Company actor, bool guest, out string reason)
	{
		if (guest && !SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		if (!ResolveTrackAsset(action, TrackKind.Rail, out int assetId, out BuildingRotation rotation, out Xyz size))
		{
			reason = "track_asset_unknown";
			return false;
		}
		if (!ResolveTrackLine(action, size, out List<Xyz> positions))
		{
			reason = "no_free_line";
			return false;
		}
		var pieces = new List<Rail>();
		double price = 0.0;
		double wires = 0.0;
		try
		{
			foreach (Xyz position in positions)
			{
				var piece = (Rail)TakeTrackSegment(TrackKind.Rail, assetId, rotation);
				piece.Place(position, true);
				piece.Company = actor;
				pieces.Add(piece);
			}
			LazyManager<RailRebuilder>.Current.Rebuild(pieces, new List<Rail>());
			SetWires(pieces, RailElectrificationMode.Right);
			foreach (Rail piece in pieces)
			{
				price += piece.Price;
				wires += piece.ElectrificationPrice;
				piece.Build(piece.Position, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: wired rail build failed: {ex.Message}");
			RemoveTrackGhosts(pieces.ConvertAll<Track>(piece => piece));
			reason = "wired_rail_build_failed";
			return false;
		}
		if (!actor.HasInfiniteMoney)
		{
			actor.AddMoney(0.0 - price - wires, BudgetItem.Buildings);
		}
		_wiredCells.Clear();
		_wiredCells.AddRange(positions);
		NoteWiredStep("BUILD", pieces, price, wires);
		TrackBuildSync.ReportPlayerBuild(TrackKind.Rail, pieces.ConvertAll<Track>(piece => piece));
		reason = guest ? "sent" : "ok";
		return true;
	}

	// Снос как у инструмента игры: перестройщик убирает куски и сам решает, чем заменить соседа.
	// Деньги — подсказка обработчика сноса: только за выбранные куски, замена соседа бесплатна
	private bool RemoveWiredRail(bool firstOnly, bool guest, out string reason)
	{
		if (guest && !SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		var pieces = new List<Rail>();
		foreach (Xyz cell in firstOnly && _wiredCells.Count > 0 ? _wiredCells.GetRange(0, 1) : _wiredCells)
		{
			Rail rail = FindBuiltBuildingOf<Rail>(cell, _ => true);
			if (rail != null)
			{
				pieces.Add(rail);
			}
		}
		if (pieces.Count == 0 || !firstOnly && pieces.Count != _wiredCells.Count)
		{
			reason = $"wired_pieces_found_{pieces.Count}_of_{_wiredCells.Count}";
			return false;
		}
		double price = 0.0;
		double wires = 0.0;
		foreach (Rail piece in pieces)
		{
			price -= RemoveHelper.GetRemovePrice(piece.Company, piece.BuildTime, piece.Price);
			if (piece.Electrified)
			{
				wires -= RemoveHelper.GetRemovePrice(piece.Company, piece.BuildTime, piece.ElectrificationPrice);
			}
		}
		NoteWiredStep("REMOVE", pieces, price, wires);
		if (!LazyManager<RailRebuilder>.Current.TryRemoveImmediately(new List<Rail>(pieces)))
		{
			reason = "rebuilder_refused";
			return false;
		}
		_wiredCells.RemoveRange(0, pieces.Count);
		Rail neighbour = _wiredCells.Count > 0 ? FindBuiltBuildingOf<Rail>(_wiredCells[0], _ => true) : null;
		if (neighbour != null)
		{
			MpLog.Info($"LIVETEST-WIRED-NEIGHBOUR role={LiveTest.Role} type={neighbour.Type} mode={(int)neighbour.ElectrificationMode} "
				+ $"price={Invariant(neighbour.Price)} wires={Invariant(neighbour.ElectrificationPrice)}");
		}
		reason = guest ? "sent" : "ok";
		return true;
	}

	private void NoteWiredStep(string what, List<Rail> pieces, double price, double wires)
	{
		Rail first = pieces[0];
		_actionTarget = $"building:{first.AssetId}@{first.Position.X},{first.Position.Y},{first.Position.Z}";
		MpLog.Info($"LIVETEST-WIRED-{what} t={_gameAtSeconds:0} role={LiveTest.Role} at={first.Position.X},{first.Position.Y},{first.Position.Z} "
			+ $"pieces={pieces.Count} types={string.Join(",", pieces.ConvertAll(piece => piece.Type.ToString()))} "
			+ $"rails={Invariant(price)} wires={Invariant(wires)} expected={Invariant(price + wires)}");
	}

	// Режим — под флагом мода: иначе гость послал бы ещё и отдельную команду электрификации,
	// которой у инструмента рельсов нет
	private static void SetWires(List<Rail> pieces, RailElectrificationMode mode)
	{
		Rail_SetElectrificationMode_Patch.Applying = true;
		try
		{
			foreach (Rail piece in pieces)
			{
				piece.ElectrificationMode = mode;
			}
		}
		finally
		{
			Rail_SetElectrificationMode_Patch.Applying = false;
		}
	}
}

using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Деньги за электрификацию рельсов, которые кладёт и сносит гость. Инструмент рельсов игры
// (RailBuilderTool.GetPrice) берёт ElectrificationPrice сверх цены каждого рельса, если включён режим
// электрификации, а обработчик сноса (TrackRemoverHandler) возвращает её той же формулой, что и цену.
// Отдельный инструмент электрификации оплачивается в MiscIntents.ApplyRailElectrification
internal static class RailElectrification
{
	private const int MaxRemembered = 4096;

	// Клетка снесённого рельса → возврат, начисленный за его электрификацию (0 — её не было)
	private static readonly Dictionary<Xyz, double> _refunded = new();

	internal static void ResetSessionState()
	{
		_refunded.Clear();
	}

	internal static void NoteRefund(Rail rail, double amount)
	{
		if (_refunded.Count >= MaxRemembered)
		{
			_refunded.Clear();
		}
		_refunded[rail.Position] = amount;
		Trace("refund", rail, amount);
	}

	/// <summary>Сколько хост берёт за электрификацию поставленного куска. replacement — кусок поставил не
	/// инструмент, а перестройщик игры: после сноса он бесплатно меняет соседний рельс на торец (или
	/// обратно). Гость сообщает об этом сносом старого соседа и постройкой нового в той же клетке, поэтому
	/// с замены берётся ровно то, что за старый уже возвращено, — в сумме ноль, как в игре.</summary>
	internal static double DueFor(Building built, bool replacement)
	{
		if (built is not Rail rail)
		{
			return 0.0;
		}
		bool demolishedHere = _refunded.TryGetValue(rail.Position, out double refunded);
		_refunded.Remove(rail.Position);
		double due = replacement && demolishedHere ? refunded
			: rail.Electrified ? rail.ElectrificationPrice : 0.0;
		Trace(replacement && demolishedHere ? "replacement" : "due", rail, due);
		return due;
	}

	private static void Trace(string what, Rail rail, double amount)
	{
		if (LiveTest.Active)
		{
			MpLog.Info(FormattableString.Invariant(
				$"LIVETEST-WIRES {what}={amount:F2} at={rail.Position.X},{rail.Position.Y},{rail.Position.Z} mode={(int)rail.ElectrificationMode}"));
		}
	}
}

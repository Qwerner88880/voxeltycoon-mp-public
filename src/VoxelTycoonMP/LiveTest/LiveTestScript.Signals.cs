using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Rails;
using UnityEngine;

namespace VoxelTycoonMP;

// Сигналы в сценарии: build_signal и remove_signal, хостом и гостем. Тот же путь, что у инструмента
// игры (Instantiate → Place → Build и Remove), поэтому работают патчи мода. Цель —
// «signal:<актив куска>@x,y,z#<номер соединения>»; кусок берётся из линии рельса (from=build_rail),
// снимаемый сигнал — из шага постановки (step=<номер> или from=build_signal)
public sealed partial class LiveTestScript
{
	private const string SignalPrefix = "signal:";

	private bool BuildSignal(ScriptAction action, Company actor, bool guest, out string reason)
	{
		reason = "ok";
		string line = RememberedTarget(action);
		var rail = line != null && line.StartsWith("building:", StringComparison.Ordinal)
			? FindBuiltBuilding(line.Substring("building:".Length)) as Rail
			: null;
		if (rail == null)
		{
			reason = "signal_rail_unknown";
			return false;
		}
		RailConnection connection = null;
		for (int i = 0; i < rail.ConnectionCount && connection == null; i++)
		{
			var candidate = rail.GetConnection(i);
			if (candidate.Signal == null && candidate.CanSetSignal())
			{
				connection = candidate;
			}
		}
		if (connection == null)
		{
			reason = "signal_no_free_connection";
			return false;
		}
		var asset = SignalAsset(action.AssetId);
		if (asset == null)
		{
			reason = "signal_asset_unknown";
			return false;
		}
		if (actor == null || !actor.HasEnoughMoney(asset.SharedData.Price))
		{
			reason = actor == null ? "no_company" : "not_enough_money";
			return false;
		}
		_actionTarget = $"{SignalPrefix}{rail.AssetId}@{rail.Position.X},{rail.Position.Y},{rail.Position.Z}#{connection.Index}";
		// деньги хоста списывает инструмент игры до постройки; за гостя списывает хост, применяя намерение
		if (!guest && !actor.HasInfiniteMoney)
		{
			actor.AddMoney(0.0 - asset.SharedData.Price, BudgetItem.Buildings);
		}
		var signal = UnityEngine.Object.Instantiate(asset);
		signal.Place(connection);
		signal.Build(connection);
		bool standing = connection.Signal != null;
		if (guest && standing)
		{
			reason = "guest_built_locally";
			return false;
		}
		if (!guest && !standing)
		{
			reason = "not_built";
			return false;
		}
		reason = guest ? "sent" : "ok";
		return true;
	}

	private bool RemoveSignal(ScriptAction action, bool guest, out string reason)
	{
		reason = "ok";
		string target = RememberedTarget(action);
		var connection = FindSignalConnection(target);
		if (connection?.Signal == null)
		{
			reason = "signal_not_found";
			return false;
		}
		_actionTarget = target;
		connection.Signal.Remove();
		bool standing = connection.Signal != null;
		// гость сам не сносит: сигнал уходит из его мира только подтверждением хоста
		if (guest != standing)
		{
			reason = guest ? "guest_removed_locally" : "not_removed";
			return false;
		}
		reason = guest ? "sent" : "ok";
		return true;
	}

	// step=<номер> точнее from=<вид>: своих целей по виду гость не хранит
	private string RememberedTarget(ScriptAction action)
	{
		if (action.Step != 0)
		{
			return _actionTargetsById.TryGetValue(action.Step, out var byStep) ? byStep : null;
		}
		return action.From != null && _lastActionTargets.TryGetValue(action.From, out var byKind) ? byKind : null;
	}

	private static RailSignal SignalAsset(int assetId)
	{
		var assets = Manager<AssetLibrary>.Current.GetAll<RailSignal>();
		RailSignal chosen = null;
		for (int i = 0; i < assets.Count; i++)
		{
			var asset = assets[i];
			if (asset?.SharedData == null || (assetId != 0 && asset.SharedData.AssetId != assetId))
			{
				continue;
			}
			// без asset= берётся наименьший номер: обе стороны и повторные прогоны выбирают одно и то же
			if (chosen == null || asset.SharedData.AssetId < chosen.SharedData.AssetId)
			{
				chosen = asset;
			}
		}
		return chosen;
	}

	private static RailConnection FindSignalConnection(string target)
	{
		if (target == null || !target.StartsWith(SignalPrefix, StringComparison.Ordinal))
		{
			return null;
		}
		int hash = target.LastIndexOf('#');
		if (hash < 0 || !int.TryParse(target.Substring(hash + 1), out int index))
		{
			return null;
		}
		var rail = FindBuiltBuilding(target.Substring(SignalPrefix.Length, hash - SignalPrefix.Length)) as Rail;
		return rail != null && index >= 0 && index < rail.ConnectionCount ? rail.GetConnection(index) : null;
	}

	private static string ProbeSignal(string target)
	{
		var connection = FindSignalConnection(target);
		return connection?.Signal != null
			? $"{target} found=1 asset={connection.Signal.SharedData.AssetId}"
			: $"{target} found=0";
	}
}

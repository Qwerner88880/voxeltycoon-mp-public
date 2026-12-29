using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Разворот конвейеров: клиент шлёт хосту, какие сегменты развернуть, хост рассылает результат.
// Guard'а Applying (как у TNT_Explode_Patch) здесь НЕ нужно: применение флипов по сети
// идёт через MiscIntents.ApplyConveyorFlip напрямую в path.IsFlipped, минуя FlipAll,
// так что патч не реентерабелен — FlipAll зовётся только игрой из OnUpdate тула.
[HarmonyPatch(typeof(ConveyorFlipperTool), "FlipAll")]
public static class ConveyorFlipperTool_FlipAll_Patch
{
	private static List<FlipStateDto> CollectFlipStates(object tool)
	{
		var states = new List<FlipStateDto>();
		if (tool.GetType().GetField("_paths", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tool) is not IEnumerable paths)
		{
			return states;
		}
		var flippedByConveyor = new Dictionary<Conveyor, HashSet<int>>();
		foreach (object path in paths)
		{
			object trackObj = path.GetType().GetProperty("Track")?.GetValue(path, null);
			var conveyor = trackObj as Conveyor;
			if (conveyor == null)
			{
				continue;
			}
			if (!flippedByConveyor.TryGetValue(conveyor, out var indexes))
			{
				indexes = flippedByConveyor[conveyor] = new HashSet<int>();
			}
			for (int i = 0; i < conveyor.PathCount; i++)
			{
				if (conveyor.GetPath(i) == path)
				{
					indexes.Add(i);
					break;
				}
			}
		}
		foreach (var entry in flippedByConveyor)
		{
			var flippedConveyor = entry.Key;
			bool[] flips = new bool[flippedConveyor.PathCount];
			for (int i = 0; i < flippedConveyor.PathCount; i++)
			{
				flips[i] = flippedConveyor.GetPath(i).IsFlipped;
			}
			foreach (int pathIndex in entry.Value)
			{
				if (pathIndex < flips.Length)
				{
					flips[pathIndex] = !flips[pathIndex];
				}
			}
			var conveyorRef = BuildCapture.RefOf(flippedConveyor);
			if (conveyorRef != null)
			{
				states.Add(new FlipStateDto
				{
					Ref = conveyorRef,
					PathFlips = flips
				});
			}
		}
		return states;
	}

	private static void Postfix(List<FlipStateDto> __state)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || __state == null)
		{
			return;
		}
		// журнал — всегда на хосте; broadcast — с аудиторией
		try
		{
			if (__state.Count > 0)
			{
				string json = MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ConveyorFlipIntent,
					FlipStates = __state.ToArray()
				});
				// ЖУРНАЛ ХОСТ-ЛОКАЛЬНОГО ДЕЙСТВИЯ:
				// этот путь обходит клиентский конвейер — без записи краш-реплей
				// не восстанавливал флипы, сделанные самим хостом (клиентские
				// интенты журналирует конвейер — здесь только локальные). Реплей
				// записи: HandleCase -> ApplyConveyorFlip с Net==null применяет
				// состояния без повторного бродкаста
				OperationStreams.BumpWorldSeq();
				OpJournal.Append(OperationStreams.WorldSeq, json);
				if (net.HasAudience())
				{
					net.Broadcast(json);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Conveyor flip broadcast failed: {ex.Message}");
		}
	}

	private static bool Prefix(object __instance, out List<FlipStateDto> __state)
	{
		__state = null;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return true;
		}
		if (net.IsHost)
		{
			// Хост-локальный флип: оригинальный FlipAll зовёт ReleaseAll(), который
			// чистит _paths ещё ДО завершения метода (game_full ConveyorFlipperTool.cs
			// FlipAll->ReleaseAll->_paths.Clear()) — в Postfix список уже пуст, читать
			// его поздно. Поэтому целевые состояния снимаем ЗДЕСЬ, до оригинала:
			// CollectFlipStates инвертирует IsFlipped выбранных путей — ровно то, что
			// применит оригинал, тем же форматом, что и клиентский интент.
			try
			{
				__state = CollectFlipStates(__instance);
			}
			catch (Exception ex)
			{
				MpLog.Error($"Conveyor flip capture failed: {ex.Message}");
			}
			return true;
		}
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		try
		{
			if (!Permissions.Check(Permissions.Tracks, "mp_act_flip_conveyors"))
			{
				return false;
			}
			var flips = CollectFlipStates(__instance);
			// Кусками не больше потолка хоста: игра захватывает всю цепь без предела, и росчерк
			// длиннее потолка отвергался бы целиком — целиком же он и разворачивается на хосте
			for (int start = 0; start < flips.Count; start += CommandPayloadLimits.MaxFlipStatesPerIntent)
			{
				int count = Math.Min(CommandPayloadLimits.MaxFlipStatesPerIntent, flips.Count - start);
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ConveyorFlipIntent,
					FlipStates = flips.GetRange(start, count).ToArray()
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Conveyor flip patch failed: {ex.Message}");
		}
		return false;
	}
}

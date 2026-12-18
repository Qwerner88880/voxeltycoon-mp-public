using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Remover;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Инструмент сноса не работает у клиента без права сносить.
[HarmonyPatch(typeof(ObjectRemoverTool), "OnUpdate")]
public static class ObjectRemoverTool_OnUpdate_Patch
{
	// Reflection кэшируется один раз (как в соседних патчах пакета): метод ходит каждый кадр,
	// пока клиент без права держит инструмент. SetTint/Clear — прямые вызовы публичных типов,
	// чтобы не платить Invoke с массивом аргументов на каждом кадре.
	private static readonly FieldInfo HandlerField = AccessTools.Field(typeof(ObjectRemoverTool), "_handler");
	private static readonly FieldInfo TargetsField = AccessTools.Field(typeof(ObjectRemoverTool), "_targets");
	private static readonly FieldInfo StateField = AccessTools.Field(typeof(ObjectRemoverTool), "_state");

	// Picking = 0 (приватный enum тула): боксируем один раз, чтобы SetValue не аллоцировал каждый кадр
	private static readonly object PickingState = StateField != null ? Enum.ToObject(StateField.FieldType, 0) : 0;

	// Вердикт прав кэшируется по значению права: Prefix ходит каждый кадр, а Permissions.Check
	// на отказе пишет PERM-DENIED в лог при КАЖДОМ вызове (_denialNotified гейтит только тост,
	// Permissions.cs) — без кэша клиент без права заливал бы файл лога строкой на кадр всё
	// время, пока держит тул сноса. Полный Check (лог + тост) выполняется один раз на смену
	// значения права; сетевые состояния (нет сети / хост) выходят раньше и кэша не касаются.
	private static bool _verdictValid;
	private static bool _verdictDemolish;
	private static bool _verdictAllowed;

	private static bool Prefix(ObjectRemoverTool __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		if (!_verdictValid || _verdictDemolish != Permissions.Demolish)
		{
			_verdictValid = true;
			_verdictDemolish = Permissions.Demolish;
			_verdictAllowed = Permissions.Check(_verdictDemolish, "mp_act_demolish");
		}
		if (_verdictAllowed)
		{
			return true;
		}
		CleanUpRemover(__instance);
		return false;
	}

	private static void CleanUpRemover(ObjectRemoverTool tool)
	{
		try
		{
			var handler = (IRemoverHandler)HandlerField?.GetValue(tool);
			var targets = (UniqueList<Component>)TargetsField?.GetValue(tool);
			if (handler != null && targets != null)
			{
				// снятие подсветки — тот же вызов, что в ObjectRemoverTool.Deactivate
				handler.SetTint(targets, null);
			}
			targets?.Clear();
			LazyManager<ToolHintManager>.Current.Hide();
			if (StateField != null)
			{
				StateField.SetValue(tool, PickingState);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ObjectRemoverTool_OnUpdate_Patch.CleanUpRemover failed: {ex.Message}");
		}
	}
}

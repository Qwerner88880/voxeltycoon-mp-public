using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Стройка конвейеров: проверка прав и готовности клиента до постройки, затем сообщение хосту о построенном и снесённом.
[HarmonyPatch(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "BuildGhosts")]
public static class ConveyorBuilderTool_BuildGhosts_Patch
{
	private static readonly PropertyInfo ToBuildProp =
		AccessTools.Property(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "TracksToBuild");

	private static readonly PropertyInfo ToRemoveProp =
		AccessTools.Property(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "TracksToRemove");

	private static bool Prefix(object __instance, out TrackBuildSync.Snapshot __state)
	{
		__state = null;
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost && !Permissions.Check(Permissions.Tracks, "mp_act_build_tracks"))
		{
			return false;
		}
		// ГЕЙТ ГОТОВНОСТИ ДО ЛОКАЛЬНОЙ МУТАЦИИ — см. Rail-вариант
		if (net != null
			&& net.IsActive
			&& !net.IsHost
			&& SaveManager.LoadingMetadata == null
			&& !SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		if (ModEntry.Net != null && ModEntry.Net.IsActive)
		{
			// Begin раньше пина превью: тогда флаг «пин отправлен» в снапшоте гарантирует,
			// что закрывающий OnTrackCommitted доступен и Postfix'у, и Finalizer'у
			// (инъекция __state работает в обоих)
			__state = TrackBuildSync.Begin(TrackKind.Conveyor, __instance, ToBuildProp, ToRemoveProp);
			try
			{
				ModEntry.BuildPreview?.OnTrackCommitStart(__instance);
				// пин StageAwaiting закрывается (StageClosed) только если отправлялся в ЭТОМ
				// вызове: при заблокированном Prefix Postfix всё равно выполняется и слал бы
				// StageClosed по чужому/протухшему превью (фикс Rail-варианта; флаг едет
				// в снапшоте, а не в static-поле)
				__state.PreviewPinSent = true;
			}
			catch (Exception ex)
			{
				MpLog.Error($"Preview commit snapshot failed: {ex.Message}");
			}
		}
		return true;
	}

	// Postfix не выполнится при исключении в BuildGhosts — сбрасываем застрявшие
	// флаги TrackBuildSync, иначе BuildingTracks==true навсегда глушит анализ десинка
	[HarmonyFinalizer]
	private static Exception Finalizer(Exception __exception, TrackBuildSync.Snapshot __state)
	{
		if (__exception != null)
		{
			TrackBuildSync.Reset();
			// пин уже ушёл, а закрывающий Postfix не выполнится — снимаем сразу,
			// не дожидаясь экспирации (типично ~6 с, худший случай 60 с)
			if (__state is { PreviewPinSent: true })
			{
				ClosePreviewPin();
			}
		}
		return __exception;
	}

	private static void Postfix(TrackBuildSync.Snapshot __state)
	{
		TrackBuildSync.Finish(__state);
		// Finish(null) безвреден; StageClosed — только для пина этого вызова
		if (__state is not { PreviewPinSent: true })
		{
			return;
		}
		try
		{
			ModEntry.BuildPreview?.OnTrackCommitted();
		}
		catch (Exception ex)
		{
			MpLog.Error($"Preview commit finish failed: {ex.Message}");
		}
	}

	private static void ClosePreviewPin()
	{
		try
		{
			ModEntry.BuildPreview?.OnTrackCommitted();
		}
		catch (Exception ex)
		{
			MpLog.Error($"Preview commit abort failed: {ex.Message}");
		}
	}
}

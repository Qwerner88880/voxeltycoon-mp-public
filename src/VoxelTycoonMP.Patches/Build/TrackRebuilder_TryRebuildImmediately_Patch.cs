using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Снос путей через перестройщик игры (инструмент сноса, TrackRebuilder.TryRebuildImmediately):
// игра сама ставит куски-замены — заглушку на новом конце, поворот вместо развилки. Раньше
// замены знала только сторона, где сносили, и у второй оставались голые концы.
//  - хост: замены рассылаются всем (TrackBuildSync.ReportRebuild);
//  - клиент в общей компании: снос локальный, замены уходят хосту обычной стройкой путей;
//  - клиент в раздельных компаниях: снос ждёт плана хоста, поэтому замены локально НЕ строятся
//    (раньше вставали поверх ещё стоящих кусков); их построит хост при применении сноса.
internal static class TrackRebuildSync
{
	// повторный вход (перестройщик внутри перестройщика, общий код дженериков) — без действий
	private static int _depth;

	// Запасной путь без Harmony на generic-методе: куски пути, построенные ВНЕ инструментов стройки и
	// вне применения чужих сообщений (после сноса перестройщик ставит заглушки/повороты), ловятся по
	// событию BuildingBuilt и отправляются пачкой в следующем кадре. В логе первого плейтеста патч на
	// TryRebuildImmediately не срабатывал вовсе (TRACK-REBUILD ни разу), и у второй стороны концы
	// снесённой дороги оставались прямыми.
	private static readonly List<Track> _eventPending = new();

	internal static void OnTrackBuilt(Building building)
	{
		try
		{
			if (building is not Track track || track.Parent != null || track.Company == null)
			{
				return;
			}
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || _depth > 0 || ModEntry.ReplayingJournal || DemolitionSync.SuppressSend
				|| TrackBuildSync.BuildingTracks)
			{
				return;
			}
			if (track is Road || track is Rail || track is Conveyor)
			{
				_eventPending.Add(track);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("TrackRebuildSync.OnTrackBuilt", ex);
		}
	}

	/// <summary>Куски, которые sync-слой уже отправил явным репортом (ReportPlayerBuild —
	/// постройки без инструмента, ReportRebuild — замены после сноса): вычёркиваем их из
	/// буфера ловца. BuildingBuilt поднимается прямо на Build, поэтому без этого насос
	/// следующей пачкой отправил бы те же куски вторично (стенд late13: вторая пачка
	/// TrackBuild built=3, у гостя линия построилась дважды).</summary>
	internal static void DropReported(List<Track> built)
	{
		for (int i = _eventPending.Count - 1; i >= 0; i--)
		{
			for (int j = 0; j < built.Count; j++)
			{
				if (ReferenceEquals(_eventPending[i], built[j]))
				{
					_eventPending.RemoveAt(i);
					break;
				}
			}
		}
	}

	// Отправка буфера пачкой по видам пути (хост — бродкаст всем, клиент — хосту). Насос — общий
	// тик сессии (ModEntry.TickSessionSyncs), ОБЕ роли: OnTrackBuilt ловит куски на обеих сторонах,
	// и host-only насос оставлял бы клиентский буфер неотправленным и растущим бесконечно.
	internal static void FlushEventPending()
	{
		if (_eventPending.Count == 0)
		{
			return;
		}
		try
		{
			var roads = new List<Track>();
			var rails = new List<Track>();
			var conveyors = new List<Track>();
			foreach (var track in _eventPending)
			{
				if (track == null || !track.IsBuilt)
				{
					continue;
				}
				if (track is Road)
				{
					roads.Add(track);
				}
				else if (track is Rail)
				{
					rails.Add(track);
				}
				else if (track is Conveyor)
				{
					conveyors.Add(track);
				}
			}
			_eventPending.Clear();
			if (roads.Count > 0)
			{
				TrackBuildSync.ReportRebuild(TrackKind.Road, roads);
			}
			if (rails.Count > 0)
			{
				TrackBuildSync.ReportRebuild(TrackKind.Rail, rails);
			}
			if (conveyors.Count > 0)
			{
				TrackBuildSync.ReportRebuild(TrackKind.Conveyor, conveyors);
			}
		}
		catch (Exception ex)
		{
			_eventPending.Clear();
			MpLog.Swallowed("TrackRebuildSync.FlushEventPending", ex);
		}
	}

	internal static bool Prefix(object tracksToBuild, object tracksToRemove, ref bool result, out bool report)
	{
		report = false;
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || ModEntry.ReplayingJournal || _depth > 0)
			{
				return true;
			}
			var toBuild = tracksToBuild as IList;
			var toRemove = tracksToRemove as IList;
			// только чистый снос: стройку городом (TryBuildImmediately) рассылает CityGrowthSync
			bool pureRemoval = toRemove != null && toRemove.Count > 0 && (toBuild == null || toBuild.Count == 0);
			if (!pureRemoval)
			{
				return true;
			}
			// трассировка только перехватываемых вызовов (чистый снос): рост городов зовёт
			// TryRebuildImmediately на каждую дорогу, и трассировка до фильтра заливала лог
			MpLog.Dbg($"TRACK-REBUILD prefix: remove={toRemove.Count}");
			if (!net.IsHost)
			{
				// применение сетевого сообщения или собственная стройка путей — не действие игрока
				if (DemolitionSync.SuppressSend || TrackBuildSync.BuildingTracks)
				{
					return true;
				}
				if (CompanyRegistry.IsSeparate)
				{
					var targets = new List<Building>();
					foreach (object item in toRemove)
					{
						if (item is Building building)
						{
							targets.Add(building);
						}
					}
					// Remove перехватывает RemovalFlow: цели уходят в план сноса хоста
					foreach (var building in targets)
					{
						building.Remove();
					}
					result = true;
					return false;
				}
			}
			_depth++;
			report = true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackRebuildSync.Prefix failed: {ex.Message}");
		}
		return true;
	}

	internal static void Postfix(TrackKind kind, object tracksToBuild, bool result, bool report)
	{
		if (!report)
		{
			return;
		}
		_depth = Math.Max(0, _depth - 1);
		try
		{
			if (!result || tracksToBuild is not IList built)
			{
				return;
			}
			var pieces = new List<Track>();
			foreach (object item in built)
			{
				if (item is Track track && track.IsBuilt)
				{
					pieces.Add(track);
				}
			}
			TrackBuildSync.ReportRebuild(kind, pieces);
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackRebuildSync.Postfix failed: {ex.Message}");
		}
	}

	internal static Exception Finalizer(Exception exception, bool report)
	{
		// исключение в оригинале: Postfix не выполнится, глубина не должна залипнуть
		if (exception != null && report)
		{
			_depth = Math.Max(0, _depth - 1);
		}
		return exception;
	}

	/// <summary>Хост, раздельные компании: снос пути от клиента — через перестройщик игры, как
	/// у инструмента сноса, чтобы встали заглушки/повороты (их разошлёт Postfix). Что
	/// перестройщик не снёс (занято, отказ) — останется простому сносу вызывающего.</summary>
	internal static void RemoveTracksWithRebuild(BuildingRefDto[] obstacles)
	{
		try
		{
			if (obstacles == null || obstacles.Length == 0)
			{
				return;
			}
			var roads = new List<Road>();
			var rails = new List<Rail>();
			var conveyors = new List<Conveyor>();
			foreach (var building in BuildCapture.FindByRefs(obstacles))
			{
				// куски-дети (станция, депо, мост) сносятся вместе с родителем — не трогаем
				if (building == null || !building.IsBuilt || building.Parent != null)
				{
					continue;
				}
				switch (building)
				{
					case Road road:
						roads.Add(road);
						break;
					case Rail rail:
						rails.Add(rail);
						break;
					case Conveyor conveyor:
						conveyors.Add(conveyor);
						break;
				}
			}
			NoteForRollback(roads);
			NoteForRollback(rails);
			NoteForRollback(conveyors);
			if (roads.Count > 0 && !LazyManager<RoadRebuilder>.Current.TryRemoveImmediately(roads))
			{
				MpLog.Info("TRACK-REBUILD: road removal via rebuilder refused — plain removal");
			}
			if (rails.Count > 0 && !LazyManager<RailRebuilder>.Current.TryRemoveImmediately(rails))
			{
				MpLog.Info("TRACK-REBUILD: rail removal via rebuilder refused — plain removal");
			}
			if (conveyors.Count > 0 && !LazyManager<ConveyorRebuilder>.Current.TryRemoveImmediately(conveyors))
			{
				MpLog.Info("TRACK-REBUILD: conveyor removal via rebuilder refused — plain removal");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackRebuildSync.RemoveTracksWithRebuild failed (plain removal follows): {ex.Message}");
		}
	}

	private static void NoteForRollback<T>(List<T> tracks) where T : Track
	{
		foreach (var track in tracks)
		{
			MutationJournal.NoteRemovedBuilding(BuildCapture.RefOf(track), track);
		}
	}
}

[HarmonyPatch(typeof(TrackRebuilder<RoadRebuilder, Road>), "TryRebuildImmediately")]
public static class RoadRebuilder_TryRebuildImmediately_Patch
{
	private static bool Prefix(object __instance, object tracksToBuild, object tracksToRemove, ref bool __result, out bool __state)
	{
		__state = false;
		return __instance is not RoadRebuilder || TrackRebuildSync.Prefix(tracksToBuild, tracksToRemove, ref __result, out __state);
	}

	private static void Postfix(object tracksToBuild, bool __result, bool __state)
	{
		TrackRebuildSync.Postfix(TrackKind.Road, tracksToBuild, __result, __state);
	}

	private static Exception Finalizer(Exception __exception, bool __state)
	{
		return TrackRebuildSync.Finalizer(__exception, __state);
	}
}

[HarmonyPatch(typeof(TrackRebuilder<RailRebuilder, Rail>), "TryRebuildImmediately")]
public static class RailRebuilder_TryRebuildImmediately_Patch
{
	private static bool Prefix(object __instance, object tracksToBuild, object tracksToRemove, ref bool __result, out bool __state)
	{
		__state = false;
		return __instance is not RailRebuilder || TrackRebuildSync.Prefix(tracksToBuild, tracksToRemove, ref __result, out __state);
	}

	private static void Postfix(object tracksToBuild, bool __result, bool __state)
	{
		TrackRebuildSync.Postfix(TrackKind.Rail, tracksToBuild, __result, __state);
	}

	private static Exception Finalizer(Exception __exception, bool __state)
	{
		return TrackRebuildSync.Finalizer(__exception, __state);
	}
}

[HarmonyPatch(typeof(TrackRebuilder<ConveyorRebuilder, Conveyor>), "TryRebuildImmediately")]
public static class ConveyorRebuilder_TryRebuildImmediately_Patch
{
	private static bool Prefix(object __instance, object tracksToBuild, object tracksToRemove, ref bool __result, out bool __state)
	{
		__state = false;
		return __instance is not ConveyorRebuilder || TrackRebuildSync.Prefix(tracksToBuild, tracksToRemove, ref __result, out __state);
	}

	private static void Postfix(object tracksToBuild, bool __result, bool __state)
	{
		TrackRebuildSync.Postfix(TrackKind.Conveyor, tracksToBuild, __result, __state);
	}

	private static Exception Finalizer(Exception __exception, bool __state)
	{
		return TrackRebuildSync.Finalizer(__exception, __state);
	}
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Синхронизация кусков-замен после сноса путей (заглушка на конце, поворот развилки).
// Раньше здесь были Harmony-патчи на generic TrackRebuilder<...>.TryRebuildImmediately,
// но обновление 25.12 добавило внутрь shared-generic вызов LevelCrossing.CanRemove<T>,
// и пропатченный Mono generic-код стал падать при создании города (CityRoadSpawner).
// Оставляем только безопасный путь-событие BuildingBuilt → OnTrackBuilt → FlushEventPending:
// он ловит replacements на обеих сторонах без патча generic-метода. Правило раздельных компаний
// (снос гостя ждёт хоста) держат патчи обычных классов инструмента сноса — см. DeferRemovalToHost.
internal static class TrackRebuildSync
{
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
			if (net == null || !net.IsActive || ModEntry.ReplayingJournal || DemolitionSync.SuppressSend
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
			// у пачки одна компания на всех, поэтому куски разных компаний уходят порознь
			var batches = _eventPending.Where(track => track != null && track.IsBuilt)
				.GroupBy(track => (Kind: KindOf(track), track.Company)).ToList();
			_eventPending.Clear();
			foreach (var batch in batches)
			{
				TrackBuildSync.ReportRebuild(batch.Key.Kind, batch.ToList());
			}
		}
		catch (Exception ex)
		{
			_eventPending.Clear();
			MpLog.Swallowed("TrackRebuildSync.FlushEventPending", ex);
		}
	}

	private static TrackKind KindOf(Track track)
	{
		return track is Road ? TrackKind.Road : track is Rail ? TrackKind.Rail : TrackKind.Conveyor;
	}

	/// <summary>Хост, раздельные компании: снос пути от клиента — через перестройщик игры, как
	/// у инструмента сноса, чтобы встали заглушки/повороты (уйдут гостям следующим кадром). Что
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
			RemoveAndReport(roads, (built, removed) => LazyManager<RoadRebuilder>.Current.TryRebuildImmediately(built, removed));
			RemoveAndReport(rails, (built, removed) => LazyManager<RailRebuilder>.Current.TryRebuildImmediately(built, removed));
			RemoveAndReport(conveyors, (built, removed) => LazyManager<ConveyorRebuilder>.Current.TryRebuildImmediately(built, removed));
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackRebuildSync.RemoveTracksWithRebuild failed (plain removal follows): {ex.Message}");
		}
	}

	// Замены ставятся внутри применения чужой команды, где ловец построек молчит: без явной
	// отправки у гостей оставались прежние соседи
	private static void RemoveAndReport<T>(List<T> tracks, Func<List<T>, List<T>, bool> rebuild) where T : Track
	{
		if (tracks.Count == 0)
		{
			return;
		}
		var replacements = new List<T>();
		if (!rebuild(replacements, tracks))
		{
			MpLog.Info($"TRACK-REBUILD: {typeof(T).Name} removal via rebuilder refused — plain removal");
			return;
		}
		// ничьи куски рассылает рост городов
		_eventPending.AddRange(replacements.Where(track => track.Parent == null && track.Company != null));
	}

	/// <summary>Гость в раздельных компаниях: снос пути ждёт решения хоста, поэтому замены соседей
	/// локально не строятся — их поставит хост, применяя снос. Иначе они вставали поверх ещё стоящих
	/// кусков, уходили хосту с чужой компанией и возвращались отказом «компания ещё не назначена».
	/// true — цели переданы хосту, перестройщик игры запускать нельзя.</summary>
	internal static bool DeferRemovalToHost(IList targets)
	{
		try
		{
			var net = ModEntry.Net;
			if (targets == null || net == null || !net.IsActive || net.IsHost || !CompanyRegistry.IsSeparate
				|| ModEntry.ReplayingJournal || DemolitionSync.SuppressSend || TrackBuildSync.BuildingTracks)
			{
				return false;
			}
			var buildings = new List<Building>();
			foreach (object target in targets)
			{
				if (target is Building building)
				{
					buildings.Add(building);
				}
			}
			// Remove перехватывает RemovalFlow: цели уходят в план сноса хоста
			foreach (var building in buildings)
			{
				building.Remove();
			}
			return buildings.Count > 0;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrackRebuildSync.DeferRemovalToHost failed: {ex.Message}");
			return false;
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

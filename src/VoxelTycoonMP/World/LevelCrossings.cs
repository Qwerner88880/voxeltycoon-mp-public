using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Железнодорожные переезды (обновление 25.12.2026). Игра складывает переезд сама, когда рядом стоят
// все его куски (две дороги и три рельса), поэтому по сети он не передаётся: у каждой стороны он
// появляется вместе с последним куском. Отдельно от кусков живут две вещи, которые мод обязан
// повторить: надбавка к цене (инструмент игры берёт её при постройке и возвращает при сносе) и
// предупреждение о поезде — его подаёт тик движения, которого у гостя нет.
// Типы переезда в игре internal, поэтому обращение к ним — отражением; имена сверяет patchtest (Bound)
internal static class LevelCrossings
{
	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	// Train.OnMoving ищет переезды впереди с тем же шагом (LevelCrossing.ScanInterval)
	private const float ScanInterval = 0.1f;

	private static readonly PropertyInfo Section = typeof(Track).GetProperty("CrossingSection", Any);

	private static readonly PropertyInfo Roads = Section?.PropertyType.GetProperty("Roads", Any);

	private static readonly PropertyInfo Rails = Section?.PropertyType.GetProperty("Rails", Any);

	private static readonly Func<Road, double> Surcharge = Section?.PropertyType.GetMethod("GetSurcharge", Any)
		?.CreateDelegate(typeof(Func<Road, double>)) as Func<Road, double>;

	private static readonly Func<RoadManager, ICollection> All = typeof(RoadManager).GetProperty("Crossings", Any)
		?.GetGetMethod(nonPublic: true)?.CreateDelegate(typeof(Func<RoadManager, ICollection>)) as Func<RoadManager, ICollection>;

	private static readonly Func<Train, TrackPosition, bool, bool, bool> WarnCrossings = typeof(Train).GetMethod("WarnCrossings", Any)
		?.CreateDelegate(typeof(Func<Train, TrackPosition, bool, bool, bool>)) as Func<Train, TrackPosition, bool, bool, bool>;

	/// <summary>Возврат надбавки самой игрой (RemoveHelper): считает его по первой дороге или первому рельсу переезда.</summary>
	internal static readonly Action<PriceCounter, Track> AddCrossingRefund = typeof(RemoveHelper).GetMethod("AddCrossingRefund", Any)
		?.CreateDelegate(typeof(Action<PriceCounter, Track>)) as Action<PriceCounter, Track>;

	// все члены игры нашлись: пропажа после обновления означает бесплатный переезд и поздний шлагбаум
	internal static bool Bound => Section != null && Roads != null && Rails != null && Surcharge != null
		&& All != null && WarnCrossings != null;

	/// <summary>Надбавка за переезд, который сложился постройкой этого куска; 0 — не сложился.
	/// Звать сразу после Build: переезд появляется вместе с последним своим куском, а у остальных
	/// четырёх в этот момент он ещё не стоял — одна надбавка на переезд получается сама.</summary>
	internal static double SurchargeCompletedBy(Building built)
	{
		object section = SectionOf(built);
		return section != null ? Surcharge(PiecesOf(section, Roads)[0] as Road) : 0.0;
	}

	/// <summary>Возврат надбавки за переезд, который исчезнет со сносом этого куска, и компания, которой
	/// он положен: та, чей кусок поставлен последним, — она переезд и оплачивала. Правило и сумма — как в
	/// RemoveHelper.AddCrossingRefund, но по ЛЮБОМУ куску: снос гостя приходит по одному куску, и к
	/// приходу того, по которому считает игра, переезда уже нет. Чужой кусок надбавку не возвращает.
	/// counted — переезды, уже посчитанные в этой операции.</summary>
	internal static double RefundFor(Building building, HashSet<object> counted, out Company payer)
	{
		payer = null;
		object section = SectionOf(building);
		if (section == null || !counted.Add(section))
		{
			return 0.0;
		}
		Track[] roads = PiecesOf(section, Roads);
		Track newest = Newest(roads, Newest(PiecesOf(section, Rails), null));
		payer = newest.Company;
		if (payer == null || building.Company != null && building.Company != payer)
		{
			return 0.0;
		}
		// без подмены текущей компании игра вернула бы цену со знаком платы, как за чужое
		using (ScopedCompany.Push(payer))
		{
			return 0.0 - RemoveHelper.GetRemovePrice(payer, newest.BuildTime, Surcharge(roads[0] as Road));
		}
	}

	/// <summary>Гость: предупредить переезды перед поездом, как это делает Train.OnMoving у хоста, — тем же
	/// методом игры и с тем же шагом. Без этого шлагбаум у гостя закрывался, когда поезд уже на переезде.
	/// Меняется только шлагбаум: машины у гостя ставит хост. Маршрута впереди гость не знает (его путь —
	/// только занятый поездом участок), поэтому смотрит до первой развилки.</summary>
	internal static void WarnAhead(Train train)
	{
		try
		{
			var roads = LazyManager<RoadManager>.Current;
			// на IsFlipping не смотреть: гость, загрузивший мир посреди разворота, хранит его до конца
			// сессии (снимает его только движение у хоста), и шлагбаумы перед этим поездом молчали
			if (!Bound || roads == null || All(roads).Count == 0 || !(train.Velocity > 0f) || train.IsWrecked)
			{
				return;
			}
			// раз в ScanInterval: кадр, в котором началась новая десятая секунды
			if (Mathf.FloorToInt(Time.time / ScanInterval) == Mathf.FloorToInt((Time.time - Time.deltaTime) / ScanInterval))
			{
				return;
			}
			WarnCrossings(train, train.FrontBound, true, false);
		}
		catch (Exception ex)
		{
			// кадровый путь: повторные сбои глушит Swallowed; без предупреждения шлагбаум закроется по факту
			MpLog.Swallowed("LevelCrossings.WarnAhead", ex);
		}
	}

	// все переезды мира (для стенда)
	internal static ICollection Sections()
	{
		return ((IDictionary)All(LazyManager<RoadManager>.Current)).Values;
	}

	internal static object SectionOf(Building building)
	{
		return building is Track track && Bound ? Section.GetValue(track, null) : null;
	}

	private static Track[] PiecesOf(object section, PropertyInfo pieces)
	{
		return (Track[])pieces.GetValue(section, null);
	}

	private static Track Newest(Track[] pieces, Track newest)
	{
		for (int i = 0; i < pieces.Length; i++)
		{
			if (newest == null || pieces[i].BuildTime > newest.BuildTime)
			{
				newest = pieces[i];
			}
		}
		return newest;
	}
}

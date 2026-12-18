using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Мировые границы доступной области в XZ. Верхняя граница ИСКЛЮЧИТЕЛЬНАЯ
/// в единицах ячеек → поставщик обязан передавать span уже с +1 (граница «до последней
/// ячейки включительно»). MINIMAP_PLAN §6.2: размер региона не хардкодится, Area — мировые ячейки.</summary>
public struct MapViewRect
{
	public float MinX;

	public float MinZ;

	public float MaxX;

	public float MaxZ;

	public float SpanX => MaxX - MinX;

	public float SpanZ => MaxZ - MinZ;

	public float CenterX => (MinX + MaxX) * 0.5f;

	public float CenterZ => (MinZ + MaxZ) * 0.5f;

	public bool IsValid => MapViewTransform.IsFinite(MinX)
		&& MapViewTransform.IsFinite(MinZ)
		&& MapViewTransform.IsFinite(MaxX)
		&& MapViewTransform.IsFinite(MaxZ)
		&& MaxX >= MinX
		&& MaxZ >= MinZ;
}

/// <summary>Желаемый вид карты: центр в мировых XZ, Size = половина ВЕРТИКАЛЬНОГО охвата
/// (ortho Size), aspect = W/H viewport.</summary>
public struct MapView
{
	public float CenterX;

	public float CenterZ;

	public float Size;

	public float Aspect;

	public bool IsFinite => MapViewTransform.IsFinite(CenterX)
		&& MapViewTransform.IsFinite(CenterZ)
		&& MapViewTransform.IsFinite(Size)
		&& Size > 0f
		&& MapViewTransform.IsFinite(Aspect)
		&& Aspect > 0f;
}

/// <summary>Чистая математика вида карты (MINIMAP_PLAN §6): world XZ ↔ UV, fit, zoom-at-cursor,
/// pan, clamp границ, видимость в круге/прямоугольнике. Без Unity-синглтонов — тестируется
/// самотестом без запуска мира. North-up: +X вправо, +Z вверх; конвенция координат ЕДИНСТВЕННАЯ —
/// UGUI (Y ВВЕРХ, как PointerEventData/RectTransform). Жесты полной карты выключены вместе с
/// ней (FullMapEnabled=false), математика проверяется самотестом — дублей нет.
/// Contains*Px — только самотест: живая обрезка меток — RectTransform канваса.</summary>
public static class MapViewTransform
{
	/// <summary>Исходный отступ fit (5%) — план §6.2: отступ, а не неизменяемое правило.</summary>
	private const float FitMargin = 1.05f;

	/// <summary>Насколько центр может выйти за «мир + полэкрана» при панорамировании.</summary>
	private const float PanOvershootUnits = 16f;

	public static bool IsFinite(float v)
	{
		return !float.IsNaN(v) && !float.IsInfinity(v);
	}

	/// <summary>UV без clamp: точки вне [0,1] остаются вне — план §6.1 (никакого сброса на границу).</summary>
	public static Vector2 WorldToUv(in MapView v, float x, float z)
	{
		float worldWidth = 2f * v.Size * v.Aspect;
		float worldHeight = 2f * v.Size;
		return new Vector2(0.5f + (x - v.CenterX) / worldWidth, 0.5f + (z - v.CenterZ) / worldHeight);
	}

	private static Vector2 UvToWorld(in MapView v, float u, float vv)
	{
		float worldWidth = 2f * v.Size * v.Aspect;
		float worldHeight = 2f * v.Size;
		return new Vector2(v.CenterX + (u - 0.5f) * worldWidth, v.CenterZ + (vv - 0.5f) * worldHeight);
	}

	/// <summary>fit доступной области: вся область внутри вида + отступ. Для вырожденных
	/// (нулевая ширина/высота/пусто) — конечный положительный размер, не NaN.</summary>
	public static float FitSize(in MapViewRect r, float aspect)
	{
		if (aspect <= 0f || !IsFinite(aspect) || !r.IsValid)
		{
			return 1f;
		}
		float fittedSize = Mathf.Max(r.SpanZ * 0.5f, r.SpanX / (2f * aspect)) * FitMargin;
		if (!IsFinite(fittedSize) || fittedSize <= 0f)
		{
			fittedSize = 1f;
		}
		return fittedSize;
	}

	/// <summary>Минимальный (самый близкий) зум и максимальный (обзор) в мировых единицах,
	/// вычисляются из размера мира — план §6.2, не хардкод абсолютных значений. Пол 2f —
	/// жёсткий предел близости: на крошечных областях обзор расширяется до него,
	/// поэтому minAllowed ≤ maxAllowed всегда.</summary>
	public static void ZoomLimits(in MapViewRect r, float aspect, out float minAllowed, out float maxAllowed)
	{
		float fittedSize = FitSize(in r, aspect);
		minAllowed = Mathf.Clamp(fittedSize / 256f, 2f, 64f);
		maxAllowed = Mathf.Max(fittedSize * 1.5f, minAllowed);
	}

	public static MapView FitView(in MapViewRect r, float aspect)
	{
		MapView fitted = default;
		fitted.CenterX = r.IsValid ? r.CenterX : 0f;
		fitted.CenterZ = r.IsValid ? r.CenterZ : 0f;
		fitted.Size = FitSize(in r, aspect);
		fitted.Aspect = (aspect > 0f && IsFinite(aspect)) ? aspect : 1f;
		return fitted;
	}

	/// <summary>Ограничение центра: ось, где viewport шире мира, центрируется по миру;
	/// иначе — небольшой отступ за границы. Не вызывает деления на ноль при Span=0.</summary>
	public static MapView ClampCenter(in MapView v, in MapViewRect r)
	{
		var clamped = v;
		if (!r.IsValid)
		{
			return clamped;
		}
		float halfWidth = v.Size * v.Aspect;
		float overshoot = Mathf.Min(PanOvershootUnits, Mathf.Max(r.SpanX, r.SpanZ) * 0.05f);
		if (r.SpanX <= halfWidth * 2f)
		{
			clamped.CenterX = r.CenterX;
		}
		else
		{
			clamped.CenterX = Mathf.Clamp(v.CenterX, r.MinX + halfWidth - overshoot, r.MaxX - halfWidth + overshoot);
		}
		if (r.SpanZ <= v.Size * 2f)
		{
			clamped.CenterZ = r.CenterZ;
		}
		else
		{
			clamped.CenterZ = Mathf.Clamp(v.CenterZ, r.MinZ + v.Size - overshoot, r.MaxZ - v.Size + overshoot);
		}
		return clamped;
	}

	/// <summary>Зум с сохранением мировой точки-якоря на её экранных UV: c' = a − (u − 0.5)·2·s'·Aspect.
	/// Якорь a = UvToWorld от DISPLAY-вида (что видно сейчас), а формула применяется
	/// к ЖЕЛАЕМОМУ виду — виды могут различаться (рендер догоняет), якорь всё равно
	/// остаётся под тем же UV. u/vv не валидируются (живой путь даёт Clamp01);
	/// невалидные Size/newSize → вид без изменений. clamp применяется ОТДЕЛЬНО (затем ClampCenter).</summary>
	private static MapView ZoomAtUv(in MapView v, Vector2 anchor, float u, float vv, float newSize)
	{
		var zoomed = v;
		if (v.Size <= 0f || !IsFinite(v.Size) || !IsFinite(newSize) || newSize <= 0f)
		{
			return zoomed;
		}
		zoomed.CenterX = anchor.x - (u - 0.5f) * (2f * newSize * v.Aspect);
		zoomed.CenterZ = anchor.y - (vv - 0.5f) * (2f * newSize);
		zoomed.Size = newSize;
		return zoomed;
	}

	/// <summary>Пан UGUI-дельтой (PointerEventData.delta, Y ВВЕРХ): мировое смещение центра
	/// по принципу «мир едет за мышью» — драг вправо (dx>0) даёт смещение влево, драг вверх
	/// (dy>0) — на юг. Масштаб считается от вида, который пользователь ВИДИТ (display),
	/// а смещение применяется вызывающим к ЖЕЛАЕМОМУ виду.
	/// w/h ≤ 0 → нулевое смещение.</summary>
	private static Vector2 UguiPanWorldDelta(in MapView scaleFrom, float w, float h, float dxPx, float dyPx)
	{
		if (w <= 0f || h <= 0f)
		{
			return Vector2.zero;
		}
		return new Vector2(
			-dxPx * (2f * scaleFrom.Size * scaleFrom.Aspect) / w,
			-dyPx * (2f * scaleFrom.Size) / h);
	}

	/// <summary>Видимость в прямоугольном viewport: точка в пикселях + радиус метки.
	/// Только самотест: живая обрезка меток — RectTransform канваса (ось Y симметрична, конвенция не важна).</summary>
	private static bool ContainsRectPx(float px, float py, float w, float h, float markerRadiusPx)
	{
		if (px >= 0f - markerRadiusPx && px <= w + markerRadiusPx && py >= 0f - markerRadiusPx)
		{
			return py <= h + markerRadiusPx;
		}
		return false;
	}

	/// <summary>Видимость в круге мини-карты: расстояние от центра виджета с учётом радиуса метки.
	/// Только самотест: живая обрезка меток — RectTransform канваса.</summary>
	private static bool ContainsCirclePx(float cxPx, float cyPx, float radiusPx, float px, float py, float markerRadiusPx)
	{
		float dx = px - cxPx;
		float dy = py - cyPx;
		return dx * dx + dy * dy <= (radiusPx + markerRadiusPx) * (radiusPx + markerRadiusPx);
	}

	/// <summary>Самотест чистой математики (план §13 «Автоматические»): round-trip, направления,
	/// fit вырожденных случаев, аспекты, zoom-at-anchor, pan, видимость. Запускается один раз
	/// при первом доступном мире. Возвращает число проваленных проверок: 0 — успешный прогон
	/// (сбойный отличим от успешного по значению); детали — в MpLog, без UI.</summary>
	public static int RunSelfTest(bool logPerTest = false)
	{
		var failures = new List<string>();
		int checkCount = 0;
		void check(string name, bool ok)
		{
			checkCount++;
			if (!ok)
			{
				failures.Add(name);
			}
			if (logPerTest)
			{
				MpLog.Dbg($"MAPSELFTEST {(ok ? "ok " : "FAIL ")}{name}");
			}
		}
		var world = new MapViewRect
		{
			MinX = -40f,
			MinZ = -70f,
			MaxX = 570f,
			MaxZ = 525f
		};
		var view = FitView(in world, 16f / 9f);
		// 1) round-trip: центр, углы, отрицательные и большие координаты
		var roundTrip = UvToWorld(in view, WorldToUv(in view, 265f, 228f).x, WorldToUv(in view, 265f, 228f).y);
		check("roundtrip-center", Mathf.Abs(roundTrip.x - 265f) < 0.01f && Mathf.Abs(roundTrip.y - 228f) < 0.01f);
		var cornerWorld = UvToWorld(in view, 0f, 0f);
		var cornerUv = WorldToUv(in view, cornerWorld.x, cornerWorld.y);
		check("roundtrip-corner00", Mathf.Abs(cornerUv.x) < 1E-05f && Mathf.Abs(cornerUv.y) < 1E-05f);
		var extremeUv = WorldToUv(in view, -5000f, 9000f);
		var extremeWorld = UvToWorld(in view, extremeUv.x, extremeUv.y);
		check("roundtrip-extremes", Mathf.Abs(extremeWorld.x + 5000f) < 0.5f && Mathf.Abs(extremeWorld.y - 9000f) < 0.5f);
		// 2) направления в единственной конвенции файла (UGUI, v растёт вверх — как RectTransform):
		// +Z — вверх, +X — вправо
		check("dir-z-up",
			WorldToUv(in view, view.CenterX, view.CenterZ + view.Size).y > 0.99f
			&& WorldToUv(in view, view.CenterX, view.CenterZ - view.Size).y < 0.01f);
		check("dir-x-right", WorldToUv(in view, view.CenterX + view.Size * view.Aspect, view.CenterZ).x > 0.99f);
		// 3) fit: вся область внутри при аспектах 1:1, 16:9, 21:9, 32:9. Отступ 1.05
		// оставляет поле ~2.4% с каждой стороны, связующая ось занимает ~95.2% вида.
		float[] aspectRatios = new float[] { 1f, 16f / 9f, 21f / 9f, 32f / 9f };
		foreach (float aspectRatio in aspectRatios)
		{
			var fittedView = FitView(in world, aspectRatio);
			var minUv = WorldToUv(in fittedView, world.MinX, world.MinZ);
			var maxUv = WorldToUv(in fittedView, world.MaxX, world.MaxZ);
			bool coversBounds = minUv.x >= -0.001f && minUv.y >= -0.001f && maxUv.x <= 1.001f && maxUv.y <= 1.001f;
			bool fitsTightly = minUv.x <= 0.05f && maxUv.x >= 0.95f || minUv.y <= 0.05f && maxUv.y >= 0.95f;
			check($"fit-covers-aspect-{aspectRatio:0.##}", coversBounds && fitsTightly);
		}
		// 4) вырожденные границы: одна ячейка, нулевой span, невалидный rect — конечный размер, без NaN
		var tinyBounds = new MapViewRect
		{
			MinX = 5f,
			MinZ = 5f,
			MaxX = 6f,
			MaxZ = 6f
		};
		float singleCellSize = FitSize(in tinyBounds, 1f);
		check("fit-single-cell", IsFinite(singleCellSize) && singleCellSize > 0f && singleCellSize <= 2f);
		var zeroSpanBounds = new MapViewRect
		{
			MinX = 5f,
			MinZ = 5f,
			MaxX = 5f,
			MaxZ = 5f
		};
		float zeroSpanSize = FitSize(in zeroSpanBounds, 1.7777778f);
		check("fit-zero-span", IsFinite(zeroSpanSize) && zeroSpanSize > 0f);
		// Невалидный rect — NaN поля или инвертированные границы: именно они включают
		// ранний возврат FitSize по !r.IsValid (default-инстанс валиден — это zero-span в нуле).
		var nanBounds = new MapViewRect
		{
			MinX = float.NaN,
			MinZ = -70f,
			MaxX = 570f,
			MaxZ = 525f
		};
		var invertedBounds = new MapViewRect
		{
			MinX = 570f,
			MinZ = -70f,
			MaxX = -40f,
			MaxZ = 525f
		};
		float nanSize = FitSize(in nanBounds, 1f);
		float invertedSize = FitSize(in invertedBounds, 1f);
		check("fit-invalid-rect", !nanBounds.IsValid && !invertedBounds.IsValid
			&& IsFinite(nanSize) && nanSize > 0f && IsFinite(invertedSize) && invertedSize > 0f);
		// 4b) лимиты зума согласованы на любых границах: пол 2f не инвертирует диапазон
		ZoomLimits(in tinyBounds, 1f, out var tinyMin, out var tinyMax);
		check("zoom-limits-ordered-tiny", tinyMin <= tinyMax);
		ZoomLimits(in nanBounds, 1f, out var invalidMin, out var invalidMax);
		check("zoom-limits-ordered-invalid", invalidMin <= invalidMax);
		// 5) zoom-at-anchor — живая последовательность жеста колеса (UvToWorld якоря →
		// ZoomAtUv): точка под курсором остаётся под тем же UV ДО clamp (зум вдали от краёв)
		float anchorU = 0.7f;
		float anchorVv = 0.6f;
		var anchorWorld = UvToWorld(in view, anchorU, anchorVv);
		var zoomed = ZoomAtUv(in view, anchorWorld, anchorU, anchorVv, view.Size * 0.5f);
		var anchorAfterZoom = WorldToUv(in zoomed, anchorWorld.x, anchorWorld.y);
		check("zoom-keeps-anchor",
			Mathf.Abs(anchorAfterZoom.x - anchorU) < 1E-04f && Mathf.Abs(anchorAfterZoom.y - anchorVv) < 1E-04f);
		// якорь взят от DISPLAY-вида, зум применяется к ОТЛИЧАЮЩЕМУСЯ желаемому (рендер
		// догоняет после предыдущего пана) — якорь всё равно остаётся под тем же UV
		var laggedDesired = view;
		laggedDesired.CenterX += 30f;
		laggedDesired.CenterZ -= 20f;
		var zoomedLag = ZoomAtUv(in laggedDesired, anchorWorld, anchorU, anchorVv, view.Size * 0.5f);
		var anchorInLag = WorldToUv(in zoomedLag, anchorWorld.x, anchorWorld.y);
		check("zoom-keeps-anchor-lagged",
			Mathf.Abs(anchorInLag.x - anchorU) < 1E-04f && Mathf.Abs(anchorInLag.y - anchorVv) < 1E-04f);
		// 6) pan UGUI-дельтой (Y ВВЕРХ — PointerEventData.delta, как живой драг):
		// 100px вправо = смещение центра влево ровно на долю охвата; драг вверх (+dy) = вид на юг
		var panDelta = UguiPanWorldDelta(in view, 800f, 600f, 100f, 0f);
		float expectedPan = 2f * view.Size * view.Aspect / 800f * 100f;
		check("pan-px-to-world", Mathf.Abs(panDelta.x + expectedPan) < 1E-04f && Mathf.Abs(panDelta.y) < 1E-06f);
		var upwardPanDelta = UguiPanWorldDelta(in view, 800f, 600f, 0f, 50f);
		check("pan-drag-up-moves-view-south", upwardPanDelta.y < 0f && Mathf.Abs(upwardPanDelta.x) < 1E-06f);
		// 7) clamp: viewport шире мира центрируется; выход за границы ограничен отступом
		var clampBounds = new MapViewRect
		{
			MinX = 0f,
			MinZ = 0f,
			MaxX = 100f,
			MaxZ = 100f
		};
		MapView oversizedView = default;
		oversizedView.CenterX = 500f;
		oversizedView.CenterZ = 500f;
		oversizedView.Size = 500f;
		oversizedView.Aspect = 1f;
		var centeredView = ClampCenter(in oversizedView, in clampBounds);
		check("clamp-oversize-centers", Mathf.Abs(centeredView.CenterX - 50f) < 0.01f && Mathf.Abs(centeredView.CenterZ - 50f) < 0.01f);
		MapView outsideView = default;
		outsideView.CenterX = 5000f;
		outsideView.CenterZ = 0f;
		outsideView.Size = 30f;
		outsideView.Aspect = 1f;
		var clampedView = ClampCenter(in outsideView, in clampBounds);
		check("clamp-overshoot-bounded", clampedView.CenterX <= 100f - 30f + 5f + 0.01f);
		// 8) видимость: круг и прямоугольник с радиусом метки
		check("contains-rect-margin", ContainsRectPx(-3f, 300f, 800f, 600f, 4f) && !ContainsRectPx(-6f, 300f, 800f, 600f, 4f));
		check("contains-circle", ContainsCirclePx(80f, 80f, 70f, 100f, 80f, 0f)
			&& !ContainsCirclePx(80f, 80f, 70f, 151f, 80f, 0f)
			&& ContainsCirclePx(80f, 80f, 70f, 148f, 80f, 3f));
		// 9) NaN/∞ отбрасываются
		check("nan-rejected", !new MapView
		{
			CenterX = float.NaN,
			CenterZ = 0f,
			Size = 10f,
			Aspect = 1f
		}.IsFinite && !new MapView
		{
			CenterX = 0f,
			CenterZ = 0f,
			Size = float.PositiveInfinity,
			Aspect = 1f
		}.IsFinite);
		if (failures.Count > 0)
		{
			MpLog.Error($"MAPSELFTEST: {failures.Count}/{checkCount} FAIL: {string.Join(", ", failures)}");
		}
		else
		{
			MpLog.Info($"MAPSELFTEST: {checkCount}/{checkCount} PASS");
		}
		// Число провалов, а не общее число проверок: 0 однозначно означает успешный прогон.
		return failures.Count;
	}
}

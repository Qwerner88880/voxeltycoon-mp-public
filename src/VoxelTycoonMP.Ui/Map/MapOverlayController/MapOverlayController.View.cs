using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Геометрия вида: границы мира, аспект вьюпорта, uv-окно 1/1.6, FitAll/GoHome.
// Полная карта выключена (FullMapEnabled=false, Session.cs): из файла живы только
// TickBounds/TryWorldBounds/LocalCameraXZ (мини-карта); DefaultBounds/FullViewportAspect/
// ViewportScreenRect/CurrentDisplayView/FitAll/GoHome — полнокартные пути и в текущей
// сборке не исполняются (OpenFull отсекается флагом, IsFullOpen() всегда false).
internal static partial class MapOverlayController
{
	/// <summary>Границы доступного мира по Region.Area (мировые Xz-ячейки, только Unlocked,
	/// верх включительно +1 — паттерн пробы Этапа 0). Пересчитываются периодически:
	/// разблокировка региона расширяет границы (§6.2), вид остаётся — только clamp.</summary>
	private static void TickBounds()
	{
		if (Time.unscaledTime < _nextBoundsCheckAt)
		{
			return;
		}
		_nextBoundsCheckAt = Time.unscaledTime + 5f;
		if (TryWorldBounds(out var bounds)
			&& (!_boundsValid
				|| Math.Abs(bounds.MinX - _bounds.MinX) > 0.5f
				|| Math.Abs(bounds.MinZ - _bounds.MinZ) > 0.5f
				|| Math.Abs(bounds.MaxX - _bounds.MaxX) > 0.5f
				|| Math.Abs(bounds.MaxZ - _bounds.MaxZ) > 0.5f))
		{
			_bounds = bounds;
			bool hadBounds = _boundsValid;
			_boundsValid = true;
			MpLog.Info(
				$"MAP bounds: X[{bounds.MinX:0}..{bounds.MaxX:0}] "
					+ $"Z[{bounds.MinZ:0}..{bounds.MaxZ:0}{(hadBounds ? "] (обновлены)" : "]")}");
			if (_hadFullView)
			{
				_desired = MapViewTransform.ClampCenter(in _desired, in _bounds);
			}
		}
	}

	private static bool TryWorldBounds(out MapViewRect bounds)
	{
		bounds = default;
		try
		{
			var regionManager = Manager<RegionManager>.Current;
			if (regionManager == null)
			{
				return false;
			}
			var regions = regionManager.Regions.ToList();
			if (regions == null || regions.Count == 0)
			{
				return false;
			}
			long maxX = long.MinValue;
			long minX = long.MaxValue;
			long maxZ = long.MinValue;
			long minZ = long.MaxValue;
			long cellCount = 0;
			for (int i = 0; i < regions.Count; i++)
			{
				var region = regions[i];
				if (region == null || region.State != RegionState.Unlocked || region.Area == null)
				{
					continue;
				}
				foreach (var cell in region.Area)
				{
					cellCount++;
					maxX = Math.Max(maxX, cell.X);
					minX = Math.Min(minX, cell.X);
					maxZ = Math.Max(maxZ, cell.Z);
					minZ = Math.Min(minZ, cell.Z);
				}
			}
			if (cellCount == 0)
			{
				return false;
			}
			bounds.MinX = minX;
			bounds.MaxX = maxX + 1;
			bounds.MinZ = minZ;
			bounds.MaxZ = maxZ + 1;
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.TryWorldBounds: {ex.Message}");
			return false;
		}
	}

	private static MapViewRect DefaultBounds()
	{
		MapViewRect bounds = default;
		bounds.MinX = -32f;
		bounds.MaxX = 32f;
		bounds.MinZ = -32f;
		bounds.MaxZ = 32f;
		return bounds;
	}

	/// <summary>Аспект viewport'а полной карты по фактическим размерам экрана в логических
	/// единицах канваса (header/footer фиксированы). Зум на вырожденном окне не роняет.</summary>
	private static float FullViewportAspect()
	{
		if (_canvas == null)
		{
			return 1.7777778f;
		}
		float canvasWidth = Screen.width / _canvas.scaleFactor;
		float viewportHeight = Screen.height / _canvas.scaleFactor - HeaderHeight - BottomMargin;
		if (viewportHeight < 32f)
		{
			viewportHeight = 32f;
		}
		return Mathf.Clamp(canvasWidth / viewportHeight, 0.25f, 4f);
	}

	/// <summary>Экранная (в пикселях) площадь viewport (§6.2): ScreenRectOf с null-камерой —
	/// наш канвас overlay (Render.cs). Собственный буфер углов и своя конверсия убраны
	/// как дубль ScreenRectOf (UiSuppression): утилита одна на весь контроллер.</summary>
	private static Rect ViewportScreenRect()
	{
		return ScreenRectOf(_fullViewport.rectTransform, null);
	}

	private static Vector2 LocalCameraXZ()
	{
		try
		{
			// Target — точка на земле, куда смотрит камера игрока (точнее самой позиции
			// трансформа камеры); Camera.main — fallback
			var cameraView = GameCameraView.Current;
			if (cameraView != null)
			{
				return new Vector2(cameraView.Target.x, cameraView.Target.z);
			}
			var main = Camera.main;
			if (main != null)
			{
				return new Vector2(main.transform.position.x, main.transform.position.z);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.LocalCameraXZ: {ex.Message}");
		}
		return _boundsValid ? new Vector2(_bounds.CenterX, _bounds.CenterZ) : Vector2.zero;
	}

	/// <summary>Расписание полного рендера (§10) + ГЛАДКИЙ ПАН (лаг при движении карты):
	/// между рендерами текстура сдвигается uvRect-ом на дельту desired−rendered (бесплатно,
	/// каждый кадр), рендеры догоняют с каденцией: зум/далёкий пан — 120 мс, спокойный
	/// пан — 300 мс. _displayView (rendered + сдвиг) — для проекции ВСЕХ меток: они едут
	/// синхронно с текстурой. Публикация RenderedFrame только после успешного прохода.</summary>
	private static MapView _displayView;

	/// <summary>Базовое uv-окно: RT рендерится с запасом 1.6×, окно = 1/1.6 текстуры,
	/// центрировано. uv-сдвиги пана ≤28% вьюпорта остаются внутри реальных пикселей —
	/// clamp-размытие края («плыло при движении») исключено.</summary>
	private const float UvWindow = 0.625f;

	private const float BaseUv = 0.1875f;

	/// <summary>Вид, который реально на экране: отрендеренный + uv-сдвиг панорамирования
	/// (гладкий пан без рендера). Пока рендера не было — сам _rendered.View.</summary>
	private static MapView CurrentDisplayView()
	{
		return !_displayView.IsFinite ? _rendered.View : _displayView;
	}

	private static void FitAll()
	{
		try
		{
			if (!IsFullOpen())
			{
				return;
			}
			var bounds = _boundsValid ? _bounds : DefaultBounds();
			var view = MapViewTransform.FitView(in bounds, _desired.Aspect);
			MpLog.Dbg(
				$"MAP: FitAll {_desired.CenterX:0},{_desired.CenterZ:0} size {_desired.Size:0} "
					+ $"→ {view.CenterX:0},{view.CenterZ:0} size {view.Size:0}");
			_desired = view;
		}
		catch (Exception ex)
		{
			Fault(ex);
		}
	}

	private static void GoHome()
	{
		try
		{
			if (!IsFullOpen())
			{
				return;
			}
			// фикс «К себе не работает» (лог: камера 201,145, итог 225,243): при полном
			// отдалении clamp центрирует вид на мире и сдвиг к камере гасился. Теперь
			// «к себе» ещё и приближает до комфортного зума, если видели весь мир.
			var bounds = _boundsValid ? _bounds : DefaultBounds();
			float fitSize = MapViewTransform.FitSize(in bounds, _desired.Aspect);
			MapViewTransform.ZoomLimits(in bounds, _desired.Aspect, out var minAllowed, out var maxAllowed);
			if (_desired.Size > fitSize * 0.3f)
			{
				_desired.Size = Mathf.Clamp(fitSize * 0.3f, minAllowed, maxAllowed);
			}
			var cameraXZ = LocalCameraXZ();
			float centerX = _desired.CenterX;
			float centerZ = _desired.CenterZ;
			_desired.CenterX = cameraXZ.x;
			_desired.CenterZ = cameraXZ.y;
			_desired = MapViewTransform.ClampCenter(in _desired, in bounds);
			MpLog.Dbg(
				$"MAP: GoHome {centerX:0},{centerZ:0} size→{_desired.Size:0} → камера {cameraXZ.x:0},{cameraXZ.y:0} (итог "
					+ $"{_desired.CenterX:0},{_desired.CenterZ:0})");
		}
		catch (Exception ex)
		{
			Fault(ex);
		}
	}
}

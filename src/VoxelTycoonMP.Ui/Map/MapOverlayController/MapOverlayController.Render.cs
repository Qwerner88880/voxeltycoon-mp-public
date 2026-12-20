using System;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using System.IO;

namespace VoxelTycoonMP.Ui;

// Рендер: мини/полный кадры через MapRenderer, канвас, круговые текстуры, PNG-дамп.
// Полная карта выключена (FullMapEnabled=false, Session.cs): TickFullRender —
// полнокартный путь и в текущей сборке не исполняется (OpenFull отсекается флагом,
// IsFullOpen() всегда false); Alt+P жив, но DumpFullMapPng не находит кадра
// (FullRt не создаётся) и всегда пишет «карты нет». Живая часть файла — расписание
// мини-рендера (TickMiniRender/ShiftMiniUv), канвас и мини-виджет, спрайты.
internal static partial class MapOverlayController
{
	private const int CanvasSortingOrder = 32700;

	private const float MiniMarginRight = 10f;

	// Верх HUD-строки: 46 + высота 36 = 82; круг мини-карты начинается с 174 - 80 = 94,
	// то есть между панелью и картой остаётся 12 px.
	private const float MiniTopOffset = 174f;

	private const float MiniFollowHalfHeight = 96f;

	// лаг при езде камеры: мини перерисовывалась каждые 125 мс по сдвигу 1 ед.
	// Теперь: обычный режим — порог 6 ед + интервал 0.33с; при активном инструменте
	// постройки — адаптивно до 30 Гц, но только если проход укладывается в бюджет.
	private const float MiniMinRenderInterval = 0.33f;

	private const float IdleRefreshSeconds = 0.5f;

	private const float ToolRenderInterval = 0.033f;

	private const double ToolRenderBudgetMs = 3.0;

	/// <summary>Диагностика «летающих» бейджей (Alt+P): сохраняет текущую текстуру полной
	/// карты в PNG с МАРКЕРАМИ: красные 7×7 — вычисленные RT-пиксели бейджей городов,
	/// зелёный 9×9 — проекция позиции камеры игрока, синие 5×5 — углы bbox мира.
	/// Один взгляд на дамп отвечает: якоря над городами или нет, и сдвинута ли текстура.</summary>
	private static void DumpFullMapPng()
	{
		try
		{
			var fullRt = MapRenderer.FullRt;
			if (fullRt == null || !_rendered.Valid)
			{
				MpLog.Info("MAP DUMP: карты нет (полная карта отключена)");
				return;
			}
			int width = fullRt.width;
			int height = fullRt.height;
			var view = CurrentDisplayView();
			var active = RenderTexture.active;
			RenderTexture.active = fullRt;
			var texture = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false);
			texture.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
			texture.Apply();
			RenderTexture.active = active;
			var dump =
				new StringBuilder($"MAP DUMP: {width}x{height}; вид центр ({view.CenterX:0.0},{view.CenterZ:0.0}) size {view.Size:0.0} асп "
					+ $"{view.Aspect:0.000}; игрок мир ({LocalCameraXZ().x:0},{LocalCameraXZ().y:0})");
			// синие маркеры: углы bbox мира
			if (_boundsValid)
			{
				DrawMarker(texture, width, height, in view, _bounds.MinX, _bounds.MinZ, new Color32(0, 96, 255, 255), 5);
				DrawMarker(texture, width, height, in view, _bounds.MaxX, _bounds.MinZ, new Color32(0, 96, 255, 255), 5);
				DrawMarker(texture, width, height, in view, _bounds.MinX, _bounds.MaxZ, new Color32(0, 96, 255, 255), 5);
				DrawMarker(texture, width, height, in view, _bounds.MaxX, _bounds.MaxZ, new Color32(0, 96, 255, 255), 5);
				dump.Append($"; мир X[{_bounds.MinX:0}..{_bounds.MaxX:0}] Z[{_bounds.MinZ:0}..{_bounds.MaxZ:0}]");
			}
			// зелёный: где игрок
			var cameraXZ = LocalCameraXZ();
			DrawMarker(texture, width, height, in view, cameraXZ.x, cameraXZ.y, new Color32(0, 255, 64, 255), 9);
			// красные: бейджи городов; город — из самого бейджа (badge.City), а не
			// Cities[i] по индексу: список мог переупорядочиться без смены набора
			// городов, и дамп приписал бы бейджу чужую CityPos
			for (int i = 0; i < _cityBadges.Count; i++)
			{
				var badge = _cityBadges[i];
				var anchor = badge.Anchor;
				var anchorUv = MapViewTransform.WorldToUv(in view, anchor.x, anchor.y);
				DrawMarker(texture, width, height, uv: anchorUv, color: new Color32(255, 32, 32, 255), size: 7);
				if (i < 5 && badge.City != null)
				{
					dump.Append(
						$" | бейдж{i} якорь ({anchor.x:0},{anchor.y:0}) RTpx ({anchorUv.x * width:0},{anchorUv.y * height:0}) CityPos "
							+ $"({badge.City.Position.X},{badge.City.Position.Z})");
				}
			}
			byte[] bytes = ImageConversion.EncodeToPNG(texture);
			UnityEngine.Object.Destroy(texture);
			string logDirectory = MpLog.LogDirectory();
			Directory.CreateDirectory(logDirectory);
			string path = Path.Combine(logDirectory, $"mapdump_{DateTime.Now:HHmmss}.png");
			File.WriteAllBytes(path, bytes);
			MpLog.Info($"MAP DUMP: {Path.GetFileName(path)} | {dump}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"MAP DUMP: {ex.Message}");
		}
	}

	private static void DrawMarker(Texture2D tex, int w, int h, in MapView view, float worldX, float worldZ, Color32 color, int size)
	{
		var uv = MapViewTransform.WorldToUv(in view, worldX, worldZ);
		DrawMarker(tex, w, h, in uv, color, size);
	}

	private static void DrawMarker(Texture2D tex, int w, int h, in Vector2 uv, Color32 color, int size)
	{
		int centerX = Mathf.Clamp(Mathf.RoundToInt(uv.x * w), 0, w - 1);
		int centerY = Mathf.Clamp(Mathf.RoundToInt(uv.y * h), 0, h - 1);
		for (int i = -size / 2; i <= size / 2; i++)
		{
			for (int j = -size / 2; j <= size / 2; j++)
			{
				int x = Mathf.Clamp(centerX + i, 0, w - 1);
				int y = Mathf.Clamp(centerY + j, 0, h - 1);
				tex.SetPixel(x, y, color);
			}
		}
	}

	private static bool _schematicShown;

	/// <summary>Схема готова и включена. Смена режима сбрасывает «отрендеренные» кадры:
	/// иначе режим камеры сдвигал бы uvRect относительно вида, который в RT не рисовался.</summary>
	private static bool UseSchematic()
	{
		bool use = MpSettings.Data.MapSchematic && MapSchematic.Ready && MapSchematic.Texture != null;
		if (use != _schematicShown)
		{
			_schematicShown = use;
			_rendered = default;
			_renderedMini = default;
			_nextMiniRenderAt = 0f;
			_nextFullRenderAt = 0f;
			if (!use && _miniGround != null)
			{
				_miniGround.uvRect = new Rect(BaseUv, BaseUv, UvWindow, UvWindow);
			}
		}
		return use;
	}

	/// <summary>Активен ли инструмент стройки/сноса. При нём миникарта рисует превью
	/// постройки в адаптивном быстром режиме (см. TickMiniRender).</summary>
	private static bool IsToolActive()
	{
		try
		{
			return VoxelTycoon.UI.UIManager.Current != null && VoxelTycoon.UI.UIManager.Current.Tool != null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MapOverlayController.IsToolActive", swallowed);
			return false;
		}
	}

	private static void TickMiniRender()
	{
		if (UseSchematic())
		{
			if (_miniGround != null && _miniGround.texture != MapSchematic.Texture)
			{
				_miniGround.texture = MapSchematic.Texture;
			}
			var cam = LocalCameraXZ();
			MapView sv = default;
			sv.CenterX = cam.x;
			sv.CenterZ = cam.y;
			sv.Size = MiniFollowHalfHeight;
			sv.Aspect = 1f;
			if (_miniGround != null)
			{
				_miniGround.uvRect = MapSchematic.UvFor(cam.x - sv.Size, cam.y - sv.Size, cam.x + sv.Size, cam.y + sv.Size);
			}
			MapSchematic.SetPixelsPerCell(MiniDiameter / (2f * sv.Size));
			_renderedMini.View = sv;
			_renderedMini.At = Time.unscaledTime;
			_renderedMini.Valid = true;
			_miniDisplayView = sv;
			return;
		}
		MapRenderer.EnsureMiniRt();
		if (MapRenderer.MiniRt == null)
		{
			return;
		}
		if (_miniGround != null && _miniGround.texture != MapRenderer.MiniRt)
		{
			_miniGround.texture = MapRenderer.MiniRt;
		}
		MapView mapView = default;
		var cameraXZ = LocalCameraXZ();
		mapView.CenterX = cameraXZ.x;
		mapView.CenterZ = cameraXZ.y;
		mapView.Size = MiniFollowHalfHeight;
		mapView.Aspect = 1f;
		float now = Time.unscaledTime;
		// порог сдвига 6 ед (было 4) — живой прогон непрерывное движение
		// хоста рендерило мини каждые 0.2с (sync Camera.Render ~10мс = видимые рывки);
		// 6 ед + интервал 0.33с держит мини свежей без покадровых рендеров.
		// При активном инструменте карта должна показывать превью постройки, а не
		// обновляться раз в секунду. На быстром хосте (замер: 1.3 мс) рисуем до 30 Гц;
		// если проход дороже 3 мс, сами возвращаемся к обычному интервалу.
		bool toolActive = IsToolActive();
		float shiftThreshold = 6f;
		bool viewMoved = !_renderedMini.Valid
			|| Mathf.Abs(_renderedMini.View.CenterX - mapView.CenterX) > shiftThreshold
			|| Mathf.Abs(_renderedMini.View.CenterZ - mapView.CenterZ) > shiftThreshold;
		bool refreshDue = toolActive || now - _renderedMini.At > IdleRefreshSeconds;
		// край запаса RT близко (быстрый WASD) — рендерим, не дожидаясь интервала
		bool nearEdge = _renderedMini.Valid
			&& (Mathf.Abs(_renderedMini.View.CenterX - mapView.CenterX) > MiniFollowHalfHeight * 0.5f
				|| Mathf.Abs(_renderedMini.View.CenterZ - mapView.CenterZ) > MiniFollowHalfHeight * 0.5f);
		if ((viewMoved || refreshDue) && (now >= _nextMiniRenderAt || (!toolActive && nearEdge)))
		{
			var view = mapView;
			long renderStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
			MapRenderer.Render(in view, MapRenderer.MiniRt);
			double renderMs = (System.Diagnostics.Stopwatch.GetTimestamp() - renderStartedAt)
				* 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			_renderedMini.View = view;
			_renderedMini.At = now;
			_renderedMini.Valid = true;
			_nextMiniRenderAt = now + (toolActive && renderMs <= ToolRenderBudgetMs
				? ToolRenderInterval
				: MiniMinRenderInterval);
		}
		ShiftMiniUv(mapView);
	}

	/// <summary>Лаг мини-карты при WASD: поворот шёл трансформом каждый кадр, а сдвиг —
	/// только перерисовкой (порог 6 ед, не чаще 0.33с), и земля ехала рывками ~3 раза/с.
	/// Теперь между рендерами текстура сдвигается uvRect-ом на дельту камера−рендер (как у
	/// полной карты), точки игроков считаются от сдвинутого вида _miniDisplayView.</summary>
	private static void ShiftMiniUv(MapView camView)
	{
		if (!_renderedMini.Valid)
		{
			return;
		}
		var rendered = _renderedMini.View;
		float maxShift = BaseUv / UvWindow;
		float dx = Mathf.Clamp((camView.CenterX - rendered.CenterX) / (2f * rendered.Size * rendered.Aspect), -maxShift, maxShift);
		float dz = Mathf.Clamp((camView.CenterZ - rendered.CenterZ) / (2f * rendered.Size), -maxShift, maxShift);
		if (_miniGround != null)
		{
			_miniGround.uvRect = new Rect(BaseUv + dx * UvWindow, BaseUv + dz * UvWindow, UvWindow, UvWindow);
		}
		var display = rendered;
		display.CenterX = rendered.CenterX + dx * (2f * rendered.Size * rendered.Aspect);
		display.CenterZ = rendered.CenterZ + dz * (2f * rendered.Size);
		_miniDisplayView = display;
	}

	private static void TickFullRender()
	{
		if (UseSchematic())
		{
			float sa = FullViewportAspect();
			if (Mathf.Abs(_desired.Aspect - sa) > 0.01f)
			{
				_desired.Aspect = sa;
			}
			if (_fullViewport != null)
			{
				if (_fullViewport.texture != MapSchematic.Texture)
				{
					_fullViewport.texture = MapSchematic.Texture;
				}
				float hw = _desired.Size * _desired.Aspect;
				float hh = _desired.Size;
				_fullViewport.uvRect = MapSchematic.UvFor(_desired.CenterX - hw,
					_desired.CenterZ - hh, _desired.CenterX + hw, _desired.CenterZ + hh);
				MapSchematic.SetPixelsPerCell(ViewportScreenRect().height / Mathf.Max(1f, 2f * hh));
			}
			_rendered.View = _desired;
			_rendered.At = Time.unscaledTime;
			_rendered.Valid = true;
			_displayView = _desired;
			return;
		}
		float aspect = FullViewportAspect();
		float actualAspect = MapRenderer.EnsureFullRt(aspect);
		if (MapRenderer.FullRt == null)
		{
			return;
		}
		if (Mathf.Abs(_desired.Aspect - actualAspect) > 0.01f)
		{
			_desired.Aspect = actualAspect;
		}
		if (_fullViewport != null && _fullViewport.texture != MapRenderer.FullRt)
		{
			_fullViewport.texture = MapRenderer.FullRt;
		}
		float now = Time.unscaledTime;
		float viewWidth = 2f * _desired.Size * _desired.Aspect;
		float viewHeight = 2f * _desired.Size;
		bool zoomChanged = !_rendered.Valid
			|| Mathf.Abs(_rendered.View.Size - _desired.Size) > Mathf.Max(0.01f, _desired.Size * 0.002f)
			|| Mathf.Abs(_rendered.View.Aspect - _desired.Aspect) > 0.02f;
		// 0.28, не 0.35: uv-окно (BaseUv 0.1875 + width 0.625) выходит за край текстуры
		// уже на сдвиге 0.30 — между 0.30 и 0.35 при быстром пане была полоса смазанного края
		bool panTooFar = _rendered.Valid
			&& (Mathf.Abs(_desired.CenterX - _rendered.View.CenterX) > viewWidth * 0.28f
				|| Mathf.Abs(_desired.CenterZ - _rendered.View.CenterZ) > viewHeight * 0.28f);
		bool refreshDue = now - _rendered.At > 1.2f;
		float refreshDelay = (zoomChanged || panTooFar) ? 0.12f : 0.3f;
		if (!zoomChanged && !panTooFar && !refreshDue || now < _nextFullRenderAt)
		{
			if (_rendered.Valid && !zoomChanged)
			{
				// клэпим сдвиг, как в ShiftMiniUv (окно симметрично: 1 − UvWindow − BaseUv = BaseUv):
				// без клэмпа быстрый пан в окне троттлинга выносит uvRect за край текстуры —
				// та самая полоса смазанного края, о которой предупреждает комментарий выше
				float maxShift = BaseUv / UvWindow;
				float panUvX = Mathf.Clamp((_desired.CenterX - _rendered.View.CenterX) / (2f * _rendered.View.Size * _rendered.View.Aspect), -maxShift, maxShift);
				float panUvY = Mathf.Clamp((_desired.CenterZ - _rendered.View.CenterZ) / (2f * _rendered.View.Size), -maxShift, maxShift);
				// вьюпорт мог быть разобран DestroyMapObjects'ом: UI-запись мимо null
				// даёт NRE → Fault карты; вид при этом продолжает вестись (как в ShiftMiniUv)
				if (_fullViewport != null)
				{
					_fullViewport.uvRect = new Rect(BaseUv + panUvX * UvWindow, BaseUv + panUvY * UvWindow, UvWindow, UvWindow);
				}
				var mapView = _rendered.View;
				mapView.CenterX = _rendered.View.CenterX + panUvX * (2f * _rendered.View.Size * _rendered.View.Aspect);
				mapView.CenterZ = _rendered.View.CenterZ + panUvY * (2f * _rendered.View.Size);
				_displayView = mapView;
			}
			return;
		}
		var view = _desired;
		MapRenderer.Render(in view, MapRenderer.FullRt);
		_rendered.View = view;
		_rendered.At = now;
		_rendered.Valid = true;
		_displayView = view;
		if (_fullViewport != null)
		{
			_fullViewport.uvRect = new Rect(BaseUv, BaseUv, UvWindow, UvWindow);
		}
		_nextFullRenderAt = now + refreshDelay;
	}

	private static void EnsureCanvasAndMini()
	{
		WireFrameHook();
		if (_canvas == null)
		{
			var root = new GameObject("VTMP_MapOverlayRoot", typeof(Canvas))
			{
				layer = 5
			};
			UnityEngine.Object.DontDestroyOnLoad(root);
			var canvas = root.GetComponent<Canvas>();
			canvas.renderMode = RenderMode.ScreenSpaceOverlay;
			canvas.sortingOrder = CanvasSortingOrder;
			var scaler = root.AddComponent<CanvasScaler>();
			scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
			scaler.referenceResolution = new Vector2(1920f, 1080f);
			scaler.matchWidthOrHeight = 0.5f;
			root.AddComponent<GraphicRaycaster>();
			// двойная загрузка DLL: прошлый владелец недоступен по типу — его одноимённые
			// объекты (VTMP_MapOverlayRoot/VTMP_MapCamera) и RT (VTMP_MapMiniRt/VTMP_MapFullRt)
			// удаляются по имени. ReleaseAll() старой копии недостижим (её статика), а
			// RenderTexture не находится через FindObjectsOfType — только по имени среди
			// всех загруженных, мимо собственных RT MapRenderer
			var sceneObjects = UnityEngine.Object.FindObjectsOfType<GameObject>(includeInactive: true);
			foreach (var sceneObject in sceneObjects)
			{
				if (sceneObject != root
					&& (sceneObject.name == "VTMP_MapOverlayRoot" || sceneObject.name == "VTMP_MapCamera"))
				{
					UnityEngine.Object.Destroy(sceneObject);
				}
			}
			var loadedTextures = Resources.FindObjectsOfTypeAll<RenderTexture>();
			for (int textureIndex = 0; textureIndex < loadedTextures.Length; textureIndex++)
			{
				var staleTexture = loadedTextures[textureIndex];
				if (staleTexture == null || staleTexture == MapRenderer.MiniRt || staleTexture == MapRenderer.FullRt)
				{
					continue;
				}
				if (staleTexture.name == "VTMP_MapMiniRt" || staleTexture.name == "VTMP_MapFullRt")
				{
					staleTexture.Release();
					UnityEngine.Object.Destroy(staleTexture);
				}
			}
			_canvas = canvas;
			BringCanvasToFront();
			MpLog.Info($"MAP: канвас создан (sort={canvas.sortingOrder}, scaler 1920x1080)");
		}
		if (_miniRoot == null)
		{
			BuildMini();
		}
	}

	/// <summary>Игровой HUD оказался ВЫШЕ любого фиксированного порядка (32700
	/// проиграл — деньги/тулбар/бейджи городов закрывали карту и наши кнопки). Поэтому
	/// порядок вычисляется динамически: max по чужим overlay-канвасам + 10 — при создании
	/// и при каждом открытии полной карты (окна игры могут появиться позже).</summary>
	private static void BringCanvasToFront()
	{
		try
		{
			int highestSortOrder = 0;
			var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>(includeInactive: true);
			var canvasesToInspect = canvases;
			foreach (var canvas in canvasesToInspect)
			{
				if (!(canvas == _canvas) && canvas.renderMode == RenderMode.ScreenSpaceOverlay)
				{
					highestSortOrder = Mathf.Max(highestSortOrder, canvas.sortingOrder);
				}
			}
			int frontSortOrder = highestSortOrder + 10;
			if (_canvas.sortingOrder != frontSortOrder)
			{
				_canvas.sortingOrder = frontSortOrder;
				MpLog.Info($"MAP: канвас поднят над всеми overlay (sort={frontSortOrder}, чужой максимум {highestSortOrder})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.BringCanvasToFront: {ex.Message}");
		}
	}

	private static void BuildMini()
	{
		var miniMapObject = new GameObject("MiniMap");
		miniMapObject.transform.SetParent(_canvas.transform, false);
		var miniRect = miniMapObject.GetComponent<RectTransform>();
		if (miniRect == null)
		{
			miniRect = miniMapObject.AddComponent<RectTransform>();
		}
		miniRect.anchorMin = new Vector2(1f, 1f);
		miniRect.anchorMax = new Vector2(1f, 1f);
		miniRect.pivot = new Vector2(0.5f, 0.5f);
		miniRect.anchoredPosition = new Vector2(0f - (MiniMarginRight + MiniDiameter * 0.5f), 0f - MiniTopOffset);
		miniRect.sizeDelta = new Vector2(MiniDiameter, MiniDiameter);
		var fill = new GameObject("Fill", typeof(Image));
		fill.transform.SetParent(miniMapObject.transform, false);
		var image = fill.GetComponent<Image>();
		image.sprite = GetCircleSprite();
		image.color = new Color(0.07f, 0.09f, 0.11f, 0.88f);
		// круг — ЕДИНСТВЕННЫЙ raycast-блокатор виджета: alphaHitTestMinimumThreshold
		// отсекает углы квадратного RectTransform (§4.1/§7.1), клик — только завершённый (Button)
		image.alphaHitTestMinimumThreshold = 0.5f;
		image.raycastTarget = true;
		var buttonRect = fill.GetComponent<RectTransform>();
		buttonRect.anchorMin = Vector2.zero;
		buttonRect.anchorMax = Vector2.one;
		buttonRect.offsetMin = Vector2.zero;
		buttonRect.offsetMax = Vector2.zero;
		var openMapButton = fill.AddComponent<Button>();
		// клик по мини-карте больше ничего не открывает (полной карты нет): без подсветки-приглашения
		openMapButton.transition = Selectable.Transition.None;
		openMapButton.targetGraphic = image;
		openMapButton.onClick.AddListener(OpenFull);
		// стенсил-маска по кругу: земля (RawImage) рисуется только внутри окружности (§4.1)
		var mask = fill.AddComponent<Mask>();
		mask.showMaskGraphic = true;
		var groundObject = new GameObject("Ground", typeof(RawImage));
		groundObject.transform.SetParent(fill.transform, false);
		var groundImage = groundObject.GetComponent<RawImage>();
		groundImage.raycastTarget = false;
		var groundRect = groundObject.GetComponent<RectTransform>();
		groundRect.anchorMin = Vector2.zero;
		groundRect.anchorMax = Vector2.one;
		groundRect.offsetMin = Vector2.zero;
		groundRect.offsetMax = Vector2.zero;
		_miniGround = groundImage;
		// миникарта рендерится с тем же запасом 1.6x, что и полная (MapRenderer),
		// но не обрезалась: видимая область была в 1.6 раза больше, чем предполагала
		// математика точек игроков, и точки радиально уезжали до 60% у края.
		// Обрезка центральной части — как у полного вьюпорта (BaseUv/UvWindow)
		groundImage.uvRect = new Rect(BaseUv, BaseUv, UvWindow, UvWindow);
		BuildMiniChrome(miniMapObject);
		var ringObject = new GameObject("Ring", typeof(Image));
		ringObject.transform.SetParent(miniMapObject.transform, false);
		var ringImage = ringObject.GetComponent<Image>();
		ringImage.sprite = GetRingSprite();
		ringImage.color = new Color32(0xFB, 0xF9, 0xF0, 0xD9);
		ringImage.raycastTarget = false;
		var ringRect = ringObject.GetComponent<RectTransform>();
		ringRect.anchorMin = Vector2.zero;
		ringRect.anchorMax = Vector2.one;
		ringRect.offsetMin = Vector2.zero;
		ringRect.offsetMax = Vector2.zero;
		_miniRoot = miniMapObject;
	}

	private static void BuildMiniChrome(GameObject miniMapObject)
	{
		var shadow = new GameObject("Shadow", typeof(Image));
		shadow.transform.SetParent(miniMapObject.transform, false);
		var shadowImage = shadow.GetComponent<Image>();
		shadowImage.sprite = GetCircleSprite();
		shadowImage.color = new Color(0f, 0f, 0f, 0.22f);
		shadowImage.raycastTarget = false;
		var shadowRect = shadow.GetComponent<RectTransform>();
		shadowRect.anchorMin = Vector2.zero;
		shadowRect.anchorMax = Vector2.one;
		shadowRect.offsetMin = new Vector2(-2f, -3f);
		shadowRect.offsetMax = new Vector2(2f, 1f);
		shadow.transform.SetAsFirstSibling();

		var contourObject = new GameObject("RingContour", typeof(Image));
		contourObject.transform.SetParent(miniMapObject.transform, false);
		var contourImage = contourObject.GetComponent<Image>();
		contourImage.sprite = GetRingSprite();
		contourImage.color = new Color32(0x2D, 0x35, 0x30, 0xC8);
		contourImage.raycastTarget = false;
		var contourRect = contourObject.GetComponent<RectTransform>();
		contourRect.anchorMin = Vector2.zero;
		contourRect.anchorMax = Vector2.one;
		contourRect.offsetMin = new Vector2(-3f, -3f);
		contourRect.offsetMax = new Vector2(3f, 3f);
	}

	private static float _miniRotation;

	/// <summary>Поворот мини-карты за камерой (карта v2, roadmap): содержимое круга
	/// вращается на yaw камеры (сглаженно), север остаётся фиксированным при выключенной
	/// настройке. Круг инвариантен к повороту — угловые пустоты не возникают.</summary>
	private static void UpdateMiniRotation()
	{
		if (_miniRoot == null)
		{
			return;
		}
		try
		{
			float target = 0f;
			if (MpSettings.Data.MapMiniRotate)
			{
				var view = GameCameraView.Current;
				if (view != null)
				{
					target = view.RotationY;
				}
			}
			_miniRotation = Time.unscaledDeltaTime > 0f
				? Mathf.LerpAngle(_miniRotation, target, Mathf.Clamp01(10f * Time.unscaledDeltaTime))
				: target;
			_miniRoot.transform.localEulerAngles = new Vector3(0f, 0f, _miniRotation);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdateMiniRotation: {ex.Message}");
		}
	}

	private static Sprite GetCircleSprite()
	{
		if (_circleSprite == null)
		{
			_circleTex = MakeCircleTexture(256, filled: true);
			_circleSprite = Sprite.Create(_circleTex, new Rect(0f, 0f, 256f, 256f), new Vector2(0.5f, 0.5f), 256f);
			_circleSprite.name = "VTMP_MapCircle";
		}
		return _circleSprite;
	}

	private static Sprite GetRingSprite()
	{
		if (_ringSprite == null)
		{
			_ringTex = MakeCircleTexture(256, filled: false);
			_ringSprite = Sprite.Create(_ringTex, new Rect(0f, 0f, 256f, 256f), new Vector2(0.5f, 0.5f), 256f);
			_ringSprite.name = "VTMP_MapRing";
		}
		return _ringSprite;
	}

	private static Sprite _arrowSprite;

	private static Texture2D _arrowTex;

	/// <summary>Стрелка «игрок за краем круга» мини-карты: треугольник вверх,
	/// рантайм-текстура с антиалиасингом по edge-functions.</summary>
	private static Sprite GetArrowSprite()
	{
		if (_arrowSprite == null)
		{
			int size = 64;
			_arrowTex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
			{
				wrapMode = TextureWrapMode.Clamp
			};
			var pixels = new Color[size * size];
			var a = new Vector2(0.5f * size, 0.94f * size);
			var b = new Vector2(0.08f * size, 0.08f * size);
			var c = new Vector2(0.92f * size, 0.08f * size);
			for (int i = 0; i < size; i++)
			{
				for (int j = 0; j < size; j++)
				{
					var p = new Vector2(i, j);
					float edgeAB = Edge(p, a, b);
					float edgeBC = Edge(p, b, c);
					float edgeCA = Edge(p, c, a);
					float min = Mathf.Min(edgeAB, Mathf.Min(edgeBC, edgeCA));
					float alpha = Mathf.Clamp01(min + 0.5f);
					pixels[j * size + i] = new Color(1f, 1f, 1f, alpha);
				}
			}
			_arrowTex.SetPixels(pixels);
			_arrowTex.Apply();
			_arrowSprite = Sprite.Create(_arrowTex, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f), size);
			_arrowSprite.name = "VTMP_MapArrow";
		}
		return _arrowSprite;
	}

	private static float Edge(Vector2 p, Vector2 a, Vector2 b)
	{
		return (p.x - b.x) * (a.y - b.y) - (a.x - b.x) * (p.y - b.y);
	}

	/// <summary>Рантайм-спрайты вместо ассетов: заполненный круг и кольцо с антиалиасингом ~1px.
	/// Текстура остаётся readable — обязательное условие alphaHitTestMinimumThreshold.</summary>
	private static Texture2D MakeCircleTexture(int size, bool filled)
	{
		var texture = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false)
		{
			wrapMode = TextureWrapMode.Clamp
		};
		float center = (size - 1) * 0.5f;
		float outerRadius = center - 1.5f;
		float ringWidth = 6f;
		var pixels = new Color[size * size];
		for (int i = 0; i < size; i++)
		{
			for (int j = 0; j < size; j++)
			{
				float distance = Mathf.Sqrt((i - center) * (i - center) + (j - center) * (j - center));
				float alpha = filled
					? Mathf.Clamp01(outerRadius + 0.5f - distance)
					: Mathf.Clamp01(ringWidth * 0.5f + 0.5f - Mathf.Abs(distance - (outerRadius - ringWidth * 0.5f)));
				pixels[j * size + i] = new Color(1f, 1f, 1f, alpha);
			}
		}
		texture.SetPixels(pixels);
		texture.Apply();
		return texture;
	}
}

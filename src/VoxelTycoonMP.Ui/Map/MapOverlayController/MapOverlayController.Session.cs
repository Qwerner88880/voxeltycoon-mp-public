using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Жизненный цикл: старт мира, Shutdown, Tick, открытие/закрытие полной карты, хоткеи, идентичность мира.
internal static partial class MapOverlayController
{
	// В текущей сборке (игра 0.90): собственная карта и миникарта мода вырезаны — в игре есть
	// официальные WorldMap (M) и WorldMinimap. Код контроллера оставлен только как
	// исторический/для 0.89-линии; в main Tick не создаёт UI, не читает настройки и
	// не перехватывает ввод.
#if GAME_089
	private static bool MapFeatureRemoved => false;
#else
	private static bool MapFeatureRemoved => true;
#endif

	private static RegionManager _worldRegionManager;

	private static bool _selfTestDone;

	private static bool _faultReported;

	// поздно появившийся чужой канвас выше порядком мог закрыть мини:
	// периодический подъём своего канваса (дёшево — раз в 10с)
	private static float _nextSortCheckAt;

	/// <summary>Новая игровая партия (в т.ч. загрузка сейва в сессии): Faulted снимается,
	/// всё мировое состояние сбрасывается. Вызывается из ModEntry.OnGameStarted.</summary>
	public static void OnWorldStarted()
	{
		try
		{
			ResetWorld();
			_faultReported = false;
			_state = MapControllerState.Unavailable;
			_worldRegionManager = null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MapOverlayController.OnWorldStarted: {ex.Message}");
		}
	}

	/// <summary>Выход из сессии/остановка хоста/потеря хоста: полный демонтаж, включая
	/// GPU-ресурсы спрайтов и камеру. Вызывается из LeaveSession и HandleHostDisconnected.</summary>
	public static void Shutdown()
	{
		try
		{
			ResetWorld();
			MapRenderer.ReleaseAll();
			ReleaseMarkerSprites();
			if (_circleSprite != null)
			{
				UnityEngine.Object.Destroy(_circleSprite);
				_circleSprite = null;
			}
			if (_ringSprite != null)
			{
				UnityEngine.Object.Destroy(_ringSprite);
				_ringSprite = null;
			}
			if (_circleTex != null)
			{
				UnityEngine.Object.Destroy(_circleTex);
				_circleTex = null;
			}
			if (_ringTex != null)
			{
				UnityEngine.Object.Destroy(_ringTex);
				_ringTex = null;
			}
			// стрелка «игрок за краем круга» — тот же рантайм-ресурс, что круг/кольцо
			if (_arrowSprite != null)
			{
				UnityEngine.Object.Destroy(_arrowSprite);
				_arrowSprite = null;
			}
			if (_arrowTex != null)
			{
				UnityEngine.Object.Destroy(_arrowTex);
				_arrowTex = null;
			}
			_selfTestDone = false;
			_faultReported = false;
			// симметрично OnWorldStarted: без сброса _state до ближайшего Tick
			// держал бы Mini/Full при уже уничтоженных объектах (аудит 042-F8)
			_state = MapControllerState.Unavailable;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MapOverlayController.Shutdown: {ex.Message}");
		}
	}

	/// <summary>Основной тик: доступность до ранних выходов MP-Update (§9) — вызывающий
	/// передаёт sessionActive сам. Смена мира определяется по смене RegionManager.</summary>
	private static float _nextSlowTickLogAt;

	public static void Tick(bool sessionActive)
	{
		long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			TickInner(sessionActive);
		}
		finally
		{
			// диагностика рывков: тяжёлый тик карты (мс) с признаком «активен инструмент» — по логу видно,
			// виновата ли карта в лаге при постройке, и в какой фазе
			double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			if (ms > 6.0 && Time.unscaledTime >= _nextSlowTickLogAt)
			{
				_nextSlowTickLogAt = Time.unscaledTime + 1f;
				bool tool = IsToolActive();
				MpLog.Info($"MAP SLOW tick {ms:0.0}ms state={_state} tool={tool} schematic={MpSettings.Data.MapSchematic}");
			}
		}
	}

	private static void TickInner(bool sessionActive)
	{
		if (MapFeatureRemoved)
		{
			return;
		}
		try
		{
			// мира нет или сессия выключена — карта недоступна, мировое состояние сбрасывается.
			// Эта ветка стоит ДО проверки Faulted: по контракту (MapControllerState) Faulted
			// держится «до смены мира/сессии» — ранний return перед сбросом оставлял Faulted
			// переживающим конец сессии (EndHosting не зовёт Shutdown), и повторный хостинг
			// того же мира жил без миникарты до перезагрузки мира.
			if (!UpdateWorldIdentity() || !sessionActive)
			{
				if (_state != MapControllerState.Unavailable)
				{
					ResetWorld();
					_state = MapControllerState.Unavailable;
				}
				return;
			}
			if (_state == MapControllerState.Faulted)
			{
				return;
			}
			if (!_selfTestDone)
			{
				_selfTestDone = true;
				MapViewTransform.RunSelfTest();
			}
			TickBounds();
			EnsureCanvasAndMini();
			if (MpSettings.Data.MapSchematic)
			{
				MapSchematic.Tick(IsFullOpen() || _miniRoot != null && _miniRoot.activeSelf);
			}
			else
			{
				// Настройка выключена посреди сессии: без сброса хуки MarkVoxelDirty/
				// SetBuildingList продолжали набивать _dirty без потребителя (Tick уже
				// не зовётся) до конца мира. Reset разоружает хуки (_hooksLive=false);
				// повторное включение строит текстуру заново по актуальному миру.
				MapSchematic.Reset();
			}
			// поздно появившийся чужой overlay-канвас выше порядком мог закрыть мини:
			// дешёвая периодическая перепроверка сортировки (FindObjectsOfType раз в 10с)
			if (Time.unscaledTime >= _nextSortCheckAt)
			{
				_nextSortCheckAt = Time.unscaledTime + 10f;
				if (_state == MapControllerState.Mini)
				{
					BringCanvasToFront();
				}
			}
			HotkeyTick();
			ApplyShowMiniSetting();
			if (IsFullOpen())
			{
				TickFullMap();
				_state = MapControllerState.Full;
			}
			else if (_state != MapControllerState.Hidden)
			{
				TickMiniMap();
				_state = MapControllerState.Mini;
			}
		}
		catch (Exception ex)
		{
			Fault(ex);
		}
	}

	// §9/§11: ShowMiniMap=false скрывает только виджет (Hidden — рендера мини нет),
	// полная карта остаётся доступной по Alt+M. Unavailable гасим в ТОМ ЖЕ тике:
	// иначе переход Unavailable→Mini успевает отрендерить и показать виджет (BuildMini
	// создаёт активный root), и спрятан он будет лишь следующим тиком
	private static void ApplyShowMiniSetting()
	{
		bool showMini = MpSettings.Data.ShowMiniMap;
		if (!showMini && (_state == MapControllerState.Mini || _state == MapControllerState.Unavailable) && _miniRoot != null)
		{
			_miniRoot.SetActive(false);
			_state = MapControllerState.Hidden;
		}
		else if (showMini && _state == MapControllerState.Hidden && _miniRoot != null)
		{
			_miniRoot.SetActive(true);
			_state = MapControllerState.Mini;
		}
	}

	private static void TickFullMap()
	{
		TickFullRender();
		EnsureStationMarkers();
		EnsurePlayerMarkers();
		RebuildDepositBadgesIfChanged();
		// бейджи месторождений — косметика: исключение не должно эскалировать
		// в Fault всего контроллера карты
		try
		{
			UpdateDepositLabels();
		}
		catch (Exception exLabels)
		{
			MpLog.Dbg($"MapOverlay UpdateDepositLabels failed: {exLabels.Message}");
		}
		UpdateStationMarkers();
		UpdatePlayerMarkers();
		UpdateVehicleMarkers();
		UpdateRouteLines();
		SweepGamePopups();
	}

	private static void TickMiniMap()
	{
		// открыто игровое окно (настройки/диалог) — мини прячем:
		// оно должно быть НАД миникартой, а наш канвас сортировкой выше
		UpdateMiniHiddenByGameWindow();
		bool hideMini = _miniHiddenByGameWindow;
		if (_miniRoot != null && _miniRoot.activeSelf == hideMini)
		{
			_miniRoot.SetActive(!hideMini);
		}
		if (!hideMini)
		{
			TickMiniRender();
			// поворот корня — до расстановки меток: контр-вращение в UpdateMiniCityMarkers читает
			// _miniRotation и обязано видеть значение этого тика, иначе текст городов отстаёт на кадр
			UpdateMiniRotation();
			UpdateMiniCityMarkers();
			UpdateMiniPlayerMarkers();
		}
	}

	internal static bool IsFullOpen()
	{
		return _fullRoot != null && _fullRoot.activeSelf;
	}

	/// <summary>Хоткей из стека InputManager: только пока полная карта открыта. Escape
	/// закрывает карту; остальные хоткеи потребляются, не доходя до мира (§7.2).
	/// Исключение здесь сломало бы игровой цикл хоткеев — глотаем всё.</summary>
	public static bool HandleHotkey(HotkeyValue hotkeyValue)
	{
		try
		{
			if (!IsFullOpen())
			{
				return false;
			}
			if (hotkeyValue.Code == KeyCode.Escape)
			{
				CloseFull();
				return true;
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"MAP HandleHotkey: {ex.Message}");
			return false;
		}
	}

	/// <summary>Полная карта убрана по решению владельца проекта (вид и управление не вышли).
	/// Единственные входы в неё — клик по мини-карте и Alt+M — отсекаются здесь; остальной код полной
	/// карты не достижим и будет вычищен отдельным заходом. Мини-карта работает как раньше.</summary>
	private const bool FullMapEnabled = false;

	private static void OpenFull()
	{
		if (!FullMapEnabled)
		{
			return;
		}
		if (_state == MapControllerState.Faulted || _canvas == null)
		{
			return;
		}
		try
		{
			BringCanvasToFront();
			SetIndicatorsVisible(false);
			// Нижнее меню построек гасится на время карты (требование пользователя) и
			// возвращается при закрытии. Кнопки полосы лежат в СВОЁМ слое, поэтому
			// гашение тулбара их не затрагивает — это и есть исходный баг «после
			// выхода с карты меню построек нет».
			SetGameToolbarVisible(false);
			SetGameUiSuppressed(suppress: true);
			if (!_hadFullView)
			{
				var bounds = _boundsValid ? _bounds : DefaultBounds();
				_desired = MapViewTransform.FitView(in bounds, FullViewportAspect());
				_hadFullView = true;
				MpLog.Dbg(
					$"MAP: fit при первом открытии (центр {_desired.CenterX:0},{_desired.CenterZ:0}, size {_desired.Size:0})");
			}
			_fullRoot.SetActive(true);
			if (_miniRoot != null)
			{
				_miniRoot.SetActive(false);
			}
			AcquireInput();
			_state = MapControllerState.Full;
			MpLog.Dbg("MAP: полная карта открыта");
		}
		catch (Exception ex)
		{
			Fault(ex);
		}
	}

	private static void CloseFull()
	{
		try
		{
			SetIndicatorsVisible(true);
			SetGameToolbarVisible(true);
			SetGameUiSuppressed(suppress: false);
			if (_fullRoot != null)
			{
				_fullRoot.SetActive(false);
			}
			if (_miniRoot != null && _state != MapControllerState.Unavailable && MpSettings.Data.ShowMiniMap)
			{
				_miniRoot.SetActive(true);
			}
			ReleaseInput();
			if (_state == MapControllerState.Full)
			{
				_state = MpSettings.Data.ShowMiniMap ? MapControllerState.Mini : MapControllerState.Hidden;
			}
			MpLog.Dbg("MAP: полная карта закрыта, ввод возвращён");
		}
		catch (Exception ex)
		{
			Fault(ex);
		}
	}

	/// <summary>Сброс мирового состояния (идемпотентен, §9): ввод → UI → GPU-RT → кеши/виды.
	/// Личные настройки/спрайты переживают смену мира, уничтожаются только в Shutdown.</summary>
	private static void ResetWorld()
	{
		try
		{
			ReleaseInput();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP ResetWorld.ReleaseInput: {ex.Message}");
		}
		try
		{
			RestoreGameUi();
			DestroyMapObjects();
			MapRenderer.ReleaseRts();
			MapSchematic.Reset();
			_schematicShown = false;
			// UiSuppression: разовая диагностика тултипа снова «один раз за сессию»
			_tooltipAttachLogged = false;
			_rendered = default;
			_displayView = default;
			_renderedMini = default;
			_boundsValid = false;
			_nextBoundsCheckAt = 0f;
			_hadFullView = false;
			_nextMiniRenderAt = 0f;
			_nextFullRenderAt = 0f;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP ResetWorld.Destroy: {ex.Message}");
		}
	}

	// Вернуть игре то, что карта прятала: индикаторы, тулбар, остальной интерфейс.
	private static void RestoreGameUi()
	{
		if (_indicatorsHiddenByUs)
		{
			SetIndicatorsVisible(true);
		}
		if (_toolbarHiddenByUs)
		{
			SetGameToolbarVisible(true);
		}
		if (_disabledRaycasters.Count > 0 || _hiddenGameUi.Count > 0)
		{
			SetGameUiSuppressed(suppress: false);
		}
		_indicatorCanvases.Clear();
	}

	// Уничтожить объекты карты (бейджи, окна, канвас, маркеры) и забыть ссылки на них.
	private static void DestroyMapObjects()
	{
		foreach (var badge in _cityBadges)
		{
			if (badge.Go != null)
			{
				UnityEngine.Object.Destroy(badge.Go);
			}
		}
		_cityBadges.Clear();
		DestroyDepositBadges();
		if (_fullRoot != null)
		{
			UnityEngine.Object.Destroy(_fullRoot);
			_fullRoot = null;
		}
		if (_miniRoot != null)
		{
			UnityEngine.Object.Destroy(_miniRoot);
			_miniRoot = null;
		}
		if (_canvas != null)
		{
			UnityEngine.Object.Destroy(_canvas.gameObject);
			_canvas = null;
		}
		_miniGround = null;
		_fullViewport = null;
		_badgeLayer = null;
		_stationLayer = null;
		_miniMarkersLayer = null;
		ResetMiniCityMarkers();
		_routeLayer = null;
		_routeLines.Clear();
		_routePoints = null;
		_routeColors = null;
		_nextRouteSnapshotAt = 0f;
			_miniDotsById.Clear();
			// сглаженные позиции привязаны к координатам СТАРОГО мира: без очистки
			// Lerp тянет точки игроков из прошлого мира до снапа (>90 ед)
			_miniSmoothed.Clear();
			_miniRoster = null;
		_miniRosterIds = null;
		_nextMiniRosterAt = 0f;
		foreach (var marker in _vehicleMarkers)
		{
			if (marker.Go != null)
			{
				UnityEngine.Object.Destroy(marker.Go);
			}
		}
		_vehicleMarkers.Clear();
		_vehicleList = null;
		_nextVehicleListAt = 0f;
		_vehicleCapLogged = false;
		_nextSortCheckAt = 0f;
		foreach (var stationMarker in _stationMarkers)
		{
			if (stationMarker.Go != null)
			{
				UnityEngine.Object.Destroy(stationMarker.Go);
			}
		}
		_stationMarkers.Clear();
		_buildingIds = new HashSet<int>();
		foreach (var playerMarker in _playerMarkers)
		{
			if (playerMarker.Go != null)
			{
				UnityEngine.Object.Destroy(playerMarker.Go);
			}
		}
		_playerMarkers.Clear();
		_indicatorCanvases.Clear();
	}

	private static void Fault(Exception ex)
	{
		try
		{
			ReleaseInput();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MapOverlayController.Fault: ReleaseInput", swallowed);
		}
		try
		{
			ResetWorld();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MapOverlayController.Fault: ResetWorld", swallowed);
		}
		_state = MapControllerState.Faulted;
		MpLog.Error($"MAP: карта отключена из-за ошибки: {ex}");
		if (!_faultReported)
		{
			_faultReported = true;
			MpUi.ErrorToast("map_fault", MpStrings.Get("mp_map_faulted"));
		}
	}

	private static bool SaveInProgress()
	{
		try
		{
			if (SceneController.Current is GameController controller)
			{
				var field = typeof(GameController).GetField("_saveInProgress", BindingFlags.Instance | BindingFlags.NonPublic);
				return field != null && field.GetValue(controller) is bool inProgress && inProgress;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MapOverlayController.SaveInProgress", swallowed);
		}
		return false;
	}

	private static void HotkeyTick()
	{
		if (MpUi.IsTyping)
		{
			return;
		}
		// WASD/стрелки панорамируют ОТКРЫТУЮ карту (nord-up: W = +Z), скорость — доля
		// высоты вида в секунду; мировые хоткеи в это время всё равно съедаются перехватчиком
		if (IsFullOpen())
		{
			if (Input.GetKeyDown(KeyCode.F))
			{
				FitAll();
			}
			if (Input.GetKeyDown(KeyCode.H))
			{
				GoHome();
			}
			Vector2 panDirection = default;
			if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow))
			{
				panDirection.y += 1f;
			}
			if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow))
			{
				panDirection.y -= 1f;
			}
			if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow))
			{
				panDirection.x -= 1f;
			}
			if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow))
			{
				panDirection.x += 1f;
			}
			if (panDirection.sqrMagnitude > 0f)
			{
				float panSpeed = 0.9f * 2f * _desired.Size;
				_desired.CenterX += panDirection.x * panSpeed * Time.unscaledDeltaTime;
				_desired.CenterZ += panDirection.y * panSpeed * Time.unscaledDeltaTime;
				// непосчитанные границы (нулевой rect) центрировали бы вид в (0,0)
				var bounds = _boundsValid ? _bounds : DefaultBounds();
				_desired = MapViewTransform.ClampCenter(in _desired, in bounds);
			}
		}
		if (Input.GetKeyDown(KeyCode.P) && (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)))
		{
			DumpFullMapPng();
		}
		if (!Input.GetKeyDown(KeyCode.M) || !Input.GetKey(KeyCode.LeftAlt) && !Input.GetKey(KeyCode.RightAlt))
		{
			return;
		}
		if (IsFullOpen())
		{
			CloseFull();
		}
		else
		{
			OpenFull();
		}
	}

	/// <summary>Мир готов, если загружен менеджер регионов и активна игровая сцена
	/// (в меню/на загрузочном экране RegionManager отсутствует). Смена экземпляра
	/// RegionManager = смена мира → ResetWorld.</summary>
	private static bool UpdateWorldIdentity()
	{
		var regionManager = Manager<RegionManager>.Current;
		if (regionManager == null || SceneController.Current is not GameController)
		{
			return false;
		}
		if (!ReferenceEquals(regionManager, _worldRegionManager))
		{
			bool hadWorld = _worldRegionManager != null;
			_worldRegionManager = regionManager;
			if (hadWorld)
			{
				ResetWorld();
			}
		}
		return true;
	}

	// GameUI.Minimap — internal-свойство нового типа WorldMinimap. В обычном игровом
	// виде он выключен; включается только в прогулке/поездке и занимает тот же угол.
	private static bool IsOfficialMinimapActive()
	{
#if GAME_089
		return false;
#else
		var view = CameraController.Current?.View as FreeCameraView;
		return view != null
			&& ((view.WalkMode && view.WalkMinimapVisible) || (view.RiddenVehicle != null && view.RideMinimapVisible));
#endif
	}
}

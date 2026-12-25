using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Game.UI.ModernUI;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Подавление игрового UI поверх карты: тулбар, райкастеры, скрытие окон, FrameAttached-хук.
// Полная карта выключена (FullMapEnabled=false, Session.cs): подавители
// (SetGameToolbarVisible/SetGameUiSuppressed/SuppressGameUiChildren/SetIndicatorsVisible)
// зовутся только из OpenFull/CloseFull/RestoreGameUi и в текущей
// сборке не исполняются (OpenFull отсекается флагом, IsFullOpen() всегда false);
// живая часть файла — прятание МИНИ-карты под окнами игры (WireFrameHook/
// OnGameFrameAttached/HideMiniWhileGameWindowOpen/UpdateMiniHiddenByGameWindow/ScreenRectOf).
// CanvasesOfSideItems удалена вместе с кнопками полосы (_sideItems): белый список
// канвасов всегда был пуст и удаление тождественно.
internal static partial class MapOverlayController
{
	/// <summary>Диагностика тултипа пишется один раз за сессию: иначе наведение на
	/// кнопку засоряет лог на каждом ховере. Сброс — ResetWorld (смена мира или
	/// конец сессии): без него вторая MP-сессия того же процесса строку уже не видела.</summary>
	private static bool _tooltipAttachLogged;

	/// <summary>Нижняя панель выбора построек (Toolbar) гасится при открытой карте
	/// (запрос пользователя) и возвращается при закрытии/сбросе. Кнопки карты
	/// занимают её место внизу по центру. Полнокартный путь — сейчас мёртв
	/// (FullMapEnabled=false, Session.cs).</summary>
	private static bool _toolbarHiddenByUs;

	private static void SetGameToolbarVisible(bool visible)
	{
		try
		{
			var toolbar = Toolbar.Current;
			if (toolbar == null)
			{
				return;
			}
			var toolbarObject = toolbar.gameObject;
			if (visible)
			{
				if (_toolbarHiddenByUs)
				{
					toolbarObject.SetActive(true);
					_toolbarHiddenByUs = false;
					MpLog.Info("MAP: нижняя панель построек возвращена");
				}
			}
			else if (toolbarObject.activeSelf)
			{
				toolbarObject.SetActive(false);
				_toolbarHiddenByUs = true;
				MpLog.Dbg("MAP: нижняя панель построек скрыта");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SetGameToolbarVisible: {ex.Message}");
		}
	}

	/// <summary>Пока карта открыта: (1) GraphicRaycaster ВСЕХ чужих канвасов выключен —
	/// игровой UI остаётся видимым (деньги/игроки), но не реагирует на мышь: ни ховеров,
	/// ни всплывающих тултипов, ни кликов по меню; (2) верхние меню канваса GameUI
	/// гасятся, кроме белого списка (деньги/игроки/важное). Всё возвращается при закрытии.
	/// Полнокартный путь — сейчас мёртв (FullMapEnabled=false, Session.cs).</summary>
	private static readonly List<GraphicRaycaster> _disabledRaycasters = new();

	private static readonly List<GameObject> _hiddenGameUi = new();

	private static bool _gameUiDumped;

	private static readonly string[] _gameUiWhitelist = new string[]
	{
		"budget", "money", "balance", "player", "session", "notif", "clock", "time", "pause", "daynight",
		// Тулбар НЕ гасим: полоса кнопок карты живёт в его контейнере
		// (TryAdoptGameToolbarContainer). Раньше он попадал под гашение вместе со
		// всем moderngameui, и наши кнопки исчезали вместе с ним — полосы не было
		// видно, хотя кнопки создавались (лог: «7 чужих кнопок скрыто», toolbar off).
		"toolbar"
	};

	private static void SetGameUiSuppressed(bool suppress)
	{
		try
		{
			if (suppress)
			{
				var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>(includeInactive: true);
				var canvasList = canvases;
				foreach (var canvas in canvasList)
				{
					if (canvas == _canvas)
					{
						continue;
					}
					var raycaster = canvas.GetComponent<GraphicRaycaster>();
					if (raycaster != null && raycaster.enabled)
					{
						raycaster.enabled = false;
						_disabledRaycasters.Add(raycaster);
					}
					if (canvas.name == "GameUI")
					{
						SuppressGameUiChildren(canvas.transform);
					}
				}
				MpLog.Dbg($"MAP: рейкастеры погашены — {_disabledRaycasters.Count}");
			}
			else
			{
				foreach (var disabledRaycaster in _disabledRaycasters)
				{
					if (disabledRaycaster == null)
					{
						continue;
					}
					// Рейкастер канваса фрейма — игровое состояние: Frame.Hide()/Close()
					// сами его гасят и ставят IsVisible=false (game_full, Frame.cs), а
					// Show() включает обратно. Если фрейм скрылся, пока карта была
					// открыта, «выключен» — уже решение игры, включать поверх нельзя
					// (скрытое окно снова ловило бы клики). Канвасы БЕЗ фрейма
					// (HUD/GameUI — только из сцены) игра так не гасит: их возвращаем.
					var frame = disabledRaycaster.GetComponent<Frame>();
					if (frame == null || frame.IsVisible)
					{
						disabledRaycaster.enabled = true;
					}
				}
				_disabledRaycasters.Clear();
				foreach (var hidden in _hiddenGameUi)
				{
					if (hidden != null)
					{
						hidden.SetActive(true);
					}
				}
				_hiddenGameUi.Clear();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SetGameUiSuppressed: {ex.Message}");
		}
	}

	private static void SuppressGameUiChildren(Transform gameUi)
	{
		var dump = !_gameUiDumped ? new StringBuilder("MAP GameUI children:") : null;
		for (int i = 0; i < gameUi.childCount; i++)
		{
			var child = gameUi.GetChild(i);
			string childName = child.name.ToLowerInvariant();
			dump?.Append(" [").Append(childName).Append(child.gameObject.activeSelf ? "" : " off").Append("]");
			bool whitelisted = false;
			string[] gameUiWhitelist = _gameUiWhitelist;
			foreach (string allowedName in gameUiWhitelist)
			{
				if (childName.Contains(allowedName))
				{
					whitelisted = true;
					break;
				}
			}
			// у GameUI всего два ребёнка (common, moderngameui) — белый список на этом
			// уровне не совпадал ни с чем, и гасился весь HUD, включая часы (DayNight) и
			// лог уведомлений. Внутри moderngameui применяем список к его детям
			if (!whitelisted && childName == "moderngameui" && child.gameObject.activeSelf)
			{
				SuppressGameUiChildren(child);
				continue;
			}
			if (!whitelisted && child.gameObject.activeSelf)
			{
				child.gameObject.SetActive(false);
				_hiddenGameUi.Add(child.gameObject);
			}
		}
		if (dump != null)
		{
			_gameUiDumped = true;
			MpLog.Info(dump.ToString());
		}
	}

	/// <summary>Окно игры получает приоритет над картой (§7): любое новое окно (статистика/
	/// настройки/игроки/прочие Frame) закрывает карту — модалки больше не проваливаются
	/// за неё. Подписка идемпотентна, живёт вечно (UIManager переживает миры).</summary>
	private static UIManager _hookedUiManager;

	private static void WireFrameHook()
	{
		// UIManager переживает смены мира/меню (пересоздаётся) — подписка «один раз»
		// терялась со старым инстансом, и авто-закрытие карты поверх чужого окна
		// молча умирало до конца процесса. Перепривязываемся при смене инстанса
		try
		{
			var uiManager = UIManager.Current;
			if (uiManager == null || ReferenceEquals(uiManager, _hookedUiManager))
			{
				return;
			}
			if (_hookedUiManager != null)
			{
				_hookedUiManager.FrameAttached -= OnGameFrameAttached;
			}
			uiManager.FrameAttached += OnGameFrameAttached;
			_hookedUiManager = uiManager;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.WireFrameHook: {ex.Message}");
		}
	}

	private static void OnGameFrameAttached(Frame frame)
	{
		try
		{
			// Tooltip у игры — это Popup, а Popup наследует MovingFrame, то есть
			// «окно». Из-за этого наведение на кнопку полосы (у нас штатный
			// Tooltip.For на каждой кнопке) поднимало Frame — и авто-закрытие карты
			// срабатывало на НАШЕЙ ЖЕ подсказке: наведёшь на «выход» — карта гаснет.
			// Лог: «открылось окно игры (Tooltip) — карта закрыта».
			// Подсказка по наведению — не открытое окно: карту она не закрывает.
			// Настоящие окна (настройки, диалоги) по-прежнему закрывают.
			if (frame is Tooltip)
			{
				// Разовая диагностика цепочки тултипа: дошёл ли он до UIManager.
				// Если строки нет — тултип не создаётся вовсе (нет PointerEnter,
				// то есть рейкастер погашен). Раньше это выглядело как тишина.
				if (!_tooltipAttachLogged)
				{
					_tooltipAttachLogged = true;
					MpLog.Info($"MAP: тултип создан ({frame.name})");
				}
				return;
			}
			if (IsFullOpen())
			{
				CloseFull();
				MpLog.Dbg($"MAP: открылось окно игры ({(frame != null ? frame.name : "?")}) — карта закрыта");
			}
			// любое игровое окно (настройки/диалоги) — НАД мини-картой:
			// наш overlay-канвас сортировкой выше игровых окон, поэтому пока окно
			// открыто — мини-карту прячем (живой прогон настройки перекрывались
			// миникартой). Полная карта закрывается целиком выше
			HideMiniWhileGameWindowOpen(frame);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.OnGameFrameAttached: {ex.Message}");
		}
	}

	private static void HideMiniWhileGameWindowOpen(Frame frame)
	{
		// сразу, не дожидаясь кадра опроса: окно не должно мигнуть под мини-картой
		if ((frame is MovingFrame || frame is WorldMapFrame) && _miniRoot != null)
		{
			_miniHiddenByGameWindow = true;
			if (frame is WorldMapFrame)
			{
				SessionHud.SetHiddenByGameUi(true);
			}
			// и перепроверить по факту на ближайшем тике: ложное срабатывание (окно
			// открылось НЕ над мини) иначе держало бы мини скрытой до конца троттл-окна
			_nextMiniWindowCheckAt = 0f;
		}
	}

	private static readonly FieldInfo _uiFramesField = typeof(UIManager).GetField("_frames",
		BindingFlags.Instance | BindingFlags.NonPublic);

	/// <summary>Единственный буфер углов контроллера: заполняется ScreenRectOf и используется
	/// обоими partial-файлами (включая ViewportScreenRect из View.cs — раньше там был свой
	/// дубль-буфер). Вызовы не вложены, реентерабельность не нужна.</summary>
	private static readonly Vector3[] _cornersBuf = new Vector3[4];

	/// <summary>Троттл опроса «окно перекрывает мини» — 0.5 с (каденция соседних мини-путей:
	/// ростер/бейджи городов), чтобы рефлексия и GetWorldCorners не шли каждым кадром.
	/// FrameAttached сбрасывает в 0 — ближайший тик перепроверяет по факту.</summary>
	private static float _nextMiniWindowCheckAt;

	/// <summary>Мини-карта прячется, пока ВИДИМОЕ окно/попап игры перекрывает её круг.
	/// Раньше: подписка на frame.Closed по FrameAttached. Но FrameAttached приходит лишь
	/// при первом Attach, а попапы (меню в правом верхнем углу, видимость) только
	/// Hide()-ятся и Closed не шлют никогда. Итог: меню игры рисовалось ПОД мини-картой,
	/// клик по пункту попадал в мини-карту и открывал полную карту; после её закрытия
	/// попап оставался IsVisible под кругом, и кнопка меню больше ничего не открывала
	/// (Popup.Show при IsVisible выходит сразу). Теперь — опрос видимых окон раз в 0.5 с:
	/// новое окно прячется мгновенно по FrameAttached (HideMiniWhileGameWindowOpen),
	/// а опрос подтверждает/снимает скрытие по факту перекрытия.</summary>
	internal static void InvalidateMiniWindowCheck()
	{
		_nextMiniWindowCheckAt = 0f;
	}

	private static void UpdateMiniHiddenByGameWindow()
	{
		if (Time.unscaledTime < _nextMiniWindowCheckAt)
		{
			return;
		}
		_nextMiniWindowCheckAt = Time.unscaledTime + 0.5f;
		bool hide = false;
		bool hideHud = false;
		try
		{
			var ui = UIManager.Current;
			bool hudExpanded = SessionHud.IsExpanded;
			bool settingsOpen = false;
			if (ui != null && _miniRoot != null)
			{
				var settings = ui.FindWindow<MpSettingsWindow>();
				settingsOpen = settings != null && settings.IsVisible;
				if (hudExpanded || settingsOpen)
				{
					hide = true;
				}
			}
			if (!hudExpanded && !settingsOpen && ui != null && _miniRoot != null
				&& _uiFramesField?.GetValue(ui) is List<Frame> frames && frames.Count > 0)
			{
				var mini = ScreenRectOf((RectTransform)_miniRoot.transform, null);
				for (int i = 0; i < frames.Count && !hideHud; i++)
				{
					var frame = frames[i];
					// Тултип — тоже MovingFrame (Tooltip : Popup : MovingFrame) и сидит в
					// _frames, но «подсказка по наведению — не открытое окно» — то же правило,
					// что в OnGameFrameAttached выше. Без исключения ховер у круга мини
					// держал её скрытой на всё время показа подсказки.
					if (frame == null
						|| !(frame is MovingFrame || frame is WorldMapFrame)
						|| frame is Tooltip
						|| !frame.IsVisible
						|| !frame.gameObject.activeInHierarchy
						|| frame.RectTransform == null)
					{
						continue;
					}
					if (frame is WorldMapFrame)
					{
						// Новый WorldMapFrame — Frame, а не MovingFrame. Он полноэкранный:
						// прячем и мини-карту, и HUD, иначе наш верхний канвас перекроет карту.
						hide = true;
						hideHud = true;
						break;
					}
					var canvas = frame.GetComponentInParent<Canvas>();
					var cam = (canvas != null && canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
						? canvas.rootCanvas.worldCamera
						: null;
					hide = ScreenRectOf(frame.RectTransform, cam).Overlaps(mini);
				}
			}
			// В режимах прогулки/поездки игра показывает свой WorldMinimap в том же углу.
			if (IsOfficialMinimapActive())
			{
				hide = true;
				hideHud = true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdateMiniHiddenByGameWindow: {ex.Message}");
		}
		_miniHiddenByGameWindow = hide;
		SessionHud.SetHiddenByGameUi(hideHud);
	}

	private static Rect ScreenRectOf(RectTransform rt, Camera cam)
	{
		rt.GetWorldCorners(_cornersBuf);
		var min = new Vector2(float.MaxValue, float.MaxValue);
		var max = new Vector2(float.MinValue, float.MinValue);
		for (int i = 0; i < 4; i++)
		{
			var p = RectTransformUtility.WorldToScreenPoint(cam, _cornersBuf[i]);
			min = Vector2.Min(min, p);
			max = Vector2.Max(max, p);
		}
		return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
	}

	// FieldInfo кэшируется: раньше GetField выполнялся при каждом вызове
	// SetIndicatorsVisible, пока список канвасов не найден (паттерн _uiFramesField выше)
	private static readonly FieldInfo _indicatorRootField = typeof(IndicatorManager).GetField("_root",
		BindingFlags.Instance | BindingFlags.NonPublic);

	/// <summary>ВСЕ канвасы под корнем IndicatorManager (скриншот показал: гашения
	/// одного корневого мало — слои Labels/Indicators это ВЛОЖЕННЫЕ канвасы, рисуют
	/// независимо). Пока полная карта открыта — гасим весь список, при закрытии возвращаем.
	/// Полнокартный путь — сейчас мёртв (FullMapEnabled=false, Session.cs).</summary>
	private static void SetIndicatorsVisible(bool visible)
	{
		try
		{
			if (_indicatorCanvases.Count == 0 && !visible)
			{
				var indicatorManager = Manager<IndicatorManager>.Current;
				if (indicatorManager == null)
				{
					return;
				}
				var root = _indicatorRootField?.GetValue(indicatorManager) as Component;
				if (root != null)
				{
					_indicatorCanvases.AddRange(root.GetComponentsInChildren<Canvas>(includeInactive: true));
				}
				if (_indicatorCanvases.Count == 0)
				{
					MpLog.Dbg("MAP: канвасы индикаторов не найдены");
				}
			}
			int toggled = 0;
			foreach (var indicatorCanvas in _indicatorCanvases)
			{
				if (indicatorCanvas != null && indicatorCanvas.enabled != visible)
				{
					indicatorCanvas.enabled = visible;
					toggled++;
				}
			}
			_indicatorsHiddenByUs = !visible;
			if (!visible && toggled > 0)
			{
				MpLog.Info($"MAP: погашено канвасов индикаторов: {toggled} (всего {_indicatorCanvases.Count})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SetIndicatorsVisible: {ex.Message}");
		}
	}
}

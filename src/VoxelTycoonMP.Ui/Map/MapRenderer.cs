using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Единственный владелец служебной ортокамеры и RT карты: камера
/// disabled между проходами, рендер ТОЛЬКО явным вызовом по расписанию контроллера.
/// Глобальное состояние экранируется хуками OnBefore/AfterIconRender (internal игры →
/// reflection) и Clouds-брекетом — паттерн пробы Этапа 0, живьём проверен.
/// aspect задаётся явно по размеру RT: проекция не зависит от аспекта экрана.</summary>
internal static class MapRenderer
{
	private const int MiniRtSize = 256;

	/// <summary>Полный RT рендерится с ЗАПАСОМ ×RenderMargin: гладкий пан сдвигает uvRect
	/// внутри настоящих пикселей — без clamp-размытия краёв («плыло при движении»).</summary>
	private const float RenderMargin = 1.6f;

	private const int FullRtLongSide = 1600;

	private static Camera _camera;

	private static readonly Stopwatch _sw = new();

	public static RenderTexture MiniRt { get; private set; }

	public static RenderTexture FullRt { get; private set; }

	private static Camera EnsureCamera()
	{
		if (_camera == null)
		{
			var cameraObject = new GameObject("VTMP_MapCamera");
			_camera = cameraObject.AddComponent<Camera>();
			// allowlist-маска: 0=Default, 4=Water(стандартный Unity),
			// 10=здания (Building.gameObject.layer=10 в исходнике игры), 8=воксели
			// рельефа (проверен живьём на Этапе 0). НЕ «всё кроме UI»
			_camera.cullingMask = (1 << 0) | (1 << 4) | (1 << 10) | (1 << 8);
			_camera.clearFlags = CameraClearFlags.SolidColor;
			_camera.backgroundColor = new Color(0.15f, 0.17f, 0.2f, 1f);
			_camera.orthographic = true;
			// камера на Y=400, взгляд вниз: near=-50 захватывает 50ед. НАД камерой,
			// far=600 достаёт до Y=-200 — весь рельеф (0..255) и здания с запасом,
			// без тысячи юнитов пустоты в frustum
			_camera.nearClipPlane = -50f;
			_camera.farClipPlane = 600f;
			_camera.enabled = false;
			cameraObject.SetActive(false);
			MpLog.Dbg("MAP: служебная камера создана (без MainCamera/AudioListener, disabled)");
		}
		return _camera;
	}

	public static void EnsureMiniRt()
	{
		if (MiniRt == null)
		{
			MiniRt = NewRt(MiniRtSize, MiniRtSize, "VTMP_MapMiniRt");
		}
	}

	/// <summary>Полный RT: длинная сторона FullRtLongSide, аспект viewport. Пересоздаётся
	/// только при изменении размера (план §6.3 — не дёргать цель на каждый пиксель resize).
	/// Возвращает фактический аспект RT — контроллер синхронизирует им DesiredView.</summary>
	public static float EnsureFullRt(float aspect)
	{
		float clampedAspect = Mathf.Clamp(aspect, 0.25f, 4f);
		int w;
		int h;
		if (clampedAspect >= 1f)
		{
			w = FullRtLongSide;
			h = Mathf.Max(128, Mathf.RoundToInt(FullRtLongSide / clampedAspect));
		}
		else
		{
			h = FullRtLongSide;
			w = Mathf.Max(128, Mathf.RoundToInt(FullRtLongSide * clampedAspect));
		}
		if (FullRt == null || FullRt.width != w || FullRt.height != h)
		{
			if (FullRt != null)
			{
				FullRt.Release();
				UnityEngine.Object.Destroy(FullRt);
				FullRt = null;
			}
			FullRt = NewRt(w, h, "VTMP_MapFullRt");
		}
		return aspectRatio(FullRt);
	}

	/// <summary>Один проход рендера вида view в rt. Исключение уйдёт вызывающему
	/// (контроллер → Fault), finally гарантирует восстановление глобального состояния.</summary>
	public static void Render(in MapView view, RenderTexture rt)
	{
		var camera = EnsureCamera();
		_sw.Restart();
		bool enabled = LazyManager<Clouds>.Current.Enabled;
		bool whiteModeHooked = false;
		try
		{
			// активация камеры — строго первой строкой внутри try: исключение выше
			// (например, NRE на Clouds.Current при чтении enabled) не оставит
			// GameObject активным мимо finally
			camera.gameObject.SetActive(true);
			LazyManager<Clouds>.Current.Enabled = false;
			if (SceneController.Current is GameController)
			{
				CallIconRenderHook(typeof(WhiteMode), "OnBeforeIconRender");
				whiteModeHooked = true;
			}
			CallIconRenderHook(typeof(LightingManager), "OnBeforeIconRender");
			camera.transform.position = new Vector3(view.CenterX, 400f, view.CenterZ);
			camera.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
			// в RT кладём вид С ЗАПАСОМ (RenderMargin): центр тот же, охват больше —
			// uv-сдвиги гладкого пана остаются внутри реальных пикселей
			camera.orthographicSize = view.Size * RenderMargin;
			camera.targetTexture = rt;
			// ПОСЛЕ назначения targetTexture: Unity сам переопределяет аспект под RT —
			// назначаем ещё раз фактическим аспектом RT, чтобы проекция совпадала точно
			camera.aspect = aspectRatio(rt);
			CameraExtensions.Render(camera, notifyCanvases: false);
		}
		finally
		{
			CallIconRenderHook(typeof(LightingManager), "OnAfterIconRender");
			if (whiteModeHooked)
			{
				CallIconRenderHook(typeof(WhiteMode), "OnAfterIconRender");
			}
			LazyManager<Clouds>.Current.Enabled = enabled;
			camera.targetTexture = null;
			camera.gameObject.SetActive(false);
		}
		_sw.Stop();
		NoteRenderStat(rt == MiniRt, _sw.Elapsed.TotalMilliseconds);
	}

	// Бюджет проходов карты: 0.5с-инвалидация мини рендерит мир даже без движения —
	// без замера это невидимый налог на кадр. Окно 30с, avg/max/count по целям (как HOST HEALTH)
	private static double _statMsMini;
	private static double _statMsFull;
	private static long _statCntMini;
	private static long _statCntFull;
	private static double _statMaxMini;
	private static double _statMaxFull;
	private static float _statSinceAt = -1f;

	private static void NoteRenderStat(bool isMini, double ms)
	{
		if (isMini)
		{
			_statMsMini += ms;
			_statCntMini++;
			_statMaxMini = Math.Max(_statMaxMini, ms);
		}
		else
		{
			_statMsFull += ms;
			_statCntFull++;
			_statMaxFull = Math.Max(_statMaxFull, ms);
		}
		float now = Time.realtimeSinceStartup;
		if (_statSinceAt < 0f)
		{
			_statSinceAt = now;
		}
		else if (now - _statSinceAt >= 30f)
		{
			string line = "MAP RENDER 30s:";
			line += _statCntMini > 0
				? $" mini n={_statCntMini} avg={_statMsMini / _statCntMini:0.0}ms max={_statMaxMini:0.0}ms"
				: " mini n=0";
			line += _statCntFull > 0
				? $" | full n={_statCntFull} avg={_statMsFull / _statCntFull:0.0}ms max={_statMaxFull:0.0}ms"
				: " | full n=0";
			MpLog.Info(line);
			_statMsMini = _statMsFull = 0.0;
			_statCntMini = _statCntFull = 0;
			_statMaxMini = _statMaxFull = 0.0;
			_statSinceAt = now;
		}
	}

	/// <summary>Смена мира: RT освобождаются (план §9 ResetWorld), камера переживает —
	/// она миров не держит и пересоздаётся лениво, если сцена её убила.</summary>
	public static void ReleaseRts()
	{
		if (MiniRt != null)
		{
			MiniRt.Release();
			UnityEngine.Object.Destroy(MiniRt);
			MiniRt = null;
		}
		if (FullRt != null)
		{
			FullRt.Release();
			UnityEngine.Object.Destroy(FullRt);
			FullRt = null;
		}
	}

	public static void ReleaseAll()
	{
		ReleaseRts();
		if (_camera != null)
		{
			UnityEngine.Object.Destroy(_camera.gameObject);
			_camera = null;
		}
	}

	private static RenderTexture NewRt(int w, int h, string name)
	{
		var texture = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32)
		{
			name = name
		};
		return texture;
	}

	private static float aspectRatio(RenderTexture rt)
	{
		return rt.width / (float)rt.height;
	}

	// reflection по internal-методам игры: без кэша GetProperty/GetMethod гонялись
	// на КАЖДЫЙ проход рендера (2-4 вызова каждые 0.5с мини-инвалидации)
	private static readonly Dictionary<string, PropertyInfo> _currentPropCache = new();

	private static readonly Dictionary<string, MethodInfo> _hookCache = new();

	private static void CallIconRenderHook(Type managerType, string methodName)
	{
		try
		{
			string cacheKey = $"{managerType.FullName}.{methodName}";
			if (!_currentPropCache.TryGetValue($"C:{managerType.FullName}", out var currentProperty))
			{
				currentProperty = managerType.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				_currentPropCache[$"C:{managerType.FullName}"] = currentProperty;
			}
			if (!_hookCache.TryGetValue(cacheKey, out var hook))
			{
				hook = managerType.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				_hookCache[cacheKey] = hook;
			}
			if (currentProperty == null || hook == null)
			{
				return;
			}
			object manager = currentProperty.GetValue(null);
			if (manager != null)
			{
				hook.Invoke(manager, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP hook {managerType.Name}.{methodName}: {ex.Message}");
		}
	}
}

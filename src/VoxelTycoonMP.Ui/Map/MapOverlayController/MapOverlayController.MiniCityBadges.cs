using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Компактные метки городов на миникарте: точка + имя над ней. Полные бейджи (с населением/иконкой)
// остались только для полной карты (сейчас отключена). Здесь — маленький маркер, читаемый на круге 160px.
// Слой — ребёнок _miniRoot (вращается вместе с картой: позиция следует за миром), но каждый маркер
// контр-вращается на -_miniRotation, чтобы текст оставался горизонтальным.
internal static partial class MapOverlayController
{
	private sealed class MiniCityMarker
	{
		public GameObject Go;
		public RectTransform Rt;
		public City City;
	}

	private static RectTransform _miniCityLayer;

	private static readonly Dictionary<int, MiniCityMarker> _miniCityById = new();

	private static void EnsureMiniCityLayer()
	{
		if (_miniCityLayer != null || _miniRoot == null)
		{
			return;
		}
		var layer = new GameObject("CityMarkers", typeof(RectTransform));
		// внутри круга с маской (родитель земли): подписи у края обрезаются по окружности, а не торчат наружу
		var maskedParent = _miniGround != null ? _miniGround.transform.parent : _miniRoot.transform;
		layer.transform.SetParent(maskedParent, false);
		_miniCityLayer = layer.GetComponent<RectTransform>();
		_miniCityLayer.anchorMin = _miniCityLayer.anchorMax = new Vector2(0.5f, 0.5f);
		_miniCityLayer.sizeDelta = new Vector2(MiniDiameter, MiniDiameter);
		_miniCityLayer.anchoredPosition = Vector2.zero;
	}

	private static MiniCityMarker CreateMiniCityMarker(City city)
	{
		var go = new GameObject("City", typeof(RectTransform));
		go.transform.SetParent(_miniCityLayer, false);
		var rt = go.GetComponent<RectTransform>();
		rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
		rt.sizeDelta = new Vector2(8f, 8f);

		// точка города
		var dotGo = new GameObject("Dot", typeof(Image));
		dotGo.transform.SetParent(rt, false);
		var dotImg = dotGo.GetComponent<Image>();
		dotImg.sprite = GetMarkerSprite(MarkerShape.Dot);
		dotImg.color = GameColors.CityColor;
		dotImg.raycastTarget = false;
		var dotRt = dotGo.GetComponent<RectTransform>();
		dotRt.anchorMin = dotRt.anchorMax = dotRt.pivot = new Vector2(0.5f, 0.5f);
		dotRt.sizeDelta = new Vector2(8f, 8f);

		// имя над точкой
		var label = MpUi.MakeText(rt, city.Name ?? "", 9, new Color32(0x27, 0x2F, 0x2A, 0xFF), bold: true);
		label.alignment = TextAnchor.MiddleCenter;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.raycastTarget = false;
		var labelRt = label.GetComponent<RectTransform>();
		labelRt.anchorMin = labelRt.anchorMax = labelRt.pivot = new Vector2(0.5f, 0.5f);
		labelRt.anchoredPosition = new Vector2(0f, 10f);
		float labelWidth = Mathf.Max(18f, label.preferredWidth + 8f);
		const float labelHeight = 13f;
		var borderGo = new GameObject("LabelBorder", typeof(RectTransform));
		borderGo.transform.SetParent(rt, false);
		borderGo.transform.SetSiblingIndex(label.transform.GetSiblingIndex());
		var border = borderGo.AddComponent<VoxelTycoon.UI.Panel>();
		border.CornersType = VoxelTycoon.UI.PanelCornerType.Round3;
		border.color = new Color32(0xB5, 0xAF, 0xA0, 0xE6);
		border.raycastTarget = false;
		var borderRt = (RectTransform)borderGo.transform;
		borderRt.anchorMin = borderRt.anchorMax = borderRt.pivot = new Vector2(0.5f, 0.5f);
		borderRt.anchoredPosition = new Vector2(0f, 10f);
		borderRt.sizeDelta = new Vector2(labelWidth, labelHeight);
		var labelBgGo = new GameObject("LabelBg", typeof(RectTransform));
		labelBgGo.transform.SetParent(rt, false);
		labelBgGo.transform.SetSiblingIndex(label.transform.GetSiblingIndex());
		var labelBg = labelBgGo.AddComponent<VoxelTycoon.UI.Panel>();
		labelBg.CornersType = VoxelTycoon.UI.PanelCornerType.Round3;
		labelBg.color = new Color32(0xFB, 0xF9, 0xF0, 0xF4);
		labelBg.raycastTarget = false;
		var labelBgRt = (RectTransform)labelBgGo.transform;
		labelBgRt.anchorMin = labelBgRt.anchorMax = labelBgRt.pivot = new Vector2(0.5f, 0.5f);
		labelBgRt.anchoredPosition = new Vector2(0f, 10f);
		labelBgRt.sizeDelta = new Vector2(labelWidth - 2f, labelHeight - 2f);

		return new MiniCityMarker { Go = go, Rt = rt, City = city };
	}

	private static float _nextMiniCityCheckAt;

	// троттл лога ошибок тика: персистентное исключение не должно писать лог каждый кадр
	private static float _nextMiniCityErrorAt;

	private static bool MiniCitySetChanged(ImmutableList<City> cities)
	{
		if (cities.Count != _miniCityById.Count)
		{
			return true;
		}
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city != null && !_miniCityById.ContainsKey(city.Id))
			{
				return true;
			}
		}
		return false;
	}

	private static void UpdateMiniCityMarkers()
	{
		try
		{
			// настройка — единственный живой источник: полная карта выключена (FullMapEnabled=false),
			// её тумблер, синхронизировавший _showCities с MapLayerCities, недостижим — без чтения
			// здесь выключенный в настройках слой городов не действовал ни на одну поверхность
			if (!_showCities || !MpSettings.Data.MapLayerCities)
			{
				if (_miniCityLayer != null && _miniCityLayer.gameObject.activeSelf)
				{
					_miniCityLayer.gameObject.SetActive(false);
				}
				return;
			}
			if (!_renderedMini.Valid || _miniRoot == null || !_miniRoot.activeSelf)
			{
				return;
			}
			var cityManager = Manager<CityManager>.Current;
			if (cityManager == null)
			{
				return;
			}
			EnsureMiniCityLayer();
			if (_miniCityLayer != null && !_miniCityLayer.gameObject.activeSelf)
			{
				_miniCityLayer.gameObject.SetActive(true);
			}
			var cities = cityManager.Cities;
			// сверка по набору id (не по числу: город мог смениться при том же числе), не чаще 2 раз в секунду —
			// и сбой пересоздания не крутится каждый кадр
			if (Time.unscaledTime >= _nextMiniCityCheckAt)
			{
				_nextMiniCityCheckAt = Time.unscaledTime + 0.5f;
				if (MiniCitySetChanged(cities))
				{
					RebuildMiniCityMarkers(cities);
				}
			}

			var view = _miniDisplayView;
			// контр-вращение: родитель повёрнут на _miniRotation (обновляется в UpdateMiniRotation
			// ранее в этом же тике — порядок вызовов в TickMiniMap), маркеры возвращаем к горизонтали
			float counter = -_miniRotation;
			foreach (var pair in _miniCityById)
			{
				var marker = pair.Value;
				if (marker.Go == null || marker.City == null)
				{
					continue;
				}
				var anchor = CityBadgeAnchor(marker.City);
				var uv = MapViewTransform.WorldToUv(in view, anchor.x, anchor.y);
				float localX = (uv.x - 0.5f) * MiniDiameter;
				float localY = (uv.y - 0.5f) * MiniDiameter;
				bool visible = localX * localX + localY * localY <= MiniMarkerCullRadius * MiniMarkerCullRadius;
				marker.Go.SetActive(visible);
				if (visible)
				{
					marker.Rt.localPosition = new Vector3(localX, localY, 0f);
					marker.Rt.localEulerAngles = new Vector3(0f, 0f, counter);
				}
			}
		}
		catch (Exception ex)
		{
			// не чаще раза в секунду — как _nextSlowTickLogAt у медленного тика карты (Session.Tick)
			if (Time.unscaledTime >= _nextMiniCityErrorAt)
			{
				_nextMiniCityErrorAt = Time.unscaledTime + 1f;
				MpLog.Dbg($"MAP.UpdateMiniCityMarkers: {ex.Message}");
			}
		}
	}

	private static void RebuildMiniCityMarkers(ImmutableList<City> cities)
	{
		foreach (var pair in _miniCityById)
		{
			if (pair.Value.Go != null)
			{
				UnityEngine.Object.Destroy(pair.Value.Go);
			}
		}
		_miniCityById.Clear();
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city == null)
			{
				continue;
			}
			_miniCityById[city.Id] = CreateMiniCityMarker(city);
		}
		MpLog.Info($"MAP: метки городов на миникарте — {_miniCityById.Count} шт.");
	}

	private static void ResetMiniCityMarkers()
	{
		_miniCityLayer = null;
		_miniCityById.Clear();
	}
}

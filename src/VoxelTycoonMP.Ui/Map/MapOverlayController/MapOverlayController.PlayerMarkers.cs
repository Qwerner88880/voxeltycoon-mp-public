using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Карта: маркеры игроков (по положению их камер) на полной карте и точки на мини-карте.
// Полная карта выключена (FullMapEnabled=false, Session.cs): полнокартные маркеры
// (EnsurePlayerMarkers/MakePlayerMarker/UpdatePlayerMarkers/SetAllPlayerMarkersActive)
// зовутся только из TickFullMap и в текущей сборке не исполняются (OpenFull отсекается
// флагом, IsFullOpen() всегда false); живая часть файла — точки чужих игроков на
// МИНИ-карте (UpdateMiniPlayerMarkers и её помощники).
internal static partial class MapOverlayController
{
	// 70 при радиусе круга 80: точка 8px (пол-точки 4) не липнет к ободу — 6px запаса
	private const float MiniMarkerCullRadius = 70f;

	// возраст данных камеры, после которого точка чужого игрока приглушается: единый порог
	// для полной и мини-карты (док-комментарий CursorSync: «приглушает старше 9с»); keepalive
	// камеры шлётся раз в 4с, поэтому порог меньше 9с приглушал бы точку простаивающего игрока
	private const float MarkerDimAgeSeconds = 9f;

	private static float _nextPlayerMarkerRefreshAt;

	/// <summary>Маркеры игроков: локальный — точка камеры GameCameraView.Target
	/// с белой обводкой; удалённые — CursorSync.TryGetPlayerCameraPosition (12-с встроенная
	/// свежесть, поток живёт независимо от ShowCursors, хост релеит). Позиция — по
	/// RENDERED-виду, как у бейджей городов.</summary>
	private static void EnsurePlayerMarkers()
	{
		if (Time.unscaledTime < _nextPlayerMarkerRefreshAt)
		{
			return;
		}
		_nextPlayerMarkerRefreshAt = Time.unscaledTime + 1f;
		try
		{
			if (_badgeLayer == null)
			{
				return;
			}
			var players = PlayerRegistry.Players;
			int myPlayerId = MultiplayerState.MyPlayerId;
			bool markersChanged = false;
			foreach (var player in players)
			{
				int playerId = player.PlayerId;
				bool isSelf = playerId == myPlayerId;
				if (!isSelf && !CursorSync.TryGetPlayerCameraPosition(playerId, out var _))
				{
					continue;
				}
				if (_playerMarkers.FindIndex(m => m.PlayerId == playerId) < 0)
				{
					// своё имя берём из настроек (в solo-сессии запись реестра может быть пустой —
					// «ник человека не виден»); цвет — авто-цвет по имени
					string displayName = isSelf ? MpSettings.DisplayName : player.Name;
					MakePlayerMarker(playerId, isSelf, displayName, isSelf ? null : player.ColorHex);
					markersChanged = true;
				}
			}
			for (int markerIndex = _playerMarkers.Count - 1; markerIndex >= 0; markerIndex--)
			{
				var marker = _playerMarkers[markerIndex];
				int id = marker.PlayerId;
				if (marker.IsSelf)
				{
					continue;
				}
				bool hasCameraPosition = false;
				foreach (var candidatePlayer in players)
				{
					if (candidatePlayer.PlayerId == id)
					{
						hasCameraPosition = CursorSync.TryGetPlayerCameraPosition(id, out var _);
						break;
					}
				}
				if (!hasCameraPosition)
				{
					if (marker.Go != null)
					{
						UnityEngine.Object.Destroy(marker.Go);
					}
					_playerMarkers.RemoveAt(markerIndex);
					markersChanged = true;
				}
			}
			if (markersChanged)
			{
				MpLog.Dbg($"MAP: маркеры игроков — {_playerMarkers.Count}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.EnsurePlayerMarkers: {ex.Message}");
		}
	}

	private static void MakePlayerMarker(int playerId, bool isSelf, string name, string colorHex)
	{
		var markerObject = new GameObject("PlayerMarker", typeof(RectTransform));
		markerObject.transform.SetParent(_badgeLayer, false);
		var color = MpUi.ColorOf(colorHex, name);
		Image image = null;
		if (isSelf)
		{
			var ringObject = new GameObject("Ring", typeof(Image));
			ringObject.transform.SetParent(markerObject.transform, false);
			image = ringObject.GetComponent<Image>();
			image.sprite = GetCircleSprite();
			image.color = Color.white;
			image.raycastTarget = false;
			var ringRect = ringObject.GetComponent<RectTransform>();
			ringRect.anchorMin = ringRect.anchorMax = ringRect.pivot = new Vector2(0.5f, 0.5f);
			ringRect.sizeDelta = new Vector2(22f, 22f);
		}
		var dotObject = new GameObject("Dot", typeof(Image));
		dotObject.transform.SetParent(markerObject.transform, false);
		var dotImage = dotObject.GetComponent<Image>();
		dotImage.sprite = GetMarkerSprite(MarkerShape.Dot);
		dotImage.color = color;
		dotImage.raycastTarget = false;
		var dotRect = dotObject.GetComponent<RectTransform>();
		dotRect.anchorMin = dotRect.anchorMax = dotRect.pivot = new Vector2(0.5f, 0.5f);
		dotRect.sizeDelta = new Vector2(!isSelf ? 14f : 16f, !isSelf ? 14f : 16f);
		Text label = null;
		if (!string.IsNullOrEmpty(name))
		{
			label = MpUi.MakeText(markerObject.transform, name, 11);
			label.alignment = TextAnchor.UpperCenter;
			label.raycastTarget = false;
			label.color = new Color(1f, 1f, 1f, 0.95f);
			AddLabelOutline(label);
			var labelRect = label.GetComponent<RectTransform>();
			labelRect.anchorMin = labelRect.anchorMax = new Vector2(0.5f, 0.5f);
			labelRect.pivot = new Vector2(0.5f, 1f);
			labelRect.anchoredPosition = new Vector2(0f, -10f);
			labelRect.sizeDelta = new Vector2(140f, 16f);
		}
		var markerRect = markerObject.GetComponent<RectTransform>();
		markerRect.anchorMin = markerRect.anchorMax = new Vector2(0f, 0f);
		markerRect.pivot = new Vector2(0.5f, 0.5f);
		_playerMarkers.Add(new PlayerMarker
		{
			Go = markerObject,
			Dot = dotImage,
			Ring = image,
			Label = label,
			Rt = markerRect,
			PlayerId = playerId,
			IsSelf = isSelf
		});
	}

	private static void UpdatePlayerMarkers()
	{
		if (!_rendered.Valid || _badgeLayer == null || _playerMarkers.Count == 0 || !_showPlayers)
		{
			if (!_showPlayers)
			{
				SetAllPlayerMarkersActive(active: false);
			}
			return;
		}
		try
		{
			var rect = _badgeLayer.rect;
			if (rect.width < 1f || rect.height < 1f)
			{
				return;
			}
			var view = CurrentDisplayView();
			foreach (var marker in _playerMarkers)
			{
				var go = marker.Go;
				if (go == null)
				{
					continue;
				}
				Vector2 world;
				float markerAge = 0f;
				if (marker.IsSelf)
				{
					var cameraXZ = LocalCameraXZ();
					world = cameraXZ;
				}
				else if (!CursorSync.TryGetPlayerCameraPosition(marker.PlayerId, out var position, out markerAge))
				{
					go.SetActive(false);
					continue;
				}
				else
				{
					world = new Vector2(position.x, position.z);
				}
				if (marker.Dot != null)
				{
					var dotColor = marker.Dot.color;
					float dotAlpha = markerAge > MarkerDimAgeSeconds ? 0.4f : 1f;
					if (!Mathf.Approximately(dotColor.a, dotAlpha))
					{
						dotColor.a = dotAlpha;
						marker.Dot.color = dotColor;
					}
				}
				var markerUv = MapViewTransform.WorldToUv(in view, world.x, world.y);
				float x = rect.xMin + markerUv.x * rect.width;
				float y = rect.yMin + markerUv.y * rect.height;
				bool isVisible = x >= rect.xMin - 60f && x <= rect.xMax + 60f && y >= rect.yMin - 40f && y <= rect.yMax + 40f;
				go.SetActive(isVisible);
				if (isVisible && marker.Rt != null)
				{
					marker.Rt.localPosition = new Vector3(x, y, 0f);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.UpdatePlayerMarkers: {ex.Message}");
		}
	}

	private static void SetAllPlayerMarkersActive(bool active)
	{
		foreach (var marker in _playerMarkers)
		{
			if (marker.Go != null)
			{
				marker.Go.SetActive(active);
			}
		}
	}

	// троттл лога ошибок тика: персистентное исключение не должно писать лог каждый кадр
	private static float _nextMiniPlayerErrorAt;

	/// <summary>Маркеры на мини-карте: только удалённые игроки (своя камера — всегда центр
	/// мини), точки 8px внутри круга, по RENDERED-виду мини. Родитель — слой под маской.
	/// Кэш id→точка + ростер раз в 0.5с: раньше каждый кадр копировался список игроков
	/// и делался Transform.Find с конкатенацией строки (GC-шум). Точка старше 9с
	/// приглушается, старше 12с — скрывается (семантика CursorSync).</summary>
	private static void UpdateMiniPlayerMarkers()
	{
		try
		{
			if (!_renderedMini.Valid || _miniRoot == null || !_miniRoot.activeSelf)
			{
				return;
			}
			EnsureMiniMarkersLayer();
			RefreshMiniRoster(Time.unscaledTime);
			var view = _miniDisplayView;
			int myPlayerId = MultiplayerState.MyPlayerId;
			foreach (var player in _miniRoster)
			{
				if (player.PlayerId == myPlayerId)
				{
					continue;
				}
				// ПОТЕРЯ ДАННЫХ = СКРЫТИЕ, не «continue»:
				// раньше при возрасте >6с TryGetPlayerCameraPosition возвращал false
				// и точка с ArrowGo замирали навсегда в последнем положении — фантом
				if (!CursorSync.TryGetPlayerCameraPosition(player.PlayerId, out var position, out var age))
				{
					if (_miniDotsById.TryGetValue(player.PlayerId, out var staleDot) && staleDot.Go != null)
					{
						staleDot.Go.SetActive(false);
						if (staleDot.ArrowGo != null && staleDot.ArrowGo.activeSelf)
						{
							staleDot.ArrowGo.SetActive(false);
						}
					}
					continue;
				}
				if (!_miniDotsById.TryGetValue(player.PlayerId, out var dot) || dot.Go == null)
				{
					dot = CreateMiniDot(player);
					_miniDotsById[player.PlayerId] = dot;
				}
				// камеры других игроков приходят раз в ~1 с (4 с в простое): без сглаживания точка
				// «телепортируется» от пакета к пакету. Подтягиваем отображаемую позицию к полученной.
				PlaceMiniDot(dot, in view, SmoothedPlayerPosition(player.PlayerId, position), age);
			}
			HideDepartedMiniDots();
		}
		catch (Exception ex)
		{
			// не чаще раза в секунду — как _nextMiniCityErrorAt у мини-городов
			// (Dbg всегда пишет в файл — MpLog.TryLog → WriteFile безусловно)
			if (Time.unscaledTime >= _nextMiniPlayerErrorAt)
			{
				_nextMiniPlayerErrorAt = Time.unscaledTime + 1f;
				MpLog.Dbg($"MAP.UpdateMiniPlayerMarkers: {ex.Message}");
			}
		}
	}

	private static readonly Dictionary<int, (Vector3 Position, float At)> _miniSmoothed = new();

	private static Vector3 SmoothedPlayerPosition(int playerId, Vector3 target)
	{
		float now = Time.unscaledTime;
		Vector3 shown;
		if (!_miniSmoothed.TryGetValue(playerId, out var previous) || (previous.Position - target).sqrMagnitude > 90f * 90f)
		{
			shown = target;
		}
		else
		{
			float dt = Mathf.Clamp(now - previous.At, 0f, 0.25f);
			shown = Vector3.Lerp(previous.Position, target, 1f - Mathf.Exp(-dt * 4f));
		}
		_miniSmoothed[playerId] = (shown, now);
		return shown;
	}

	private static void EnsureMiniMarkersLayer()
	{
		if (_miniMarkersLayer != null)
		{
			return;
		}
		var layer = new GameObject("Markers", typeof(RectTransform));
		// внутри круга с маской (родитель земли, как слой мини-городов): Mask висит
		// на fill, а не на _miniRoot — парентинг мимо маски оставлял стрелки на ободе
		// торчать за диск, вопреки собственному комментарию «слой под маской»
		var maskedParent = _miniGround != null ? _miniGround.transform.parent : _miniRoot.transform;
		layer.transform.SetParent(maskedParent, false);
		_miniMarkersLayer = layer.GetComponent<RectTransform>();
		_miniMarkersLayer.anchorMin = Vector2.zero;
		_miniMarkersLayer.anchorMax = Vector2.one;
		_miniMarkersLayer.offsetMin = Vector2.zero;
		_miniMarkersLayer.offsetMax = Vector2.zero;
	}

	// Список игроков перечитывается раз в 0.5 с.
	private static void RefreshMiniRoster(float now)
	{
		if (_miniRoster != null && now < _nextMiniRosterAt)
		{
			return;
		}
		_miniRoster = PlayerRegistry.Players;
		_miniRosterIds = new HashSet<int>();
		foreach (var rosterPlayer in _miniRoster)
		{
			_miniRosterIds.Add(rosterPlayer.PlayerId);
		}
		_nextMiniRosterAt = now + 0.5f;
	}

	// Точка игрока и стрелка «игрок за краем круга» (изначально скрыта), обе цвета игрока.
	private static MiniDot CreateMiniDot(PlayerRegistry.Entry player)
	{
		var dotObject = new GameObject($"P{player.PlayerId}", typeof(Image));
		dotObject.transform.SetParent(_miniMarkersLayer, false);
		var image = dotObject.GetComponent<Image>();
		image.sprite = GetMarkerSprite(MarkerShape.Dot);
		image.color = MpUi.ColorOf(player.ColorHex, player.Name);
		image.raycastTarget = false;
		var dotRect = dotObject.GetComponent<RectTransform>();
		dotRect.anchorMin = dotRect.anchorMax = new Vector2(0.5f, 0.5f);
		dotRect.sizeDelta = new Vector2(10f, 10f);
		// стрелка «за краем круга»: тот же цвет игрока, треугольник 10px
		var arrowGo = new GameObject($"PA{player.PlayerId}", typeof(Image));
		arrowGo.transform.SetParent(_miniMarkersLayer, false);
		var arrowImg = arrowGo.GetComponent<Image>();
		arrowImg.sprite = GetArrowSprite();
		arrowImg.color = MpUi.ColorOf(player.ColorHex, player.Name);
		arrowImg.raycastTarget = false;
		var arrowRt = arrowGo.GetComponent<RectTransform>();
		arrowRt.anchorMin = arrowRt.anchorMax = arrowRt.pivot = new Vector2(0.5f, 0.5f);
		arrowRt.sizeDelta = new Vector2(10f, 10f);
		arrowGo.SetActive(false);
		return new MiniDot
		{
			Go = dotObject,
			Rt = dotRect,
			Img = image,
			ArrowGo = arrowGo,
			ArrowRt = arrowRt,
			ArrowImg = arrowImg
		};
	}

	// Внутри круга — точка; за краем — стрелка на ободе в сторону игрока. age — возраст данных в секундах.
	private static void PlaceMiniDot(MiniDot miniDot, in MapView view, Vector3 position, float age)
	{
		var uv = MapViewTransform.WorldToUv(in view, position.x, position.z);
		float localX = (uv.x - 0.5f) * MiniDiameter;
		float localY = (uv.y - 0.5f) * MiniDiameter;
		bool isVisible = localX * localX + localY * localY <= MiniMarkerCullRadius * MiniMarkerCullRadius;
		miniDot.Go.SetActive(isVisible);
		if (isVisible)
		{
			miniDot.Rt.localPosition = new Vector3(localX, localY, 0f);
			if (miniDot.ArrowGo != null && miniDot.ArrowGo.activeSelf)
			{
				miniDot.ArrowGo.SetActive(false);
			}
		}
		else if (miniDot.ArrowGo != null)
		{
			// игрок за краем круга: стрелка на ободе, смотрит наружу
			float len = Mathf.Max(Mathf.Sqrt(localX * localX + localY * localY), 1f);
			float dirX = localX / len;
			float dirY = localY / len;
			float edge = MiniMarkerCullRadius + 6f;
			miniDot.ArrowGo.SetActive(true);
			miniDot.ArrowRt.localPosition = new Vector3(dirX * edge, dirY * edge, 0f);
			// спрайт смотрит вверх: поворот = угол направления − 90°
			miniDot.ArrowRt.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(dirY, dirX) * 57.29578f - 90f);
			var arrowImage = miniDot.ArrowImg;
			if (arrowImage != null)
			{
				var arrowColor = arrowImage.color;
				arrowColor.a = age > MarkerDimAgeSeconds ? 0.4f : 1f;
				arrowImage.color = arrowColor;
			}
		}
		// §8.2: 9с без обновления — приглушение (раньше «замершая» точка
		// выглядела как игрок, стоящий на месте)
		var color = miniDot.Img.color;
		float alpha = age > MarkerDimAgeSeconds ? 0.4f : 1f;
		if (!Mathf.Approximately(color.a, alpha))
		{
			color.a = alpha;
			miniDot.Img.color = color;
		}
	}

	// ушли из ростера — скрыть ТОЧКУ И СТРЕЛКУ (раньше
	// ArrowGo не гасился — стрелка ушедшего висела на ободе вечно;
	// объекты живут до смены мира: id переиспользуются)
	private static void HideDepartedMiniDots()
	{
		foreach (var pair in _miniDotsById)
		{
			if (pair.Value.Go != null && pair.Value.Go.activeSelf && !_miniRosterIds.Contains(pair.Key))
			{
				pair.Value.Go.SetActive(false);
			}
			if (pair.Value.ArrowGo != null && pair.Value.ArrowGo.activeSelf && !_miniRosterIds.Contains(pair.Key))
			{
				pair.Value.ArrowGo.SetActive(false);
			}
		}
	}
}

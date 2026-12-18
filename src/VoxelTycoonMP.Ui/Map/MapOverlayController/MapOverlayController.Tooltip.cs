using System;
using UnityEngine;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Тултипы на карте.
//
// Раньше здесь был свой тултип маркеров: панель у курсора, позиция каждый тик,
// таймаут и рейкаст «держать, пока курсор над маркером». Текст ему задавал
// MapMarkerInput, а тот вешался ТОЛЬКО на боковые кнопки полосы — на самих
// маркерах карты его не было никогда, так что подсказки маркеров не показывались
// НИКОГДА, а проверка ховера всегда давала false и гасила панель. Боковые кнопки
// теперь префабы ToolbarItem со штатным игровым Tooltip, компонент удалён —
// вместе с ним стала недостижимой и вся эта подсистема. Подсказки маркеров, если
// они понадобятся, делаются через игровой Tooltip.For(marker, ...).
internal static partial class MapOverlayController
{
	/// <summary>«Все всплывающие не показываются» + фикс залипающей белой плашки. 
	/// доказал: игровые всплывашки живут (одна погашена при открытии), но зачистка ПО
	/// КАНИВАСАМ их не все берёт — тултип игры может быть ребёнком чужого канваса. Теперь
	/// метим по КОМПОНЕНТАМ: все активные Popup (вкл. подкласс Tooltip) гасим раз в секунду,
	/// пока карта открыта.</summary>
	private static float _nextPopupSweepAt;

	/// <summary>Фрейм игры гасится ТОЛЬКО штатным Hide(): голый SetActive(false) оставлял
	/// IsVisible=true — попап меню (правый верх: сохранить/настройки/выход) после полной
	/// карты больше не открывался никогда (Frame.Show при IsVisible выходит сразу).</summary>
	private static bool HideGameFrame(Frame frame)
	{
		if (!frame.IsVisible)
		{
			// уже прячется (анимация Hide) — сам деактивируется в конце корутины
			return false;
		}
		frame.Hide();
		return true;
	}

	private static void SweepGamePopups()
	{
		if (Time.unscaledTime < _nextPopupSweepAt)
		{
			return;
		}
		_nextPopupSweepAt = Time.unscaledTime + 1f;
		try
		{
			int hiddenCount = 0;
			var popups = UnityEngine.Object.FindObjectsOfType<Popup>(includeInactive: false);
			foreach (var popup in popups)
			{
				if (popup != null && popup.gameObject.activeSelf && HideGameFrame(popup))
				{
					hiddenCount++;
				}
			}
			var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>(includeInactive: false);
			var canvasList = canvases;
			foreach (var canvas in canvasList)
			{
				if (canvas == _canvas)
				{
					continue;
				}
				string canvasName = canvas.name;
				if ((canvasName.IndexOf("Tooltip", StringComparison.OrdinalIgnoreCase) >= 0
					|| canvasName.IndexOf("Popup", StringComparison.OrdinalIgnoreCase) >= 0)
					&& canvas.gameObject.activeSelf)
				{
					var frame = canvas.GetComponent<Frame>();
					if (frame != null)
					{
						if (HideGameFrame(frame))
						{
							hiddenCount++;
						}
					}
					else
					{
						// без запоминания голый SetActive(false) выключал канвас
						// безвозвратно: единственный путь возврата — _hiddenGameUi
						// (SetGameUiSuppressed(false) при закрытии карты)
						canvas.gameObject.SetActive(false);
						if (!_hiddenGameUi.Contains(canvas.gameObject))
						{
							_hiddenGameUi.Add(canvas.gameObject);
						}
						hiddenCount++;
					}
				}
			}
			if (hiddenCount > 0)
			{
				MpLog.Dbg($"MAP: погашено игровых всплывающих — {hiddenCount}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.SweepGamePopups: {ex.Message}");
		}
	}
}

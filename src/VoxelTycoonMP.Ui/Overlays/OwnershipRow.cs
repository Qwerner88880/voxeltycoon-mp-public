using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Общая строка владения окна здания/транспорта: «кто построил» и чип компании.
/// Живёт в нижнем футере окна (последний ряд его Root), а не в шапке/теле: футер одинаков
/// для всех окон и не зависит от их раскладки. У футера свои нижние скруглённые углы;
/// нижние углы последней панели контента убираются, чтобы не было стыка/щели на стыке.</summary>
internal static class OwnershipRow
{
	private static readonly string RowName = "VTMP_OwnershipRow";

	/// <summary>Метка строки: на каком фоне она лежит (от этого зависят цвета текста).</summary>
	internal sealed class RowStyle : MonoBehaviour
	{
		public bool Light;
	}

	internal static bool IsLight(Transform row)
	{
		var style = row != null ? row.GetComponent<RowStyle>() : null;
		return style != null && style.Light;
	}

	internal static Transform GetOrCreate(Transform header, Component windowComponent = null)
	{
		var window = windowComponent as RichWindow;
		Transform root = header != null ? header.parent : null;
		if (root == null && window != null)
		{
			root = window.transform;
		}
		Transform searchRoot = window != null ? window.transform : root;
		if (searchRoot != null)
		{
			var existingStyle = searchRoot.GetComponentInChildren<RowStyle>(true);
			if (existingStyle != null)
			{
				return existingStyle.transform;
			}
		}
		if (root == null)
		{
			return header;
		}
		Transform content = root.Find("Content");
		MpLog.Info($"OwnershipRow: footer row in '{(root != null ? root.name : "?")}' (window={(window != null ? window.GetType().Name : "none")})");
		var rowObject = new GameObject(RowName, typeof(RectTransform));
		rowObject.transform.SetParent(root, false);
		rowObject.transform.SetAsLastSibling();
		rowObject.AddComponent<RowStyle>().Light = true;
		var background = rowObject.AddComponent<Panel>();
		background.color = Color.white;
		background.CornersType = PanelCornerType.Round10;
		background.EnabledCorners = PanelCorners.Bottom;
		background.raycastTarget = false;
		var element = rowObject.AddComponent<LayoutElement>();
		element.minHeight = MpUi.Scaled(34f);
		element.preferredHeight = MpUi.Scaled(34f);
		element.flexibleWidth = 1f;
		var group = rowObject.AddComponent<HorizontalLayoutGroup>();
		group.padding = new RectOffset((int)MpUi.Scaled(16f), (int)MpUi.Scaled(16f), (int)MpUi.Scaled(4f), (int)MpUi.Scaled(4f));
		group.spacing = MpUi.Scaled(10f);
		group.childAlignment = TextAnchor.MiddleLeft;
		group.childControlWidth = true;
		group.childControlHeight = true;
		group.childForceExpandWidth = false;
		group.childForceExpandHeight = false;
		AddTopSeparator(rowObject.transform);
		rowObject.AddComponent<CanvasGroup>();
		if (content != null)
		{
			rowObject.AddComponent<OwnershipFooterFix>().Initialize(content);
		}
		return rowObject.transform;
	}

	private static void AddTopSeparator(Transform parent)
	{
		var separatorObject = new GameObject("Separator", typeof(RectTransform));
		separatorObject.transform.SetParent(parent, false);
		var separator = separatorObject.AddComponent<Image>();
		separator.color = new Color(0.9f, 0.9f, 0.9f, 1f);
		separator.raycastTarget = false;
		var layoutElement = separatorObject.AddComponent<LayoutElement>();
		layoutElement.ignoreLayout = true;
		var rect = (RectTransform)separatorObject.transform;
		rect.anchorMin = new Vector2(0f, 1f);
		rect.anchorMax = new Vector2(1f, 1f);
		rect.pivot = new Vector2(0.5f, 1f);
		rect.sizeDelta = new Vector2(0f, 1f);
		rect.anchoredPosition = Vector2.zero;
	}
}

/// <summary>Держит футер видимым только при видимом бейдже (у машины в coop это только
/// владелец — он скрыт, значит футер тоже не должен висеть пустой). Пока футер виден,
/// убирает нижнее скругление у самой нижней панели контента, чтобы не было тёмной щели
/// на стыке; при скрытии футера возвращает углы на место.</summary>
internal sealed class OwnershipFooterFix : MonoBehaviour
{
	private Transform _content;

	private CanvasGroup _group;

	private LayoutElement _layout;

	private readonly Dictionary<Panel, PanelCorners> _savedCorners = new();

	private float _next;

	private bool _shown;

	public void Initialize(Transform content)
	{
		_content = content;
		_group = GetComponent<CanvasGroup>();
		_layout = GetComponent<LayoutElement>();
		Apply(true);
	}

	private void Update()
	{
		if (_content == null || Time.unscaledTime < _next)
		{
			return;
		}
		_next = Time.unscaledTime + 0.25f;
		Apply(false);
	}

	private void Apply(bool force)
	{
		bool visible = HasVisibleBadge();
		if (_group != null)
		{
			_group.alpha = visible ? 1f : 0f;
			_group.interactable = visible;
			_group.blocksRaycasts = visible;
		}
		if (_layout != null)
		{
			_layout.ignoreLayout = !visible;
		}
		if (visible != _shown || force)
		{
			_shown = visible;
			if (visible)
			{
				ClearBottomCorners();
			}
			else
			{
				RestoreCorners();
			}
		}
		else if (visible)
		{
			// вкладка могла смениться/перестроиться — подчищаем новый нижний ряд
			ClearBottomCorners();
		}
	}

	private bool HasVisibleBadge()
	{
		for (int i = 0; i < transform.childCount; i++)
		{
			var child = transform.GetChild(i);
			if (child == null || child.name == "Separator")
			{
				continue;
			}
			var group = child.GetComponent<CanvasGroup>();
			if (group == null || group.alpha > 0.5f)
			{
				return true;
			}
		}
		return false;
	}

	private void ClearBottomCorners()
	{
		if (_content == null)
		{
			return;
		}
		var panels = _content.GetComponentsInChildren<Panel>(false);
		if (panels.Length == 0)
		{
			return;
		}
		var corners = new Vector3[4];
		float lowest = float.MaxValue;
		for (int i = 0; i < panels.Length; i++)
		{
			var panel = panels[i];
			if (panel == null || !panel.isActiveAndEnabled || (panel.EnabledCorners & PanelCorners.Bottom) == 0)
			{
				continue;
			}
			panel.rectTransform.GetWorldCorners(corners);
			float bottom = Mathf.Min(Mathf.Min(corners[0].y, corners[1].y), Mathf.Min(corners[2].y, corners[3].y));
			if (bottom < lowest)
			{
				lowest = bottom;
			}
		}
		if (lowest == float.MaxValue)
		{
			return;
		}
		for (int i = 0; i < panels.Length; i++)
		{
			var panel = panels[i];
			if (panel == null || !panel.isActiveAndEnabled || (panel.EnabledCorners & PanelCorners.Bottom) == 0)
			{
				continue;
			}
			panel.rectTransform.GetWorldCorners(corners);
			float bottom = Mathf.Min(Mathf.Min(corners[0].y, corners[1].y), Mathf.Min(corners[2].y, corners[3].y));
			if (bottom <= lowest + 1.5f)
			{
				if (!_savedCorners.ContainsKey(panel))
				{
					_savedCorners[panel] = panel.EnabledCorners;
				}
				panel.EnabledCorners = panel.EnabledCorners & ~PanelCorners.Bottom;
			}
		}
	}

	private void RestoreCorners()
	{
		foreach (var pair in _savedCorners)
		{
			if (pair.Key != null)
			{
				pair.Key.EnabledCorners = pair.Value;
			}
		}
		_savedCorners.Clear();
	}
}

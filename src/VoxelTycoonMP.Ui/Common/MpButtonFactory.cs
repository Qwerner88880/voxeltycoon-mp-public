using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;

namespace VoxelTycoonMP.Ui;

// Общая широкая кнопка нового стиля: серая или зелёная, высота 38 CSS-пикселей.
internal static class MpButtonFactory
{
	internal static ButtonEx AddWide(Transform parent, string label, Color background, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "WideButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = background;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(38f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		var text = MpUi.MakeText(go.transform, label, Mathf.RoundToInt(14f / 1.3f), Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}
}

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Окно несовместимых модов в стиле нативных окон: тёмная шапка, белые списки
// «нет у вас» / «другая версия», серая подсказка и кнопка OK внизу.
internal sealed class MpModsWindow : RichWindow
{
	private ModCompatibility.Report _report;

	private bool _initialized;

	internal static void Show(ModCompatibility.Report report)
	{
		try
		{
			var window = UIManager.Current.CreateFrame<MpModsWindow>(0);
			window._report = report;
			window.Initialize();
			window.Show();
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpModsWindow.Show failed: {ex.Message}");
		}
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this);
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private void Initialize()
	{
		if (_initialized)
		{
			return;
		}
		_initialized = true;
		Title = MpStrings.Get(_report?.OnlyGameFiles == true ? "mp_files_window_title" : "mp_mods_window_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(360f));
		Height = Constraint.FitContent(null);
		var body = MpUi.MakePanelBody(ContentContainer.transform, "ModsBody");
		var outer = body.parent.GetComponent<Panel>();
		if (outer != null)
		{
			outer.color = Color.white;
		}
		LayoutHelper.MakeLayoutGroup(body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		if (_report != null)
		{
			AddSection(body, "mp_mods_missing_cap", _report.Missing);
			AddSection(body, "mp_mods_different_cap", _report.Different);
			AddSection(body, "mp_files_different_cap", GameFileRows(_report.GameFiles), workshop: false);
			AddNote(body);
		}
		MpButtonFactory.AddWide(body, MpStrings.Get("mp_ok"), new Color32(0x6b, 0x6b, 0x6b, 0xff), Close);
	}

	// игроку важно, земля это или остальное; сами виды файлов — в логе
	private static List<string> GameFileRows(List<string> kinds)
	{
		var rows = new List<string>();
		if (kinds.Exists(GameFiles.IsLandKind))
		{
			rows.Add(MpStrings.Get("mp_files_land"));
		}
		if (kinds.Exists(kind => !GameFiles.IsLandKind(kind)))
		{
			rows.Add(MpStrings.Get("mp_files_other"));
		}
		return rows;
	}

	private static void AddSection(Transform body, string captionKey, List<string> items, bool workshop = true)
	{
		if (items == null || items.Count == 0)
		{
			return;
		}
		var section = LayoutHelper.AddUIChild(body, "ModsSection");
		LayoutHelper.MakeLayoutGroup(section.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(18f), (int)RefPx(6f)), RefPx(2f),
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var cap = RefText(section.transform, MpStrings.Get(captionKey), 10f, new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
		cap.alignment = TextAnchor.MiddleLeft;
		cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		for (int i = 0; i < items.Count; i++)
		{
			AddModRow(section.transform, items[i], workshop);
		}
	}

	private static void AddModRow(Transform parent, string title, bool workshop)
	{
		var row = LayoutHelper.AddUIChild(parent, "ModsRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(7f), (int)RefPx(7f)), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var label = RefText(row.transform, title, 14f, new Color32(0x33, 0x33, 0x33, 0xff));
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		if (workshop)
		{
			var link = RefText(row.transform, MpStrings.Get("mp_mods_workshop"), 12f, new Color32(0x2f, 0x8f, 0xd8, 0xff));
			link.alignment = TextAnchor.MiddleRight;
			link.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		var line = LayoutHelper.AddUIChild(parent, "ModsRowLine");
		var image = line.AddComponent<Image>();
		image.color = new Color32(0xec, 0xec, 0xec, 0xff);
		var lineLayout = line.AddComponent<LayoutElement>();
		lineLayout.preferredHeight = RefPx(1f);
		lineLayout.minHeight = lineLayout.preferredHeight;
		lineLayout.flexibleWidth = 1f;
	}

	private void AddNote(Transform body)
	{
		string note = MpStrings.Get(_report.OnlyGameFiles ? "mp_files_hint" : "mp_mods_restart_hint");
		if (_report.GameFiles.Count > 0 && !_report.OnlyGameFiles)
		{
			note += "\n" + MpStrings.Get("mp_files_hint");
		}
		if (_report.GameDiffers)
		{
			note = MpStrings.Get("mp_mods_game", _report.HostGame ?? "?", _report.LocalGame ?? "?") + "\n" + note;
		}
		if (!string.IsNullOrEmpty(_report.Failure))
		{
			note = _report.Failure + "\n" + note;
		}
		var box = LayoutHelper.AddUIChild(body, "ModsNote");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(12f), (int)RefPx(12f)), 0f,
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var text = RefText(box.transform, note, 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		text.alignment = TextAnchor.UpperLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
		text.lineSpacing = 1.15f;
	}
}

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;

namespace VoxelTycoonMP.Ui;

// Подтверждение сноса обычным окном игры: тёмная шапка, список затронутых
// маршрутов, серая поясняющая полоса и кнопки Отмена / Снести.
internal sealed class MpRemovalConfirmWindow : RichWindow
{
	private RemovalFlow.ReportView _view;

	private int _planId;

	private int _requestId;

	private byte _kind;

	private bool _initialized;

	private Transform _body;

	private int _targetCount;

	private List<string> _targetNames;

	internal void Apply(RemovalFlow.ReportView view, int planId, int requestId, byte kind,
		(int Count, List<string> Names) targetSummary)
	{
		EnsureInitialized();
		_view = view;
		_planId = planId;
		_requestId = requestId;
		_kind = kind;
		_targetCount = targetSummary.Count;
		_targetNames = targetSummary.Names;
		Rebuild();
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

	private void EnsureInitialized()
	{
		if (_initialized)
		{
			return;
		}
		_initialized = true;
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(360f));
		Height = Constraint.FitContent(null);
		_body = MpUi.MakePanelBody(ContentContainer.transform, "RemovalBody");
		var outer = _body.parent.GetComponent<Panel>();
		if (outer != null)
		{
			outer.color = Color.white;
		}
		LayoutHelper.MakeLayoutGroup(_body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
	}

	private void Rebuild()
	{
		for (int i = _body.childCount - 1; i >= 0; i--)
		{
			Destroy(_body.GetChild(i).gameObject);
		}
		if (_view == null)
		{
			Title = MpStrings.Get("mp_removal_confirm_title");
			return;
		}
		Title = MpStrings.Get(_kind == RemovalPlanStore.KindTrackRebuild ? "mp_removal_track_title" : "mp_removal_confirm_title");
		if (_view.IsForbidden)
		{
			BuildForbidden();
			return;
		}
		BuildBody();
	}

	private void BuildForbidden()
	{
		if (_kind != RemovalPlanStore.KindTrackRebuild && _targetCount > 0)
		{
			var heading = LayoutHelper.AddUIChild(_body, "RemovalForbiddenSubject");
			LayoutHelper.MakeLayoutGroup(heading.transform, LayoutHelper.Orientation.Vertical,
				new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(20f), 0), RefPx(2f),
				TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
			AddSubject(heading.transform);
		}
		string reasons = _view.ForbiddenReasons != null && _view.ForbiddenReasons.Count > 0
			? string.Join("; ", _view.ForbiddenReasons.ConvertAll(MpStrings.Reason))
			: MpStrings.Get("mp_removal_unknown_reason");
		AddTextBlock(_body, MpStrings.Get("mp_removal_rejected", reasons), 14f, new Color32(0x33, 0x33, 0x33, 0xff));
		AddFooterSingle(MpStrings.Get("mp_removal_ok"), new Color32(0x6b, 0x6b, 0x6b, 0xff), RemovalConfirmDialog.Hide);
	}

	private void BuildBody()
	{
		var top = LayoutHelper.AddUIChild(_body, "RemovalTop");
		LayoutHelper.MakeLayoutGroup(top.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(20f), (int)RefPx(8f)), RefPx(2f),
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddSubject(top.transform);
		if (_view.KnownAffectedRoutes > 0)
		{
			var cap = RefText(top.transform, MpStrings.Get("mp_removal_affected_cap", _view.KnownAffectedRoutes), 10f,
				new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
			cap.alignment = TextAnchor.MiddleLeft;
			cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		if (_view.AffectedRouteNames != null)
		{
			for (int i = 0; i < _view.AffectedRouteNames.Count; i++)
			{
				AddRouteRow(top.transform, i + 1, _view.AffectedRouteNames[i]);
			}
		}
		if (!_view.IsComplete)
		{
			AddGrayNote(MpStrings.Get("mp_removal_incomplete"));
		}
		var footer = LayoutHelper.AddUIChild(_body, "RemovalFooter");
		LayoutHelper.MakeLayoutGroup(footer.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(6f), 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		MpButtonFactory.AddWide(footer.transform, MpStrings.Get("mp_removal_cancel"),
			new Color32(0x6b, 0x6b, 0x6b, 0xff), OnCancel);
		MpButtonFactory.AddWide(footer.transform, MpStrings.Get(_kind == RemovalPlanStore.KindTrackRebuild ? "mp_removal_continue" : "mp_removal_demolish"),
			new Color32(0xc0, 0x39, 0x2b, 0xff), OnConfirm);
	}

	private void AddSubject(Transform parent)
	{
		if (_kind == RemovalPlanStore.KindTrackRebuild || _targetCount <= 0)
		{
			return;
		}
		string heading;
		if (_targetCount == 1)
		{
			string name = _targetNames != null && _targetNames.Count > 0 ? _targetNames[0] : "";
			heading = name.Length > 0 ? MpStrings.Get("mp_removal_subject_one", name) : MpStrings.Get("mp_removal_subject_unknown");
		}
		else
		{
			heading = MpStrings.Get("mp_removal_subject_many", _targetCount.ToString("N0"));
		}
		var title = RefText(parent, heading, 16f, new Color32(0x33, 0x33, 0x33, 0xff), bold: true);
		title.alignment = TextAnchor.UpperLeft;
		title.horizontalOverflow = HorizontalWrapMode.Wrap;
		title.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		if (_targetCount <= 1 || _targetNames == null || _targetNames.Count == 0)
		{
			return;
		}
		string summary = SummarizeNames(_targetNames);
		if (summary.Length == 0)
		{
			return;
		}
		var line = RefText(parent, summary, 12f, new Color32(0x88, 0x88, 0x88, 0xff));
		line.alignment = TextAnchor.UpperLeft;
		line.horizontalOverflow = HorizontalWrapMode.Wrap;
		line.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private static string SummarizeNames(List<string> names)
	{
		var order = new List<string>();
		var counts = new Dictionary<string, int>();
		for (int i = 0; i < names.Count; i++)
		{
			string name = names[i];
			if (string.IsNullOrEmpty(name))
			{
				continue;
			}
			if (!counts.ContainsKey(name))
			{
				order.Add(name);
				counts[name] = 0;
			}
			counts[name]++;
		}
		if (order.Count == 0)
		{
			return "";
		}
		const int MaxGroups = 3;
		var parts = new List<string>();
		int shown = Math.Min(MaxGroups, order.Count);
		for (int i = 0; i < shown; i++)
		{
			string name = order[i];
			parts.Add(counts[name] > 1 ? MpStrings.Get("mp_removal_item_count", name, counts[name]) : name);
		}
		if (order.Count > MaxGroups)
		{
			parts.Add(MpStrings.Get("mp_removal_more", order.Count - MaxGroups));
		}
		return string.Join(", ", parts);
	}

	private static void AddRouteRow(Transform parent, int number, string name)
	{
		var row = LayoutHelper.AddUIChild(parent, "RemovalRoute");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(8f), (int)RefPx(8f)), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var num = RefText(row.transform, number.ToString(), 10f, new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
		num.alignment = TextAnchor.MiddleLeft;
		num.gameObject.AddComponent<LayoutElement>().preferredWidth = RefPx(18f);
		var text = RefText(row.transform, name, 14f, new Color32(0x33, 0x33, 0x33, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var line = LayoutHelper.AddUIChild(parent, "RemovalRouteLine");
		var image = line.AddComponent<Image>();
		image.color = new Color32(0xec, 0xec, 0xec, 0xff);
		var layout = line.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(1f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
	}

	private static void AddTextBlock(Transform parent, string text, float cssSize, Color color)
	{
		var wrap = LayoutHelper.AddUIChild(parent, "RemovalText");
		LayoutHelper.MakeLayoutGroup(wrap.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(20f), (int)RefPx(12f)), 0f,
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var label = RefText(wrap.transform, text, cssSize, color);
		label.alignment = TextAnchor.UpperLeft;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
		label.lineSpacing = 1.15f;
	}

	private void AddGrayNote(string text)
	{
		var box = LayoutHelper.AddUIChild(_body, "RemovalNote");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(12f), (int)RefPx(12f)), 0f,
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var note = RefText(box.transform, text, 13f, new Color32(0x88, 0x88, 0x88, 0xff));
		note.alignment = TextAnchor.UpperLeft;
		note.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private void AddFooterSingle(string label, Color color, Action onClick)
	{
		MpButtonFactory.AddWide(_body, label, color, onClick);
	}

	internal void OnCancel()
	{
		int planId = _planId;
		int requestId = _requestId;
		RemovalConfirmDialog.Hide();
		RemovalFlow.CancelPlan(planId, requestId);
	}

	internal void OnConfirm()
	{
		int planId = _planId;
		int requestId = _requestId;
		RemovalConfirmDialog.Hide();
		RemovalFlow.ConfirmPlan(planId, requestId);
	}
}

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
// «нет у вас» / «другая версия», серая подсказка и кнопки внизу. На моды из Workshop можно подписаться
// прямо здесь: ход загрузки — в строках, после неё сверка с хостом повторяется.
internal sealed class MpModsWindow : RichWindow
{
	private ModCompatibility.Report _report;

	private bool _initialized;

	private WorkshopMods _workshop;

	private readonly List<(WorkshopMods.Item Item, Text Label, Text State)> _rows = new();

	private ButtonEx _subscribe;

	private float _nextRefresh;

	private bool _rechecking;

	// окно открыто повторно, после загрузки модов
	private bool _afterInstall;

	internal static void Show(ModCompatibility.Report report)
	{
		Show(report, afterInstall: false);
	}

	private static void Show(ModCompatibility.Report report, bool afterInstall)
	{
		try
		{
			var window = UIManager.Current.CreateFrame<MpModsWindow>(0);
			window._report = report;
			window._afterInstall = afterInstall;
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
		Title = MpStrings.Get(_report?.OnlyGameFiles == true ? "mp_files_window_title"
			: MatchesHost ? "mp_mods_ready_title" : "mp_mods_window_title");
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
			if (_report.Workshop.Count > 0 && SteamSnsTransport.SteamAvailable)
			{
				_workshop = new WorkshopMods(_report.Workshop);
			}
			AddSection(body, "mp_mods_missing_cap", _report.Missing, StateAdder(missing: true));
			AddSection(body, "mp_mods_different_cap", _report.Different, StateAdder(missing: false));
			AddSection(body, "mp_files_different_cap", GameFileRows(_report.GameFiles), null);
			AddNote(body);
		}
		if (_workshop != null && !_afterInstall)
		{
			_subscribe = MpButtonFactory.AddWide(body, MpStrings.Get("mp_mods_subscribe_all"), new Color32(0x7c, 0xc5, 0x1f, 0xff), Subscribe);
			_workshop.RequestDetails();
			RefreshWorkshop();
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

	private void Subscribe()
	{
		if (_workshop.CanSubscribe)
		{
			_workshop.SubscribeAll();
			RefreshWorkshop();
		}
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (_subscribe == null || _rechecking || Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 0.5f;
		_workshop.Refresh();
		RefreshWorkshop();
		if (_workshop.AllInstalled)
		{
			_rechecking = true;
			WorkshopMods.ReloadPacks(Recheck);
		}
	}

	private void RefreshWorkshop()
	{
		_subscribe.interactable = _workshop.CanSubscribe;
		foreach (var row in _rows)
		{
			row.Label.text = row.Item.Title;
			row.State.text = StateText(row.Item);
		}
	}

	private static string StateText(WorkshopMods.Item item)
	{
		return item.Step switch
		{
			WorkshopMods.Step.Checking => MpStrings.Get("mp_mods_step_checking"),
			WorkshopMods.Step.NotFound => MpStrings.Get("mp_mods_not_in_workshop"),
			WorkshopMods.Step.Downloading => MpStrings.Get("mp_mods_step_downloading", item.Percent),
			WorkshopMods.Step.Installed => MpStrings.Get("mp_mods_step_installed"),
			WorkshopMods.Step.Failed => MpStrings.Get("mp_mods_step_failed"),
			_ => MpStrings.Get("mp_mods_workshop")
		};
	}

	// Моды на месте: сверить их с хостом ещё раз и показать, что осталось
	private void Recheck()
	{
		if (this == null || !_rechecking)
		{
			return;
		}
		var report = ModCompatibility.Check(_report.HostManifest);
		MpLog.Info($"WORKSHOP: checked again: missing {report.Missing.Count}, different {report.Different.Count}, ok={report.Ok}");
		WorkshopMods.CarrySteps(_workshop.Items, report.Workshop);
		Close();
		Show(report, afterInstall: true);
	}

	protected override void OnClose()
	{
		base.OnClose();
		_workshop?.Dispose();
	}

	private static void AddSection(Transform body, string captionKey, List<string> items, Action<(string Title, Text Label, Transform Row)> addState)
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
			AddModRow(section.transform, items[i], addState);
		}
	}

	private Action<(string Title, Text Label, Transform Row)> StateAdder(bool missing)
	{
		return row => AddWorkshopState(row.Title, row.Label, row.Row, missing);
	}

	// Справа в строке — ссылка на страницу мода и ход загрузки. Мод без номера хост поставил сам, не из Workshop
	private void AddWorkshopState(string title, Text label, Transform row, bool missing)
	{
		var item = _report.Workshop.Find(known => known.Missing == missing && known.Title == title
			&& !_rows.Exists(shown => shown.Item == known));
		bool absent = item == null || item.Step == WorkshopMods.Step.NotFound;
		var state = RefText(row, MpStrings.Get(absent ? "mp_mods_not_in_workshop" : "mp_mods_workshop"), 12f,
			absent ? new Color32(0xa8, 0xa8, 0xa8, 0xff) : new Color32(0x2f, 0x8f, 0xd8, 0xff));
		state.alignment = TextAnchor.MiddleRight;
		state.horizontalOverflow = HorizontalWrapMode.Overflow;
		if (item == null)
		{
			return;
		}
		var button = state.gameObject.AddComponent<ButtonEx>();
		button.targetGraphic = state;
		button.onClick.AddListener(() => WorkshopMods.OpenPage(item.Id));
		_rows.Add((item, label, state));
	}

	private static void AddModRow(Transform parent, string title, Action<(string Title, Text Label, Transform Row)> addState)
	{
		var row = LayoutHelper.AddUIChild(parent, "ModsRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(7f), (int)RefPx(7f)), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var label = RefText(row.transform, title, 14f, new Color32(0x33, 0x33, 0x33, 0xff));
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		addState?.Invoke((title, label, row.transform));
		var line = LayoutHelper.AddUIChild(parent, "ModsRowLine");
		var image = line.AddComponent<Image>();
		image.color = new Color32(0xec, 0xec, 0xec, 0xff);
		var lineLayout = line.AddComponent<LayoutElement>();
		lineLayout.preferredHeight = RefPx(1f);
		lineLayout.minHeight = lineLayout.preferredHeight;
		lineLayout.flexibleWidth = 1f;
	}

	// список модов хоста известен не всегда (отказ уже при загрузке мира): тогда совпадение не проверено
	private bool MatchesHost => _afterInstall && Matches(_report);

	private static bool Matches(ModCompatibility.Report report)
	{
		return report?.Ok == true && report.HostManifest != null;
	}

	internal static string NoteKey(ModCompatibility.Report report, bool canSubscribe, bool afterInstall)
	{
		if (report.OnlyGameFiles)
		{
			return "mp_files_hint";
		}
		if (!afterInstall)
		{
			return canSubscribe ? "mp_mods_subscribe_hint" : "mp_mods_restart_hint";
		}
		if (Matches(report))
		{
			return "mp_mods_ready_hint";
		}
		if (report.NeedsHostFiles)
		{
			return "mp_mods_host_files_hint";
		}
		// у гостя уже последняя версия из Workshop: устарел мод у хоста
		return report.Missing.Count == 0 && report.Different.Count > 0 ? "mp_mods_host_older_hint" : "mp_mods_restart_hint";
	}

	private void AddNote(Transform body)
	{
		string note = MpStrings.Get(NoteKey(_report, _workshop != null, _afterInstall));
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

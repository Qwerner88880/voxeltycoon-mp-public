using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP.Ui;

// Окно настроек мультиплеера: три вкладки, белые строки и карточки в языке
// переделанных «Сохранить» / «История».
public partial class MpSettingsWindow : TabbedRichWindow
{
	private bool _initialized;

	private Transform _personalRoot;

	private Transform _helpRoot;

	private Transform _aboutRoot;

	private bool _moreExpanded;

	private int _lastUpdateRevision = -1;

	private static readonly float[] CursorSizes = new[] { 0.75f, 1f, 1.5f };

	private static readonly float[] CursorOpacities = new[] { 0.4f, 0.6f, 0.8f, 1f };

	public static void Open()
	{
		var window = MpUi.Open<MpSettingsWindow>(0);
		if (window != null)
		{
			if (!window._initialized)
			{
				window.Initialize();
			}
			window.Show();
		}
	}

	private void Initialize()
	{
		_initialized = true;
		Title = MpStrings.Get("mp_settings_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(600f));
		Height = Constraint.Fixed(MpUi.Scaled(520f));
		_personalRoot = CreateRawTab(MpStrings.Get("mp_personal"));
		_helpRoot = CreateRawTab(MpStrings.Get("mp_help_tab"));
		_aboutRoot = CreateRawTab(MpStrings.Get("mp_diagnostics"));
		VisibilityChanged += visible =>
		{
			if (visible)
			{
				RebuildAll();
			}
		};
		RebuildAll();
	}

	private Transform CreateRawTab(string name)
	{
		var page = MpUi.MakePage(this, name, background: PlayersWindow.PartyBackground);
		if (page == null)
		{
			return null;
		}
		var root = LayoutHelper.AddUIChild(page, $"{name}Settings").transform;
		LayoutHelper.MakeLayoutGroup(root, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(6f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		return root;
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

	private void RebuildAll()
	{
		RebuildPersonal();
		RebuildHelp();
		RebuildAbout();
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		TickMetricsCard();
		int revision = MpUpdateChecker.Revision;
		if (revision == _lastUpdateRevision)
		{
			return;
		}
		_lastUpdateRevision = revision;
		MpUpdateChecker.Tick(false);
		if (SelectedTab == 2)
		{
			RebuildAbout();
		}
	}

	private static void Clear(Transform root)
	{
		if (root == null)
		{
			return;
		}
		for (int i = root.childCount - 1; i >= 0; i--)
		{
			Destroy(root.GetChild(i).gameObject);
		}
	}

	private void RebuildPersonal()
	{
		var root = _personalRoot;
		if (root == null)
		{
			return;
		}
		Clear(root);
		// VT205-13: НЕ звали LoadOrCreate(resumeSlot) из UI — он подменял
		// CurrentWhitelist/Current активного мира (а в меню — прошлого), и
		// следующий MarkSaved записывал чужой список в этот мир. Показываем только
		// уже загруженное состояние текущего мира; загрузка меты — дело мира.
		AddRulesBar(root, MpMeta.Current);
		AddLabel(root, "mp_who_you_are");
		AddNameRow(root);
		AddColorRow(root);
		AddLabel(root, "mp_what_to_show");
		AddToggleRow(root, MpStrings.Get("mp_cursors_toggle"), MpSettings.Data.ShowCursors, value => MpSettings.Data.ShowCursors = value);
		AddToggleRow(root, MpStrings.Get("mp_cursor_names_toggle"), MpSettings.Data.ShowCursorNames, value => MpSettings.Data.ShowCursorNames = value);
		AddToggleRow(root, MpStrings.Get("mp_chat_toggle"), MpSettings.Data.ShowChat, value => MpSettings.Data.ShowChat = value);
#if GAME_089
		AddToggleRow(root, MpStrings.Get("mp_minimap_toggle"), MpSettings.Data.ShowMiniMap, value => MpSettings.Data.ShowMiniMap = value);
#endif
		AddMoreRow(root);
		if (_moreExpanded)
		{
			AddMoreOptions(root);
		}
	}

	private void AddRulesBar(Transform root, MpMeta.Rules rules)
	{
		var bar = LayoutHelper.AddUIChild(root, "SettingsRules");
		var panel = bar.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0x2b, 0x2b, 0x2b, 0xff);
		LayoutHelper.MakeLayoutGroup(bar.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(7f), (int)RefPx(7f)), 0f,
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var label = RefText(bar.transform, MpStrings.Get("mp_party_rules") + " (" + MpStrings.Get("mp_rules_by_host") + "): "
			+ MpStrings.Get("mp_rules_now",
				rules.AutosaveMinutes > 0
					? MpStrings.Get("mp_min", rules.AutosaveMinutes)
					: MpStrings.Get("mp_autosave_off"),
				rules.AcceptSaveRequests ? MpStrings.Get("mp_requests_accepted") : MpStrings.Get("mp_requests_disabled")),
			12f, new Color32(0xdd, 0xdd, 0xdd, 0xff));
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddLabel(Transform root, string key)
	{
		var text = RefText(root, MpStrings.Get(key), 12f, new Color32(0x55, 0x55, 0x55, 0xff), bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddNameRow(Transform root)
	{
		var row = AddWhiteRow(root, "SettingsNameRow", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var key = RefText(row, MpStrings.Get("mp_profile_name"), 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		key.alignment = TextAnchor.MiddleLeft;
		key.gameObject.AddComponent<LayoutElement>().preferredWidth = RefPx(60f);
		var name = RefText(row, MpSettings.DisplayName, 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string playerName = MpSettings.Data.PlayerName;
		AddMiniButton(row, MpStrings.Get("mp_home_edit"), () =>
		{
			MpTextPromptWindow.ShowName(playerName, value =>
			{
				MpSettings.SetPlayerName(value);
				RebuildPersonal();
			});
		});
	}

	private void AddColorRow(Transform root)
	{
		var row = AddWhiteRow(root, "SettingsColorRow", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var key = RefText(row, MpStrings.Get("mp_profile_color"), 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		key.alignment = TextAnchor.MiddleLeft;
		key.gameObject.AddComponent<LayoutElement>().preferredWidth = RefPx(60f);
		Color current = MpSettings.PlayerColorOrAuto;
		for (int i = 0; i < MpPalette.Count; i++)
		{
			Color swatch = MpPalette.At(i);
			bool selected = Mathf.Abs(swatch.r - current.r) < 0.02f && Mathf.Abs(swatch.g - current.g) < 0.02f
				&& Mathf.Abs(swatch.b - current.b) < 0.02f;
			var holder = LayoutHelper.AddUIChild(row, "SettingsSwatch");
			var holderPanel = holder.AddComponent<Panel>();
			holderPanel.CornersType = PanelCornerType.Round3;
			holderPanel.color = selected ? new Color32(0x2b, 0x2b, 0x2b, 0xff) : new Color(0f, 0f, 0f, 0f);
			var holderLayout = holder.AddComponent<LayoutElement>();
			holderLayout.preferredWidth = RefPx(selected ? 24f : 20f);
			holderLayout.preferredHeight = RefPx(selected ? 24f : 20f);
			holderLayout.minWidth = holderLayout.preferredWidth;
			holderLayout.minHeight = holderLayout.preferredHeight;
			LayoutHelper.MakeLayoutGroup(holder.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(selected ? 2f : 0f), (int)RefPx(selected ? 2f : 0f),
					(int)RefPx(selected ? 2f : 0f), (int)RefPx(selected ? 2f : 0f)), 0f, TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var colorGo = LayoutHelper.AddUIChild(holder.transform, "SettingsSwatchColor");
			var colorPanel = colorGo.AddComponent<Panel>();
			colorPanel.CornersType = PanelCornerType.Round3;
			colorPanel.color = swatch;
			var colorLayout = colorGo.AddComponent<LayoutElement>();
			colorLayout.preferredWidth = RefPx(20f);
			colorLayout.preferredHeight = RefPx(20f);
			Color picked = swatch;
			var button = holder.AddComponent<ButtonEx>();
			button.targetGraphic = holderPanel;
			button.onClick.AddListener(() =>
			{
				MpSettings.SetPlayerColor(picked);
				RebuildPersonal();
			});
		}
	}

	private void AddToggleRow(Transform root, string label, bool value, Action<bool> apply, Action rebuild = null)
	{
		var row = AddWhiteRow(root, "SettingsToggle", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(row, label, 13f, new Color32(0x22, 0x22, 0x22, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddSwitch(row, value);
		var button = row.gameObject.AddComponent<ButtonEx>();
		button.targetGraphic = row.GetComponent<Panel>();
		button.onClick.AddListener(() =>
		{
			apply(!value);
			MpSettings.Save();
			(rebuild ?? RebuildPersonal)();
		});
	}

	internal static void AddSwitch(Transform row, bool value)
	{
		var sw = LayoutHelper.AddUIChild(row, "SettingsSwitch");
		var panel = sw.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = value ? new Color32(0x7c, 0xc5, 0x1f, 0xff) : new Color32(0xc4, 0xc4, 0xc4, 0xff);
		var layout = sw.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(32f);
		layout.preferredHeight = RefPx(18f);
		layout.minWidth = layout.preferredWidth;
		layout.minHeight = layout.preferredHeight;
		var knob = LayoutHelper.AddUIChild(sw.transform, "SettingsKnob");
		var knobPanel = knob.AddComponent<Panel>();
		knobPanel.CornersType = PanelCornerType.Round3;
		knobPanel.color = Color.white;
		var knobRect = (RectTransform)knob.transform;
		knobRect.anchorMin = new Vector2(value ? 1f : 0f, 0.5f);
		knobRect.anchorMax = knobRect.anchorMin;
		knobRect.pivot = knobRect.anchorMin;
		knobRect.sizeDelta = new Vector2(RefPx(14f), RefPx(14f));
		knobRect.anchoredPosition = new Vector2(value ? RefPx(-2f) : RefPx(2f), 0f);
	}

	private void AddMoreRow(Transform root)
	{
		var row = AddWhiteRow(root, "SettingsMore", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(row, MpStrings.Get("mp_more_title"), 13f, new Color32(0x55, 0x55, 0x55, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var arrow = RefText(row, _moreExpanded ? "⌄" : "›", 16f, new Color32(0x55, 0x55, 0x55, 0xff));
		arrow.alignment = TextAnchor.MiddleRight;
		var button = row.gameObject.AddComponent<ButtonEx>();
		button.targetGraphic = row.GetComponent<Panel>();
		button.onClick.AddListener(() =>
		{
			_moreExpanded = !_moreExpanded;
			RebuildPersonal();
		});
	}

	private void AddMoreOptions(Transform root)
	{
		AddChoiceRow(root, MpStrings.Get("mp_cursor_size_label"), ChoiceLabels(CursorSizes), IndexOf(CursorSizes, MpSettings.Data.CursorSize), index =>
		{
			MpSettings.Data.CursorSize = CursorSizes[index];
			MpSettings.Save();
			RebuildPersonal();
		});
		AddChoiceRow(root, MpStrings.Get("mp_cursor_opacity_label"), ChoiceLabels(CursorOpacities), IndexOf(CursorOpacities, MpSettings.Data.CursorOpacity), index =>
		{
			MpSettings.Data.CursorOpacity = CursorOpacities[index];
			MpSettings.Save();
			RebuildPersonal();
		});
		AddToggleRow(root, MpStrings.Get("mp_previews_toggle"), MpSettings.Data.ShowPreviews, value => MpSettings.Data.ShowPreviews = value);
#if GAME_089
		AddToggleRow(root, MpStrings.Get("mp_set_mini_rotate"), MpSettings.Data.MapMiniRotate, value => MpSettings.Data.MapMiniRotate = value);
		AddToggleRow(root, MpStrings.Get("mp_set_map_schematic"), MpSettings.Data.MapSchematic, value => MpSettings.Data.MapSchematic = value);
#endif
		AddToggleRow(root, MpStrings.Get("mp_set_share_logs"), MpSettings.Data.ShareLogs, value =>
		{
			if (!value)
			{
				MpSettings.Data.ShareLogs = false;
				MpSettings.Save();
				MpLog.DisableShareAndClear();
				return;
			}
			MpConfirmDialogs.ShowShareLogsWarning(() =>
			{
				MpSettings.Data.ShareLogs = true;
				MpSettings.Save();
				RebuildPersonal();
			}, () => RebuildPersonal());
		});
		AddToggleRow(root, MpStrings.Get("mp_backups_toggle"), MpSettings.Data.PartyBackups, value => MpSettings.Data.PartyBackups = value);
		AddToggleRow(root, MpStrings.Get("mp_interest_toggle"), MpSettings.Data.HostInterestMgmt, value => MpSettings.Data.HostInterestMgmt = value);
		AddToggleRow(root, MpStrings.Get("mp_fleet_only_mine"), ForeignReadOnly.OnlyMine, value => ForeignReadOnly.OnlyMine = value);
		float[] scales = { 0.8f, 1f, 1.3f };
		string[] scaleLabels = { "80%", "100%", "130%" };
		int selectedScale = 1;
		for (int i = 0; i < scales.Length; i++)
		{
			if (Mathf.Abs(scales[i] - MpSettings.Data.UiScale) < 0.1f)
			{
				selectedScale = i;
			}
		}
		AddChoiceRow(root, MpStrings.Get("mp_scale_label"), scaleLabels, selectedScale, index =>
		{
			MpSettings.Data.UiScale = scales[index];
			MpSettings.Save();
			RebuildPersonal();
			ModEntry.ShowNotification(MpStrings.Get("mp_scale_note"));
		});
	}

	private static string[] ChoiceLabels(float[] steps)
	{
		var labels = new string[steps.Length];
		for (int i = 0; i < steps.Length; i++)
		{
			labels[i] = $"{Mathf.RoundToInt(steps[i] * 100f)}%";
		}
		return labels;
	}

	private static int IndexOf(float[] steps, float current)
	{
		int selected = 0;
		for (int i = 0; i < steps.Length; i++)
		{
			if (Mathf.Abs(steps[i] - current) <= Mathf.Abs(steps[selected] - current))
			{
				selected = i;
			}
		}
		return selected;
	}

	private void AddChoiceRow(Transform root, string label, string[] labels, int selected, Action<int> pick)
	{
		var row = AddWhiteRow(root, "SettingsChoice", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(8f), 0, 0), RefPx(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(row, label, 13f, new Color32(0x22, 0x22, 0x22, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		for (int i = 0; i < labels.Length; i++)
		{
			int index = i;
			var option = LayoutHelper.AddUIChild(row, "SettingsOption");
			var panel = option.AddComponent<Panel>();
			panel.CornersType = PanelCornerType.Round3;
			panel.color = i == selected ? new Color32(0xe6, 0xf0, 0xd5, 0xff) : new Color32(0xf2, 0xf2, 0xf2, 0xff);
			LayoutHelper.MakeLayoutGroup(option.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(10f), (int)RefPx(10f), (int)RefPx(3f), (int)RefPx(3f)), 0f,
				TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
			var optionText = RefText(option.transform, labels[i], 12f,
				i == selected ? new Color32(0x35, 0x52, 0x1a, 0xff) : new Color32(0x66, 0x66, 0x66, 0xff), bold: i == selected);
			optionText.alignment = TextAnchor.MiddleCenter;
			optionText.horizontalOverflow = HorizontalWrapMode.Overflow;
			var button = option.AddComponent<ButtonEx>();
			button.targetGraphic = panel;
			button.onClick.AddListener(() => pick(index));
		}
	}

	private static Transform AddWhiteRow(Transform parent, string name, float height)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = Color.white;
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(height);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		return go.transform;
	}

	private static ButtonEx AddMiniButton(Transform row, string label, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(row, "SettingsMiniButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xe3, 0xe3, 0xe3, 0xff);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(26f);
		layout.minHeight = layout.preferredHeight;
		var text = RefText(go.transform, label, 12f, new Color32(0x30, 0x30, 0x30, 0xff));
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}

	private static ButtonEx AddWideButton(Transform parent, string label, bool green, Action onClick)
	{
		return MpButtonFactory.AddWide(parent, label,
			green ? new Color32(0x7c, 0xc5, 0x1f, 0xff) : new Color32(0x6b, 0x6b, 0x6b, 0xff), onClick);
	}

	private void RebuildHelp()
	{
		var root = _helpRoot;
		if (root == null)
		{
			return;
		}
		Clear(root);
		AddGuideCard(root, "mp_guide_start_title", "mp_guide_start_text");
		AddGuideCard(root, "mp_guide_modes_title", "mp_guide_modes_text");
		AddGuideCard(root, "mp_guide_permissions_title", "mp_guide_permissions_text");
		AddGuideCard(root, "mp_guide_contracts_title", "mp_guide_contracts_text");
		AddGuideCard(root, "mp_guide_saving_title", "mp_guide_saving_text");
		AddGuideCard(root, "mp_guide_access_title", "mp_guide_access_text");
	}

	private static void AddGuideCard(Transform root, string titleKey, string textKey)
	{
		var card = LayoutHelper.AddUIChild(root, "SettingsGuideCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = Color.white;
		var layout = card.AddComponent<LayoutElement>();
		layout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(10f), (int)RefPx(10f)), RefPx(3f),
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var title = RefText(card.transform, MpStrings.Get(titleKey), 13f, new Color32(0x22, 0x22, 0x22, 0xff), bold: true);
		title.alignment = TextAnchor.UpperLeft;
		title.horizontalOverflow = HorizontalWrapMode.Wrap;
		var body = RefText(card.transform, MpStrings.Get(textKey), 12f, new Color32(0x55, 0x55, 0x55, 0xff));
		body.alignment = TextAnchor.UpperLeft;
		body.horizontalOverflow = HorizontalWrapMode.Wrap;
		body.lineSpacing = 1.15f;
	}

	private void RebuildAbout()
	{
		var root = _aboutRoot;
		if (root == null)
		{
			return;
		}
		Clear(root);
		AddLabel(root, "mp_diag_version_label");
		AddInfoRow(root, MpStrings.Get("mp_diag_protocol"), $"v{MpLog.Version}");
		AddInfoRow(root, MpStrings.Get("mp_diag_mod"), $"v{MpLog.BuildId}");
		AddLabel(root, "mp_update_label");
		string latestText = MpUpdateChecker.IsChecking ? MpStrings.Get("mp_update_checking")
			: MpUpdateChecker.HasFailed && string.IsNullOrEmpty(MpUpdateChecker.LatestVersion) ? MpStrings.Get("mp_update_failed")
			: string.IsNullOrEmpty(MpUpdateChecker.LatestVersion) ? MpStrings.Get("mp_update_never")
			: MpUpdateChecker.LatestVersion;
		AddInfoRow(root, MpStrings.Get("mp_update_latest"), latestText);
		if (MpUpdateChecker.IsNewerAvailable(out bool protocolMismatch))
		{
			string noticeText = MpStrings.Get("mp_update_available", MpUpdateChecker.LatestVersion, MpLog.ModVersion);
			if (protocolMismatch)
			{
				noticeText += " " + MpStrings.Get("mp_update_protocol_note");
			}
			var notice = RefText(root, noticeText, 11f, new Color32(0x3f, 0x6b, 0x24, 0xff), bold: true);
			notice.alignment = TextAnchor.UpperLeft;
			notice.horizontalOverflow = HorizontalWrapMode.Wrap;
			notice.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		}
		var updateButtons = LayoutHelper.AddUIChild(root, "SettingsUpdateButtons");
		LayoutHelper.MakeLayoutGroup(updateButtons.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		ButtonEx checkUpdate = null;
		checkUpdate = AddWideButton(updateButtons.transform, MpStrings.Get("mp_update_check"), false, () =>
		{
			MpUpdateChecker.CheckNow();
			RebuildAbout();
		});
		checkUpdate.interactable = !MpUpdateChecker.IsChecking;
		AddWideButton(updateButtons.transform, MpStrings.Get("mp_update_open_workshop"), false,
			() => Application.OpenURL(MpUpdateChecker.WorkshopUrl));
		AddMetricsCard(root);
		AddHelpCard(root);
		AddLabel(root, "mp_mod_files");
		var pathCard = LayoutHelper.AddUIChild(root, "SettingsPathCard");
		var pathPanel = pathCard.AddComponent<Panel>();
		pathPanel.CornersType = PanelCornerType.Round3;
		pathPanel.color = Color.white;
		LayoutHelper.MakeLayoutGroup(pathCard.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(6f), (int)RefPx(8f), (int)RefPx(8f)), RefPx(8f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var path = RefText(pathCard.transform, MpSettings.Directory, 12f, new Color32(0x22, 0x22, 0x22, 0xff));
		path.alignment = TextAnchor.MiddleLeft;
		path.horizontalOverflow = HorizontalWrapMode.Wrap;
		path.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		ButtonEx copyPath = null;
		copyPath = AddMiniButton(pathCard.transform, MpStrings.Get("mp_diag_copy"), () =>
		{
			PlayersWindow.CopyToClipboard(MpSettings.Directory);
			MpCopyFeedback.MarkCopied(copyPath);
		});
	}

	// отчёт для автора мода: собрать файл, скопировать сведения, открыть папку логов
	private void AddHelpCard(Transform root)
	{
		AddLabel(root, "mp_diag_help_label");
		var helpCard = AddWhiteCard(root, "SettingsDiagHelp");
		var helpText = RefText(helpCard, MpStrings.Get("mp_diag_help_text"), 12f, new Color32(0x55, 0x55, 0x55, 0xff));
		helpText.alignment = TextAnchor.UpperLeft;
		helpText.horizontalOverflow = HorizontalWrapMode.Wrap;
		helpText.lineSpacing = 1.15f;
		helpText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		ButtonEx report = null;
		report = AddWideButton(helpCard, MpStrings.Get("mp_report_build"), true, () =>
		{
			report.interactable = false;
			MpDiagnostics.BuildReport(() =>
			{
				if (report != null)
				{
					report.interactable = true;
				}
			});
		});
		var buttons = LayoutHelper.AddUIChild(helpCard, "SettingsDiagButtons");
		LayoutHelper.MakeLayoutGroup(buttons.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		ButtonEx copyInfo = null;
		copyInfo = AddWideButton(buttons.transform, MpStrings.Get("mp_copy_info"), false, () =>
		{
			PlayersWindow.CopyToClipboard(MpDiagnostics.Report());
			MpCopyFeedback.MarkCopied(copyInfo);
		});
		AddWideButton(buttons.transform, MpStrings.Get("mp_open_logs"), false, () => MpDiagnostics.OpenLogFolder());
	}

	private Text AddInfoRow(Transform root, string label, string value)
	{
		var row = AddWhiteRow(root, "SettingsInfoRow", 38f);
		LayoutHelper.MakeLayoutGroup(row, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(row, label, 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var valueText = RefText(row, value, 13f, new Color32(0x22, 0x22, 0x22, 0xff));
		valueText.alignment = TextAnchor.MiddleRight;
		valueText.horizontalOverflow = HorizontalWrapMode.Overflow;
		return valueText;
	}

	private static Transform AddWhiteCard(Transform root, string name)
	{
		var card = LayoutHelper.AddUIChild(root, name);
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = Color.white;
		var cardLayout = card.AddComponent<LayoutElement>();
		cardLayout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(10f), (int)RefPx(10f)), RefPx(8f),
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		return card.transform;
	}
}

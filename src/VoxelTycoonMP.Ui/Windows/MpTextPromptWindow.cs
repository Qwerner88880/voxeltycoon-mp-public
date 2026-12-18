using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Небольшой текстовый диалог в новом стиле: белое поле, зелёное подчёркивание,
// серая Отмена и зелёная основная кнопка. Используется для имени и SteamID64.
internal sealed class MpTextPromptWindow : RichWindow
{
	private InputField _input;

	private Image _underline;

	private Panel _confirmPanel;

	private bool _steamMode;

	private bool _valid;

	private Action<string> _onConfirm;

	private Action _onClosed;

	private Transform _field;

	private Transform _footer;

	internal static void ShowAddPlayer(Action<string> onAdd, Action onClosed = null)
	{
		var window = Create(MpStrings.Get("mp_add_player_title"));
		window.SetField(MpStrings.Get("mp_add_player_steamid"), MpStrings.Get("mp_add_player_hint"), "", true);
		window.SetCallbacks(onAdd, onClosed, MpStrings.Get("mp_add_player_btn"));
	}

	internal static void ShowName(string initial, Action<string> onName, Action onClosed = null)
	{
		var window = Create(MpStrings.Get("mp_name_prompt_title"));
		window.SetField(MpStrings.Get("mp_connect_name"), MpStrings.Get("mp_connect_name_hint"), initial ?? "", false);
		window.SetCallbacks(onName, onClosed, MpStrings.Get("mp_save_btn"));
	}

	private static MpTextPromptWindow Create(string title)
	{
		var window = UIManager.Current.CreateFrame<MpTextPromptWindow>(0);
		window.BuildWindow(title);
		window.Show();
		return window;
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private void BuildWindow(string title)
	{
		Title = title;
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(320f));
		Height = Constraint.FitContent(null);
		Closed += HandleClosed;
		var body = MpUi.MakePanelBody(ContentContainer.transform, "TextPromptBody");
		var bodyPanel = body.parent.GetComponent<Panel>();
		if (bodyPanel != null)
		{
			bodyPanel.color = PlayersWindow.PartyBackground;
		}
		LayoutHelper.MakeLayoutGroup(body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		_field = body;
		var footer = LayoutHelper.AddUIChild(body, "TextPromptFooter");
		_footer = footer.transform;
		LayoutHelper.MakeLayoutGroup(footer.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(6f), 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var cancel = AddButton(footer.transform, MpStrings.Get("mp_cancel"), false, Close);
		cancel.GetComponent<LayoutElement>().flexibleWidth = 1f;
		_confirmPanel = AddButton(footer.transform, "", true, OnConfirmClick).GetComponent<Panel>();
		_confirmPanel.GetComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void HandleClosed()
	{
		_onClosed?.Invoke();
	}

	private void SetField(string label, string hint, string initial, bool steamMode)
	{
		_steamMode = steamMode;
		var field = AddLabel(_field, label);
		var card = LayoutHelper.AddUIChild(_field, "TextPromptField");
		var cardPanel = card.AddComponent<Panel>();
		cardPanel.CornersType = PanelCornerType.Round3;
		cardPanel.color = Color.white;
		var cardLayout = card.AddComponent<LayoutElement>();
		cardLayout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var row = LayoutHelper.AddUIChild(card.transform, "TextPromptInputRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.preferredHeight = RefPx(38f);
		rowLayout.minHeight = rowLayout.preferredHeight;
		var inputTransform = Instantiate(R.UI.InputDialogInputField, row.transform).transform;
		MpUi.ClearInputFieldBackground(inputTransform);
		var inputLayout = inputTransform.GetComponent<LayoutElement>();
		if (inputLayout != null)
		{
			inputLayout.flexibleWidth = 1f;
		}
		_input = TransformExtensions.Find<InputField>(inputTransform, "InputField");
		if (_input != null)
		{
			_input.characterLimit = steamMode ? 24 : 32;
			_input.text = initial;
			_input.onValueChanged.AddListener(OnValueChanged);
		}
		var underlineGo = LayoutHelper.AddUIChild(card.transform, "TextPromptUnderline");
		_underline = underlineGo.AddComponent<Image>();
		var underlineLayout = underlineGo.AddComponent<LayoutElement>();
		underlineLayout.preferredHeight = RefPx(2f);
		underlineLayout.minHeight = underlineLayout.preferredHeight;
		underlineLayout.flexibleWidth = 1f;
		var hintText = RefText(_field, hint, 12f, new Color32(0x77, 0x77, 0x77, 0xff));
		hintText.alignment = TextAnchor.UpperLeft;
		hintText.horizontalOverflow = HorizontalWrapMode.Wrap;
		hintText.lineSpacing = 1.15f;
		hintText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		if (_footer != null)
		{
			_footer.SetAsLastSibling();
		}
	}

	private void SetCallbacks(Action<string> onConfirm, Action onClosed, string confirmLabel)
	{
		_onConfirm = onConfirm;
		_onClosed = onClosed;
		var confirm = _confirmPanel.gameObject;
		var button = confirm.GetComponent<ButtonEx>();
		if (button != null)
		{
			// текст кнопки создаётся вместе с ней; заменяем его содержимое
			var texts = confirm.GetComponentsInChildren<Text>(true);
			for (int i = 0; i < texts.Length; i++)
			{
				texts[i].text = confirmLabel;
				texts[i].alignment = TextAnchor.MiddleCenter;
				texts[i].horizontalOverflow = HorizontalWrapMode.Overflow;
			}
		}
		OnValueChanged(_input != null ? _input.text : "");
	}

	private void OnValueChanged(string value)
	{
		string text = (value ?? "").Trim();
		if (_steamMode)
		{
			_valid = text.Length > 0 && ulong.TryParse(text, out var steamId) && SessionWhitelist.IsValidSteamId64(steamId);
		}
		else
		{
			_valid = true;
		}
		if (_underline != null)
		{
			_underline.color = _valid ? new Color32(0x7c, 0xc5, 0x1f, 0xff)
				: text.Length > 0 ? new Color32(0xc0, 0x39, 0x2b, 0xff) : new Color32(0xc4, 0xc4, 0xc4, 0xff);
		}
		if (_confirmPanel != null)
		{
			_confirmPanel.color = _valid ? new Color32(0x7c, 0xc5, 0x1f, 0xff) : new Color32(0xa9, 0xa9, 0xa9, 0xff);
		}
	}

	private void OnConfirmClick()
	{
		if (!_valid)
		{
			if (_steamMode)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_wl_add_bad"));
			}
			return;
		}
		string value = _input != null ? _input.text ?? "" : "";
		_onConfirm?.Invoke(value);
		Close();
	}

	private static Text AddLabel(Transform parent, string text)
	{
		var label = RefText(parent, text, 12f, new Color32(0x55, 0x55, 0x55, 0xff), bold: true);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		return label;
	}

	private static ButtonEx AddButton(Transform parent, string label, bool green, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "TextPromptButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = green ? new Color32(0xa9, 0xa9, 0xa9, 0xff) : new Color32(0x6b, 0x6b, 0x6b, 0xff);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(38f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		var text = RefText(go.transform, label, 13f, Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}
}

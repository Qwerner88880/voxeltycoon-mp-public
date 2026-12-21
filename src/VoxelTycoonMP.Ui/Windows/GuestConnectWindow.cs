using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP.Ui;

// Экран подключения гостя: имя, игры в локальной сети и код комнаты в одном окне.
internal sealed class GuestConnectWindow : RichWindow
{
	private enum ConnectButton
	{
		SmallGreen,
		Code,
		Wide,
	}

	private bool _initialized;

	private Transform _body;

	private Transform _lanRoot;

	private InputField _nameInput;

	private InputField _codeInput;

	private Panel _codeJoinPanel;

	private Text[] _codeCells;

	private Panel[] _codeMarks;

	private string _code = "";

	private bool _codeFocused;

	private string _lanSignature = "";

	private float _nextLanRefresh;

	internal static void Open()
	{
		var window = MpUi.Open<GuestConnectWindow>(0);
		if (window == null)
		{
			return;
		}
		if (!window._initialized)
		{
			window.Initialize();
		}
		window.Show();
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
		_initialized = true;
		Title = MpStrings.Get("mp_connect_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(400f));
		Height = Constraint.FitContent(null);
		_body = MpUi.MakePanelBody(ContentContainer.transform, "ConnectBody");
		var bodyPanel = _body.parent.GetComponent<Panel>();
		if (bodyPanel != null)
		{
			bodyPanel.color = PlayersWindow.PartyBackground;
		}
		LayoutHelper.MakeLayoutGroup(_body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddLabel(_body, MpStrings.Get("mp_connect_name"));
		BuildNameRow();
		AddLabel(_body, MpStrings.Get("mp_connect_lan"));
		_lanRoot = LayoutHelper.AddUIChild(_body, "ConnectLanRoot").transform;
		LayoutHelper.MakeLayoutGroup(_lanRoot, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		_lanRoot.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddLabel(_body, MpStrings.Get("mp_connect_by_code"));
		BuildCodeRow();
		var cancel = AddButton(_body, MpStrings.Get("mp_cancel"), ConnectButton.Wide, Close);
		cancel.GetComponent<LayoutElement>().flexibleWidth = 1f;
		RefreshLan(force: true);
	}

	private void BuildNameRow()
	{
		var row = AddWhiteRow(_body, "ConnectNameRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.gameObject.AddComponent<LayoutElement>();
		rowLayout.preferredHeight = RefPx(36f);
		rowLayout.minHeight = rowLayout.preferredHeight;
		var inputTransform = Instantiate(R.UI.InputDialogInputField, row.transform).transform;
		MpUi.ClearInputFieldBackground(inputTransform);
		var inputLayout = inputTransform.GetComponent<LayoutElement>();
		if (inputLayout != null)
		{
			inputLayout.flexibleWidth = 1f;
		}
		_nameInput = TransformExtensions.Find<InputField>(inputTransform, "InputField");
		if (_nameInput != null)
		{
			_nameInput.text = MpSettings.DisplayName;
			_nameInput.onEndEdit.AddListener(OnNameEdited);
		}
		var hint = RefText(row.transform, MpStrings.Get("mp_connect_name_hint"), 12f,
			new Color32(0x88, 0x88, 0x88, 0xff));
		hint.alignment = TextAnchor.MiddleRight;
		hint.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void BuildCodeRow()
	{
		var row = LayoutHelper.AddUIChild(_body, "ConnectCodeRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var wrap = LayoutHelper.AddUIChild(row.transform, "ConnectCodeCells");
		var wrapLayout = wrap.AddComponent<LayoutElement>();
		wrapLayout.preferredHeight = RefPx(40f);
		wrapLayout.minHeight = wrapLayout.preferredHeight;
		wrapLayout.flexibleWidth = 1f;
		_codeCells = new Text[6];
		_codeMarks = new Panel[6];
		for (int i = 0; i < 6; i++)
		{
			var cellGo = LayoutHelper.AddUIChild(wrap.transform, "CodeCell");
			var cell = cellGo.AddComponent<Panel>();
			cell.CornersType = PanelCornerType.Round3;
			cell.color = PlayersWindow.PartyWhite;
			var rect = cellGo.GetComponent<RectTransform>();
			rect.anchorMin = new Vector2(0f, 0f);
			rect.anchorMax = new Vector2(0f, 1f);
			rect.pivot = new Vector2(0f, 0.5f);
			rect.sizeDelta = new Vector2(RefPx(40f), 0f);
			rect.anchoredPosition = new Vector2(i * RefPx(42f), 0f);
			var text = RefText(cellGo.transform, "", 20f, new Color32(0x2b, 0x2b, 0x2b, 0xff), bold: true);
			text.alignment = TextAnchor.MiddleCenter;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			var textRect = (RectTransform)text.transform;
			textRect.anchorMin = Vector2.zero;
			textRect.anchorMax = Vector2.one;
			textRect.offsetMin = Vector2.zero;
			textRect.offsetMax = Vector2.zero;
			_codeCells[i] = text;
			var markGo = LayoutHelper.AddUIChild(cellGo.transform, "CodeMark");
			var mark = markGo.AddComponent<Panel>();
			mark.CornersType = PanelCornerType.Round3;
			mark.color = new Color(0f, 0f, 0f, 0f);
			var markRect = markGo.GetComponent<RectTransform>();
			markRect.anchorMin = new Vector2(0f, 0f);
			markRect.anchorMax = new Vector2(1f, 0f);
			markRect.pivot = new Vector2(0.5f, 0f);
			markRect.sizeDelta = new Vector2(0f, RefPx(3f));
			markRect.anchoredPosition = Vector2.zero;
			_codeMarks[i] = mark;
		}
		var inputGo = LayoutHelper.AddUIChild(wrap.transform, "CodeInputOverlay");
		var inputBg = inputGo.AddComponent<Image>();
		inputBg.color = new Color(1f, 1f, 1f, 0f);
		inputBg.raycastTarget = true;
		_codeInput = inputGo.AddComponent<InputField>();
		var hidden = MpUi.MakeText(inputGo.transform, "", 1, new Color(0f, 0f, 0f, 0f));
		hidden.supportRichText = false;
		hidden.raycastTarget = false;
		var hiddenRect = (RectTransform)hidden.transform;
		hiddenRect.anchorMin = Vector2.zero;
		hiddenRect.anchorMax = Vector2.one;
		hiddenRect.offsetMin = Vector2.zero;
		hiddenRect.offsetMax = Vector2.zero;
		_codeInput.textComponent = hidden;
		_codeInput.targetGraphic = inputBg;
		_codeInput.characterLimit = 6;
		_codeInput.lineType = InputField.LineType.SingleLine;
		_codeInput.contentType = InputField.ContentType.Standard;
		_codeInput.customCaretColor = true;
		_codeInput.caretColor = new Color(0f, 0f, 0f, 0f);
		_codeInput.selectionColor = new Color(0f, 0f, 0f, 0f);
		_codeInput.onValueChanged.AddListener(OnCodeChanged);
		var inputRect = (RectTransform)inputGo.transform;
		inputRect.anchorMin = Vector2.zero;
		inputRect.anchorMax = Vector2.one;
		inputRect.offsetMin = Vector2.zero;
		inputRect.offsetMax = Vector2.zero;
		var codeButton = AddButton(row.transform, MpStrings.Get("mp_join_friend_code"), ConnectButton.Code, OnJoinCode);
		_codeJoinPanel = codeButton.GetComponent<Panel>();
		OnCodeChanged("");
	}

	private void OnNameEdited(string value)
	{
		MpSettings.SetPlayerName((value ?? "").Trim());
	}

	private void OnCodeChanged(string value)
	{
		string normalized = "";
		string raw = value ?? "";
		for (int i = 0; i < raw.Length && normalized.Length < 6; i++)
		{
			char c = char.ToUpperInvariant(raw[i]);
			if (char.IsLetterOrDigit(c))
			{
				normalized += c;
			}
		}
		if (_codeInput != null && _codeInput.text != normalized)
		{
			_codeInput.SetTextWithoutNotify(normalized);
		}
		_code = normalized;
		bool focused = _codeInput != null && _codeInput.isFocused;
		_codeFocused = focused;
		int activeIndex = Mathf.Min(_code.Length, 5);
		for (int i = 0; i < 6; i++)
		{
			if (_codeCells[i] != null)
			{
				_codeCells[i].text = i < _code.Length ? _code.Substring(i, 1) : "";
			}
			if (_codeMarks[i] != null)
			{
				_codeMarks[i].color = focused && i == activeIndex
					? new Color32(0x2b, 0x2b, 0x2b, 0xff) : new Color(0f, 0f, 0f, 0f);
			}
		}
		if (_codeJoinPanel != null)
		{
			_codeJoinPanel.color = _code.Length == 6
				? new Color32(0x2b, 0x2b, 0x2b, 0xff) : new Color32(0xa9, 0xa9, 0xa9, 0xff);
		}
	}

	private void OnJoinCode()
	{
		if (_code.Length != 6)
		{
			return;
		}
		if (_nameInput != null)
		{
			OnNameEdited(_nameInput.text);
		}
		string code = _code;
		Close();
		SteamLobby.JoinByCode(code);
	}

	private void JoinByAddress(string address, string hostName)
	{
		MpConfirmDialogs.ShowLanJoinWarning(() => JoinByAddressConfirmed(address, hostName));
	}

	private void JoinByAddressConfirmed(string address, string hostName)
	{
		if (_nameInput != null)
		{
			OnNameEdited(_nameInput.text);
		}
		Close();
		MainMenuFrame_AddMenuItems_Patch.JoinByAddress(address);
		MpSettings.RememberHost(address, hostName);
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		bool focused = _codeInput != null && _codeInput.isFocused;
		if (focused != _codeFocused)
		{
			OnCodeChanged(_code);
		}
		if (Time.unscaledTime < _nextLanRefresh)
		{
			return;
		}
		_nextLanRefresh = Time.unscaledTime + 1f;
		RefreshLan(force: false);
	}

	private void RefreshLan(bool force)
	{
		if (_lanRoot == null)
		{
			return;
		}
		var peers = MainMenuEntry.Discovery?.GetPeers();
		if (peers == null)
		{
			return;
		}
		string signature = "";
		for (int i = 0; i < peers.Count; i++)
		{
			signature += peers[i].DisplayName + "|" + peers[i].Address + "\n";
		}
		if (!force && signature == _lanSignature)
		{
			return;
		}
		_lanSignature = signature;
		for (int i = _lanRoot.childCount - 1; i >= 0; i--)
		{
			Destroy(_lanRoot.GetChild(i).gameObject);
		}
		if (peers.Count == 0)
		{
			var search = AddWhiteRow(_lanRoot, "ConnectSearchRow");
			LayoutHelper.MakeLayoutGroup(search.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(9f), (int)RefPx(9f)), 0f,
				TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			RefText(search.transform, MpStrings.Get("mp_connect_searching"), 13f, new Color32(0x88, 0x88, 0x88, 0xff));
			return;
		}
		for (int i = 0; i < peers.Count; i++)
		{
			var captured = peers[i];
			string display = string.IsNullOrEmpty(captured.DisplayName) ? MpStrings.Get("mp_session_word") : captured.DisplayName;
			var row = AddWhiteRow(_lanRoot, "ConnectLanRow");
			LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(6f), (int)RefPx(6f), (int)RefPx(6f)), RefPx(10f),
				TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			var avatarGo = LayoutHelper.AddUIChild(row.transform, "ConnectAvatar");
			var avatarPanel = avatarGo.AddComponent<Panel>();
			avatarPanel.CornersType = PanelCornerType.Round3;
			avatarPanel.color = new Color32(0x5b, 0x6b, 0x7c, 0xff);
			var avatarLayout = avatarGo.AddComponent<LayoutElement>();
			avatarLayout.preferredWidth = RefPx(22f);
			avatarLayout.preferredHeight = RefPx(22f);
			avatarLayout.minWidth = avatarLayout.preferredWidth;
			avatarLayout.minHeight = avatarLayout.preferredHeight;
			var letter = RefText(avatarGo.transform, display.Substring(0, 1).ToUpperInvariant(), 11f, Color.white, bold: true);
			letter.alignment = TextAnchor.MiddleCenter;
			letter.horizontalOverflow = HorizontalWrapMode.Overflow;
			var letterRect = (RectTransform)letter.transform;
			letterRect.anchorMin = Vector2.zero;
			letterRect.anchorMax = Vector2.one;
			letterRect.offsetMin = Vector2.zero;
			letterRect.offsetMax = Vector2.zero;
			var name = RefText(row.transform, display, 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
			name.alignment = TextAnchor.MiddleLeft;
			name.horizontalOverflow = HorizontalWrapMode.Overflow;
			name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			var address = RefText(row.transform, captured.Address, 12f, new Color32(0x88, 0x88, 0x88, 0xff));
			address.alignment = TextAnchor.MiddleRight;
			address.horizontalOverflow = HorizontalWrapMode.Overflow;
			var capturedAddress = captured.Address;
			var capturedName = captured.DisplayName;
			AddButton(row.transform, MpStrings.Get("mp_connect_join"), ConnectButton.SmallGreen,
				() => JoinByAddress(capturedAddress, capturedName));
		}
	}

	private static void AddLabel(Transform parent, string label)
	{
		var text = RefText(parent, label, 12f, new Color32(0x55, 0x55, 0x55, 0xff), bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static Transform AddWhiteRow(Transform parent, string name)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		go.AddComponent<Panel>();
		var layout = go.AddComponent<LayoutElement>();
		layout.flexibleWidth = 1f;
		return go.transform;
	}

	private static ButtonEx AddButton(Transform parent, string label, ConnectButton style, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "ConnectButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		float height;
		float fontSize;
		switch (style)
		{
			case ConnectButton.SmallGreen:
				panel.color = new Color32(0x7c, 0xc5, 0x1f, 0xff);
				height = 28f;
				fontSize = 13f;
				break;
			case ConnectButton.Code:
				panel.color = new Color32(0xa9, 0xa9, 0xa9, 0xff);
				height = 40f;
				fontSize = 14f;
				break;
			default:
				panel.color = new Color32(0x6b, 0x6b, 0x6b, 0xff);
				height = 40f;
				fontSize = 14f;
				break;
		}
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(height);
		layout.minHeight = layout.preferredHeight;
		var text = RefText(go.transform, label, fontSize, Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}
}

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Плашка сессии: в свёрнутом виде роль, цвета других игроков и их число;
// по клику под ней раскрывается светлая карточка команды.
public class SessionHud : Frame
{
	private const float CardWidth = 340f;

	private const float RowHeight = 43f;

	private static SessionHud _current;

	private static float _nextRetryAt;

	internal static bool IsExpanded => _current != null && _current._expanded;

	private Transform _pill;

	private Transform _stack;

	private float _nextRefresh;

	private string _signature = "";

	private bool _expanded;

	private bool _avatarRetryNeeded;

	private Transform _chatButton;

	private Transform _chatSeparatorBefore;

	private Transform _chatSeparatorAfter;

	private GameObject _chatBadge;

	private Text _chatBadgeText;

	private int _unreadCount;

	private float _nextUnreadCheckAt;

	public static void Ensure()
	{
		if (_current != null || Time.unscaledTime < _nextRetryAt)
		{
			return;
		}
		try
		{
			_current = UIManager.Current.CreateFrame<SessionHud>(Anchoring.TopRight, new Vector2(MpUi.Scaled(10f), MpUi.Scaled(46f)));
			_current.Show();
		}
		catch (Exception ex)
		{
			MpLog.Error($"SessionHud failed: {ex.Message}");
			Remove();
			_nextRetryAt = Time.unscaledTime + 3f;
		}
	}

	public static void Remove()
	{
		try
		{
			if (_current != null)
			{
				_current.Close();
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("SessionHud.Remove", ex);
		}
		_current = null;
		_nextRetryAt = 0f;
	}

	/// <summary>Новая официальная карта/миникарта занимает тот же правый верхний угол.
	/// На время их показа прячем HUD целиком; карта сама вернёт его на следующем тике.</summary>
	internal static void SetHiddenByGameUi(bool hidden)
	{
		var current = _current;
		if (current == null || current.gameObject.activeSelf == !hidden)
		{
			return;
		}
		current.gameObject.SetActive(!hidden);
	}

	protected override void InitializeFrame()
	{
		base.InitializeFrame();
		try
		{
			LayoutHelper.MakeLayoutGroup(transform, LayoutHelper.Orientation.Vertical,
				new RectOffset(0, 0, 0, 0), RefPx(5f), TextAnchor.UpperRight, LayoutHelper.ChildSizing.ChildControlsSize);
			LayoutHelper.FitContent(transform, FitContentAxis.Both);
			var topRowGo = LayoutHelper.AddUIChild(transform, "SessionHudTopRow");
			LayoutHelper.MakeLayoutGroup(topRowGo.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleRight, LayoutHelper.ChildSizing.ChildControlsSize);
			var topPanel = topRowGo.AddComponent<Panel>();
			topPanel.color = new Color32(0xf9, 0xfc, 0xf8, 0xf8);
			topPanel.CornersType = PanelCornerType.Round10;
			topPanel.raycastTarget = false;
			var topShadow = topRowGo.AddComponent<Shadow>();
			topShadow.effectColor = new Color(0f, 0f, 0f, 0.22f);
			topShadow.effectDistance = new Vector2(0f, -RefPx(2f));
			BuildMultiplayerButton(topRowGo.transform);
			_chatSeparatorBefore = AddTopRowSeparator(topRowGo.transform);
			BuildChatButton(topRowGo.transform);
			_chatSeparatorAfter = AddTopRowSeparator(topRowGo.transform);
			var pillGo = LayoutHelper.AddUIChild(topRowGo.transform, "SessionHudPill");
			_pill = pillGo.transform;
			var pillPanel = pillGo.AddComponent<Panel>();
			pillPanel.color = Color.white;
			pillPanel.CornersType = PanelCornerType.Round10;
			LayoutHelper.MakeLayoutGroup(_pill, LayoutHelper.Orientation.Horizontal,
				new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			pillGo.AddComponent<LayoutElement>().preferredHeight = RefPx(36f);
			var button = pillGo.AddComponent<ButtonEx>();
			button.onClick.AddListener(ToggleExpanded);
			StyleHudButton(button, pillPanel);
			Tooltip.For(pillGo.transform, MpStrings.Get("mp_hud_open_hint"), null);
			var stackGo = LayoutHelper.AddUIChild(transform, "SessionHudStack");
			_stack = stackGo.transform;
			var card = stackGo.AddComponent<Panel>();
			card.color = new Color32(0xff, 0xff, 0xff, 0xff);
			card.CornersType = PanelCornerType.Round10;
			LayoutHelper.MakeLayoutGroup(_stack, LayoutHelper.Orientation.Vertical,
				new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
				LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
			var stackLayout = stackGo.AddComponent<LayoutElement>();
			stackLayout.preferredWidth = RefPx(CardWidth);
			stackLayout.minWidth = stackLayout.preferredWidth;
			stackLayout.flexibleWidth = 0f;
			stackGo.SetActive(false);
			Rebuild();
			TickChatBadge();
		}
		catch (Exception ex)
		{
			MpLog.Error($"SessionHud init failed: {ex.Message}");
		}
	}

	private void BuildMultiplayerButton(Transform parent)
	{
		try
		{
			var go = LayoutHelper.AddUIChild(parent, "SessionHudMultiplayer");
			var panel = go.AddComponent<Panel>();
			panel.color = Color.white;
			panel.CornersType = PanelCornerType.Round10;
			LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(6f), TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var layout = go.AddComponent<LayoutElement>();
			layout.preferredHeight = RefPx(36f);
			layout.minHeight = layout.preferredHeight;
			Color ink = new Color32(0x21, 0x34, 0x2d, 0xff);
			AddHudIcon(go.transform, FontIcon.Fa6Solid("\uf0c0"), ink);
			var label = RefText(go.transform, MpStrings.Get("mp_menu_item"), 13f, ink);
			label.alignment = TextAnchor.MiddleCenter;
			label.horizontalOverflow = HorizontalWrapMode.Overflow;
			label.raycastTarget = false;
			var button = go.AddComponent<ButtonEx>();
			button.onClick.AddListener(PlayersWindow.Open);
			StyleHudButton(button, panel);
			Tooltip.For(go.transform, MpStrings.Get("mp_hud_open_hint"), null);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SessionHud.MultiplayerButton failed: {ex.Message}");
		}
	}

	private void BuildChatButton(Transform parent)
	{
		try
		{
			var go = LayoutHelper.AddUIChild(parent, "SessionHudChat");
			_chatButton = go.transform;
			var panel = go.AddComponent<Panel>();
			panel.color = Color.white;
			panel.CornersType = PanelCornerType.Round10;
			LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(5f), TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var layout = go.AddComponent<LayoutElement>();
			layout.preferredHeight = RefPx(36f);
			layout.minHeight = layout.preferredHeight;
			Color ink = new Color32(0x21, 0x34, 0x2d, 0xff);
			AddHudIcon(go.transform, FontIcon.Fa6Solid("\uf075"), ink);
			var label = RefText(go.transform, MpStrings.Get("mp_chat_toggle"), 13f, ink);
			label.alignment = TextAnchor.MiddleCenter;
			label.horizontalOverflow = HorizontalWrapMode.Overflow;
			label.raycastTarget = false;
			var badgeGo = LayoutHelper.AddUIChild(go.transform, "SessionHudChatBadge");
			_chatBadge = badgeGo;
			var badgePanel = badgeGo.AddComponent<Panel>();
			badgePanel.color = new Color32(0x84, 0xcc, 0x16, 0xff);
			badgePanel.CornersType = PanelCornerType.Round3;
			badgePanel.raycastTarget = false;
			LayoutHelper.MakeLayoutGroup(badgeGo.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(6f), (int)RefPx(6f), 0, 0), 0f, TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var badgeLayout = badgeGo.AddComponent<LayoutElement>();
			badgeLayout.preferredHeight = RefPx(18f);
			badgeLayout.minHeight = badgeLayout.preferredHeight;
			_chatBadgeText = RefText(badgeGo.transform, "", 10f, new Color32(0x26, 0x26, 0x26, 0xff), bold: true);
			_chatBadgeText.alignment = TextAnchor.MiddleCenter;
			_chatBadgeText.horizontalOverflow = HorizontalWrapMode.Overflow;
			_chatBadgeText.raycastTarget = false;
			badgeGo.SetActive(false);
			var button = go.AddComponent<ButtonEx>();
			button.onClick.AddListener(ChatWindow.Toggle);
			StyleHudButton(button, panel);
			Tooltip.For(go.transform, MpStrings.Get("mp_chat_hud_hint"), null);
			go.SetActive(MpSettings.Data.ShowChat);
			ChatLog.LineAddedForOthers += OnChatLineForOthers;
		}
		catch (Exception ex)
		{
			MpLog.Error($"SessionHud.ChatButton failed: {ex.Message}");
		}
	}

	private void OnChatLineForOthers()
	{
		if (!MpSettings.Data.ShowChat || ChatWindow.IsVisibleAndAtBottom)
		{
			return;
		}
		_unreadCount = Math.Min(_unreadCount + 1, 999);
		UpdateChatBadge();
	}

	private void TickChatBadge()
	{
		bool showChat = MpSettings.Data.ShowChat;
		if (_chatButton != null && _chatButton.gameObject.activeSelf != showChat)
		{
			_chatButton.gameObject.SetActive(showChat);
		}
		if (_chatSeparatorBefore != null && _chatSeparatorBefore.gameObject.activeSelf != showChat)
		{
			_chatSeparatorBefore.gameObject.SetActive(showChat);
		}
		if (_chatSeparatorAfter != null && _chatSeparatorAfter.gameObject.activeSelf != showChat)
		{
			_chatSeparatorAfter.gameObject.SetActive(showChat);
		}
		if (!showChat)
		{
			_unreadCount = 0;
		}
		else if (_unreadCount > 0 && Time.unscaledTime >= _nextUnreadCheckAt)
		{
			_nextUnreadCheckAt = Time.unscaledTime + 0.25f;
			if (ChatWindow.IsVisibleAndAtBottom)
			{
				_unreadCount = 0;
			}
		}
		UpdateChatBadge();
	}

	private void UpdateChatBadge()
	{
		bool show = _unreadCount > 0;
		if (_chatBadge != null && _chatBadge.activeSelf != show)
		{
			_chatBadge.SetActive(show);
		}
		if (_chatBadgeText != null)
		{
			string text = _unreadCount > 99 ? "99+" : _unreadCount.ToString();
			if (_chatBadgeText.text != text)
			{
				_chatBadgeText.text = text;
			}
		}
	}

	private static float RefPx(float css)
	{
		return MpUi.Scaled(css);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize), color, bold);
	}

	private static Text AddHudIcon(Transform parent, FontIcon icon, Color color)
	{
		var text = RefText(parent, "", 13f, color);
		icon.SetTo(text);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.raycastTarget = false;
		return text;
	}

	private static Transform AddTopRowSeparator(Transform parent)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudTopSeparator");
		var image = go.AddComponent<Image>();
		image.color = new Color32(0x21, 0x36, 0x2f, 0x38);
		image.raycastTarget = false;
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(1f);
		layout.minWidth = layout.preferredWidth;
		layout.preferredHeight = RefPx(18f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 0f;
		return go.transform;
	}

	// Сегменты светлой капсулы: подложка-хитбокс прозрачная в обычном состоянии,
	// но Button красит её своим ColorBlock (обычный цвет — alpha 0, наведение/нажатие — тёмный).
	private static void StyleHudButton(ButtonEx button, Panel panel)
	{
		panel.color = Color.white;
		panel.raycastTarget = true;
		var colors = button.colors;
		colors.normalColor = new Color(1f, 1f, 1f, 0f);
		colors.highlightedColor = new Color(0f, 0f, 0f, 0.07f);
		colors.pressedColor = new Color(0f, 0f, 0f, 0.12f);
		colors.selectedColor = colors.normalColor;
		colors.disabledColor = new Color(1f, 1f, 1f, 0.06f);
		button.colors = colors;
		button.targetGraphic = panel;
		panel.canvasRenderer.SetColor(colors.normalColor);
	}

	private static void Clear(Transform root)
	{
		for (int i = root.childCount - 1; i >= 0; i--)
		{
			Destroy(root.GetChild(i).gameObject);
		}
	}

	private void ToggleExpanded()
	{
		_expanded = !_expanded;
		MapOverlayController.InvalidateMiniWindowCheck();
		Rebuild();
	}

	private void Rebuild()
	{
		if (_pill == null || _stack == null)
		{
			return;
		}
		Clear(_pill);
		BuildPill();
		_stack.gameObject.SetActive(_expanded);
		Clear(_stack);
		if (_expanded)
		{
			BuildStack();
		}
	}

	private void BuildPill()
	{
		var net = ModEntry.Net;
		if (net == null)
		{
			return;
		}
		Color dotColor = !net.IsHost && !net.IsConnected ? MpUi.WarnColor
			: (PingSync.RttMs > 200 ? MpUi.BadColor : (PingSync.RttMs > 80 ? MpUi.WarnColor : new Color32(0x84, 0xcc, 0x16, 0xff)));
		var left = CreateSegment(_pill, "SessionHudRole", 12, 12, RefPx(8f));
		AddSquare(left, 8f, dotColor, PanelCornerType.Round3);
		RefText(left, MpStrings.Get(net.IsHost ? "mp_hud_host" : "mp_hud_guest"), 14f, new Color32(0x21, 0x34, 0x2d, 0xff));
		var others = OtherPlayers(net.IsHost);
		if (others.Count > 0)
		{
			AddVerticalBorder(_pill);
			var swatches = CreateSegment(_pill, "SessionHudSwatches", 12, 12, RefPx(3f));
			int shown = Math.Min(3, others.Count);
			for (int i = 0; i < shown; i++)
			{
				var player = others[i];
				Color color = MpUi.ColorOf(player.ColorHex, player.Name);
				if (player.State != PlayerRegistry.PlayerState.Playing)
				{
					color.a = 0.45f;
				}
				var panel = AddSquare(swatches, 14f, color, PanelCornerType.Round3);
				Tooltip.For(panel.transform, string.IsNullOrEmpty(player.Name) ? "?" : player.Name, null);
			}
			AddSpacer(swatches, 2f);
			RefText(swatches, others.Count.ToString(), 13f, new Color32(0x34, 0x47, 0x40, 0xff));
		}
		var caret = CreateSegment(_pill, "SessionHudCaret", 5, 10, 0f);
		RefText(caret, "›", 13f, new Color32(0x34, 0x47, 0x40, 0xff));
	}

	private void BuildStack()
	{
		_avatarRetryNeeded = false;
		BuildHeader(SteamLobby.JoinCode ?? "");
		var list = LayoutHelper.AddUIChild(_stack, "SessionHudList");
		LayoutHelper.MakeLayoutGroup(list.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(7f), (int)RefPx(7f), 0, (int)RefPx(8f)), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var players = PlayerRegistry.Players;
		bool drewHost = false;
		for (int i = 0; i < players.Count; i++)
		{
			if (!drewHost && players[i].IsHost)
			{
				drewHost = true;
				AddPlayerRow(list.transform, players[i]);
			}
		}
		for (int i = 0; i < players.Count; i++)
		{
			if (!players[i].IsHost)
			{
				AddPlayerRow(list.transform, players[i]);
			}
		}
		BuildFooter(SteamLobby.JoinCode ?? "");
	}

	private void BuildHeader(string code)
	{
		var header = LayoutHelper.AddUIChild(_stack, "SessionHudHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(17f), (int)RefPx(15f), (int)RefPx(14f), (int)RefPx(6f)), RefPx(8f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var cap = RefText(header.transform, MpStrings.Get("mp_room_players").ToUpperInvariant(), 10f,
			new Color32(0x92, 0x92, 0x92, 0xff), bold: true);
		cap.alignment = TextAnchor.MiddleLeft;
		cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		cap.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var chip = LayoutHelper.AddUIChild(header.transform, "SessionHudCodeChip");
		var chipPanel = chip.AddComponent<Panel>();
		chipPanel.CornersType = PanelCornerType.Round3;
		chipPanel.color = new Color32(0xf0, 0xf0, 0xf0, 0xff);
		LayoutHelper.MakeLayoutGroup(chip.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(9f), (int)RefPx(9f), (int)RefPx(4f), (int)RefPx(4f)), 0f,
			TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var codeText = RefText(chip.transform, code.Length > 0 ? code : "—", 13f,
			new Color32(0x33, 0x33, 0x33, 0xff), bold: true);
		codeText.alignment = TextAnchor.MiddleCenter;
		codeText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddPlayerRow(Transform parent, PlayerRegistry.Entry player)
	{
		bool host = player.IsHost;
		bool self = player.PlayerId == MultiplayerState.MyPlayerId;
		bool lost = player.State != PlayerRegistry.PlayerState.Playing;
		var go = LayoutHelper.AddUIChild(parent, "SessionHudRow");
		var background = go.AddComponent<Panel>();
		background.CornersType = PanelCornerType.Round3;
		background.color = self ? new Color32(0xf4, 0xf4, 0xf4, 0xff) : new Color(1f, 1f, 1f, 0f);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(RowHeight);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), RefPx(11f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		AddAvatar(go.transform, player, lost);
		string label = string.IsNullOrEmpty(player.Name)
			? MpStrings.Get(host ? "mp_fallback_host" : "mp_fallback_player", player.PlayerId)
			: player.Name;
		var name = RefText(go.transform, MpUi.Ellipsis(label, 25), 13f,
			lost ? new Color32(0xa0, 0xa0, 0xa0, 0xff) : new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddRowMeta(go.transform, host, self, lost);
	}

	private static void AddRowMeta(Transform parent, bool host, bool self, bool lost)
	{
		if (lost)
		{
			var text = RefText(parent, MpStrings.Get("mp_no_link"), 11f, new Color32(0xbd, 0x7b, 0x00, 0xff), bold: true);
			text.alignment = TextAnchor.MiddleRight;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			return;
		}
		if (host)
		{
			string label = MpStrings.Get("mp_hud_host").ToUpperInvariant();
			if (self)
			{
				label += " · " + MpStrings.Get("mp_hud_you").ToUpperInvariant();
			}
			var text = RefText(parent, label, 11f, new Color32(0x6f, 0x9d, 0x22, 0xff), bold: true);
			text.alignment = TextAnchor.MiddleRight;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			return;
		}
		if (self)
		{
			var text = RefText(parent, MpStrings.Get("mp_hud_you").ToUpperInvariant(), 11f,
				new Color32(0x99, 0x99, 0x99, 0xff), bold: true);
			text.alignment = TextAnchor.MiddleRight;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
	}

	private void AddAvatar(Transform parent, PlayerRegistry.Entry player, bool lost)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudAvatar");
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(28f);
		layout.preferredHeight = RefPx(28f);
		layout.minWidth = layout.preferredWidth;
		layout.minHeight = layout.preferredHeight;
		Sprite sprite = MpSteamAvatars.Get(player, out bool retryPending);
		if (retryPending)
		{
			_avatarRetryNeeded = true;
		}
		if (sprite != null)
		{
			var image = go.AddComponent<Image>();
			image.sprite = sprite;
			image.preserveAspect = true;
			image.raycastTarget = false;
			image.color = lost ? new Color(1f, 1f, 1f, 0.5f) : Color.white;
			return;
		}
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		Color color = MpUi.ColorOf(player.ColorHex, player.Name);
		if (lost)
		{
			color.a = 0.5f;
		}
		panel.color = color;
		string name = string.IsNullOrEmpty(player.Name) ? "?" : player.Name;
		var initial = RefText(go.transform, name.Substring(0, 1).ToUpperInvariant(), 11f, Color.white, bold: true);
		initial.alignment = TextAnchor.MiddleCenter;
		initial.horizontalOverflow = HorizontalWrapMode.Overflow;
		var rect = (RectTransform)initial.transform;
		rect.anchorMin = Vector2.zero;
		rect.anchorMax = Vector2.one;
		rect.offsetMin = Vector2.zero;
		rect.offsetMax = Vector2.zero;
	}

	private void BuildFooter(string code)
	{
		var footer = LayoutHelper.AddUIChild(_stack, "SessionHudFooter");
		var background = footer.AddComponent<Panel>();
		background.CornersType = PanelCornerType.Round3;
		background.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		LayoutHelper.MakeLayoutGroup(footer.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var footerLayout = footer.AddComponent<LayoutElement>();
		footerLayout.preferredHeight = RefPx(40f);
		footerLayout.minHeight = footerLayout.preferredHeight;
		footerLayout.flexibleWidth = 1f;
		AddFooterButton(footer.transform, MpStrings.Get("mp_lobby_copy_code_short"),
			code.Length > 0 ? (Action<ButtonEx>)(button => CopyCode(code, button)) : null);
		AddFooterSeparator(footer.transform);
		AddFooterButton(footer.transform, MpStrings.Get("mp_hud_settings"), _ => OpenSettings());
	}

	private static void AddFooterButton(Transform parent, string label, Action<ButtonEx> onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudFooterButton");
		var hitPanel = go.AddComponent<Panel>();
		hitPanel.color = new Color(1f, 1f, 1f, 0f);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(40f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		var text = RefText(go.transform, label, 13f, new Color32(0x55, 0x55, 0x55, 0xff));
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		if (onClick != null)
		{
			var button = go.AddComponent<ButtonEx>();
			button.targetGraphic = hitPanel;
			button.onClick.AddListener(() => onClick(button));
		}
	}

	private static void AddFooterSeparator(Transform parent)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudFooterSeparator");
		var image = go.AddComponent<Image>();
		image.color = new Color32(0xe3, 0xe3, 0xe3, 0xff);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(1f);
		layout.minWidth = layout.preferredWidth;
		layout.preferredHeight = RefPx(40f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 0f;
	}

	private static void CopyCode(string code, ButtonEx button)
	{
		PlayersWindow.CopyToClipboard(code);
		MpCopyFeedback.MarkCopied(button);
	}

	private void OpenSettings()
	{
		_expanded = false;
		MapOverlayController.InvalidateMiniWindowCheck();
		MpSettingsWindow.Open();
		Rebuild();
	}

	private static Transform CreateSegment(Transform parent, string name, int leftPadding, int rightPadding, float spacing)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(leftPadding), (int)RefPx(rightPadding), 0, 0), spacing, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		return go.transform;
	}

	private static List<PlayerRegistry.Entry> OtherPlayers(bool isHost)
	{
		var result = new List<PlayerRegistry.Entry>();
		var players = PlayerRegistry.Players;
		int myPlayerId = MultiplayerState.MyPlayerId;
		for (int i = 0; i < players.Count; i++)
		{
			var player = players[i];
			if (player.PlayerId == myPlayerId)
			{
				continue;
			}
			if (isHost && player.IsHost)
			{
				continue;
			}
			result.Add(player);
		}
		return result;
	}

	private static Panel AddSquare(Transform parent, float size, Color color, PanelCornerType corners)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudSquare");
		var panel = go.AddComponent<Panel>();
		panel.color = color;
		panel.CornersType = corners;
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(size);
		layout.preferredHeight = RefPx(size);
		layout.minWidth = layout.preferredWidth;
		layout.minHeight = layout.preferredHeight;
		return panel;
	}

	private static void AddSpacer(Transform parent, float width)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudSpacer");
		go.AddComponent<LayoutElement>().preferredWidth = RefPx(width);
	}

	private static void AddVerticalBorder(Transform parent)
	{
		var go = LayoutHelper.AddUIChild(parent, "SessionHudBorder");
		var image = go.AddComponent<Image>();
		image.color = new Color(0f, 0f, 0f, 0.14f);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(1f);
		layout.minWidth = layout.preferredWidth;
		layout.preferredHeight = RefPx(18f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 0f;
	}

	private static string BuildSignature()
	{
		var net = ModEntry.Net;
		if (net == null)
		{
			return "";
		}
		string signature = (net.IsHost ? "H" : "C") + (net.IsConnected ? "1" : "0") + "|"
			+ (SteamLobby.JoinCode ?? "") + "|" + PingSync.RttMs + "|";
		var players = PlayerRegistry.Players;
		for (int i = 0; i < players.Count; i++)
		{
			var player = players[i];
			signature += player.PlayerId + ":" + player.Name + ":" + player.ColorHex + ":" + player.State + ";";
		}
		return signature;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		TickChatBadge();
		if (_expanded && Input.GetMouseButtonDown(0) && !PointerInside(_pill) && !PointerInside(_stack))
		{
			_expanded = false;
			MapOverlayController.InvalidateMiniWindowCheck();
			Rebuild();
		}
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 1f;
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				Remove();
				return;
			}
			string signature = BuildSignature();
			if (signature != _signature || (_expanded && _avatarRetryNeeded))
			{
				_signature = signature;
				Rebuild();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SessionHud.OnUpdate failed: {ex.Message}");
		}
	}

	private static bool PointerInside(Transform root)
	{
		if (root == null || !root.gameObject.activeInHierarchy)
		{
			return false;
		}
		var canvas = root.GetComponentInParent<Canvas>();
		var camera = canvas != null && canvas.rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay
			? canvas.rootCanvas.worldCamera
			: null;
		return RectTransformUtility.RectangleContainsScreenPoint((RectTransform)root, Input.mousePosition, camera);
	}

	private void OnDestroy()
	{
		ChatLog.LineAddedForOthers -= OnChatLineForOthers;
		if (_current == this)
		{
			_current = null;
		}
	}
}

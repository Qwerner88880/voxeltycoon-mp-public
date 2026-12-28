using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Комната хоста: код для друга, выбранное сохранение и участники.
internal sealed class HostRoomWindow : RichWindow
{
	private enum RoomButton
	{
		Green,
		Red,
		Dark,
		Soft,
	}

	private bool _initialized;

	private Transform _body;

	private string _signature = "";

	private float _nextRefresh;

	private bool _avatarRetryNeeded;

	internal static void Open()
	{
		var window = MpUi.Open<HostRoomWindow>(0);
		if (window == null)
		{
			return;
		}
		if (!window._initialized)
		{
			window.Initialize();
		}
		window.Show();
		window.Refresh(force: true);
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this, closeOnClick: false);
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
		Title = MpStrings.Get("mp_room_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(400f));
		Height = Constraint.FitContent(null);
		_body = MpUi.MakePanelBody(ContentContainer.transform, "RoomBody");
		var panel = _body.parent.GetComponent<Panel>();
		if (panel != null)
		{
			panel.color = PlayersWindow.PartyBackground;
		}
		Refresh(force: true);
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (SessionController.Role != SessionRole.Host)
		{
			Close();
			return;
		}
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 1f;
		Refresh(force: false);
	}

	private void Refresh(bool force)
	{
		if (_body == null)
		{
			return;
		}
		var players = PlayerRegistry.Players;
		string signature = (SteamLobby.JoinCode ?? "") + "|" + (MpWorldSave.CurrentSlotFilename ?? "");
		for (int i = 0; i < players.Count; i++)
		{
			signature += "|" + players[i].PlayerId + ":" + players[i].Name;
		}
		if (!force && signature == _signature && !_avatarRetryNeeded)
		{
			return;
		}
		_avatarRetryNeeded = false;
		_signature = signature;
		for (int i = _body.childCount - 1; i >= 0; i--)
		{
			Destroy(_body.GetChild(i).gameObject);
		}
		LayoutHelper.MakeLayoutGroup(_body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddLabel("mp_room_code_label");
		BuildCodeRow();
		AddNote();
		AddLanWarning();
		AddLabel("mp_room_save_label");
		BuildSaveRow();
		AddWorldVersionWarning();
		AddLabel("mp_room_versions");
		BuildVersionsRow();
		AddLabel("mp_room_players");
		BuildPlayers(players);
		BuildFooter();
	}

	private void BuildCodeRow()
	{
		var row = LayoutHelper.AddUIChild(_body, "RoomCodeRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var box = LayoutHelper.AddUIChild(row.transform, "RoomCodeBox");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PlayersWindow.PartyWhite;
		var boxLayout = box.AddComponent<LayoutElement>();
		boxLayout.preferredHeight = RefPx(48f);
		boxLayout.minHeight = boxLayout.preferredHeight;
		boxLayout.flexibleWidth = 0f;
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(14f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		string code = SteamLobby.JoinCode ?? "";
		string pretty = code.Length == 0 ? "…" : string.Join(" ", System.Linq.Enumerable.Select(code.ToCharArray(), c => c.ToString()));
		var codeText = RefText(box.transform, pretty, 30f, new Color32(0x2b, 0x2b, 0x2b, 0xff), bold: true);
		codeText.alignment = TextAnchor.MiddleLeft;
		codeText.horizontalOverflow = HorizontalWrapMode.Overflow;
		codeText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 0f;
		ButtonEx copy = null;
		copy = AddButton(row.transform, MpStrings.Get("mp_room_copy"), RoomButton.Dark, () =>
		{
			PlayersWindow.CopyToClipboard(code);
			MpCopyFeedback.MarkCopied(copy);
		});
		copy.GetComponent<LayoutElement>().preferredHeight = boxLayout.preferredHeight;
		copy.GetComponent<LayoutElement>().minHeight = boxLayout.preferredHeight;
		copy.GetComponent<LayoutElement>().flexibleWidth = 0f;
		copy.GetComponent<LayoutElement>().preferredWidth = RefPx(120f);
		copy.GetComponent<LayoutElement>().minWidth = RefPx(120f);
		var spacer = LayoutHelper.AddUIChild(row.transform, "RoomCodeSpacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddNote()
	{
		var text = RefText(_body, MpStrings.Get("mp_room_code_note", MpSettings.DisplayName), 13f,
			new Color32(0x55, 0x55, 0x55, 0xff));
		text.alignment = TextAnchor.UpperLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
		text.lineSpacing = 1.15f;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddLanWarning()
	{
		AddWarning(MpStrings.Get("mp_room_lan_warning"));
	}

	private void AddWorldVersionWarning()
	{
		string current = ModCompatibility.GameVersion();
		if (WorldVersion.FromOtherGame(current))
		{
			AddWarning(MpStrings.Get("mp_world_version_line", WorldVersion.OriginGame, current));
		}
	}

	private void BuildVersionsRow()
	{
		var row = AddWhiteRow("RoomVersionsRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(7f), (int)RefPx(7f)), 0f,
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var own = SideVersions.Own;
		var text = RefText(row.transform, own.Text(own), 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddWarning(string warning)
	{
		var text = RefText(_body, warning, 12f,
			new Color32(0xa8, 0x37, 0x2a, 0xff), bold: true);
		text.alignment = TextAnchor.UpperLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
		text.lineSpacing = 1.15f;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void BuildSaveRow()
	{
		var row = AddWhiteRow("RoomSaveRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(7f), (int)RefPx(7f)), RefPx(8f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		string slot = MpWorldSave.CurrentSlotFilename ?? "";
		string saveName = slot.Length == 0 ? "—" : Path.GetFileName(slot);
		var name = RefText(row.transform, saveName, 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var tag = RefText(row.transform, MpStrings.Get("mp_room_freshest"), 12f, new Color32(0x88, 0x88, 0x88, 0xff));
		tag.alignment = TextAnchor.MiddleRight;
		tag.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void BuildPlayers(List<PlayerRegistry.Entry> players)
	{
		for (int i = 0; i < players.Count; i++)
		{
			var player = players[i];
			var row = AddWhiteRow("RoomPlayerRow");
			LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(8f), (int)RefPx(8f)), RefPx(10f),
				TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			AddAvatar(row.transform, player);
			var name = RefText(row.transform, player.Name, 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
			name.alignment = TextAnchor.MiddleLeft;
			name.horizontalOverflow = HorizontalWrapMode.Overflow;
			name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			var role = RefText(row.transform, MpStrings.Get(player.IsHost ? "mp_room_host" : "mp_confirm_role_guest"),
				12f, new Color32(0x88, 0x88, 0x88, 0xff));
			role.alignment = TextAnchor.MiddleRight;
			role.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		if (players.Count <= 1)
		{
			var row = AddWhiteRow("RoomWaitingRow");
			LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(9f), (int)RefPx(9f)), 0f,
				TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			RefText(row.transform, MpStrings.Get("mp_room_waiting"), 13f, new Color32(0x88, 0x88, 0x88, 0xff));
		}
	}

	private void BuildFooter()
	{
		var row = LayoutHelper.AddUIChild(_body, "RoomFooter");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(6f), 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var close = AddButton(row.transform, MpStrings.Get("mp_room_close"), RoomButton.Red, () =>
		{
			Close();
			ModEntry.EndHosting();
		});
		close.GetComponent<LayoutElement>().flexibleWidth = 1f;
		Tooltip.For(close.transform, MpStrings.Get("mp_room_close_hint"), null);
		var enter = AddButton(row.transform, MpStrings.Get("mp_room_enter"), RoomButton.Green, Close);
		enter.GetComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddLabel(string key)
	{
		var text = RefText(_body, MpStrings.Get(key), 12f, new Color32(0x55, 0x55, 0x55, 0xff), bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static Transform AddWhiteRow(Transform parent, string name)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		go.AddComponent<Panel>();
		go.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return go.transform;
	}

	private Transform AddWhiteRow(string name)
	{
		return AddWhiteRow(_body, name);
	}

	private void AddAvatar(Transform parent, PlayerRegistry.Entry player)
	{
		var go = LayoutHelper.AddUIChild(parent, "RoomAvatar");
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(22f);
		layout.preferredHeight = RefPx(22f);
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
			return;
		}
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = player.IsHost ? new Color32(0x3a, 0x3a, 0x3a, 0xff) : new Color32(0x5b, 0x6b, 0x7c, 0xff);
		string letter = string.IsNullOrEmpty(player.Name) ? "?" : player.Name.Substring(0, 1).ToUpperInvariant();
		var text = RefText(go.transform, letter, 11f, Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var rect = (RectTransform)text.transform;
		rect.anchorMin = Vector2.zero;
		rect.anchorMax = Vector2.one;
		rect.offsetMin = Vector2.zero;
		rect.offsetMax = Vector2.zero;
	}

	private static ButtonEx AddButton(Transform parent, string label, RoomButton style, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "RoomButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		Color bg = style == RoomButton.Green ? new Color32(0x5f, 0x92, 0x24, 0xff)
			: style == RoomButton.Red ? new Color32(0xa8, 0x37, 0x2a, 0xff)
			: style == RoomButton.Dark ? new Color32(0x2b, 0x2b, 0x2b, 0xff)
			: new Color32(0xe3, 0xe3, 0xe3, 0xff);
		panel.color = bg;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(40f);
		layout.minHeight = layout.preferredHeight;
		Color textColor = style == RoomButton.Green ? new Color32(0x26, 0x33, 0x00, 0xff)
			: style == RoomButton.Soft ? new Color32(0x30, 0x30, 0x30, 0xff) : Color.white;
		var text = RefText(go.transform, label, 14f, textColor, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}
}

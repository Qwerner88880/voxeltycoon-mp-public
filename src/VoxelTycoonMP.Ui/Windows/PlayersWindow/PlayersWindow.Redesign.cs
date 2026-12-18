using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Общие элементы нового оформления окна «Игроки»: серая подложка, белые строки,
// серая плашка кода с белым ключом и Steam-аватары; если картинки нет, показываем букву.
public partial class PlayersWindow
{
	internal enum PartyButtonKind
	{
		Small,
		Primary,
		Secondary,
		SmallDanger,
		WideSecondary,
		HeroPrimary,
		ChoiceOn,
		ChoiceOff,
		Soft,
		LinkDanger,
		DangerOutline,
	}

	private bool _avatarRetryNeeded;

	internal static Color PartyText => new Color32(0x30, 0x30, 0x30, 0xff);

	internal static Color PartyMuted => new Color32(0x8f, 0x8f, 0x8f, 0xff);

	internal static Color PartyWhite => Color.white;

	internal static Color PartyBorder => new Color32(0xcf, 0xcf, 0xcf, 0xff);

	internal static Color PartyGreen => UIColors.Colors.SolidGreen;

	internal static ButtonEx AddPartyButton(Transform parent, string name, string label, PartyButtonKind kind, Action onClick)
	{
		Color background;
		Color foreground;
		float height;
		int fontSize;
		bool bold;
		bool wide = false;
		switch (kind)
		{
			case PartyButtonKind.Primary:
				background = PartyGreen;
				foreground = PartyWhite;
				height = 31f;
				fontSize = 11;
				bold = true;
				break;
			case PartyButtonKind.Secondary:
				background = PartyWhite;
				foreground = PartyText;
				height = 30f;
				fontSize = 11;
				bold = false;
				break;
			case PartyButtonKind.SmallDanger:
				background = PartyWhite;
				foreground = new Color32(0xc8, 0x23, 0x23, 0xff);
				height = 25f;
				fontSize = 10;
				bold = false;
				break;
			case PartyButtonKind.WideSecondary:
				background = PartyWhite;
				foreground = PartyText;
				height = 32f;
				fontSize = 11;
				bold = false;
				wide = true;
				break;
			case PartyButtonKind.HeroPrimary:
				background = PartyGreen;
				foreground = PartyText;
				height = 40f;
				fontSize = 12;
				bold = true;
				break;
			case PartyButtonKind.ChoiceOn:
				background = new Color32(0x30, 0x30, 0x30, 0xff);
				foreground = PartyWhite;
				height = 26f;
				fontSize = 10;
				bold = true;
				break;
			case PartyButtonKind.ChoiceOff:
				background = new Color32(0xf2, 0xf2, 0xf2, 0xff);
				foreground = new Color32(0x55, 0x55, 0x55, 0xff);
				height = 26f;
				fontSize = 10;
				bold = false;
				break;
			case PartyButtonKind.Soft:
				background = new Color32(0xf2, 0xf2, 0xf2, 0xff);
				foreground = PartyText;
				height = 30f;
				fontSize = 11;
				bold = false;
				break;
			case PartyButtonKind.LinkDanger:
				background = new Color(0f, 0f, 0f, 0f);
				foreground = new Color32(0xc8, 0x23, 0x23, 0xff);
				height = 30f;
				fontSize = 11;
				bold = false;
				break;
			case PartyButtonKind.DangerOutline:
				background = PartyWhite;
				foreground = new Color32(0xc8, 0x23, 0x23, 0xff);
				height = 34f;
				fontSize = 11;
				bold = false;
				break;
			default:
				background = new Color32(0xf2, 0xf2, 0xf2, 0xff);
				foreground = PartyText;
				height = 25f;
				fontSize = 10;
				bold = false;
				break;
		}
		var go = LayoutHelper.AddUIChild(parent, name);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = kind == PartyButtonKind.HeroPrimary || kind == PartyButtonKind.Soft
			|| kind == PartyButtonKind.LinkDanger || kind == PartyButtonKind.DangerOutline
			? PanelCornerType.Round5
			: PanelCornerType.Round3;
		panel.color = background;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(height);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = wide ? 1f : 0f;
		var text = MpUi.MakeText(go.transform, label, fontSize, foreground, bold);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.verticalOverflow = VerticalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>();
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			try
			{
				onClick?.Invoke();
			}
			catch (Exception ex)
			{
				MpLog.Error($"PlayersWindow button {name} failed: {ex.Message}");
			}
		});
		return button;
	}

	private static float PartyRowHeight => MpUi.Scaled(34f);

	private static void AddSessionCaption(Transform root, string text)
	{
		var label = MpUi.MakeText(root, text, 11, MpUi.WarnColor);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private void AddInvitePlate(Transform root)
	{
		string roomCode = SteamLobby.JoinCode;
		if (!SteamLobby.IsHostLobbyActive || string.IsNullOrEmpty(roomCode))
		{
			return;
		}
		var outer = LayoutHelper.AddUIChild(root, "InvitePlate");
		var outerPanel = outer.AddComponent<Panel>();
		outerPanel.CornersType = PanelCornerType.Round3;
		outerPanel.color = PartyBorder;
		LayoutHelper.MakeLayoutGroup(outer.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(1, 1, 1, 1), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsWidth | LayoutHelper.ChildSizing.ChildControlsHeight
			| LayoutHelper.ChildSizing.ChildForceWidthExpand | LayoutHelper.ChildSizing.ChildForceHeightExpand);
		var outerLayout = outer.AddComponent<LayoutElement>();
		outerLayout.preferredHeight = MpUi.Scaled(44f);
		outerLayout.minHeight = outerLayout.preferredHeight;

		var inner = LayoutHelper.AddUIChild(outer.transform, "Inner");
		var innerPanel = inner.AddComponent<Panel>();
		innerPanel.CornersType = PanelCornerType.Round3;
		innerPanel.color = new Color32(0xe5, 0xe5, 0xe5, 0xff);
		LayoutHelper.MakeLayoutGroup(inner.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(6f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var innerLayout = inner.AddComponent<LayoutElement>();
		innerLayout.flexibleWidth = 1f;
		innerLayout.flexibleHeight = 1f;

		AddInviteKeyBox(inner.transform, roomCode);
		var spacer = LayoutHelper.AddUIChild(inner.transform, "Spacer");
		var spacerLayout = spacer.AddComponent<LayoutElement>();
		spacerLayout.flexibleWidth = 1f;

		AddPartyButton(inner.transform, "InviteFriend", "+ " + MpStrings.Get("mp_lobby_invite"), PartyButtonKind.Primary,
			() => SteamLobby.ShowInviteDialog());
	}

	private void AddInviteKeyBox(Transform parent, string roomCode)
	{
		var keyBox = LayoutHelper.AddUIChild(parent, "KeyBox");
		var keyPanel = keyBox.AddComponent<Panel>();
		keyPanel.CornersType = PanelCornerType.Round3;
		keyPanel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(keyBox.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(5f), (int)MpUi.Scaled(4f), (int)MpUi.Scaled(4f)),
			MpUi.Scaled(9f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var keyLayout = keyBox.AddComponent<LayoutElement>();
		keyLayout.preferredHeight = MpUi.Scaled(32f);
		keyLayout.minHeight = keyLayout.preferredHeight;

		var codeCol = LayoutHelper.AddUIChild(keyBox.transform, "CodeCol");
		LayoutHelper.MakeLayoutGroup(codeCol.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		string codeCaption = MpStrings.Get("mp_lobby_host_code", "").Trim();
		var caption = MpUi.MakeText(codeCol.transform, codeCaption, 8, PartyMuted, bold: true);
		caption.alignment = TextAnchor.MiddleLeft;
		caption.horizontalOverflow = HorizontalWrapMode.Overflow;
		caption.gameObject.AddComponent<LayoutElement>().preferredHeight = MpUi.Scaled(11f);
		var codeLabel = MpUi.MakeText(codeCol.transform, roomCode, 17, PartyText, bold: true);
		codeLabel.alignment = TextAnchor.MiddleLeft;
		codeLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
		codeLabel.gameObject.AddComponent<LayoutElement>().preferredHeight = MpUi.Scaled(20f);
		codeLabel.gameObject.AddComponent<Shadow>().effectColor = new Color(0f, 0f, 0f, 0.12f);

		ButtonEx copyCode = null;
		copyCode = AddPartyButton(keyBox.transform, "CopyCode", MpStrings.Get("mp_lobby_copy_code_short"), PartyButtonKind.Small, () =>
			{
				CopyToClipboard(roomCode);
				MpCopyFeedback.MarkCopied(copyCode);
			});
	}

	private void AddPlayersHeader(Transform root, int count)
	{
		var net = ModEntry.Net;
		var header = LayoutHelper.AddUIChild(root, "PlayersHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(2, 2, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.preferredHeight = MpUi.Scaled(18f);
		headerLayout.minHeight = headerLayout.preferredHeight;
		string leftText = $"{MpStrings.Get("mp_ui_participants")} - {count}";
		var left = MpUi.MakeText(header.transform, leftText, 10, PartyMuted, bold: true);
		left.alignment = TextAnchor.MiddleLeft;
		left.horizontalOverflow = HorizontalWrapMode.Overflow;
		left.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string mode = MpStrings.Get(CompanyRegistry.IsSeparate ? "mp_mode_separate_short" : "mp_mode_coop_short");
		string rightText = net != null && net.IsHost ? $"{mode} · {MpStrings.Get("mp_you")} {MpStrings.Get("mp_host_label")}" : mode;
		var right = MpUi.MakeText(header.transform, rightText, 10, PartyMuted);
		right.alignment = TextAnchor.MiddleRight;
		right.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddPlayersStatusLine(Transform root)
	{
		string savedAt = MpMeta.SavedAtLocalShort();
		string savedText = string.IsNullOrEmpty(savedAt)
			? MpStrings.Get("mp_party_not_saved")
			: MpStrings.Get("mp_last_save", savedAt);
		var line = LayoutHelper.AddUIChild(root, "PlayersStatusLine");
		LayoutHelper.MakeLayoutGroup(line.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(2, 2, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		line.AddComponent<LayoutElement>().preferredHeight = MpUi.Scaled(16f);
		var dotGo = LayoutHelper.AddUIChild(line.transform, "SavedDot");
		var dot = dotGo.AddComponent<Panel>();
		dot.CornersType = PanelCornerType.Round3;
		dot.color = PartyGreen;
		var dotLayout = dotGo.AddComponent<LayoutElement>();
		dotLayout.preferredWidth = MpUi.Scaled(6f);
		dotLayout.preferredHeight = MpUi.Scaled(6f);
		var text = MpUi.MakeText(line.transform, savedText, 10, PartyMuted);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var auto = MpUi.MakeText(line.transform, MpStrings.Get("mp_autosave_label"), 10, PartyMuted);
		auto.alignment = TextAnchor.MiddleRight;
		auto.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddPlayerAvatar(Transform row, PlayerRegistry.Entry player, Color playerColor)
	{
		string playerName = string.IsNullOrEmpty(player.Name) ? PlayerRegistry.NameOf(player.PlayerId) : player.Name;
		Sprite sprite = MpSteamAvatars.Get(player, out bool retryPending);
		if (retryPending)
		{
			_avatarRetryNeeded = true;
		}
		var avatarGo = LayoutHelper.AddUIChild(row, "Avatar");
		var avatarLayout = avatarGo.AddComponent<LayoutElement>();
		avatarLayout.preferredWidth = MpUi.Scaled(24f);
		avatarLayout.preferredHeight = MpUi.Scaled(24f);
		avatarLayout.minWidth = avatarLayout.preferredWidth;
		avatarLayout.minHeight = avatarLayout.preferredHeight;
		if (sprite != null)
		{
			var image = avatarGo.AddComponent<Image>();
			image.sprite = sprite;
			image.preserveAspect = true;
			image.raycastTarget = false;
			return;
		}
		var fallback = avatarGo.AddComponent<Panel>();
		fallback.CornersType = PanelCornerType.Round10;
		fallback.color = playerColor;
		var letter = MpUi.MakeText(avatarGo.transform, string.IsNullOrEmpty(playerName) ? "?" : playerName.Substring(0, 1).ToUpperInvariant(),
			13, MpPalette.ReadableOnLight(playerColor), bold: true);
		letter.alignment = TextAnchor.MiddleCenter;
		letter.horizontalOverflow = HorizontalWrapMode.Overflow;
		var letterRect = (RectTransform)letter.transform;
		letterRect.anchorMin = Vector2.zero;
		letterRect.anchorMax = Vector2.one;
		letterRect.offsetMin = Vector2.zero;
		letterRect.offsetMax = Vector2.zero;
	}
}

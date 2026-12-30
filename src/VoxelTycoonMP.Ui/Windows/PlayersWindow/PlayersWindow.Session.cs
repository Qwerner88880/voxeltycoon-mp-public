using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вкладка «Сохранение»: белые карточки на сером фоне, как в референсе:
// статус и прогресс автосейва, сегменты интервала, тумблеры, допуск и выход.
public partial class PlayersWindow
{
	private string _sessionSignature;

	private bool _sessionAvatarRetryNeeded;

	private void RebuildSession()
	{
		var root = _sessionRoot;
		if (root == null)
		{
			return;
		}
		string sessionSig = BuildSessionSignature();
		if (sessionSig == _sessionSignature && root.childCount > 0 && !_sessionAvatarRetryNeeded)
		{
			return;
		}
		_sessionSignature = null;
		_sessionAvatarRetryNeeded = false;
		MpLog.Dbg("UI rebuild PlayersWindow/Сохранение");
		for (int childIndex = root.childCount - 1; childIndex >= 0; childIndex--)
		{
			Destroy(root.GetChild(childIndex).gameObject);
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			AddSoloNotice(root);
			_sessionSignature = _sessionAvatarRetryNeeded ? null : sessionSig;
			return;
		}
		if (!net.IsHost && !net.IsConnected)
		{
			AddSessionCaption(root, MpStrings.Get("mp_link_lost"));
		}
		else if (!net.IsHost && WorldSyncStats.Current.Diverged)
		{
			AddSessionCaption(root, MpStrings.Get("mp_ws_status", WorldSyncStats.StatusText()));
		}
		AddSessionGap(root);
		AddSaveStatusCard(root);
		if (net.IsHost)
		{
			AddSessionGap(root);
			AddAutosaveCard(root);
			AddSessionGap(root);
			AddSaveOptionsCard(root);
			AddSessionGap(root);
			AddAccessCard(root);
		}
		else
		{
			AddSessionGap(root);
			AddGuestSaveControls(root);
		}
		if (ModEntry.PausedForDisconnect)
		{
			AddSessionGap(root);
			AddPartyButton(root, "ContinueWithoutDisconnected", MpStrings.Get("mp_dc_continue"), PartyButtonKind.WideSecondary, () =>
			{
				ModEntry.ContinueWithoutDisconnectedPlayer();
				RebuildSession();
			});
		}
		AddSessionGap(root);
		AddSessionFooter(root);
		_sessionSignature = _sessionAvatarRetryNeeded ? null : sessionSig;
	}

	private static void AddSessionGap(Transform root)
	{
		var gap = LayoutHelper.AddUIChild(root, "SessionGap");
		gap.AddComponent<LayoutElement>().preferredHeight = MpUi.Scaled(7f);
	}

	private void AddSaveStatusCard(Transform root)
	{
		var card = LayoutHelper.AddUIChild(root, "SaveStatusCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(13f), (int)MpUi.Scaled(11f)),
			MpUi.Scaled(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		var top = LayoutHelper.AddUIChild(card.transform, "SaveStatusTop");
		LayoutHelper.MakeLayoutGroup(top.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		string lastTime = MpMeta.SavedAtLocalShort();
		bool saved = !string.IsNullOrEmpty(lastTime);
		var time = MpUi.MakeText(top.transform, saved ? lastTime : "--:--", 26, PartyText, bold: true);
		time.alignment = TextAnchor.MiddleLeft;
		time.horizontalOverflow = HorizontalWrapMode.Overflow;
		time.gameObject.AddComponent<LayoutElement>().preferredHeight = MpUi.Scaled(32f);
		var caption = MpUi.MakeText(top.transform, saved ? MpStrings.Get("mp_ui_last_save") : MpStrings.Get("mp_party_not_saved"), 11, PartyMuted);
		caption.alignment = TextAnchor.MiddleLeft;
		caption.horizontalOverflow = HorizontalWrapMode.Overflow;
		var spacer = LayoutHelper.AddUIChild(top.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var net = ModEntry.Net;
		if (net != null && net.IsHost)
		{
			var hostNote = MpUi.MakeText(top.transform, MpStrings.Get("mp_ui_save_host_note"), 11, PartyMuted);
			hostNote.alignment = TextAnchor.MiddleRight;
			hostNote.horizontalOverflow = HorizontalWrapMode.Overflow;
			AddPartyButton(top.transform, "SaveNow", MpStrings.Get("mp_save_now"), PartyButtonKind.HeroPrimary,
				() => SaveRequests.HostSaveNow());
		}

		int interval = MpMeta.Current.AutosaveMinutes;
		if (net != null && net.IsHost && interval > 0)
		{
			float total = interval * 60f;
			float elapsed = ModEntry.AutosaveCycleElapsedSeconds;
			float progress = Mathf.Clamp01(elapsed / total);
			float remaining = Mathf.Max(0f, total - elapsed);
			var track = LayoutHelper.AddUIChild(card.transform, "AutosaveTrack");
			var trackPanel = track.AddComponent<Panel>();
			trackPanel.CornersType = PanelCornerType.Round10;
			trackPanel.color = new Color32(0xe5, 0xe5, 0xe5, 0xff);
			var trackLayout = track.AddComponent<LayoutElement>();
			trackLayout.preferredHeight = MpUi.Scaled(5f);
			trackLayout.minHeight = trackLayout.preferredHeight;
			var fill = LayoutHelper.AddUIChild(track.transform, "AutosaveFill");
			var fillPanel = fill.AddComponent<Panel>();
			fillPanel.CornersType = PanelCornerType.Round10;
			fillPanel.color = PartyGreen;
			var fillRect = (RectTransform)fill.transform;
			fillRect.anchorMin = new Vector2(0f, 0f);
			fillRect.anchorMax = new Vector2(progress, 1f);
			fillRect.offsetMin = Vector2.zero;
			fillRect.offsetMax = Vector2.zero;
			int minutesLeft = (int)Math.Ceiling(remaining / 60.0);
			string nextTime = DateTime.Now.AddSeconds(remaining).ToString("HH:mm", CultureInfo.InvariantCulture);
			var sub = AddStatusSubRow(card.transform, MpStrings.Get("mp_ui_next_autosave", minutesLeft), nextTime);
			var view = track.AddComponent<MpAutosaveView>();
			view.Bind(fillRect, sub[0], interval);
		}
		else if (net != null && net.IsHost)
		{
			AddStatusSubRow(card.transform, MpStrings.Get("mp_ui_autosave_off"), "");
		}
		else
		{
			string auto = interval > 0 ? MpStrings.Get("mp_min", interval) : MpStrings.Get("mp_off_short");
			AddStatusSubRow(card.transform, $"{MpStrings.Get("mp_autosave_label")}: {auto}", "");
		}
	}

	private static Text[] AddStatusSubRow(Transform card, string leftText, string rightText)
	{
		var row = LayoutHelper.AddUIChild(card, "SaveStatusSub");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var left = MpUi.MakeText(row.transform, leftText, 10, PartyMuted);
		left.alignment = TextAnchor.MiddleLeft;
		left.horizontalOverflow = HorizontalWrapMode.Overflow;
		left.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		Text right = null;
		if (!string.IsNullOrEmpty(rightText))
		{
			right = MpUi.MakeText(row.transform, rightText, 10, PartyMuted);
			right.alignment = TextAnchor.MiddleRight;
			right.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		return new[] { left, right };
	}

	private void AddAutosaveCard(Transform root)
	{
		int[] options = { 0, 5, 10, 20, 30 };
		int selected = MpMeta.Current.AutosaveMinutes;
		var card = LayoutHelper.AddUIChild(root, "AutosaveCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = card.AddComponent<LayoutElement>();
		layout.minHeight = MpUi.Scaled(46f);
		layout.preferredHeight = layout.minHeight;
		var label = MpUi.MakeText(card.transform, MpStrings.Get("mp_autosave_label"), 13, PartyText);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;

		var track = LayoutHelper.AddUIChild(card.transform, "AutosaveSegments");
		var trackPanel = track.AddComponent<Panel>();
		trackPanel.CornersType = PanelCornerType.Round10;
		trackPanel.color = new Color32(0xf2, 0xf2, 0xf2, 0xff);
		LayoutHelper.MakeLayoutGroup(track.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(3f), (int)MpUi.Scaled(3f), (int)MpUi.Scaled(3f), (int)MpUi.Scaled(3f)),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var trackLayout = track.AddComponent<LayoutElement>();
		trackLayout.preferredHeight = MpUi.Scaled(32f);
		trackLayout.minHeight = trackLayout.preferredHeight;
		for (int i = 0; i < options.Length; i++)
		{
			int value = options[i];
			bool on = value == selected;
			var seg = LayoutHelper.AddUIChild(track.transform, $"Autosave{value}");
			var segPanel = seg.AddComponent<Panel>();
			segPanel.CornersType = PanelCornerType.Round5;
			segPanel.color = on ? PartyWhite : new Color32(0xf2, 0xf2, 0xf2, 0xff);
			LayoutHelper.MakeLayoutGroup(seg.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)MpUi.Scaled(11f), (int)MpUi.Scaled(11f), (int)MpUi.Scaled(4f), (int)MpUi.Scaled(4f)),
				0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
			var segLayout = seg.AddComponent<LayoutElement>();
			segLayout.preferredHeight = MpUi.Scaled(26f);
			segLayout.minHeight = segLayout.preferredHeight;
			var segText = MpUi.MakeText(seg.transform, value == 0 ? MpStrings.Get("mp_off_short") : MpStrings.Get("mp_min", value),
				11, on ? PartyText : new Color32(0x77, 0x77, 0x77, 0xff), on);
			segText.alignment = TextAnchor.MiddleCenter;
			segText.horizontalOverflow = HorizontalWrapMode.Overflow;
			var segButton = seg.AddComponent<ButtonEx>();
			segButton.targetGraphic = segPanel;
			segButton.onClick.AddListener(() =>
			{
				HostAutosave.SetAutosaveMinutes(value);
				RebuildSession();
			});
		}
	}

	private void AddSaveOptionsCard(Transform root)
	{
		var net = ModEntry.Net;
		var card = LayoutHelper.AddUIChild(root, "SaveOptionsCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		bool requests = MpMeta.Current.AcceptSaveRequests;
		AddToggleRow(card.transform, MpStrings.Get("mp_accept_save_requests"), requests, () =>
		{
			SaveRequests.SetAcceptSaveRequests(!requests);
			RebuildSession();
		});
		AddSeparator(card.transform);

		bool canSwitch = net != null && net.IsHost && !ModeMigration.IsRunning && !net.HasAudience();
		bool separate = CompanyRegistry.IsSeparate;
		Transform modeRow = AddToggleRow(card.transform, MpStrings.Get("mp_ui_separate_mode"), separate, canSwitch ? () =>
		{
			MpConfirmDialogs.ShowModeSwitch(!separate, () =>
			{
			string targetName = separate ? "coop" : "separate";
			string migrationError = ModeMigration.Begin(targetName);
			if (migrationError != null)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_mode_switch_failed", MpStrings.Reason(migrationError)));
			}
			else
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_mode_switch_done",
					MpStrings.Get(separate ? "mp_mode_coop_short" : "mp_mode_separate_short")));
			}
			RebuildAll();
			});
		} : null);
		if (modeRow != null)
		{
			string tipKey = canSwitch
				? (separate ? "mp_mode_switch_to_coop_tip" : "mp_mode_switch_to_separate_tip")
				: (ModeMigration.IsRunning ? "mp_mode_switch_in_progress" : "mp_mode_locked");
			Tooltip.For(modeRow, MpStrings.Get(tipKey), null);
		}
	}

	private static void AddSeparator(Transform parent)
	{
		var separator = LayoutHelper.AddUIChild(parent, "Separator");
		var panel = separator.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xed, 0xed, 0xed, 0xff);
		var layout = separator.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(1f);
		layout.minHeight = layout.preferredHeight;
	}

	private static Transform AddToggleRow(Transform parent, string label, bool on, Action onClick)
	{
		var row = LayoutHelper.AddUIChild(parent, "ToggleRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = row.AddComponent<LayoutElement>();
		layout.minHeight = MpUi.Scaled(44f);
		layout.preferredHeight = layout.minHeight;
		var text = MpUi.MakeText(row.transform, label, 13, PartyText);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddToggleSwitch(row.transform, on);
		if (onClick != null)
		{
			var button = row.AddComponent<ButtonEx>();
			button.targetGraphic = panel;
			button.onClick.AddListener(() =>
			{
				try
				{
					onClick();
				}
				catch (Exception ex)
				{
					MpLog.Error($"Save option toggle failed: {ex.Message}");
				}
			});
		}
		return row.transform;
	}

	private static void AddToggleSwitch(Transform parent, bool on)
	{
		var track = LayoutHelper.AddUIChild(parent, "Toggle");
		var trackPanel = track.AddComponent<Panel>();
		trackPanel.CornersType = PanelCornerType.Round10;
		trackPanel.color = on ? PartyGreen : new Color32(0xd0, 0xd0, 0xd0, 0xff);
		var trackLayout = track.AddComponent<LayoutElement>();
		trackLayout.preferredWidth = MpUi.Scaled(34f);
		trackLayout.preferredHeight = MpUi.Scaled(20f);
		trackLayout.minWidth = trackLayout.preferredWidth;
		trackLayout.minHeight = trackLayout.preferredHeight;
		var knob = LayoutHelper.AddUIChild(track.transform, "Knob");
		var knobPanel = knob.AddComponent<Panel>();
		knobPanel.CornersType = PanelCornerType.Round10;
		knobPanel.color = PartyWhite;
		var knobRect = (RectTransform)knob.transform;
		knobRect.anchorMin = new Vector2(0.5f, 0.5f);
		knobRect.anchorMax = new Vector2(0.5f, 0.5f);
		knobRect.sizeDelta = new Vector2(MpUi.Scaled(14f), MpUi.Scaled(14f));
		knobRect.anchoredPosition = new Vector2(on ? MpUi.Scaled(7f) : MpUi.Scaled(-7f), 0f);
	}

	private void AddAccessCard(Transform root)
	{
		var card = LayoutHelper.AddUIChild(root, "AccessCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var entries = SessionWhitelist.Snapshot();
		AddAccessHeader(card.transform, entries.Count);
		AddSeparator(card.transform);
		if (entries.Count == 0)
		{
			var emptyRow = LayoutHelper.AddUIChild(card.transform, "AccessEmpty");
			LayoutHelper.MakeLayoutGroup(emptyRow.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
				0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			var emptyText = MpUi.MakeText(emptyRow.transform, MpStrings.Get("mp_wl_empty"), 11, PartyMuted);
			emptyText.alignment = TextAnchor.MiddleLeft;
			emptyText.horizontalOverflow = HorizontalWrapMode.Wrap;
			AddSeparator(card.transform);
		}
		else
		{
			for (int i = 0; i < entries.Count; i++)
			{
				AddWhitelistEntryRow(card.transform, entries[i], i);
				AddSeparator(card.transform);
			}
		}
		AddAddPlayerRow(card.transform);
	}

	private void AddAccessHeader(Transform parent, int count)
	{
		bool enabled = SessionWhitelist.Enabled;
		var header = LayoutHelper.AddUIChild(parent, "AccessHeader");
		var panel = header.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.minHeight = MpUi.Scaled(44f);
		headerLayout.preferredHeight = headerLayout.minHeight;
		var label = MpUi.MakeText(header.transform, MpStrings.Get("mp_wl_header"), 13, PartyText);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		var badge = LayoutHelper.AddUIChild(header.transform, "AccessCount");
		var badgePanel = badge.AddComponent<Panel>();
		badgePanel.CornersType = PanelCornerType.Round5;
		badgePanel.color = new Color32(0xf2, 0xf2, 0xf2, 0xff);
		LayoutHelper.MakeLayoutGroup(badge.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(6f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f)),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var countText = MpUi.MakeText(badge.transform, count.ToString(), 10, PartyMuted);
		countText.alignment = TextAnchor.MiddleCenter;
		countText.horizontalOverflow = HorizontalWrapMode.Overflow;
		var spacer = LayoutHelper.AddUIChild(header.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddToggleSwitch(header.transform, enabled);
		var button = header.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			if (_dialogOpen)
			{
				return;
			}
			_dialogOpen = true;
			try
			{
				if (!SessionWhitelist.SetEnabled(!enabled, Permissions.MetaSaveFilename))
				{
					ModEntry.ShowNotification(MpStrings.Get("mp_wl_add_failed"));
				}
				RebuildSession();
			}
			finally
			{
				_dialogOpen = false;
			}
		});
	}

	private void AddWhitelistEntryRow(Transform root, MpMeta.WhitelistEntry entry, int index)
	{
		var row = LayoutHelper.AddUIChild(root, "WhitelistRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(7f), (int)MpUi.Scaled(7f)),
			MpUi.Scaled(10f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = row.AddComponent<LayoutElement>();
		layout.minHeight = MpUi.Scaled(48f);
		layout.preferredHeight = layout.minHeight;
		string name = entry.Name ?? "";
		string displayName = string.IsNullOrEmpty(name) ? entry.SteamId.ToString() : name;
		Color avatarColor = ParsePartyColor(entry.SteamId);
		var avatarGo = LayoutHelper.AddUIChild(row.transform, "WhitelistAvatar");
		var avatarLayout = avatarGo.AddComponent<LayoutElement>();
		avatarLayout.preferredWidth = MpUi.Scaled(34f);
		avatarLayout.preferredHeight = MpUi.Scaled(34f);
		Sprite sprite = MpSteamAvatars.Get(entry.SteamId, out bool retryPending);
		if (retryPending)
		{
			_sessionAvatarRetryNeeded = true;
		}
		if (sprite != null)
		{
			var image = avatarGo.AddComponent<Image>();
			image.sprite = sprite;
			image.preserveAspect = true;
			image.raycastTarget = false;
		}
		else
		{
			var avatarPanel = avatarGo.AddComponent<Panel>();
			avatarPanel.CornersType = PanelCornerType.Round5;
			avatarPanel.color = avatarColor;
			var letter = MpUi.MakeText(avatarGo.transform, displayName.Substring(0, 1).ToUpperInvariant(), 15,
				MpPalette.ReadableOnLight(avatarColor), bold: true);
			letter.alignment = TextAnchor.MiddleCenter;
			letter.horizontalOverflow = HorizontalWrapMode.Overflow;
			letter.verticalOverflow = VerticalWrapMode.Overflow;
			var letterRect = (RectTransform)letter.transform;
			letterRect.anchorMin = Vector2.zero;
			letterRect.anchorMax = Vector2.one;
			letterRect.offsetMin = Vector2.zero;
			letterRect.offsetMax = Vector2.zero;
		}

		var textCol = LayoutHelper.AddUIChild(row.transform, "WhitelistText");
		textCol.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(textCol.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var nameLabel = MpUi.MakeText(textCol.transform, MpUi.Ellipsis(displayName, 26), 14, PartyText, bold: true);
		nameLabel.alignment = TextAnchor.MiddleLeft;
		nameLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
		nameLabel.gameObject.AddComponent<LayoutElement>();
		if (!string.IsNullOrEmpty(name))
		{
			var idLabel = MpUi.MakeText(textCol.transform, entry.SteamId.ToString(), 10, PartyMuted);
			idLabel.alignment = TextAnchor.MiddleLeft;
			idLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
			idLabel.gameObject.AddComponent<LayoutElement>();
		}
		ulong steamId = entry.SteamId;
		AddPartyButton(row.transform, $"WhitelistRemove{index}", MpStrings.Get("mp_wl_remove"), PartyButtonKind.Soft,
			() => RemoveWhitelistEntry(steamId, disconnect: false));
		AddPartyButton(row.transform, $"WhitelistRemoveDisconnect{index}", MpStrings.Get("mp_wl_remove_disconnect"),
			PartyButtonKind.LinkDanger, () => RemoveWhitelistEntry(steamId, disconnect: true));
	}

	private static Color ParsePartyColor(ulong steamId)
	{
		// Стабильный цвет буквы-аватара по SteamID: без новых полей состояния.
		Color[] palette =
		{
			new Color32(0x4a, 0x6b, 0x7c, 0xff),
			new Color32(0xb0, 0x46, 0x3c, 0xff),
			new Color32(0x4f, 0x7d, 0x3c, 0xff),
			new Color32(0x8a, 0x6a, 0x2f, 0xff),
			new Color32(0x6a, 0x4d, 0x8a, 0xff),
		};
		return palette[(int)(steamId % (ulong)palette.Length)];
	}

	private void AddAddPlayerRow(Transform parent)
	{
		var row = LayoutHelper.AddUIChild(parent, "AddPlayerRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(15f), (int)MpUi.Scaled(7f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(10f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = MpUi.Scaled(46f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		var plus = LayoutHelper.AddUIChild(row.transform, "AddPlus");
		var plusPanel = plus.AddComponent<Panel>();
		plusPanel.CornersType = PanelCornerType.Round5;
		plusPanel.color = new Color32(0xf2, 0xf2, 0xf2, 0xff);
		var plusLayout = plus.AddComponent<LayoutElement>();
		plusLayout.preferredWidth = MpUi.Scaled(30f);
		plusLayout.preferredHeight = MpUi.Scaled(30f);
		var plusText = MpUi.MakeText(plus.transform, "+", 18, PartyText);
		plusText.alignment = TextAnchor.MiddleCenter;
		plusText.horizontalOverflow = HorizontalWrapMode.Overflow;
		plusText.verticalOverflow = VerticalWrapMode.Overflow;
		var plusRect = (RectTransform)plusText.transform;
		plusRect.anchorMin = Vector2.zero;
		plusRect.anchorMax = Vector2.one;
		plusRect.offsetMin = Vector2.zero;
		plusRect.offsetMax = Vector2.zero;
		var text = MpUi.MakeText(row.transform, MpStrings.Get("mp_ui_add_player"), 12, PartyText);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = row.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(OpenWhitelistAddDialog);
		Tooltip.For(row.transform, MpStrings.Get("mp_wl_add"), null);
	}

	private void OpenWhitelistAddDialog()
	{
		if (_dialogOpen)
		{
			return;
		}
		_dialogOpen = true;
		try
		{
			MpTextPromptWindow.ShowAddPlayer(AddWhitelistEntry, () => _dialogOpen = false);
		}
		catch (Exception ex)
		{
			_dialogOpen = false;
			MpLog.Error($"Whitelist add dialog failed: {ex.Message}");
		}
	}

	private void AddWhitelistEntry(string rawSteamId)
	{
		if (!ulong.TryParse((rawSteamId ?? "").Trim(), out var steamId) || !SessionWhitelist.IsValidSteamId64(steamId))
		{
			ModEntry.ShowNotification(MpStrings.Get("mp_wl_add_bad"));
			return;
		}
		string saveFilename = Permissions.MetaSaveFilename;
		if (!SessionWhitelist.Add(steamId, "", saveFilename, out var error))
		{
			ModEntry.ShowNotification(MpStrings.Get(error == "whitelist_bad_id" ? "mp_wl_add_bad" : "mp_wl_add_failed"));
		}
		RebuildSession();
	}

	private void RemoveWhitelistEntry(ulong steamId, bool disconnect)
	{
		string saveFilename = Permissions.MetaSaveFilename;
		bool ok = disconnect
			? SessionWhitelist.RemoveAndDisconnect(steamId, saveFilename, out string error)
			: SessionWhitelist.Remove(steamId, saveFilename, out error);
		if (!ok)
		{
			ModEntry.ShowNotification(MpStrings.Get("mp_wl_remove_failed"));
		}
		RebuildSession();
	}

	private void AddGuestSaveControls(Transform root)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsConnected)
		{
			return;
		}
		if (!MpMeta.Current.AcceptSaveRequests)
		{
			AddSessionCaption(root, MpStrings.Get("mp_host_disabled_save"));
			return;
		}
		var card = LayoutHelper.AddUIChild(root, "GuestSaveCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(15f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var label = MpUi.MakeText(card.transform, MpStrings.Get("mp_tab_game"), 13, PartyText);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddPartyButton(card.transform, "RequestSave", MpStrings.Get("mp_request_save"), PartyButtonKind.Secondary,
			() => SaveRequests.RequestHostSave());
		AddPartyButton(card.transform, "DownloadSaveCopy", MpStrings.Get("mp_st_download_backup"), PartyButtonKind.Secondary,
			() => SaveRequests.RequestHostSave(freshCopy: true));
	}

	private void AddSessionFooter(Transform root)
	{
		var footer = LayoutHelper.AddUIChild(root, "SessionFooter");
		footer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(footer.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var spacer = LayoutHelper.AddUIChild(footer.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddPartyButton(footer.transform, "ExitSession", "↪ " + MpStrings.Get("mp_exit_session"), PartyButtonKind.DangerOutline, ConfirmExit);
	}

	private void ConfirmExit()
	{
		if (_dialogOpen)
		{
			return;
		}
		_dialogOpen = true;
		try
		{
			string warningText;
			if (SessionController.Role == SessionRole.Host)
			{
				bool savesOnExit = !MpTaint.Active && !ModeMigration.RollbackPending;
				if (savesOnExit)
				{
					warningText = MpStrings.Get("mp_leave_host");
				}
				else
				{
					string lastSavedAt = MpMeta.SavedAtLocalShort();
					warningText = string.IsNullOrEmpty(lastSavedAt)
						? MpStrings.Get("mp_leave_unsaved")
						: MpStrings.Get("mp_tainted_rollback_to", lastSavedAt);
				}
			}
			else
			{
				warningText = MpStrings.Get("mp_leave_client");
			}
			MpConfirmDialogs.ShowLeaveParty(warningText, () =>
			{
				_dialogOpen = false;
				ModEntry.LeaveSession();
				Close();
			}, () =>
			{
				_dialogOpen = false;
			});
		}
		catch (Exception ex)
		{
			_dialogOpen = false;
			MpLog.Error($"ConfirmExit failed: {ex.Message}");
		}
	}
}

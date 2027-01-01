using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

internal enum MpConfirmKind
{
	StopSharing,
	LeaveParty,
	SaveFailed,
	VersionMismatch,
	ModeSwitch,
	HostBankrupt,
	LanWarning,
	ShareLogsWarning,
	WorldVersion,
	RestoreBackup,
}

internal enum MpConfirmButton
{
	Default,
	Danger,
	DangerSoft,
	Green,
}

// Подтверждения в светлом языке Save / History: белая карточка, серые факты,
// тонкая цветная линия, значок и кнопки с ясной иерархией.
internal static class MpConfirmDialogs
{
	internal static void ShowStopSharing(Action onStop, Action onClosed = null)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_confirm_stop_title"), MpConfirmKind.StopSharing, 420f, onClosed);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_confirm_stop_body"));
		var details = MpConfirmWindow.BeginDetails(window);
		var guests = GuestNames();
		if (guests.Count > 0)
		{
			string suffix = guests.Count == 1
				? MpStrings.Get("mp_confirm_guest_one")
				: MpStrings.Get("mp_confirm_guests_many", guests.Count);
			MpConfirmWindow.AddGuestRow(details, guests[0], suffix);
		}
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_save_label"),
			MpStrings.Get("mp_confirm_save_auto"), new Color32(0x2f, 0x7a, 0x22, 0xff));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_cancel"), MpConfirmButton.Default, null, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_stop_btn"), MpConfirmButton.Danger, onStop, 1.5f);
	}

	internal static void ShowLeaveParty(string body, Action onLeave, Action onClosed = null)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_confirm_leave_title"), MpConfirmKind.LeaveParty, 420f, onClosed);
		MpConfirmWindow.AddBodyText(window, body);
		var details = MpConfirmWindow.BeginDetails(window);
		bool isHost = SessionController.Role == SessionRole.Host;
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_role_label"),
			MpStrings.Get(isHost ? "mp_confirm_role_host" : "mp_confirm_role_guest"), new Color32(0x33, 0x33, 0x33, 0xff));
		if (isHost)
		{
			MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_save_label"),
				MpStrings.Get("mp_confirm_save_host"), new Color32(0x33, 0x33, 0x33, 0xff));
		}
		else
		{
			MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_world_stays"),
				HostName(), new Color32(0x33, 0x33, 0x33, 0xff));
		}
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_stay_btn"), MpConfirmButton.Default, null, 1.5f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_leave_btn"), MpConfirmButton.Danger, onLeave, 1f);
	}

	internal static void ShowSaveFailed(bool canRetry, string body, Action onRetry, Action onQuitWithoutSave, Action onClosed = null)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_confirm_save_failed_title"), MpConfirmKind.SaveFailed, 480f, onClosed);
		MpConfirmWindow.AddBodyText(window, body);
		var details = MpConfirmWindow.BeginDetails(window);
		int minutes = MinutesSinceLastSave();
		string savedAt = MpMeta.SavedAtLocalShort();
		string savedValue = string.IsNullOrEmpty(savedAt)
			? MpStrings.Get("mp_confirm_never")
			: minutes >= 0 ? $"{savedAt} · {MpStrings.Get("mp_confirm_minutes_ago", minutes)}" : savedAt;
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_last_save"), savedValue,
			new Color32(0x33, 0x33, 0x33, 0xff));
		string lostValue = string.IsNullOrEmpty(savedAt)
			? MpStrings.Get("mp_confirm_whole_party")
			: MpStrings.Get("mp_confirm_about_minutes", Math.Max(1, minutes));
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_confirm_lost"), lostValue,
			new Color32(0xc0, 0x39, 0x2b, 0xff));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_stay_btn"), MpConfirmButton.Default, null, 0.8f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_quit_without_save"), MpConfirmButton.DangerSoft, onQuitWithoutSave, 1.2f);
		if (canRetry)
		{
			MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_retry_btn"), MpConfirmButton.Green, onRetry, 1.5f);
		}
	}

	/// <summary>Хосту: компания обанкротилась. Закрытие окна любым способом, кроме «Закончить»,
	/// значит «продолжить с долгом».</summary>
	internal static void ShowHostBankrupt(Action onFinish, Action onClosed)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_bankrupt_title"), MpConfirmKind.HostBankrupt, 480f, null);
		window.Closed += onClosed;
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_bankrupt_body"));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_bankrupt_finish_btn"), MpConfirmButton.Danger, onFinish, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_bankrupt_continue_btn"), MpConfirmButton.Green, null, 1.5f);
	}

	internal static void ShowRestoreBackup(string party, string when, Action onRestore)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_backups_confirm_title"), MpConfirmKind.RestoreBackup, 440f, null);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_backups_confirm_body"));
		var details = MpConfirmWindow.BeginDetails(window);
		MpConfirmWindow.AddDetailRow(details, party, when, new Color32(0x33, 0x33, 0x33, 0xff));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_cancel"), MpConfirmButton.Default, null, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_backups_confirm_btn"), MpConfirmButton.Green, onRestore, 1.5f);
	}

	internal static void ShowModeSwitch(bool toSeparate, Action onConfirm, Action onClosed = null)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_confirm_mode_title"), MpConfirmKind.ModeSwitch, 440f, onClosed);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get(toSeparate
			? "mp_confirm_mode_to_separate_body" : "mp_confirm_mode_to_coop_body"));
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_confirm_mode_experimental"));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_cancel"), MpConfirmButton.Default, null, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_mode_btn"), MpConfirmButton.Green, onConfirm, 1.5f);
	}

	// LAN/TCP не даёт ни шифрования, ни аутентификации. Это осознанный выбор
	// «только доверенная сеть» (THREAT_MODEL A-3), поэтому перед открытием
	// LAN-приёма или подключением нужен явный отдельный confirm, не Enter/дефолт.
	internal static void ShowLanJoinWarning(Action onConfirm, Action onClosed = null)
	{
		ShowLanWarning("mp_lan_warning_join_body", "mp_lan_warning_join_btn", onConfirm, onClosed);
	}

	internal static void ShowLanHostWarning(Action onConfirm, Action onClosed = null)
	{
		ShowLanWarning("mp_lan_warning_host_body", "mp_lan_warning_host_btn", onConfirm, onClosed);
	}

	internal static void ShowShareLogsWarning(Action onConfirm, Action onClosed = null)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_share_logs_warning_title"),
			MpConfirmKind.ShareLogsWarning, 480f, onClosed);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_share_logs_warning_body"));
		var details = MpConfirmWindow.BeginDetails(window);
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_share_logs_warning_detail_label"),
			MpStrings.Get("mp_share_logs_warning_detail_value"), new Color32(0xa8, 0x37, 0x2a, 0xff));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_cancel"), MpConfirmButton.Default, null, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_share_logs_warning_btn"),
			MpConfirmButton.Danger, onConfirm, 1.5f);
	}

	private static void ShowLanWarning(string bodyKey, string confirmKey, Action onConfirm, Action onClosed)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_lan_warning_title"), MpConfirmKind.LanWarning, 480f, onClosed);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get(bodyKey));
		var details = MpConfirmWindow.BeginDetails(window);
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_lan_warning_transport_label"),
			MpStrings.Get("mp_lan_warning_transport_value"), new Color32(0xa8, 0x37, 0x2a, 0xff));
		MpConfirmWindow.BeginFooter(window);
		// Отмена — Default/Enter; подтверждение — только явная красная кнопка.
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_cancel"), MpConfirmButton.Default, null, 1f);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get(confirmKey), MpConfirmButton.Danger, onConfirm, 1.5f);
	}

	internal static void ShowVersionMismatch(SideVersions own, SideVersions host)
	{
		string ownLabel = MpStrings.Get("mp_confirm_version_you");
		string hostLabel = MpStrings.Get("mp_confirm_version_host");
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_confirm_version_title"), MpConfirmKind.VersionMismatch, 520f, null);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get(own.AdviceKey(host)));
		MpConfirmWindow.AddVersionRow(window, hostLabel, host.Text(own), host.OlderThan(own));
		MpConfirmWindow.AddVersionRow(window, ownLabel, own.Text(host), own.OlderThan(host));
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_confirm_version_explanation"));
		string details = $"{MpStrings.Get("mp_confirm_version_title")}: {hostLabel} {host.Text(own)}; {ownLabel} {own.Text(host)}";
		MpConfirmWindow.AddCopyLink(window, MpStrings.Get("mp_confirm_copy_details"), () =>
		{
			PlayersWindow.CopyToClipboard(details);
			ModEntry.ShowNotification(MpStrings.Get("mp_copied"));
		});
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_ok_btn"), MpConfirmButton.Green, null, 1f);
	}

	/// <summary>Хосту: мир сохранён на другой версии игры, сейчас он впервые открыт на этой.</summary>
	internal static void ShowWorldVersion(string savedGame, string currentGame)
	{
		var window = MpConfirmWindow.Create(MpStrings.Get("mp_world_version_title"), MpConfirmKind.WorldVersion, 480f, null);
		MpConfirmWindow.AddBodyText(window, MpStrings.Get("mp_world_version_body"));
		var details = MpConfirmWindow.BeginDetails(window);
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_world_version_saved"), savedGame,
			new Color32(0xa8, 0x37, 0x2a, 0xff));
		MpConfirmWindow.AddDetailRow(details, MpStrings.Get("mp_world_version_now"), currentGame,
			new Color32(0x33, 0x33, 0x33, 0xff));
		MpConfirmWindow.AddBodyText(window, MpStrings.Get(SideVersions.CompareNumbers(savedGame, currentGame) > 0
			? "mp_world_version_advice_newer" : "mp_world_version_advice"));
		MpConfirmWindow.BeginFooter(window);
		MpConfirmWindow.AddFooterButton(window, MpStrings.Get("mp_confirm_ok_btn"), MpConfirmButton.Green, null, 1f);
	}

	private static List<string> GuestNames()
	{
		var names = new List<string>();
		var players = PlayerRegistry.Players;
		for (int i = 0; i < players.Count; i++)
		{
			if (!players[i].IsHost)
			{
				names.Add(players[i].Name);
			}
		}
		return names;
	}

	private static string HostName()
	{
		var players = PlayerRegistry.Players;
		for (int i = 0; i < players.Count; i++)
		{
			if (players[i].IsHost)
			{
				return players[i].Name;
			}
		}
		return "?";
	}

	private static int MinutesSinceLastSave()
	{
		if (string.IsNullOrEmpty(MpMeta.SavedAtUtc))
		{
			return -1;
		}
		if (!DateTime.TryParse(MpMeta.SavedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var saved))
		{
			return -1;
		}
		return Math.Max(0, (int)(DateTime.UtcNow - saved.ToUniversalTime()).TotalMinutes);
	}
}

internal sealed class MpConfirmWindow : Frame
{
	private Action _onClosed;

	private Transform _body;

	private Transform _footer;

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	internal static MpConfirmWindow Create(string title, MpConfirmKind kind, float width, Action onClosed)
	{
		var existing = UnityEngine.Object.FindObjectOfType<MpConfirmWindow>();
		if (existing != null)
		{
			existing.Close();
		}
		var window = UIManager.Current.CreateFrame<MpConfirmWindow>(Anchoring.Center);
		window._onClosed = onClosed;
		MpLog.Info($"CONFIRM: {kind} shown");
		window.RectTransform.sizeDelta = new Vector2(RefPx(width), 0f);
		var root = window.gameObject.AddComponent<Panel>();
		root.CornersType = PanelCornerType.Round5;
		root.color = new Color32(0xf6, 0xf6, 0xf6, 0xff);
		LayoutHelper.MakeLayoutGroup(window.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		LayoutHelper.FitContent(window.transform, FitContentAxis.Vertical);

		Color accent = AccentColor(kind);
		var accentGo = LayoutHelper.AddUIChild(window.transform, "ConfirmAccent");
		var accentPanel = accentGo.AddComponent<Panel>();
		accentPanel.CornersType = PanelCornerType.Round3;
		accentPanel.EnabledCorners = PanelCorners.Top;
		accentPanel.color = accent;
		var accentLayout = accentGo.AddComponent<LayoutElement>();
		accentLayout.preferredHeight = RefPx(3f);
		accentLayout.minHeight = accentLayout.preferredHeight;

		var header = LayoutHelper.AddUIChild(window.transform, "ConfirmHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(20f), (int)RefPx(20f), (int)RefPx(16f), (int)RefPx(3f)),
			RefPx(10f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var iconGo = LayoutHelper.AddUIChild(header.transform, "ConfirmIcon");
		var iconPanel = iconGo.AddComponent<Panel>();
		iconPanel.CornersType = PanelCornerType.Round3;
		iconPanel.color = accent;
		var iconLayout = iconGo.AddComponent<LayoutElement>();
		iconLayout.preferredWidth = RefPx(24f);
		iconLayout.preferredHeight = RefPx(24f);
		iconLayout.minWidth = iconLayout.preferredWidth;
		iconLayout.minHeight = iconLayout.preferredHeight;
		Color iconTextColor = kind == MpConfirmKind.StopSharing
			? new Color32(0x3a, 0x32, 0x00, 0xff) : Color.white;
		var icon = RefText(iconGo.transform, IconGlyph(kind), 14f, iconTextColor, bold: true);
		icon.alignment = TextAnchor.MiddleCenter;
		icon.horizontalOverflow = HorizontalWrapMode.Overflow;
		var iconRect = (RectTransform)icon.transform;
		iconRect.anchorMin = Vector2.zero;
		iconRect.anchorMax = Vector2.one;
		iconRect.offsetMin = Vector2.zero;
		iconRect.offsetMax = Vector2.zero;
		var titleText = RefText(header.transform, title, 18f, new Color32(0x27, 0x27, 0x27, 0xff), bold: true);
		titleText.alignment = TextAnchor.MiddleLeft;
		titleText.horizontalOverflow = HorizontalWrapMode.Wrap;
		titleText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;

		window._body = LayoutHelper.AddUIChild(window.transform, "ConfirmBody").transform;
		LayoutHelper.MakeLayoutGroup(window._body, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(20f), (int)RefPx(20f), (int)RefPx(5f), (int)RefPx(15f)),
			RefPx(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		window._body.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		window.Show();
		MpUi.DimBackground(window, false);
		return window;
	}

	private static Color AccentColor(MpConfirmKind kind)
	{
		return kind switch
		{
			MpConfirmKind.StopSharing => new Color32(0xe0, 0xa1, 0x00, 0xff),
			MpConfirmKind.LeaveParty => new Color32(0xc0, 0x39, 0x2b, 0xff),
			MpConfirmKind.SaveFailed or MpConfirmKind.HostBankrupt => new Color32(0xc0, 0x39, 0x2b, 0xff),
			MpConfirmKind.ModeSwitch or MpConfirmKind.WorldVersion => new Color32(0xe0, 0xa1, 0x00, 0xff),
			MpConfirmKind.LanWarning or MpConfirmKind.ShareLogsWarning => new Color32(0xa8, 0x37, 0x2a, 0xff),
			_ => new Color32(0x7c, 0x8a, 0x95, 0xff),
		};
	}

	private static string IconGlyph(MpConfirmKind kind)
	{
		return kind switch
		{
			MpConfirmKind.StopSharing => "!",
			MpConfirmKind.LeaveParty => "↪",
			MpConfirmKind.SaveFailed or MpConfirmKind.HostBankrupt => "!",
			MpConfirmKind.ModeSwitch or MpConfirmKind.WorldVersion => "!",
			MpConfirmKind.LanWarning or MpConfirmKind.ShareLogsWarning => "!",
			_ => "i",
		};
	}

	internal static void AddBodyText(MpConfirmWindow window, string text)
	{
		var label = RefText(window._body, text, 14f, new Color32(0x55, 0x55, 0x55, 0xff));
		label.alignment = TextAnchor.UpperLeft;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
		label.lineSpacing = 1.2f;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	internal static Transform BeginDetails(MpConfirmWindow window)
	{
		var wrap = LayoutHelper.AddUIChild(window._body, "ConfirmDetailsWrap");
		LayoutHelper.MakeLayoutGroup(wrap.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, (int)RefPx(16f)), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		wrap.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var box = LayoutHelper.AddUIChild(wrap.transform, "ConfirmDetails");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xec, 0xec, 0xec, 0xff);
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(7f), (int)RefPx(7f)), 0f,
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		box.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return box.transform;
	}

	private static void AddDetailSeparator(Transform details)
	{
		if (details.childCount == 0)
		{
			return;
		}
		var line = LayoutHelper.AddUIChild(details, "ConfirmDetailLine");
		var image = line.AddComponent<Image>();
		image.color = new Color32(0xdc, 0xdc, 0xdc, 0xff);
		var layout = line.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(1f);
		layout.minHeight = layout.preferredHeight;
	}

	internal static void AddDetailRow(Transform details, string label, string value, Color valueColor)
	{
		AddDetailSeparator(details);
		var row = LayoutHelper.AddUIChild(details, "ConfirmDetailRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(32f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		var labelText = RefText(row.transform, label, 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		labelText.alignment = TextAnchor.MiddleLeft;
		labelText.horizontalOverflow = HorizontalWrapMode.Overflow;
		labelText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var valueText = RefText(row.transform, value, 13f, valueColor);
		valueText.alignment = TextAnchor.MiddleRight;
		valueText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	internal static void AddGuestRow(Transform details, string name, string suffix)
	{
		AddDetailSeparator(details);
		var row = LayoutHelper.AddUIChild(details, "ConfirmGuestRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(10f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(32f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		var avatarGo = LayoutHelper.AddUIChild(row.transform, "ConfirmGuestAvatar");
		var avatarPanel = avatarGo.AddComponent<Panel>();
		avatarPanel.CornersType = PanelCornerType.Round3;
		avatarPanel.color = new Color32(0x5b, 0x6b, 0x7c, 0xff);
		var avatarLayout = avatarGo.AddComponent<LayoutElement>();
		avatarLayout.preferredWidth = RefPx(22f);
		avatarLayout.preferredHeight = RefPx(22f);
		avatarLayout.minWidth = avatarLayout.preferredWidth;
		avatarLayout.minHeight = avatarLayout.preferredHeight;
		string letter = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
		var letterText = RefText(avatarGo.transform, letter, 11f, Color.white, bold: true);
		letterText.alignment = TextAnchor.MiddleCenter;
		letterText.horizontalOverflow = HorizontalWrapMode.Overflow;
		var letterRect = (RectTransform)letterText.transform;
		letterRect.anchorMin = Vector2.zero;
		letterRect.anchorMax = Vector2.one;
		letterRect.offsetMin = Vector2.zero;
		letterRect.offsetMax = Vector2.zero;
		var nameText = RefText(row.transform, name, 13f, new Color32(0x30, 0x30, 0x30, 0xff), bold: true);
		nameText.alignment = TextAnchor.MiddleLeft;
		nameText.horizontalOverflow = HorizontalWrapMode.Overflow;
		nameText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var suffixText = RefText(row.transform, suffix, 13f, new Color32(0x77, 0x77, 0x77, 0xff));
		suffixText.alignment = TextAnchor.MiddleRight;
		suffixText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	internal static void AddVersionRow(MpConfirmWindow window, string label, string value, bool older)
	{
		var row = LayoutHelper.AddUIChild(window._body, "ConfirmVersionRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xec, 0xec, 0xec, 0xff);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(7f), (int)RefPx(7f)), RefPx(10f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(36f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		var labelText = RefText(row.transform, label, 13f, new Color32(0x33, 0x33, 0x33, 0xff));
		labelText.alignment = TextAnchor.MiddleLeft;
		labelText.horizontalOverflow = HorizontalWrapMode.Overflow;
		if (older)
		{
			var badge = LayoutHelper.AddUIChild(row.transform, "ConfirmOlderBadge");
			var badgePanel = badge.AddComponent<Panel>();
			badgePanel.CornersType = PanelCornerType.Round3;
			badgePanel.color = new Color32(0xf3, 0xd6, 0xd1, 0xff);
			LayoutHelper.MakeLayoutGroup(badge.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(6f), (int)RefPx(6f), (int)RefPx(2f), (int)RefPx(2f)), 0f,
				TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
			RefText(badge.transform, MpStrings.Get("mp_confirm_version_stale"), 11f, new Color32(0x8e, 0x2a, 0x20, 0xff), bold: true);
		}
		var spacer = LayoutHelper.AddUIChild(row.transform, "ConfirmVersionSpacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var valueText = RefText(row.transform, value, 13f,
			older ? new Color32(0xc0, 0x39, 0x2b, 0xff) : new Color32(0x29, 0x29, 0x29, 0xff), bold: true);
		valueText.alignment = TextAnchor.MiddleRight;
		valueText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	internal static void AddCopyLink(MpConfirmWindow window, string label, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(window._body, "ConfirmCopyLink");
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(go.transform, label, 12f, new Color32(0x55, 0x55, 0x55, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = text;
		button.onClick.AddListener(() => onClick?.Invoke());
	}

	internal static void BeginFooter(MpConfirmWindow window)
	{
		window._footer = LayoutHelper.AddUIChild(window.transform, "ConfirmFooter").transform;
		LayoutHelper.MakeLayoutGroup(window._footer, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(20f), (int)RefPx(20f), (int)RefPx(12f), (int)RefPx(18f)),
			RefPx(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var bg = window._footer.gameObject.AddComponent<Image>();
		bg.color = new Color32(0xef, 0xef, 0xef, 0xff);
	}

	internal static void AddFooterButton(MpConfirmWindow window, string label, MpConfirmButton style, Action action, float weight = 1f)
	{
		var go = LayoutHelper.AddUIChild(window._footer, "ConfirmButton");
		var bg = go.AddComponent<Image>();
		bg.color = style == MpConfirmButton.Green ? new Color32(0x83, 0xcf, 0x18, 0xff)
			: style == MpConfirmButton.Danger ? new Color32(0xc0, 0x39, 0x2b, 0xff)
			: style == MpConfirmButton.DangerSoft ? new Color32(0xf3, 0xe2, 0xdf, 0xff)
			: new Color32(0xe3, 0xe3, 0xe3, 0xff);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(8f), (int)RefPx(8f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.flexibleWidth = weight;
		layout.preferredHeight = RefPx(40f);
		layout.minHeight = layout.preferredHeight;
		Color textColor = style == MpConfirmButton.Green ? new Color32(0x26, 0x33, 0x00, 0xff)
			: style == MpConfirmButton.Danger ? Color.white
			: style == MpConfirmButton.DangerSoft ? new Color32(0xb0, 0x3a, 0x2e, 0xff)
			: new Color32(0x30, 0x30, 0x30, 0xff);
		var text = RefText(go.transform, label, 14f, textColor, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = bg;
		button.onClick.AddListener(() => window.Finish(action));
	}

	private void Finish(Action action)
	{
		Action closed = _onClosed;
		_onClosed = null;
		Close();
		action?.Invoke();
		closed?.Invoke();
	}
}

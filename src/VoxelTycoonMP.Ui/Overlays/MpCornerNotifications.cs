using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Немодальные уведомления мультиплеера: стопка тёмных карточек справа сверху.
// Окно с кнопками больше не останавливает игру ради входа, сохранения и приглашений.
internal static class MpCornerNotifications
{
	private enum ToastButtonStyle
	{
		Default,
		Green,
		Transparent,
	}

	private static readonly Color ToastBackground = new Color32(0x2b, 0x2b, 0x2b, 0xff);

	private static readonly Color ToastText = new Color32(0xe8, 0xe8, 0xe8, 0xff);

	private static readonly Color ToastSub = new Color32(0xaa, 0xaa, 0xaa, 0xff);

	private static readonly Color ToastGreen = new Color32(0x7c, 0xc5, 0x1f, 0xff);

	private static readonly Color ToastGrey = new Color32(0x6b, 0x6b, 0x6b, 0xff);

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	internal static void ShowJoinRequest(ulong steamId, string playerName, string watermark, Action allow, Action deny)
	{
		string display = string.IsNullOrEmpty(playerName) ? steamId.ToString() : playerName;
		string key = "join_" + steamId;
		var toast = NewToast(key, null);
		AddToastHeader(toast, display, "", display, MpStrings.Get("mp_notify_join_suffix"));
		string sub = "Steam " + steamId;
		if (!string.IsNullOrEmpty(watermark))
		{
			sub += "  ·  " + watermark;
		}
		AddToastSubline(toast, sub);
		var buttons = AddToastButtonRow(toast);
		AddToastButton(buttons, MpStrings.Get("mp_wl_allow"), ToastButtonStyle.Green, allow, key);
		AddToastButton(buttons, MpStrings.Get("mp_wl_deny"), ToastButtonStyle.Default, deny, key);
	}

	internal static void ShowSaveRequest(string playerName, Action save, Action saveCopy, Action decline, Action onDismiss)
	{
		string key = "save_" + playerName;
		var toast = NewToast(key, onDismiss);
		AddToastHeader(toast, playerName, "", playerName, MpStrings.Get("mp_notify_save_suffix"));
		AddToastSubline(toast, MpStrings.Get("mp_notify_save_copy_sub"));
		var buttons = AddToastButtonRow(toast);
		AddToastButton(buttons, MpStrings.Get("mp_save_btn"), ToastButtonStyle.Green, save, key);
		AddToastButton(buttons, MpStrings.Get("mp_notify_save_copy_btn"), ToastButtonStyle.Default, saveCopy, key);
		AddToastButton(buttons, MpStrings.Get("mp_not_now"), ToastButtonStyle.Transparent, decline, key);
	}

	internal static void ShowInvite(string friendName, Action saveAndLeave, Action later)
	{
		string key = "invite";
		var toast = NewToast(key, null);
		if (string.IsNullOrEmpty(friendName))
		{
			AddToastHeader(toast, "?", "", MpStrings.Get("mp_notify_invite_generic"), "");
		}
		else
		{
			AddToastHeader(toast, friendName, MpStrings.Get("mp_notify_invite_prefix") + " ", friendName, "");
		}
		AddToastSubline(toast, MpStrings.Get("mp_notify_invite_sub"));
		var buttons = AddToastButtonRow(toast);
		AddToastButton(buttons, MpStrings.Get("mp_notify_save_to_menu"), ToastButtonStyle.Green, saveAndLeave, key);
		AddToastButton(buttons, MpStrings.Get("mp_notify_later"), ToastButtonStyle.Transparent, later, key);
	}

	internal static void ShowDisconnect(string playerName, Func<float> remainingSeconds, Action dontWait)
	{
		const string key = "disconnect";
		Dismiss(key);
		var toast = NewToast(key, null);
		AddToastHeader(toast, playerName, "", playerName, MpStrings.Get("mp_notify_dc_suffix"));
		var sub = AddToastSubline(toast, "");
		var bar = AddToastProgressBar(toast, out var fill);
		var buttons = AddToastButtonRow(toast);
		AddToastButton(buttons, MpStrings.Get("mp_notify_dc_dont_wait"), ToastButtonStyle.Default, dontWait, key);
		SetToastTick(key, () =>
		{
			float left = Mathf.Max(0f, remainingSeconds());
			if (sub != null)
			{
				sub.text = MpStrings.Get("mp_notify_dc_wait", Mathf.CeilToInt(left));
			}
			if (fill != null)
			{
				fill.anchorMax = new Vector2(Mathf.Clamp01(left / 120f), 1f);
			}
		});
	}

	internal static void ShowDisconnectedNotice(string playerName)
	{
		const string key = "disconnect_notice";
		Dismiss(key);
		var toast = NewToast(key, null);
		AddToastHeader(toast, playerName, "", playerName, MpStrings.Get("mp_notify_dc_suffix"));
		AddToastSubline(toast, MpStrings.Get("mp_dc_continued", playerName));
		float until = Time.unscaledTime + 5f;
		SetToastTick(key, () =>
		{
			if (Time.unscaledTime >= until)
			{
				Dismiss(key);
			}
		});
	}

	internal static void ShowMessage(string message)
	{
		const string key = "message";
		Dismiss(key);
		var toast = NewToast(key, null);
		AddToastHeader(toast, "", "", MpStrings.Get("mp_notification_title"), "");
		AddToastSubline(toast, message ?? "");
		float until = Time.unscaledTime + 8f;
		SetToastTick(key, () =>
		{
			if (Time.unscaledTime >= until)
			{
				Dismiss(key);
			}
		});
	}

	internal static void ShowUpdateAvailable(string latestVersion, bool protocolMismatch)
	{
		const string key = "update_available";
		Dismiss(key);
		var toast = NewToast(key, null);
		AddToastHeader(toast, "", "", MpStrings.Get("mp_update_toast_title"), "");
		string text = MpStrings.Get("mp_update_available", latestVersion, MpLog.ModVersion);
		if (protocolMismatch)
		{
			text += "\n" + MpStrings.Get("mp_update_protocol_note");
		}
		AddToastSubline(toast, text);
		var buttons = AddToastButtonRow(toast);
		AddToastButton(buttons, MpStrings.Get("mp_update_open_workshop"), ToastButtonStyle.Green,
			() => Application.OpenURL(MpUpdateChecker.WorkshopUrl), key);
		AddToastButton(buttons, MpStrings.Get("mp_notify_later"), ToastButtonStyle.Transparent, null, key);
	}

	internal static void ShowSaving()
	{
		const string key = "saving";
		var frame = EnsureFrame();
		if (frame.HasToast(key))
		{
			return;
		}
		var toast = NewToast(key, null);
		LayoutHelper.MakeLayoutGroup(toast, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), (int)RefPx(10f), (int)RefPx(10f)),
			RefPx(10f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var dotGo = LayoutHelper.AddUIChild(toast, "ToastSpinner");
		var dot = dotGo.AddComponent<Panel>();
		dot.CornersType = PanelCornerType.Round3;
		dot.color = ToastGreen;
		var dotLayout = dotGo.AddComponent<LayoutElement>();
		dotLayout.preferredWidth = RefPx(16f);
		dotLayout.preferredHeight = RefPx(16f);
		dotLayout.minWidth = dotLayout.preferredWidth;
		dotLayout.minHeight = dotLayout.preferredHeight;
		var text = RefText(toast, MpStrings.Get("mp_save_in_progress"), 13f, ToastText);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	internal static void HideSaving()
	{
		Dismiss("saving");
	}

	internal static void HideDisconnect()
	{
		Dismiss("disconnect");
	}

	private static MpToastFrame EnsureFrame()
	{
		var frame = UnityEngine.Object.FindObjectOfType<MpToastFrame>();
		if (frame == null)
		{
			frame = UIManager.Current.CreateFrame<MpToastFrame>(Anchoring.TopRight,
				new Vector2(MpUi.Scaled(10f), MpUi.Scaled(80f)));
			frame.Show();
		}
		return frame;
	}

	private static Transform NewToast(string key, Action onDismiss)
	{
		var frame = EnsureFrame();
		if (frame.HasToast(key))
		{
			frame.Remove(key);
		}
		var go = LayoutHelper.AddUIChild(frame.transform, "Toast_" + key);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = ToastBackground;
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(390f);
		layout.minWidth = layout.preferredWidth;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		frame.Register(key, go, onDismiss, null);
		return go.transform;
	}

	private static void SetToastTick(string key, Action tick)
	{
		var frame = UnityEngine.Object.FindObjectOfType<MpToastFrame>();
		if (frame != null)
		{
			frame.SetTick(key, tick);
		}
	}

	private static void Dismiss(string key)
	{
		var frame = UnityEngine.Object.FindObjectOfType<MpToastFrame>();
		if (frame != null)
		{
			frame.Remove(key);
		}
	}

	private static void AddToastHeader(Transform toast, string avatarName, string prefix, string name, string suffix)
	{
		var header = LayoutHelper.AddUIChild(toast, "ToastHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(10f), (int)RefPx(10f), 0), RefPx(8f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		AddToastAvatar(header.transform, avatarName);
		if (!string.IsNullOrEmpty(prefix))
		{
			var before = RefText(header.transform, prefix, 13f, ToastText);
			before.alignment = TextAnchor.MiddleLeft;
			before.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		if (!string.IsNullOrEmpty(name))
		{
			var bold = RefText(header.transform, MpUi.Ellipsis(name, 22), 13f, ToastText, bold: true);
			bold.alignment = TextAnchor.MiddleLeft;
			bold.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		if (!string.IsNullOrEmpty(suffix))
		{
			var after = RefText(header.transform, suffix, 13f, ToastText);
			after.alignment = TextAnchor.MiddleLeft;
			after.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
	}

	private static Text AddToastSubline(Transform toast, string text)
	{
		var row = LayoutHelper.AddUIChild(toast, "ToastSubline");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(44f), (int)RefPx(12f), (int)RefPx(4f), (int)RefPx(10f)), 0f,
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var sub = RefText(row.transform, text, 12f, ToastSub);
		sub.alignment = TextAnchor.MiddleLeft;
		sub.horizontalOverflow = HorizontalWrapMode.Wrap;
		sub.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return sub;
	}

	private static RectTransform AddToastProgressBar(Transform toast, out RectTransform fill)
	{
		var row = LayoutHelper.AddUIChild(toast, "ToastProgressRow");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(44f), (int)RefPx(12f), 0, (int)RefPx(8f)), 0f,
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var barGo = LayoutHelper.AddUIChild(row.transform, "ToastProgressBar");
		var bar = barGo.AddComponent<Panel>();
		bar.CornersType = PanelCornerType.Round3;
		bar.color = new Color32(0x44, 0x44, 0x44, 0xff);
		var barLayout = barGo.AddComponent<LayoutElement>();
		barLayout.preferredHeight = RefPx(3f);
		barLayout.minHeight = barLayout.preferredHeight;
		barLayout.flexibleWidth = 1f;
		var fillGo = LayoutHelper.AddUIChild(barGo.transform, "ToastProgressFill");
		var fillPanel = fillGo.AddComponent<Panel>();
		fillPanel.CornersType = PanelCornerType.Round3;
		fillPanel.color = new Color32(0xe0, 0xa1, 0x00, 0xff);
		fill = fillGo.GetComponent<RectTransform>();
		fill.anchorMin = Vector2.zero;
		fill.anchorMax = new Vector2(0.6f, 1f);
		fill.offsetMin = Vector2.zero;
		fill.offsetMax = Vector2.zero;
		return fill;
	}

	private static Transform AddToastButtonRow(Transform toast)
	{
		var row = LayoutHelper.AddUIChild(toast, "ToastButtons");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(44f), (int)RefPx(12f), 0, (int)RefPx(10f)), RefPx(2f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		return row.transform;
	}

	private static void AddToastButton(Transform parent, string label, ToastButtonStyle style, Action action, string key)
	{
		var go = LayoutHelper.AddUIChild(parent, "ToastButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = style == ToastButtonStyle.Green ? ToastGreen
			: style == ToastButtonStyle.Transparent ? new Color(0f, 0f, 0f, 0f) : ToastGrey;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(28f);
		layout.minHeight = layout.preferredHeight;
		var text = RefText(go.transform, label, 13f, style == ToastButtonStyle.Transparent ? ToastSub : Color.white);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			action?.Invoke();
			Dismiss(key);
		});
	}

	private static void AddToastAvatar(Transform parent, string name)
	{
		var avatarGo = LayoutHelper.AddUIChild(parent, "ToastAvatar");
		var panel = avatarGo.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = ToastAvatarColor(name);
		var layout = avatarGo.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(24f);
		layout.preferredHeight = RefPx(24f);
		layout.minWidth = layout.preferredWidth;
		layout.minHeight = layout.preferredHeight;
		string letter = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
		var text = RefText(avatarGo.transform, letter, 11f, Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var rect = (RectTransform)text.transform;
		rect.anchorMin = Vector2.zero;
		rect.anchorMax = Vector2.one;
		rect.offsetMin = Vector2.zero;
		rect.offsetMax = Vector2.zero;
	}

	private static Color ToastAvatarColor(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return new Color32(0x5b, 0x6b, 0x7c, 0xff);
		}
		if (name == "LT-Host")
		{
			return new Color32(0x3a, 0x3a, 0x3a, 0xff);
		}
		if (name == "SalamandraYT")
		{
			return new Color32(0x5b, 0x6b, 0x7c, 0xff);
		}
		if (name == "x3 кто")
		{
			return new Color32(0xc8, 0x4a, 0x3c, 0xff);
		}
		if (name == "Druzhok")
		{
			return new Color32(0x2a, 0x66, 0xb8, 0xff);
		}
		int hash = 17;
		for (int i = 0; i < name.Length; i++)
		{
			hash = hash * 31 + name[i];
		}
		var palette = new[]
		{
			new Color32(0x5b, 0x6b, 0x7c, 0xff),
			new Color32(0xc8, 0x4a, 0x3c, 0xff),
			new Color32(0x2a, 0x66, 0xb8, 0xff),
			new Color32(0x7d, 0x5a, 0x28, 0xff),
			new Color32(0x3a, 0x3a, 0x3a, 0xff),
		};
		return palette[Math.Abs(hash) % palette.Length];
	}
}

internal sealed class MpToastFrame : Frame
{
	private readonly Dictionary<string, GameObject> _toasts = new();

	private readonly Dictionary<string, Action> _dismiss = new();

	private readonly Dictionary<string, Action> _ticks = new();

	protected override void InitializeFrame()
	{
		base.InitializeFrame();
		LayoutHelper.MakeLayoutGroup(transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 6f * (MpUi.Scale / 1.3f), TextAnchor.UpperRight,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		LayoutHelper.FitContent(transform, FitContentAxis.Both);
	}

	internal bool HasToast(string key)
	{
		return _toasts.ContainsKey(key);
	}

	internal void Register(string key, GameObject toast, Action onDismiss, Action tick)
	{
		_toasts[key] = toast;
		if (onDismiss != null)
		{
			_dismiss[key] = onDismiss;
		}
		if (tick != null)
		{
			_ticks[key] = tick;
		}
	}

	internal void SetTick(string key, Action tick)
	{
		if (_toasts.ContainsKey(key))
		{
			_ticks[key] = tick;
		}
	}

	internal void Remove(string key)
	{
		if (!_toasts.TryGetValue(key, out var toast))
		{
			return;
		}
		_toasts.Remove(key);
		_ticks.Remove(key);
		Action onDismiss = null;
		if (_dismiss.TryGetValue(key, out var callback))
		{
			_dismiss.Remove(key);
			onDismiss = callback;
		}
		if (toast != null)
		{
			Destroy(toast);
		}
		onDismiss?.Invoke();
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (_ticks.Count == 0)
		{
			return;
		}
		var keys = new List<string>(_ticks.Keys);
		for (int i = 0; i < keys.Count; i++)
		{
			if (_ticks.TryGetValue(keys[i], out var tick))
			{
				tick?.Invoke();
			}
		}
	}
}

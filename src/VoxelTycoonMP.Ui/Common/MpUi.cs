using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Общие кирпичики интерфейса: страницы с прокруткой, текст, всплывающие сообщения об ошибках.
public static class MpUi
{
	private const float ToastDedupSeconds = 3f;

	private static readonly Dictionary<string, float> _lastToastAt = new();

	// Переиспользуемый буфер скана компонентов в IsTyping (исполняется несколько раз за кадр) — без GC-мусора.
	private static readonly List<Component> _selectedComponents = new();

	public static bool IsTyping
	{
		get
		{
			try
			{
				if (ChatFocused)
				{
					return true;
				}
				var eventSystem = EventSystem.current;
				var selected = eventSystem.OrNull()?.currentSelectedGameObject;
				if (selected == null)
				{
					return false;
				}
				if (selected.GetComponent<InputField>() != null)
				{
					return true;
				}
				selected.GetComponents(_selectedComponents);
				foreach (var component in _selectedComponents)
				{
					if (component != null && component.GetType().Name.IndexOf("InputField", StringComparison.Ordinal) >= 0)
					{
						return true;
					}
				}
				return false;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("MpUi.IsTyping", swallowed);
				return false;
			}
		}
	}

	public static bool ChatFocused { get; set; }

	public static Color TextColor => UIColors.Solid.Text;

	public static Color MutedColor => UIColors.Solid.SemiTransparentText;

	public static Color WarnColor => UIColors.Solid.WarningText;

	public static Color BadColor => GameColors.ErrorColor;

	public static Color OverlayBackground
	{
		get
		{
			var background = Colors.Dark.Background;
			return new Color(background.r, background.g, background.b, 0.85f);
		}
	}

	public static Color OverlayText => Colors.Dark.Foreground;

	public static float Scale => Mathf.Clamp(MpSettings.Data.UiScale, 0.8f, 1.3f);

	public static T Open<T>(Anchoring anchoring = 0) where T : Window
	{
		try
		{
			var window = UIManager.Current.FindWindow<T>();
			if (window != null)
			{
				window.Show();
				return window;
			}
			return UIManager.Current.CreateFrame<T>(anchoring);
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpUi.Open<{typeof(T).Name}> failed: {ex.Message}");
			return default;
		}
	}

	public static void CloseIfOpen<T>() where T : Window
	{
		try
		{
			var window = UIManager.Current.FindWindow<T>();
			if (window != null)
			{
				window.Close();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpUi.CloseIfOpen failed: {ex.Message}");
		}
	}

	public static void ErrorToast(string key, string message)
	{
		try
		{
			float now = Time.unscaledTime;
			if (string.IsNullOrEmpty(key) || !_lastToastAt.TryGetValue(key, out var lastAt) || now - lastAt >= ToastDedupSeconds)
			{
				if (!string.IsNullOrEmpty(key))
				{
					_lastToastAt[key] = now;
				}
				ModEntry.ShowNotification(message);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpUi.ErrorToast failed: {ex.Message}");
		}
	}

	public static Transform MakePage(TabbedRichWindow window, string name, bool roundBottomCorners = true, Color? background = null)
	{
		var scroll = UnityEngine.Object.Instantiate(R.UI.WindowScrollView);
		if (scroll == null || scroll.content == null)
		{
			MpLog.Error("MakePage: WindowScrollView не загрузился");
			return null;
		}
		scroll.name = $"{name}Page";
		var layoutGroup = scroll.content.GetComponent<LayoutGroup>();
		if (layoutGroup != null)
		{
			layoutGroup.padding = new RectOffset(20, 20, 18, 18);
		}
		var panel = scroll.gameObject.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		Color pageColor = background ?? UIColors.Solid.ContentBackground;
		panel.color = pageColor;
		// Как у игровых вкладок без футера (GameSettingsWindowPage): скругляются только нижние углы.
		panel.EnabledCorners = roundBottomCorners ? PanelCorners.Bottom : PanelCorners.None;
		var layout = scroll.GetComponent<LayoutElement>();
		if (layout != null)
		{
			layout.preferredHeight = -1f;
			layout.flexibleHeight = 1f;
			layout.minHeight = 50f;
		}
		var autoResizer = scroll.gameObject.GetComponent<ScrollRectAutoResizer>();
		if (autoResizer != null)
		{
			autoResizer.enabled = false;
		}
		window.AddTab(name, scroll.transform, pageColor, TabContentHideMode.Hide);
		return scroll.content;
	}

	public static Transform MakePanelBody(Transform contentContainer, string name)
	{
		var body = LayoutHelper.AddUIChild(contentContainer, name);
		var panel = body.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = UIColors.Solid.ContentBackground;
		panel.EnabledCorners = PanelCorners.Bottom;
		LayoutHelper.MakeLayoutGroup(body.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(20, 20, 16, 16), Scaled(6f), 0, LayoutHelper.ChildSizing.ChildControlsSize);
		return LayoutHelper.AddUIChild(body.transform, $"{name}Inner").transform;
	}

	public static void DimBackground(Frame frame, bool closeOnClick = true)
	{
		try
		{
			Overlay.ShowFor(frame, closeOnClick);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DimBackground failed: {ex.Message}");
		}
	}

	public static float Scaled(float value)
	{
		return value * Scale;
	}

	public static Text MakeText(Transform parent, string text, int size, bool bold = false)
	{
		return MakeText(parent, text, size, TextColor, bold);
	}

	public static Text MakeText(Transform parent, string text, int size, Color color, bool bold = false)
	{
		var label = LayoutHelper.AddUIChild(parent, "MpText").AddComponent<Text>();
		label.text = text ?? "";
		label.font = bold ? R.Fonts.OpenSans.OpenSansSemiBold : R.Fonts.OpenSans.OpenSansLight;
		label.fontSize = Mathf.RoundToInt(size * Scale);
		label.color = color;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
		label.verticalOverflow = VerticalWrapMode.Overflow;
		label.supportRichText = false;
		return label;
	}

	public static Color ColorOf(string hex, string name)
	{
		// TryParseHtmlString не бросает исключений: провал парсинга — возврат false (как в OwnerBadgePresenter.ParseColor).
		if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString(hex, out var color))
		{
			return color;
		}
		return MpSettings.ColorForName(name);
	}

	public static string Ellipsis(string text, int max)
	{
		if (string.IsNullOrEmpty(text) || text.Length <= max)
		{
			return text ?? "";
		}
		// При max <= 0 усекать некуда (и Substring(0, max - 1) бросил бы исключение) — пустая строка.
		if (max <= 0)
		{
			return "";
		}
		return $"{text.Substring(0, max - 1)}…";
	}

	public static string Sanitize(string text, int maxLength)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		// Ёмкость — не больше maxLength: в результат попадает не больше maxLength символов,
		// а вход из сети может быть сколь угодно длинным (не резервируем память по его размеру).
		var clean = new StringBuilder(Math.Min(text.Length, maxLength));
		for (int i = 0; i < text.Length; i++)
		{
			if (clean.Length >= maxLength)
			{
				break;
			}
			char c = text[i];
			if (c is '\n' or '\r' or '\t')
			{
				clean.Append(' ');
			}
			else if (!char.IsControl(c))
			{
				clean.Append(c);
			}
		}
		return clean.ToString().Trim();
	}

	/// <summary>Убирает серую подложку префаба поля ввода: цвет задаёт внешняя белая карточка.</summary>
	public static void ClearInputFieldBackground(Transform inputTransform)
	{
		if (inputTransform == null)
		{
			return;
		}
		try
		{
			var images = inputTransform.GetComponentsInChildren<Image>(true);
			for (int i = 0; i < images.Length; i++)
			{
				images[i].color = new Color(1f, 1f, 1f, 0f);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("MpUi.ClearInputFieldBackground", ex);
		}
	}
}

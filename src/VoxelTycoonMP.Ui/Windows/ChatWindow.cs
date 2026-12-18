using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Окно чата: лента сообщений и поле ввода.
public class ChatWindow : RichWindow
{
	private bool _initialized;

	private Transform _logRoot;

	private ScrollRect _scroll;

	private InputField _input;

	private int _shownRevision = -1;

	// «прочитано» больше не значит «окно видно» — раньше HUD сбрасывал счётчик непрочитанных
	// при любом видимом окне чата, даже когда пользователь прокрутил историю вверх и новые
	// сообщения были ещё не просмотрены
	public static bool IsVisibleAndAtBottom
	{
		get
		{
			try
			{
				var window = UIManager.Current.FindWindow<ChatWindow>();
				if (window == null || !window.IsVisible)
				{
					return false;
				}
				return window.IsScrolledNearBottom();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ChatWindow.IsVisibleAndAtBottom", swallowed);
				return false;
			}
		}
	}

	private bool IsScrolledNearBottom()
	{
		if (_scroll == null)
		{
			return true;
		}
		// Unity: 0 = низ (свежие сообщения), 1 = верх истории
		return _scroll.verticalNormalizedPosition <= 0.02f;
	}

	public static void Open()
	{
		var window = MpUi.Open<ChatWindow>(Anchoring.BottomRight);
		if (window != null)
		{
			window.RectTransform.anchoredPosition = new Vector2(-MpUi.Scaled(10f), MpUi.Scaled(72f));
		}
		if (window != null)
		{
			if (!window._initialized)
			{
				window.Initialize();
			}
			window.Show();
			window.FocusInput();
		}
	}

	public static void Toggle()
	{
		try
		{
			var window = UIManager.Current.FindWindow<ChatWindow>();
			if (window != null && window.IsVisible)
			{
				window.Close();
				MpUi.ChatFocused = false;
				return;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ChatWindow.Toggle failed: {ex.Message}");
		}
		Open();
	}

	private void Initialize()
	{
		_initialized = true;
		Title = MpStrings.Get("mp_chat_title");
		Width = Constraint.Fixed(MpUi.Scaled(420f));
		Height = Constraint.FitContent(null);
		var body = MpUi.MakePanelBody(ContentContainer.transform, "ChatBody");
		var bodyPanel = body.parent.GetComponent<Panel>();
		if (bodyPanel != null)
		{
			bodyPanel.color = PlayersWindow.PartyBackground;
		}
		LayoutHelper.MakeLayoutGroup(body, (LayoutHelper.Orientation)1,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), 0, (LayoutHelper.ChildSizing)3);
		var hint = MpUi.MakeText(body, MpStrings.Get("mp_chat_hint"), 10, PlayersWindow.PartyMuted);
		hint.alignment = TextAnchor.MiddleLeft;
		hint.horizontalOverflow = HorizontalWrapMode.Wrap;
		// раньше — жёсткий срез «последние 14 строк» без прокрутки: после 30 сообщений
		// всё, что выше, было недоступно и молча считалось прочитанным
		try
		{
			var scroll = Instantiate(R.UI.WindowScrollView);
			scroll.name = "ChatLogScroll";
			var logCard = LayoutHelper.AddUIChild(body, "ChatLogCard");
			var logPanel = logCard.AddComponent<Panel>();
			logPanel.CornersType = PanelCornerType.Round10;
			logPanel.color = PlayersWindow.PartyWhite;
			var logCardLayout = logCard.AddComponent<LayoutElement>();
			logCardLayout.preferredHeight = MpUi.Scaled(230f);
			logCardLayout.minHeight = MpUi.Scaled(120f);
			logCardLayout.flexibleWidth = 1f;
			LayoutHelper.MakeLayoutGroup(logCard.transform, LayoutHelper.Orientation.Vertical,
				new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
				LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
			scroll.transform.SetParent(logCard.transform, false);
			var scrollLayout = scroll.GetComponent<LayoutElement>();
			if (scrollLayout == null)
			{
				scrollLayout = scroll.gameObject.AddComponent<LayoutElement>();
			}
			scrollLayout.preferredHeight = MpUi.Scaled(260f);
			scrollLayout.minHeight = MpUi.Scaled(120f);
			_scroll = scroll;
			_logRoot = scroll.content;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatWindow scroll setup failed: {ex.Message}");
			var logGo = LayoutHelper.AddUIChild(body, "ChatLog");
			LayoutHelper.MakeLayoutGroup(logGo.transform, (LayoutHelper.Orientation)1,
				new RectOffset(0, 0, 2, 6), MpUi.Scaled(2f), 0, (LayoutHelper.ChildSizing)3);
			_logRoot = logGo.transform;
		}
		try
		{
			var inputCard = LayoutHelper.AddUIChild(body, "ChatInputCard");
			var inputPanel = inputCard.AddComponent<Panel>();
			inputPanel.CornersType = PanelCornerType.Round10;
			inputPanel.color = PlayersWindow.PartyWhite;
			var inputCardLayout = inputCard.AddComponent<LayoutElement>();
			inputCardLayout.preferredHeight = MpUi.Scaled(34f);
			inputCardLayout.minHeight = inputCardLayout.preferredHeight;
			inputCardLayout.flexibleWidth = 1f;
			LayoutHelper.MakeLayoutGroup(inputCard.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f), 0, 0), 0f, TextAnchor.MiddleLeft,
				LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
			var inputTransform = Instantiate(R.UI.InputDialogInputField, inputCard.transform).transform;
			MpUi.ClearInputFieldBackground(inputTransform);
			var inputLayout = inputTransform.GetComponent<LayoutElement>();
			if (inputLayout != null)
			{
				inputLayout.flexibleWidth = 1f;
			}
			_input = TransformExtensions.Find<InputField>(inputTransform, "InputField");
			if (_input != null)
			{
				_input.characterLimit = 300;
				_input.onEndEdit.AddListener(OnSubmit);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatWindow input field failed: {ex.Message}");
		}
		Closed += () =>
		{
			MpUi.ChatFocused = false;
		};
		Refresh();
	}

	private void FocusInput()
	{
		try
		{
			if (_input != null)
			{
				_input.Select();
				_input.ActivateInputField();
				MpUi.ChatFocused = true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ChatWindow.FocusInput failed: {ex.Message}");
		}
	}

	private void OnSubmit(string value)
	{
		try
		{
			if (!Input.GetKeyDown(KeyCode.Return) && !Input.GetKeyDown(KeyCode.KeypadEnter))
			{
				MpUi.ChatFocused = false;
				return;
			}
			if (!string.IsNullOrWhiteSpace(value))
			{
				// Send молча роняет сообщение без соединения с хостом (net неактивен или
				// у клиента ещё нет пира-хоста) и не возвращает результата — судим по
				// ревизии ленты: отброс не добавил строки. Набранный текст не стираем,
				// чтобы повторить отправку после восстановления соединения
				int revisionBefore = ChatLog.Revision;
				ChatLog.Send(value);
				if (ChatLog.Revision == revisionBefore)
				{
					// строка «не готово» уместна только при живой сессии (окно реконнекта);
					// без сессии (соло) она бы обещала подключение, которого не будет
					if (ModEntry.Net != null && ModEntry.Net.IsActive)
					{
						ChatLog.AddSystem(MpStrings.Get("mp_wait_ready"));
					}
					if (_input != null)
					{
						_input.ActivateInputField();
					}
					Refresh();
					return;
				}
			}
			if (_input != null)
			{
				_input.text = "";
				_input.ActivateInputField();
			}
			Refresh();
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatWindow submit failed: {ex.Message}");
		}
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		MpUi.ChatFocused = _input != null && _input.isFocused;
		if (_shownRevision != ChatLog.Revision)
		{
			Refresh();
		}
	}

	private void Refresh()
	{
		int prevShownRevision = _shownRevision;
		try
		{
			// первый Refresh после создания окна — свежий ScrollRect ещё не позиционирован,
			// тут всегда показываем низ (свежие сообщения), а не то, где он случайно окажется
			bool isFirstRefresh = _shownRevision == -1;
			_shownRevision = ChatLog.Revision;
			var logRoot = _logRoot;
			if (logRoot != null)
			{
				// решаем ДО перестройки: если пользователь уже был у низа (или прокрутки ещё
				// нет вовсе), новое сообщение уводит вид на низ и считается просмотренным;
				// если он читает историю выше — вид и статус «непрочитано» не трогаем
				bool wasAtBottom = isFirstRefresh || IsScrolledNearBottom();
				var lines = ChatLog.Lines;
				// инкремент: прежняя полная пересборка ~200 строк (≈600 Text) на каждое
				// сообщение была основным GC-штормом окна.
				// Валидна, только если прирост ревизии равен числу новых строк — иначе
				// (rejection-пометка, Clear) честная полная перестройка
				if (!isFirstRefresh && TryAppendLines(logRoot, lines, _shownRevision - prevShownRevision))
				{
					if (wasAtBottom && _scroll != null)
					{
						Canvas.ForceUpdateCanvases();
						_scroll.verticalNormalizedPosition = 0f;
					}
					return;
				}
				for (int index = logRoot.childCount - 1; index >= 0; index--)
				{
					Destroy(logRoot.GetChild(index).gameObject);
				}
				for (int i = 0; i < lines.Count; i++)
				{
					AddLine(logRoot, lines[i]);
				}
				_renderedTail = lines.Count > 0 ? lines[lines.Count - 1] : null;
				if (wasAtBottom && _scroll != null)
				{
					Canvas.ForceUpdateCanvases();
					_scroll.verticalNormalizedPosition = 0f;
				}
			}
		}
		catch (Exception ex)
		{
			// перестройка не дошла до конца: ревизия ещё не показана, а хвост может не
			// соответствовать дочерним объектам (дозаявка добавила лишь часть строк) —
			// откатываем оба, иначе OnUpdate не заметит несовпадения до следующего сообщения,
			// а повторный инкрементный путь продублировал бы частично добавленные строки
			_shownRevision = prevShownRevision;
			_renderedTail = null;
			MpLog.Error($"ChatWindow refresh failed: {ex.Message}");
		}
	}

	// последний отрисованный Line (объекты кольца переиспользуются — сравнение по ссылке)
	private ChatLog.Line _renderedTail;

	/// <summary>Дозаявка новых строк без пересборки: true — если хвост прошлого рендера
	/// найден в новом снимке и прирост ревизии совпал с числом новых строк.</summary>
	private bool TryAppendLines(Transform logRoot, List<ChatLog.Line> lines, int revisionDelta)
	{
		if (_renderedTail == null)
		{
			return false;
		}
		int idx = -1;
		for (int i = lines.Count - 1; i >= 0; i--)
		{
			if (ReferenceEquals(lines[i], _renderedTail))
			{
				idx = i;
				break;
			}
		}
		if (idx < 0)
		{
			return false;
		}
		int appended = lines.Count - 1 - idx;
		if (revisionDelta != appended)
		{
			return false;
		}
		for (int i = idx + 1; i < lines.Count; i++)
		{
			AddLine(logRoot, lines[i]);
		}
		// Object.Destroy отложен до конца кадра: childCount не падает внутри цикла,
		// и при полном буфере (200 строк) + 1 новой строке цикл стал вечным (заморозка
		// игры у всех с открытым чатом). Избыток считаем заранее, старейшие — первые N.
		int excess = logRoot.childCount - lines.Count;
		for (int i = 0; i < excess; i++)
		{
			Destroy(logRoot.GetChild(i).gameObject);
		}
		_renderedTail = lines.Count > 0 ? lines[lines.Count - 1] : null;
		return true;
	}

	private static void AddLine(Transform root, ChatLog.Line line)
	{
		var lineGo = LayoutHelper.AddUIChild(root, "ChatLine");
		LayoutHelper.MakeLayoutGroup(lineGo.transform, 0, new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f),
			TextAnchor.MiddleLeft, (LayoutHelper.ChildSizing)3);
		if (line.System)
		{
			var system = MpUi.MakeText(lineGo.transform, line.Text, 12, MpUi.MutedColor);
			system.alignment = TextAnchor.MiddleLeft;
			system.horizontalOverflow = HorizontalWrapMode.Wrap;
			system.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			return;
		}
		var time = MpUi.MakeText(lineGo.transform, line.At.ToString("HH:mm"), 11, MpUi.MutedColor);
		time.alignment = TextAnchor.MiddleLeft;
		time.horizontalOverflow = HorizontalWrapMode.Overflow;
		time.verticalOverflow = VerticalWrapMode.Overflow;
		time.gameObject.AddComponent<LayoutElement>().preferredWidth = MpUi.Scaled(34f);
		var author = MpUi.MakeText(lineGo.transform, $"{line.Author}:", 12, MpPalette.ReadableOnLight(line.Color), bold: true);
		author.alignment = TextAnchor.MiddleLeft;
		author.horizontalOverflow = HorizontalWrapMode.Overflow;
		author.verticalOverflow = VerticalWrapMode.Overflow;
		var message = MpUi.MakeText(lineGo.transform, line.Text, 12, line.Rejected ? MpUi.MutedColor : MpUi.TextColor);
		message.alignment = TextAnchor.MiddleLeft;
		message.horizontalOverflow = HorizontalWrapMode.Wrap;
		message.verticalOverflow = VerticalWrapMode.Overflow;
		message.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		if (line.Rejected)
		{
			var limit = MpUi.MakeText(lineGo.transform, MpStrings.Get("mp_chat_rate_limited"), 11, MpUi.WarnColor);
			limit.alignment = TextAnchor.MiddleLeft;
		}
	}
}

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

// Окно входа в игру: этап подключения, прогресс загрузки сейва, повтор и отмена.
public class JoinFlowWindow : RichWindow
{
	private string _attemptId;

	private string _address;

	private Text _detailsText;

	private bool _detailsShown;

	private bool _cancelled;

	private bool _exitAfterLoad;

	private Text _stageText;

	private Text _progressText;

	private Text _stallText;

	private Text _hostVersionsText;

	private Text _ownVersionsText;

	private RectTransform _progressFill;

	private GameObject _retryGo;

	private GameObject _detailsGo;

	private string _lastStage;

	private int _stageBaseFontSize;

	private float _nextRefresh;

	public static JoinFlowWindow Current { get; private set; }

	public static void Open(string attemptId, string address = null)
	{
		// меню со второй загрузки бежит из поздней копии сборки — окно создаём только из первой (см. MpUiRoute)
		MpUiRoute.Route("OpenJoinFlow", attemptId, address, OpenCore);
	}

	internal static void OpenCore(string attemptId, string address)
	{
		if (Current != null)
		{
			Current.Close();
		}
		// окно открывается и путями без OpenLiveDialog (Steam-ретрай зовёт
		// JoinFlowWindow.Open напрямую): байты/метка прошлой попытки не должны
		// показываться в новом окне до прихода Offer. Статус — тот же хвост:
		// Steam-пути пишут StatusText только из колбэков лобби, и без сброса
		// первый же Refresh показал бы стадию/ошибку прошлой попытки (вплоть
		// до «mp_cancelled» из OnCancel) как текущую стадию новой — до статуса
		// новой попытки окно держит свой дефолт «mp_stage_connecting»
		MultiplayerState.ProgressBytes = 0;
		MultiplayerState.TotalBytes = 0;
		MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
		MultiplayerState.StatusText = null;
		MultiplayerState.HostBuildId = null;
		MultiplayerState.HostGameVersion = null;
		var window = UIManager.Current.CreateFrame<JoinFlowWindow>(0);
		window._attemptId = attemptId;
		window._address = address;
		window.Initialize();
		window.Show();
	}

	private void Initialize()
	{
		Current = this;
		Width = Constraint.Fixed(MpUi.Scaled(400f));
		Height = Constraint.FitContent(null);
		Title = MpStrings.Get("mp_join_title");
		Draggable = false;
		var body = MpUi.MakePanelBody(ContentContainer.transform, "JoinFlow");
		var outer = body.parent.GetComponent<Panel>();
		if (outer != null)
		{
			outer.color = PlayersWindow.PartyBackground;
		}
		LayoutHelper.MakeLayoutGroup(body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var host = AddFlowRow(body, "✓", new Color32(0x4f, 0x9a, 0x12, 0xff), MpStrings.Get("mp_flow_host_found"), false);
		AddFlowValue(host, AddressLabel(_address), new Color32(0x88, 0x88, 0x88, 0xff), 12f);
		if (!string.IsNullOrEmpty(_address) && !IsSteamAddress(_address))
		{
			AddFlowRow(body, "!", new Color32(0xa8, 0x37, 0x2a, 0xff),
				MpStrings.Get("mp_flow_lan_warning"), true);
		}
		var hostRow = AddFlowRow(body, "", new Color(0f, 0f, 0f, 0f), MpStrings.Get("mp_confirm_version_host"), false);
		_hostVersionsText = AddFlowValue(hostRow, "…", new Color32(0x88, 0x88, 0x88, 0xff), 12f);
		var ownRow = AddFlowRow(body, "", new Color(0f, 0f, 0f, 0f), MpStrings.Get("mp_confirm_version_you"), false);
		_ownVersionsText = AddFlowValue(ownRow, "", new Color32(0x88, 0x88, 0x88, 0xff), 12f);
		var loading = AddFlowRow(body, "●", new Color32(0x7c, 0xc5, 0x1f, 0xff), MpStrings.Get("mp_flow_loading"), true);
		_progressText = AddFlowValue(loading, "", new Color32(0x88, 0x88, 0x88, 0xff), 12f);
		BuildProgressBar(body);
		AddFlowRow(body, "", new Color(0f, 0f, 0f, 0f), MpStrings.Get("mp_flow_joining"), false);
		_stageText = RefText(body, MpStrings.Get("mp_stage_connecting"), 12f, new Color32(0x55, 0x55, 0x55, 0xff));
		_stageText.alignment = TextAnchor.UpperLeft;
		_stageText.horizontalOverflow = HorizontalWrapMode.Wrap;
		_stageText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		_stageBaseFontSize = _stageText.fontSize;
		_stallText = RefText(body, "", 12f, MpUi.WarnColor);
		_stallText.alignment = TextAnchor.UpperLeft;
		_stallText.horizontalOverflow = HorizontalWrapMode.Wrap;
		_stallText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		_detailsText = RefText(body, "", 11f, new Color32(0x88, 0x88, 0x88, 0xff));
		_detailsText.alignment = TextAnchor.UpperLeft;
		_detailsText.horizontalOverflow = HorizontalWrapMode.Wrap;
		_detailsText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var footer = LayoutHelper.AddUIChild(body, "JoinFlowButtons");
		LayoutHelper.MakeLayoutGroup(footer.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(8f), 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddFlowButton(footer.transform, MpStrings.Get("mp_cancel"), OnCancel);
		_retryGo = AddFlowButton(footer.transform, MpStrings.Get("mp_retry"), OnRetry).gameObject;
		_detailsGo = AddFlowButton(footer.transform, MpStrings.Get("mp_details"), OnDetails).gameObject;
		_retryGo.SetActive(false);
		_detailsGo.SetActive(false);
		Closed += () =>
		{
			if (Current == this)
			{
				Current = null;
			}
		};
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private static Transform AddFlowRow(Transform parent, string glyph, Color glyphColor, string label, bool bold)
	{
		var row = LayoutHelper.AddUIChild(parent, "JoinFlowRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = Color.white;
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.preferredHeight = RefPx(38f);
		rowLayout.minHeight = rowLayout.preferredHeight;
		rowLayout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(12f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		if (!string.IsNullOrEmpty(glyph))
		{
			var icon = RefText(row.transform, glyph, 13f, glyphColor, bold: true);
			icon.alignment = TextAnchor.MiddleLeft;
			icon.gameObject.AddComponent<LayoutElement>().preferredWidth = RefPx(14f);
		}
		var text = RefText(row.transform, label, 13f, new Color32(0x22, 0x22, 0x22, 0xff), bold);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return row.transform;
	}

	private static Text AddFlowValue(Transform row, string text, Color color, float size)
	{
		var value = RefText(row, text, size, color);
		value.alignment = TextAnchor.MiddleRight;
		value.horizontalOverflow = HorizontalWrapMode.Overflow;
		return value;
	}

	private static ButtonEx AddFlowButton(Transform parent, string label, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, "JoinFlowButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0x6b, 0x6b, 0x6b, 0xff);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(38f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		var text = RefText(go.transform, label, 13f, Color.white);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick?.Invoke());
		return button;
	}

	private void BuildProgressBar(Transform body)
	{
		var bar = LayoutHelper.AddUIChild(body, "JoinFlowProgress");
		var bg = bar.AddComponent<Image>();
		bg.color = Color.white;
		var barLayout = bar.AddComponent<LayoutElement>();
		barLayout.preferredHeight = RefPx(4f);
		barLayout.minHeight = barLayout.preferredHeight;
		barLayout.flexibleWidth = 1f;
		var fillGo = LayoutHelper.AddUIChild(bar.transform, "JoinFlowProgressFill");
		var fill = fillGo.AddComponent<Image>();
		fill.color = new Color32(0x7c, 0xc5, 0x1f, 0xff);
		_progressFill = (RectTransform)fillGo.transform;
		_progressFill.anchorMin = new Vector2(0f, 0f);
		_progressFill.anchorMax = new Vector2(0f, 1f);
		_progressFill.offsetMin = Vector2.zero;
		_progressFill.offsetMax = Vector2.zero;
	}

	private static string AddressLabel(string address)
	{
		if (string.IsNullOrEmpty(address))
		{
			return "—";
		}
		if (address.StartsWith("steam:") || address.StartsWith("lobby:"))
		{
			return "Steam";
		}
		if (address.StartsWith("code:"))
		{
			return MpStrings.Get("mp_session_word");
		}
		return address;
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this, closeOnClick: false);
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 0.25f;
		try
		{
			Refresh();
		}
		catch (Exception ex)
		{
			MpLog.Error($"JoinFlow refresh failed: {ex.Message}");
		}
	}

	// версии хоста известны с первого его ответа: до этого — многоточие, а не «совпадают»
	private void RefreshVersions()
	{
		var own = SideVersions.Own;
		var host = new SideVersions(MultiplayerState.HostGameVersion, MultiplayerState.HostBuildId);
		_ownVersionsText.text = own.Text(host);
		_hostVersionsText.text = host.Known ? host.Text(own) : "…";
		_hostVersionsText.color = !host.Known ? new Color32(0x88, 0x88, 0x88, 0xff)
			: host.Matches(own) ? new Color32(0x4f, 0x9a, 0x12, 0xff) : new Color32(0xa8, 0x2a, 0x20, 0xff);
	}

	private void Refresh()
	{
		RefreshVersions();
		float now = Time.realtimeSinceStartup;
		long progressBytes = MultiplayerState.ProgressBytes;
		string statusText = MultiplayerState.StatusText;
		// после отмены с ExitAfterLoad стадия зафиксирована («выйдет после загрузки»):
		// соединение в этой ветке не останавливается, и обновления StatusText (включая
		// выставленный самим OnCancel «mp_cancelled» и поздние сетевые статусы)
		// не должны затирать это сообщение до конца жизни окна
		if (!_exitAfterLoad && !string.Equals(statusText, _lastStage, StringComparison.Ordinal))
		{
			_lastStage = statusText;
			_stageText.text = statusText ?? "";
			bool prominent = IsLobbyErrorStatus(statusText);
			_stageText.fontSize = prominent ? Mathf.RoundToInt(_stageBaseFontSize * 1.5f) : _stageBaseFontSize;
			_stageText.color = prominent
				? new Color32(0xa8, 0x2a, 0x20, 0xff) : new Color32(0x55, 0x55, 0x55, 0xff);
			_stageText.fontStyle = prominent ? FontStyle.Bold : FontStyle.Normal;
		}
		long totalBytes = MultiplayerState.TotalBytes;
		bool hasProgress = false;
		float progress = 0f;
		if (totalBytes > 0 && progressBytes > 0)
		{
			progress = Mathf.Clamp01(progressBytes / (float)totalBytes);
			hasProgress = true;
		}
		else if (MultiplayerState.Progress >= 0)
		{
			progress = MultiplayerState.Progress / 100f;
			hasProgress = true;
		}
		_progressText.text = hasProgress ? $"{Mathf.RoundToInt(progress * 100f)}%" : "";
		if (_progressFill != null)
		{
			_progressFill.anchorMax = new Vector2(hasProgress ? progress : 0f, 1f);
		}
		string stallText = "";
		float lastProgressAt = MultiplayerState.LastProgressAt;
		// свежее известие хоста уже стоит в строке этапа: «нет движения» и «Повторить» рядом с ним
		// подбивали бы оборвать вход, который идёт
		if (lastProgressAt > 0f && !MultiplayerState.JoinCancelled && !HostKeepsInTouch())
		{
			if (MultiplayerState.ProgressBytes == 0 && now - lastProgressAt <= 60f)
			{
				stallText = MpStrings.Get("mp_ss_preparing");
			}
			else if (now - lastProgressAt > 4f)
			{
				stallText = MpStrings.Get("mp_no_progress", (int)(now - lastProgressAt));
			}
		}
		_stallText.text = stallText;
		_stallText.color = string.IsNullOrEmpty(stallText) ? MpUi.TextColor : MpUi.WarnColor;
		if (_retryGo != null)
		{
			bool problem = _cancelled || !string.IsNullOrEmpty(stallText);
			_retryGo.SetActive(problem && !string.IsNullOrEmpty(_address));
			_detailsGo.SetActive(problem);
		}
		if (_detailsText != null && _detailsShown)
		{
			string cancelledNote = _cancelled ? MpStrings.Get("mp_details_cancelled") : "";
			_detailsText.text =
				$"{MpStrings.Get("mp_details_attempt", _attemptId)}  ·  "
					+ $"{MpStrings.Get("mp_protocol")} v{MpLog.Version} "
					+ $"({MpLog.ModVersion}){MpStrings.Get("mp_details_bytes", progressBytes, totalBytes)}{cancelledNote}";
		}
	}

	private static bool HostKeepsInTouch()
	{
		return SessionController.State == SessionState.Connecting && MultiplayerState.HostSignalAge < 10.0;
	}

	private static bool IsLobbyErrorStatus(string statusText)
	{
		if (string.IsNullOrEmpty(statusText))
		{
			return false;
		}
		string[] keys = { "mp_lobby_not_found", "mp_lobby_join_failed", "mp_lobby_build_mismatch" };
		for (int i = 0; i < keys.Length; i++)
		{
			string template = MpStrings.Get(keys[i], "\u0001", "\u0001");
			int marker = template.IndexOf('\u0001');
			if (marker > 0
				? statusText.StartsWith(template.Substring(0, marker), StringComparison.Ordinal)
				: string.Equals(statusText, template, StringComparison.Ordinal))
			{
				return true;
			}
		}
		return false;
	}

	// Сессию входа могла создать ДРУГАЯ копия сборки: Steam-входы идут через слот
	// BeginSteamJoin в копии текущего меню, а это окно всегда живёт в первой копии
	// (MpUiRoute) — её статик MainMenuEntry.Net при таком входе null, и Stop не доходит
	// до живого соединения. Состояние NetSession целиком лежит в AppDomain-слотах
	// (IsActive/генерация/PeerClosers/Listener/outbox), составные мутации Stop идут под
	// общим GenLock, поэтому чужую сессию останавливаем свежей обёрткой — это тот же
	// NetSession.Stop по тому же общему состоянию (свою обёртку Stop и так гонял по
	// общим слотам, различий в поведении нет).
	private static void StopJoinSession()
	{
		var ownNet = MainMenuEntry.Net;
		if (ownNet != null)
		{
			ownNet.Stop();
			return;
		}
		if (SessionController.Role == SessionRole.Client)
		{
			new NetSession().Stop();
		}
	}

	private void OnRetry()
	{
		string retryAddress = _address;
		if (!string.IsNullOrEmpty(retryAddress) && !IsSteamAddress(retryAddress))
		{
			MpConfirmDialogs.ShowLanJoinWarning(RetryConfirmed);
			return;
		}
		RetryConfirmed();
	}

	private static bool IsSteamAddress(string address)
	{
		return address.StartsWith("steam:", StringComparison.OrdinalIgnoreCase)
			|| address.StartsWith("code:", StringComparison.OrdinalIgnoreCase)
			|| address.StartsWith("lobby:", StringComparison.OrdinalIgnoreCase);
	}

	private void RetryConfirmed()
	{
		try
		{
			string address = _address;
			Close();
			if (!string.IsNullOrEmpty(address))
			{
				MultiplayerState.JoinCancelled = true;
				SteamLobby.InvalidateLobbyAttempt();
				try
				{
					StopJoinSession();
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"JoinFlowWindow.OnRetry: Net.Stop failed: {ex.Message}");
				}
				MultiplayerState.JoinAttemptId = null;
				if (address.StartsWith("steam:") && ulong.TryParse(address.Substring(6), out var steamId))
				{
					SteamLobby.JoinBySteamId(steamId, "retry");
				}
				else if (address.StartsWith("code:"))
				{
					SteamLobby.JoinByCode(address.Substring(5));
				}
				else if (address.StartsWith("lobby:") && ulong.TryParse(address.Substring(6), out ulong lobbyId))
				{
					SteamLobby.JoinByLobbyId(lobbyId, "retry");
				}
				else
				{
					MainMenuFrame_AddMenuItems_Patch.JoinByAddress(address);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"JoinFlow retry failed: {ex.Message}");
		}
	}

	private void OnDetails()
	{
		_detailsShown = !_detailsShown;
		if (!_detailsShown && _detailsText != null)
		{
			_detailsText.text = "";
		}
	}

	// Крестик заголовка, Escape и «закрыть все окна» движок ведёт через TryClose
	// (Window.TryClose → Close), а наш Closed-обработчик только обнуляет Current:
	// без перекрытия эти пути закрывали бы окно мимо OnCancel, и попытка входа
	// продолжала бы качать сейв и загрузила мир без окна и без возможности отмены.
	// Программные закрытия (OpenCore, OnRetry, финальный Close самого OnCancel)
	// зовут Close напрямую и сюда не попадают — рекурсии нет.
	public override void TryClose()
	{
		OnCancel();
	}

	private void OnCancel()
	{
		try
		{
			MultiplayerState.JoinCancelled = true;
			_cancelled = true;
			MultiplayerState.StatusText = MpStrings.Get("mp_cancelled");
			MultiplayerState.Progress = -1;
			SteamLobby.InvalidateLobbyAttempt();
			// флаг читаем ровно один раз: слот мутабелен и ставится сетевым путём
			// (SaveSync при поздней отмене), два отдельных чтения по обе стороны
			// StopJoinSession могли развалить решение «стоп vs выход после загрузки»
			if (MultiplayerState.ExitAfterLoad)
			{
				// пин стадии: без флага ближайший тик Refresh (≤0.25 с) видел бы
				// StatusText «mp_cancelled» ≠ _lastStage и затирал надпись
				_exitAfterLoad = true;
				_stageText.text = MpStrings.Get("mp_exit_after_load");
				MpLog.Info($"JoinFlow: отмена попытки {_attemptId} — выход после загрузки");
				return;
			}
			try
			{
				StopJoinSession();
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"JoinFlowWindow.OnCancel: Net.Stop failed (#2): {ex.Message}");
			}
			try
			{
				ModEntry.Net?.Stop();
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"JoinFlowWindow.OnCancel: Net.Stop failed: {ex.Message}");
			}
			// Роль гостя, поставленная началом входа, снимается вместе с сетью: с ней меню
			// считало сессию живой — стирало намерение хоста и игнорировало приглашения
			try
			{
				SessionController.Transition(SessionRole.Off, SessionState.Solo, "join cancelled");
			}
			catch (Exception ex)
			{
				MpLog.Error($"JoinFlowWindow.OnCancel: role reset failed: {ex.Message}");
			}
			MpLog.Info($"JoinFlow: отмена попытки {_attemptId}");
			Close();
		}
		catch (Exception ex)
		{
			MpLog.Error($"JoinFlow cancel failed: {ex.Message}");
		}
	}

}

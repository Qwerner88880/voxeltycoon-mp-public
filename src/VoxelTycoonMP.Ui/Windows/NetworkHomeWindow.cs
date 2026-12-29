using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Modding;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP.Ui;

// Главное окно мультиплеера в меню: создать игру, подключиться по адресу, найденные и недавние сессии.
public class NetworkHomeWindow : TabbedRichWindow
{
	private float _nextRefresh;

	private bool _intentHandoff;

	private static GameSettingsWindow _openGenerator;

	private Transform _pageView;

	private Transform _rowsRoot;

	private bool _recentExpanded;

	private string _lastPageSignature = "";

	public static void Open()
	{
		// меню со второй загрузки бежит из поздней копии сборки — окно создаём только из первой (см. MpUiRoute)
		MpUiRoute.Route("OpenHome", OpenCore);
	}

	internal static void OpenCore()
	{
		var openWindow = UIManager.Current.FindWindow<NetworkHomeWindow>();
		if (openWindow != null)
		{
			openWindow.Show();
			return;
		}
		var created = UIManager.Current.CreateFrame<NetworkHomeWindow>(0);
		created.Initialize();
		created.Show();
	}

	protected void Initialize()
	{
		Title = MpStrings.Get("mp_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(620f));
		Height = Constraint.Fixed(MpUi.Scaled(340f));
		_pageView = MpUi.MakePage(this, S.Overview, background: PlayersWindow.PartyBackground);
		if (_pageView != null)
		{
			_rowsRoot = LayoutHelper.AddUIChild(_pageView, "HomeRows").transform;
			LayoutHelper.MakeLayoutGroup(_rowsRoot, (LayoutHelper.Orientation)1,
				new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.UpperLeft,
				LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		}
		VisibilityChanged += OnVisibility;
		Closed += () =>
		{
			if (!_intentHandoff)
			{
				SessionController.ClearHostIntent("window closed before load");
			}
		};
		RebuildPage();
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this, closeOnClick: false);
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (Time.unscaledTime <= _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 2f;
		try
		{
			// Сигнатуру считает сам RebuildPage (один раз за такт): по ней он выходит
			// без работы, пока не изменились сессии/адрес/интент/обратный отсчёт.
			RebuildPage();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.OnUpdate failed: {ex.Message}");
		}
	}

	private void OnVisibility(bool visible)
	{
		if (visible)
		{
			RebuildPage();
		}
	}

	private static string FriendsSignature()
	{
		string signature = "";
		foreach (var friend in SteamLobby.GetFriendLobbies())
		{
			signature = $"{signature}{friend.LobbyId};";
		}
		return signature;
	}

	private string PageSignature()
	{
		try
		{
			var peerInfos = GetFoundPeers();
			int peerCount = peerInfos.Count;
			string peerList = "";
			var peerLines = new List<string>(peerCount);
			foreach (var peer in peerInfos)
			{
				peerLines.Add($"{peer.DisplayName};{peer.Address}");
			}
			peerLines.Sort(StringComparer.Ordinal);
			foreach (string peerLine in peerLines)
			{
				peerList = $"{peerList}{peerLine};";
			}
			float reconnectMenuUntil = MultiplayerState.ReconnectMenuUntil;
			int reconnectLeft = (reconnectMenuUntil > 0f && Time.realtimeSinceStartup < reconnectMenuUntil)
				? ((int)(reconnectMenuUntil - Time.realtimeSinceStartup))
				: (-1);
			return $"{(SessionController.HasHostIntent ? 1 : 0)}|{MpSettings.Data.RecentHosts.Count}|"
				+ $"{reconnectLeft}|{peerList}|{MpSettings.DisplayName}|{(_recentExpanded ? 1 : 0)}|{FriendsSignature()}|"
				+ $"{MpUpdateChecker.Revision}|{MpUpdateChecker.LatestVersion}|{MpUpdateChecker.LatestProtocol}";
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.PageSignature failed: {ex.Message}");
			// при ошибке — последняя известная: без прыжков «?↔норма» и лишних пересборок
			return _lastPageSignature ?? "";
		}
	}

	/// <summary>Один экран: сверху главные действия, ниже найденные и недавние, редкое свёрнуто.</summary>
	private void RebuildPage()
	{
		var rowsRoot = _rowsRoot;
		if (rowsRoot == null)
		{
			return;
		}
		string signature = PageSignature();
		if (signature == _lastPageSignature && rowsRoot.childCount > 0)
		{
			return;
		}
		_lastPageSignature = signature;
		bool showUpdate = MpUpdateChecker.IsNewerAvailable(out bool protocolMismatch);
		bool showBackups = HasBackups();
		// строка про запасные копии есть не всегда, под неё нужна своя высота
		Height = Constraint.Fixed(MpUi.Scaled((showUpdate ? (protocolMismatch ? 415f : 395f) : 340f) + (showBackups ? 46f : 0f)));
		MpLog.Dbg("UI rebuild NetworkHome");
		for (int i = rowsRoot.childCount - 1; i >= 0; i--)
		{
			Destroy(rowsRoot.GetChild(i).gameObject);
		}
		AddReconnectButton(rowsRoot);
		if (showUpdate)
		{
			AddUpdateNotice(rowsRoot);
		}
		AddStartSection(rowsRoot, showBackups);
		AddFoundSessions(rowsRoot);
		AddRecentHosts(rowsRoot);
		AddIdentityFooter(AddHomeCard(rowsRoot, "HomeProfile"));
	}

	// «Вернуться к последнему хосту» — пока не истёк срок предложения после разрыва.
	private void AddReconnectButton(Transform root)
	{
		try
		{
			float reconnectMenuUntil = MultiplayerState.ReconnectMenuUntil;
			string host = MultiplayerState.ReconnectMenuHost;
			if (!string.IsNullOrEmpty(host) && Time.realtimeSinceStartup < reconnectMenuUntil)
			{
				int secondsLeft = Math.Max(0, (int)(reconnectMenuUntil - Time.realtimeSinceStartup));
				AddHomeButton(root, "Reconnect", MpStrings.Get("mp_reconnect_last", host, secondsLeft),
					PlayersWindow.PartyButtonKind.Primary, () =>
				{
					string reconnectHost = host;
					MpConfirmDialogs.ShowLanJoinWarning(() =>
					{
						MultiplayerState.ReconnectMenuUntil = 0f;
						JoinByAddressConfirmed(reconnectHost, reconnectHost);
					});
				}).gameObject.GetComponent<LayoutElement>().flexibleWidth = 1f;
			}
			else if (!string.IsNullOrEmpty(host))
			{
				MultiplayerState.ReconnectMenuHost = null;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.AddReconnectButton failed near AddMpButton: {ex.Message}");
		}
	}

	private void AddUpdateNotice(Transform root)
	{
		try
		{
			string text = MpStrings.Get("mp_update_available", MpUpdateChecker.LatestVersion, MpLog.ModVersion);
			if (MpUpdateChecker.IsNewerAvailable(out bool protocolMismatch) && protocolMismatch)
			{
				text += "\n" + MpStrings.Get("mp_update_protocol_note");
			}
			var go = LayoutHelper.AddUIChild(root, "HomeUpdateNotice");
			var panel = go.AddComponent<Panel>();
			panel.CornersType = PanelCornerType.Round10;
			panel.color = new Color32(0xff, 0xf7, 0xe0, 0xff);
			panel.raycastTarget = false;
			go.AddComponent<LayoutElement>().flexibleWidth = 1f;
			LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)MpUi.Scaled(16f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
				MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			var accentGo = LayoutHelper.AddUIChild(go.transform, "HomeUpdateAccent");
			var accent = accentGo.AddComponent<Panel>();
			accent.CornersType = PanelCornerType.Round3;
			accent.color = new Color32(0xe0, 0xa4, 0x37, 0xff);
			accent.raycastTarget = false;
			var accentLayout = accentGo.AddComponent<LayoutElement>();
			accentLayout.preferredWidth = MpUi.Scaled(4f);
			accentLayout.minWidth = accentLayout.preferredWidth;
			accentLayout.preferredHeight = MpUi.Scaled(28f);
			accentLayout.minHeight = accentLayout.preferredHeight;
			accentLayout.flexibleWidth = 0f;
			var label = MpUi.MakeText(go.transform, text, 12, new Color32(0x42, 0x34, 0x19, 0xff), bold: true);
			label.alignment = TextAnchor.MiddleLeft;
			label.horizontalOverflow = HorizontalWrapMode.Wrap;
			label.verticalOverflow = VerticalWrapMode.Overflow;
			label.raycastTarget = false;
			label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			AddHomeButton(go.transform, "OpenUpdateWorkshop", MpStrings.Get("mp_update_open_workshop"),
				PlayersWindow.PartyButtonKind.Secondary, () => Application.OpenURL(MpUpdateChecker.WorkshopUrl));
		}
		catch (Exception ex)
		{
			MpLog.Error($"NetworkHomeWindow.AddUpdateNotice failed: {ex.Message}");
		}
	}

	// Главное: создать мир или загрузить сейв (две кнопки в ряд), войти к другу по коду.
	private void AddStartSection(Transform root, bool showBackups)
	{
		var card = AddHomeCard(root, "HomeStart");
		LayoutHelper.MakeLayoutGroup(card, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f)),
			MpUi.Scaled(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddHomeActionRow(card, "mp_home_create", "mp_home_create_hint", HomeActionStyle.Accent, HostNewWorld);
		AddHomeActionRow(card, "mp_home_load", "mp_home_load_hint", HomeActionStyle.Normal, LoadWorld);
		if (showBackups)
		{
			AddHomeActionRow(card, "mp_backups_open", "mp_backups_open_hint", HomeActionStyle.Normal,
				() => MpConfirmDialogs.ShowLanHostWarning(() => PartyBackupsWindow.Open()));
		}
		if (SteamSnsTransport.SteamAvailable)
		{
			AddHomeActionRow(card, "mp_connect_open", "mp_home_connect_hint", HomeActionStyle.Normal, GuestConnectWindow.Open);
		}
		if (SessionController.HasHostIntent)
		{
			var tip = MpUi.MakeText(card, MpStrings.Get("mp_net_intent_on"), 11, MpUi.WarnColor);
			tip.alignment = TextAnchor.MiddleLeft;
			tip.horizontalOverflow = HorizontalWrapMode.Wrap;
			var cancel = AddHomeButton(card, "CancelHostIntent", MpStrings.Get("mp_net_intent_cancel"), PlayersWindow.PartyButtonKind.Soft, () =>
			{
				SessionController.ClearHostIntent("menu cancel");
				RebuildPage();
			});
			cancel.GetComponent<LayoutElement>().flexibleWidth = 1f;
		}
	}

	private static bool HasBackups()
	{
		try
		{
			return PartyBackups.List(MpWorldSave.BackupsDirectory).Count > 0;
		}
		catch (Exception ex)
		{
			MpLog.Error($"PARTY-BACKUP: the list is unavailable: {ex.Message}");
			return false;
		}
	}

	private enum HomeActionStyle
	{
		Accent,
		Normal,
	}

	private static void AddHomeActionRow(Transform parent, string labelKey, string hintKey, HomeActionStyle style, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, labelKey);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = style == HomeActionStyle.Accent
			? new Color32(0xed, 0xf4, 0xe3, 0xff) : new Color32(0xf2, 0xf2, 0xf2, 0xff);
		var rowLayout = go.AddComponent<LayoutElement>();
		rowLayout.minHeight = MpUi.Scaled(42f);
		rowLayout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(7f), (int)MpUi.Scaled(7f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var column = LayoutHelper.AddUIChild(go.transform, "HomeActionText");
		LayoutHelper.MakeLayoutGroup(column.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		column.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var title = MpUi.MakeText(column.transform, MpStrings.Get(labelKey), 12, PlayersWindow.PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		var hint = MpUi.MakeText(column.transform, MpStrings.Get(hintKey), 10, PlayersWindow.PartyMuted);
		hint.alignment = TextAnchor.MiddleLeft;
		hint.horizontalOverflow = HorizontalWrapMode.Overflow;
		var arrow = MpUi.MakeText(go.transform, "›", 18, style == HomeActionStyle.Accent
			? new Color32(0x5c, 0x7a, 0x2a, 0xff) : PlayersWindow.PartyMuted);
		arrow.alignment = TextAnchor.MiddleRight;
		arrow.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick());
	}

	private static Transform AddHomeCard(Transform parent, string name)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PlayersWindow.PartyWhite;
		go.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return go.transform;
	}

	private static ButtonEx AddHomeButton(Transform parent, string name, string label, PlayersWindow.PartyButtonKind kind, Action onClick)
	{
		return PlayersWindow.AddPartyButton(parent, name, label, kind, onClick);
	}

	private static void AddHomeSection(Transform parent, string label)
	{
		var row = LayoutHelper.AddUIChild(parent, "HomeSection");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(2f), 0, (int)MpUi.Scaled(4f), 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = MpUi.MakeText(row.transform, label, 10, PlayersWindow.PartyMuted, bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void LoadWorld()
	{
		MpConfirmDialogs.ShowLanHostWarning(LoadWorldConfirmed);
	}

	private void LoadWorldConfirmed()
	{
		SessionController.SetHostIntent("coop");
		_intentHandoff = true;
		Close();
		var loadWindow = LoadGameWindow.Create();
		HookNativeWindowClosed(loadWindow);
		loadWindow.Show();
	}

	// «Создать игру»: запомнить намерение хостить и открыть штатное окно генерации мира.
	private void HostNewWorld()
	{
		MpConfirmDialogs.ShowLanHostWarning(HostNewWorldConfirmed);
	}

	private void HostNewWorldConfirmed()
	{
		SessionController.SetHostIntent("coop");
		_intentHandoff = true;
		Close();
		try
		{
			LazyManager<MainMenuModLoader>.Current.DisableNotLoadedMods();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.HostNewWorld: DisableNotLoadedMods failed: {ex.Message}");
		}
		try
		{
			if (_openGenerator != null)
			{
				_openGenerator.Close();
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetworkHomeWindow.HostNewWorld: _openGenerator.Close", swallowed);
			_openGenerator = null;
		}
		_openGenerator = GameSettingsWindow.ShowFor(WorldSettings.PreFilled(), true);
		HookNativeWindowClosed(_openGenerator);
	}

	// Найденные LAN-сессии. Окно всегда живёт в ПЕРВОЙ копии сборки (MpUiRoute), а
	// MainMenuEntry.Discovery — статик копии, собравшей текущее меню: после первого
	// входа в мир Discovery первой копии навсегда null (безусловный Deinitialize на
	// смене сцены, Initialize первой копии повторно не выполняется) — без слота
	// LAN-раздел пропадал до перезапуска игры. Живая копия публикует пиры делегатом
	// в AppDomain-слоте (ставится в каждой Initialize — слот всегда указывает на живой
	// Discovery последней копии, паттерн «VTMP.BeginSteamJoin»); данные — только BCL
	// (string[]), экземпляры своих классов между копиями не приводятся. Локальная
	// статика — резерв до первой установки слота (первая постройка меню).
	private const string PeersSlot = "VTMP.UI.DiscoveryPeers";

	private const char PeerFieldSeparator = '\u001F';

	private readonly struct FoundPeer
	{
		public readonly string Address;

		public readonly string DisplayName;

		public FoundPeer(string address, string displayName)
		{
			Address = address;
			DisplayName = displayName;
		}
	}

	private static List<FoundPeer> GetFoundPeers()
	{
		if (SharedState.Raw(PeersSlot) is Func<string[]> slotPeers)
		{
			try
			{
				string[] lines = slotPeers();
				if (lines != null)
				{
					var peers = new List<FoundPeer>(lines.Length);
					foreach (string line in lines)
					{
						int separator = line.IndexOf(PeerFieldSeparator);
						if (separator <= 0)
						{
							continue;
						}
						peers.Add(new FoundPeer(line.Substring(0, separator), line.Substring(separator + 1)));
					}
					return peers;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"NetworkHomeWindow.GetFoundPeers: slot failed: {ex.Message}");
			}
		}
		var result = new List<FoundPeer>();
		var localPeers = MainMenuEntry.Discovery?.GetPeers();
		if (localPeers != null)
		{
			foreach (var peer in localPeers)
			{
				result.Add(new FoundPeer(peer.Address, peer.DisplayName));
			}
		}
		return result;
	}

	// Сессии, найденные в локальной сети: блок появляется, только если они есть.
	private void AddFoundSessions(Transform root)
	{
		try
		{
			bool hasSection = false;
			if (SteamSnsTransport.SteamAvailable)
			{
				var friendLobbies = SteamLobby.GetFriendLobbies();
				for (int i = 0; i < friendLobbies.Count; i++)
				{
					if (!hasSection)
					{
						AddHomeSection(root, MpStrings.Get("mp_found_sessions"));
						hasSection = true;
					}
					var captured = friendLobbies[i];
					var friendJoin = AddHomeButton(root, $"FriendLobby{i}", MpStrings.Get("mp_friend_join", captured.FriendName), PlayersWindow.PartyButtonKind.WideSecondary, () =>
					{
						try
						{
							Close();
						}
						catch (Exception ex)
						{
							MpLog.Dbg($"NetworkHomeWindow.AddFoundSessions.Close: {ex.Message}");
						}
						SteamLobby.JoinByLobbyId(captured.LobbyId, captured.FriendName);
					});
					friendJoin.GetComponent<LayoutElement>().flexibleWidth = 1f;
				}
			}
			var peerInfos = GetFoundPeers();
			for (int i = 0; i < peerInfos.Count; i++)
			{
				if (!hasSection)
				{
					AddHomeSection(root, MpStrings.Get("mp_found_sessions"));
					hasSection = true;
				}
				var captured = peerInfos[i];
				string sessionName = string.IsNullOrEmpty(captured.DisplayName) ? MpStrings.Get("mp_session_word") : captured.DisplayName;
				var lanJoin = AddHomeButton(root, $"LanSession{i}", MpStrings.Get("mp_lan_session", sessionName), PlayersWindow.PartyButtonKind.WideSecondary, () => JoinByAddress(captured.Address, captured.DisplayName));
				lanJoin.GetComponent<LayoutElement>().flexibleWidth = 1f;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.AddFoundSessions failed: {ex.Message}");
		}
	}

	private void AddRecentHosts(Transform root)
	{
		var recentHosts = MpSettings.Data.RecentHosts;
		if (recentHosts.Count == 0)
		{
			return;
		}
		AddHomeSection(root, MpStrings.Get("mp_recent_games"));
		const int Shown = 3;
		int count = _recentExpanded ? recentHosts.Count : Math.Min(Shown, recentHosts.Count);
		for (int i = 0; i < count; i++)
		{
			AddRecentButton(root, recentHosts[i]);
		}
		if (recentHosts.Count > Shown)
		{
			var more = AddHomeButton(root, "RecentMore", MpStrings.Get("mp_recent_all", recentHosts.Count - Shown), PlayersWindow.PartyButtonKind.Soft, () =>
			{
				_recentExpanded = !_recentExpanded;
				RebuildPage();
			});
			more.GetComponent<LayoutElement>().flexibleWidth = 1f;
		}
	}

	private void AddRecentButton(Transform root, MpSettings.RecentHost recent)
	{
		string hostAddress = recent.Address;
		string name = string.IsNullOrEmpty(recent.HostName) ? MpStrings.Get("mp_session_word") : recent.HostName;
		var recentJoin = AddHomeButton(root, "RecentHost", $"{name} · {recent.LastAt}", PlayersWindow.PartyButtonKind.WideSecondary, () => JoinByAddress(hostAddress, recent.HostName));
		recentJoin.GetComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddIdentityFooter(Transform card)
	{
		LayoutHelper.MakeLayoutGroup(card, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(12f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var textCol = LayoutHelper.AddUIChild(card, "ProfileText");
		LayoutHelper.MakeLayoutGroup(textCol.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		textCol.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string playerName = MpSettings.DisplayName;
		var caption = MpUi.MakeText(textCol.transform, MpStrings.Get("mp_home_profile"), 9, PlayersWindow.PartyMuted, bold: true);
		caption.alignment = TextAnchor.MiddleLeft;
		caption.horizontalOverflow = HorizontalWrapMode.Overflow;
		var name = MpUi.MakeText(textCol.transform, MpUi.Ellipsis(playerName, 24), 14, PlayersWindow.PartyText, true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		AddHomeButton(card, "EditName", MpStrings.Get("mp_home_edit"), PlayersWindow.PartyButtonKind.Soft, () =>
		{
			MpTextPromptWindow.ShowName(playerName, value =>
			{
				MpSettings.SetPlayerName(value);
				RebuildPage();
			});
		});
		AddHomeButton(card, "OpenSettings", MpStrings.Get("mp_settings_short"), PlayersWindow.PartyButtonKind.Secondary, () => MpSettingsWindow.Open());
	}

	private static void HookNativeWindowClosed(Frame window)
	{
		try
		{
			window.Closed += () =>
			{
				if (SessionController.HasHostIntent && SessionController.LoadAttemptAt < SessionController.HostIntentAt)
				{
					SessionController.ClearHostIntent("native window closed before load");
					MultiplayerState.RunOnMainThread(Open);
				}
			};
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"HookNativeWindowClosed failed: {ex.Message}");
		}
	}

	private void JoinByAddress(string address, string hostName)
	{
		MpConfirmDialogs.ShowLanJoinWarning(() => JoinByAddressConfirmed(address, hostName));
	}

	private void JoinByAddressConfirmed(string address, string hostName)
	{
		try
		{
			Close();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NetworkHomeWindow.JoinByAddressConfirmed: this.Close failed: {ex.Message}");
		}
		MainMenuFrame_AddMenuItems_Patch.JoinByAddress(address);
		// вызов выше сам делает RememberHost(address, address) и затёр бы дружественное
		// имя безвозвратно — записываем имя ПОСЛЕ него, уже правильное
		MpSettings.RememberHost(address, hostName);
	}
}

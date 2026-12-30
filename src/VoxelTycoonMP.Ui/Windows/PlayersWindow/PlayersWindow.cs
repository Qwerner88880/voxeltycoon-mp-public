using System;
using System.Text;
using UnityEngine;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Окно игроков и сессии (открывается из HUD): создание вкладок и их перестроение при изменении данных.
public partial class PlayersWindow : TabbedRichWindow
{
	private bool _initialized;

	private Transform _playersRoot;

	private Transform _permissionsRoot;

	private Transform _sessionRoot;

	private Transform _companyRoot;

	private Transform _contractsRoot;

	private Transform _chronicleRoot;

	private int _chronicleTabIndex = -1;

	private int _heightTab = -1;

	// режим, под который собран набор вкладок (Initialize): расхождение с текущим
	// режимом = окно надо пересоздать (см. OnUpdate)
	private bool _tabsForSeparate;

	private float _nextRefresh;

	// поле окна, а не статика: мир, закрытый вместе с диалогом, оставлял бы кнопки нового окна мёртвыми
	private bool _dialogOpen;

	internal static Color PartyBackground => new Color32(0xe5, 0xe5, 0xe5, 0xff);

	public static void Open()
	{
		var window = MpUi.Open<PlayersWindow>(0);
		if (window != null)
		{
			if (!window._initialized)
			{
				window.Initialize();
			}
			window.Show();
		}
	}

	private void Initialize()
	{
		_initialized = true;
		_tabsForSeparate = CompanyRegistry.IsSeparate;
		Title = MpStrings.Get("mp_party_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(600f));
		Height = Constraint.Fixed(MpUi.Scaled(260f));
		_playersRoot = CreateRawTab(MpStrings.Get("mp_tab_players"));
		_sessionRoot = CreateRawTab(MpStrings.Get("mp_tab_game"));
		_permissionsRoot = CreateRawTab(MpStrings.Get("mp_tab_rights"));
		if (CompanyRegistry.IsSeparate)
		{
			_companyRoot = CreateRawTab(MpStrings.Get("mp_tab_company"));
			CreateContractsTab(MpStrings.Get("mp_tab_contracts"));
		}
		_chronicleTabIndex = 3 + (CompanyRegistry.IsSeparate ? 2 : 0);
		_chronicleRoot = CreateRawTab(MpStrings.Get("mp_tab_history"));
		VisibilityChanged += OnVisibility;
		RebuildAll();
	}

	private Transform CreateRawTab(string name)
	{
		var tabPage = MpUi.MakePage(this, name, background: PartyBackground);
		if (tabPage == null)
		{
			return null;
		}
		var rows = LayoutHelper.AddUIChild(tabPage, $"{name}Rows").transform;
		LayoutHelper.MakeLayoutGroup(rows, (LayoutHelper.Orientation)1,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(3f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		return rows;
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this);
	}

	private void OnVisibility(bool visible)
	{
		if (visible)
		{
			RebuildAll();
		}
	}

	private void RebuildAll()
	{
		RebuildPlayers();
		RebuildPermissions();
		RebuildSession();
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		UpdateTabHeight();
		if (UpdateContractsView())
		{
			return;
		}
		// СМЕНА РЕЖИМА ПРИ ОТКРЫТОМ ОКНЕ: состав
		// вкладок и _chronicleTabIndex фиксируются в Initialize — при coop->separate
		// вкладка «Предприятие» не появлялась до переоткрытия, при обратном переходе
		// оставалась мёртвой. MpUi.Open переиспользует живое окно, поэтому
		// пересоздаём экземпляр принудительно
		if (CompanyRegistry.IsSeparate != _tabsForSeparate)
		{
			try
			{
				// Close() — штатный путь (UIManager.Detach): окно синхронно уходит
				// из UIManager._frames и поднимает Closed, которым закрывается
				// и оверлей затемнения из Prepare (прямой Destroy оставлял бы
				// «зомби» в _frames и вечное затемнение). Open() отложен, а не
				// из собственного OnUpdate: даже если насос очереди сработает
				// в этом же кадре, FindWindow закрываемый экземпляр уже не найдёт
				MultiplayerState.RunOnMainThread(() =>
				{
					Open();
				});
				Close();
			}
			catch (Exception exMode)
			{
				MpLog.Dbg($"PlayersWindow mode-recreate close: {exMode.Message}");
			}
			return;
		}
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 1f;
		try
		{
			if (SelectedTab == 0)
			{
				RebuildPlayers();
			}
			else if (SelectedTab == 1)
			{
				RebuildSession();
			}
			else if (SelectedTab == 2)
			{
				RebuildPermissions();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PlayersWindow refresh failed: {ex.Message}");
		}
		if (_companyRoot != null && CompanyRegistry.IsSeparate && SelectedTab == 3)
		{
			// как у «Контрактов»/«Летописи» ниже: вне внутреннего try RebuildCompanyTab
			// остаются Clear/запись сигнатуры — без обёртки исключение сорвало бы
			// апдейт остальных окон кадра в UIManager.Update
			try
			{
				RebuildCompanyTab();
			}
			catch (Exception ex)
			{
				MpLog.Error($"RebuildCompanyTab failed: {ex.Message}");
			}
		}
		if (_contractsRoot != null && CompanyRegistry.IsSeparate && SelectedTab == 4)
		{
			try
			{
				RebuildContractsTab();
			}
			catch (Exception ex)
			{
				MpLog.Error($"RebuildContractsTab failed: {ex.Message}");
			}
		}
		if (_chronicleRoot != null && SelectedTab == _chronicleTabIndex)
		{
			try
			{
				RebuildChronicle();
			}
			catch (Exception ex)
			{
				MpLog.Error($"RebuildChronicle failed: {ex.Message}");
			}
		}
	}

	private static float TabHeightFor(int tab)
	{
		if (tab == 0)
		{
			return 260f;
		}
		if (tab == 1)
		{
			return 590f;
		}
		if (tab == 2)
		{
			return 520f;
		}
		if (CompanyRegistry.IsSeparate && (tab == 3 || tab == 4))
		{
			return 430f;
		}
		return 520f;
	}

	private void UpdateTabHeight()
	{
		if (SelectedTab >= 0 && SelectedTab != _heightTab)
		{
			_heightTab = SelectedTab;
			Height = Constraint.Fixed(MpUi.Scaled(TabHeightFor(SelectedTab)));
		}
	}

	private static string BuildSessionSignature()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return "off";
			}
			var signature = new StringBuilder();
			signature.Append(SteamLobby.JoinCode ?? "").Append('|');
			signature.Append(ModEntry.Net.HostPort).Append('|');
			signature.Append(MpMeta.Current.AutosaveMinutes).Append('|');
			// смена AcceptSaveRequests хостом рассылается и применяется, но без флага
			// в сигнатуре кнопка «запросить сохранение»/подсказка оставались устаревшими
			// (переоткрытие окна тоже не помогало — сигнатура экземпляра не менялась)
			signature.Append(MpMeta.Current.AcceptSaveRequests ? 1 : 0).Append('|');
			signature.Append(MpMeta.SavedAtLocalShort() ?? "").Append('|');
			signature.Append(net.IsHost ? 1 : 0).Append(net.IsConnected ? 1 : 0).Append('|');
			signature.Append(PlayerRegistry.Players.Count).Append('|');
			signature.Append(WorldSyncStats.StatusCode()).Append('|').Append(WorldSyncStats.Current.DifferingZones).Append('|');
			signature.Append(CompanyRegistry.Mode).Append('|');
			// Count без аллокаций: Snapshot() ради одного числа копировал бы весь список под локом
			signature.Append(SessionWhitelist.Enabled ? 1 : 0).Append(':').Append(SessionWhitelist.Count);
			// disconnect-эпизод: без него кнопка «продолжить без игрока» не появлялась
			// при обрыве гостя и не исчезала при отпускании паузы
			signature.Append('|').Append(ModEntry.PausedForDisconnect ? 1 : 0);
			return signature.ToString();
		}
		catch (Exception ex)
		{
			// сигнатура детекта изменений окна: err просто пересоздаст окно чаще
			MpLog.Swallowed("PlayersWindow.BuildSessionSignature", ex);
			return "err";
		}
	}

	private static string BuildPermissionsSignature()
	{
		try
		{
			// ВСЕ 11 полей Permissions: сигнатура из 8 пропускала Research/RegionLicense/
			// Finance — переключение не перестраивало вкладку, а захваченный value кнопки
			// продолжал применять старое отрицание (вернуть право через окно было нельзя)
			return $"{Permissions.Buildings},{Permissions.Tracks},{Permissions.Demolish},{Permissions.Vehicles},"
				+ $"{Permissions.Terrain},{Permissions.Electrification},{Permissions.Research},"
				+ $"{Permissions.RegionLicense},{Permissions.Finance},{Permissions.OwnCompanyOnly},"
				+ $"{Permissions.PersonalAuthorshipOnly},{CompanyRegistry.Mode},{(IsHostSafe() ? "H" : "C")}";
		}
		catch (Exception ex)
		{
			// сигнатура детекта изменений окна: err просто пересоздаст окно чаще
			MpLog.Swallowed("PlayersWindow.BuildPermissionsSignature", ex);
			return "err";
		}
	}

	// безопасная проверка «мы хост»: в соло ModEntry.Net == null, а неактивная
	// сессия ролей не имеет (клиент/хост рисуют вкладку «Права» по-разному)
	private static bool IsHostSafe()
	{
		var net = ModEntry.Net;
		return net != null && net.IsActive && net.IsHost;
	}

	private static string BuildCompanySignature()
	{
		try
		{
			var signature = new StringBuilder();
			signature.Append(CompanyClient.MyCompanyGuid ?? "").Append('|');
			for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
			{
				var record = CompanyRegistry.Companies[i];
				var company = CompanyRegistry.GameCompany(record);
				long moneyThousands = company != null ? ((long)(company.Money / 1000f)) : (-1L);
				signature.Append(record.Guid).Append(':')
					.Append(record.Name).Append(':').Append(moneyThousands).Append('|');
			}
			return signature.ToString();
		}
		catch (Exception ex)
		{
			// сигнатура детекта изменений окна: err просто пересоздаст окно чаще
			MpLog.Swallowed("PlayersWindow.BuildCompanySignature", ex);
			return "err";
		}
	}

	private static string BuildPlayersSignature()
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return "off";
		}
		var signature = new StringBuilder();
		foreach (var player in PlayerRegistry.Players)
		{
			signature.Append(player.PlayerId).Append(':').Append(player.Name)
				.Append(':')
				.Append((int)player.State)
				.Append(':')
				.Append(player.PingMs < 0 ? (-1) : (player.PingMs / 100))
				.Append('|');
		}
		return signature.ToString();
	}

	private void AddCaption(Transform root, string text)
	{
		MpUi.MakeText(root, text, 12, MpUi.MutedColor).alignment = TextAnchor.MiddleLeft;
	}

	internal static void CopyToClipboard(string text)
	{
		try
		{
			GUIUtility.systemCopyBuffer = text ?? "";
		}
		catch (Exception ex)
		{
			MpLog.Error($"Clipboard copy failed: {ex.Message}");
		}
	}
}

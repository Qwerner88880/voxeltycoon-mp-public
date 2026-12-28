using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вкладка «Мультиплеер» в окне настроек игры.
public static class MpSettingsTab
{
	private static SettingsWindow _owner;

	private const string ContentHostKey = "VTMP.SettingsTab.ContentHost";

	private static int TabIndex = -1;

	public static void Attach(SettingsWindow window, SettingsControl page)
	{
		_owner = window;
		try
		{
			object tabsObject =
				typeof(TabbedRichWindow).GetProperty("Tabs", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window);
			var tabs = tabsObject as WindowTabs;
			TabIndex = tabs != null ? (tabs.Count - 1) : (-1);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MpSettingsTab.Attach", swallowed);
			TabIndex = -1;
		}
		SharedState.Set(ContentHostKey, page != null ? page.ContentHost : null);
		Refresh();
	}

	public static void Refresh()
	{
		var contentHost = SharedState.Get<Transform>(ContentHostKey);
		if (_owner == null || contentHost == null)
		{
			return;
		}
		try
		{
			Rebuild(contentHost);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MpSettingsTab refresh failed: {ex.Message}");
		}
	}

	public static void Detach(SettingsWindow window)
	{
		if (_owner == window)
		{
			_owner = null;
			SharedState.Set(ContentHostKey, null);
		}
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private static void Rebuild(Transform contentHost)
	{
		for (int i = contentHost.childCount - 1; i >= 0; i--)
		{
			UnityEngine.Object.Destroy(contentHost.GetChild(i).gameObject);
		}
		bool inWorld = Company.Current != null;
		bool isHosting = SessionController.Role == SessionRole.Host && SessionController.State == SessionState.Hosting;
		bool isClient = SessionController.Role == SessionRole.Client;
		bool hasAudience = isHosting && ModEntry.Net != null && ModEntry.Net.HasAudience();
		bool hasGuestCompany = false;
		foreach (var company in CompanyRegistry.Companies)
		{
			if (!company.IsMain)
			{
				hasGuestCompany = true;
				break;
			}
		}
		var rootGo = LayoutHelper.AddUIChild(contentHost, "MpSettingsTabRoot");
		var rootPanel = rootGo.AddComponent<Panel>();
		rootPanel.CornersType = PanelCornerType.Round3;
		rootPanel.color = PlayersWindow.PartyBackground;
		var rootLayout = rootGo.AddComponent<LayoutElement>();
		rootLayout.flexibleWidth = 1f;
		rootLayout.preferredHeight = RefPx(660f);
		rootLayout.minHeight = rootLayout.preferredHeight;
		LayoutHelper.MakeLayoutGroup(rootGo.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), (int)RefPx(10f), (int)RefPx(10f)), RefPx(2f),
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddShareRow(rootGo.transform, inWorld, isHosting, isClient);
		AddModeRow(rootGo.transform, inWorld, isClient, hasAudience, hasGuestCompany);
		AddConnectionRow(rootGo.transform, isHosting, isClient);
		if (isClient)
		{
			AddActionRow(rootGo.transform, MpStrings.Get("mp_exit_session"), MpStrings.Get("mp_settings_leave_btn"), ConfirmLeave);
		}
		else if (isHosting)
		{
			AddActionRow(rootGo.transform, MpStrings.Get("mp_settings_stop_sharing"), MpStrings.Get("mp_settings_stop_btn"), ToggleSharing);
		}
	}

	private static Transform AddRow(Transform parent, string name, Action onClick)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = Color.white;
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(38f);
		layout.minHeight = layout.preferredHeight;
		layout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(8f), 0, 0), RefPx(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		if (onClick != null)
		{
			var button = go.AddComponent<ButtonEx>();
			button.targetGraphic = panel;
			button.onClick.AddListener(() => onClick());
		}
		return go.transform;
	}

	private static Text AddRowLabel(Transform row, string key, Color? color = null)
	{
		var text = RefText(row, MpStrings.Get(key), 13f, color ?? new Color32(0x22, 0x22, 0x22, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		return text;
	}

	private static void AddShareRow(Transform root, bool inWorld, bool isHosting, bool isClient)
	{
		bool enabled = inWorld && !isClient;
		var row = AddRow(root, "MpTabShare", enabled ? ToggleSharing : null);
		AddRowLabel(row, "mp_settings_share", enabled ? (Color?)null : new Color32(0x88, 0x88, 0x88, 0xff));
		MpSettingsWindow.AddSwitch(row, enabled && isHosting);
	}

	private static void AddModeRow(Transform root, bool inWorld, bool isClient, bool hasAudience, bool hasGuestCompany)
	{
		var row = AddRow(root, "MpTabMode", null);
		AddRowLabel(row, "mp_settings_mode");
		bool enabled = inWorld && !isClient && !hasAudience && !hasGuestCompany;
		bool separate = CompanyRegistry.IsSeparate;
		string[] labels = { MpStrings.Get("mp_mode_coop_short"), MpStrings.Get("mp_mode_separate_short") };
		for (int i = 0; i < labels.Length; i++)
		{
			int index = i;
			bool selected = (i == 1) == separate;
			var go = LayoutHelper.AddUIChild(row, "MpTabModeOption");
			var panel = go.AddComponent<Panel>();
			panel.CornersType = PanelCornerType.Round3;
			panel.color = selected ? (enabled ? new Color32(0xe6, 0xf0, 0xd5, 0xff) : new Color32(0xdf, 0xdf, 0xdf, 0xff))
				: new Color32(0xf2, 0xf2, 0xf2, 0xff);
			LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(10f), (int)RefPx(10f), (int)RefPx(3f), (int)RefPx(3f)), 0f,
				TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
			var text = RefText(go.transform, labels[i], 12f,
				selected ? new Color32(0x35, 0x52, 0x1a, 0xff) : new Color32(0x66, 0x66, 0x66, 0xff), bold: selected);
			text.alignment = TextAnchor.MiddleCenter;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			if (enabled && !selected)
			{
				var button = go.AddComponent<ButtonEx>();
				button.targetGraphic = panel;
				button.onClick.AddListener(() =>
				{
					if ((index == 1) != CompanyRegistry.IsSeparate)
					{
						MpConfirmDialogs.ShowModeSwitch(index == 1, TogglePartyMode);
					}
				});
			}
		}
	}

	private static void AddConnectionRow(Transform root, bool isHosting, bool isClient)
	{
		var row = AddRow(root, "MpTabConnection", null);
		AddRowLabel(row, "mp_settings_connection", new Color32(0x77, 0x77, 0x77, 0xff));
		var dotGo = LayoutHelper.AddUIChild(row, "MpTabConnectionDot");
		var dot = dotGo.AddComponent<Panel>();
		dot.CornersType = PanelCornerType.Round3;
		dot.color = isHosting || isClient ? new Color32(0x7c, 0xc5, 0x1f, 0xff) : new Color32(0xc4, 0xc4, 0xc4, 0xff);
		var dotLayout = dotGo.AddComponent<LayoutElement>();
		dotLayout.preferredWidth = RefPx(8f);
		dotLayout.preferredHeight = RefPx(8f);
		dotLayout.minWidth = dotLayout.preferredWidth;
		dotLayout.minHeight = dotLayout.preferredHeight;
		var text = RefText(row, ConnectionText(isHosting, isClient), 12f, new Color32(0x77, 0x77, 0x77, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static string ConnectionText(bool isHosting, bool isClient)
	{
		if (isHosting)
		{
			int guests = Math.Max(0, PlayerRegistry.Players.Count - 1);
			return guests == 0 ? MpStrings.Get("mp_settings_hosting_zero")
				: guests == 1 ? MpStrings.Get("mp_settings_hosting_one") : MpStrings.Get("mp_settings_hosting_many", guests);
		}
		if (isClient)
		{
			string hostName = null;
			foreach (var player in PlayerRegistry.Players)
			{
				if (player.IsHost)
				{
					hostName = player.Name;
					break;
				}
			}
			int rttMs = PingSync.RttMs;
			return $"{hostName ?? "?"} · {(rttMs > 0 ? MpStrings.Get("mp_ping", rttMs) : "—")}";
		}
		return MpStrings.Get("mp_settings_connection_off");
	}

	private static void AddActionRow(Transform root, string label, string buttonLabel, Action onClick)
	{
		var row = AddRow(root, "MpTabAction", null);
		AddRowLabel(row, label, new Color32(0x55, 0x55, 0x55, 0xff));
		var go = LayoutHelper.AddUIChild(row, "MpTabActionButton");
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xc0, 0x39, 0x2b, 0xff);
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var buttonLayout = go.AddComponent<LayoutElement>();
		buttonLayout.preferredHeight = RefPx(26f);
		buttonLayout.minHeight = buttonLayout.preferredHeight;
		var text = RefText(go.transform, buttonLabel, 12f, Color.white, bold: true);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() => onClick());
	}

	public static bool IsAttachedTo(SettingsWindow window)
	{
		if (_owner == window)
		{
			return _owner != null;
		}
		return false;
	}

	public static void OpenSettingsAtMultiplayerTab()
	{
		var window = UIManager.Current.CreateFrame<SettingsWindow>(0);
		if (TabIndex >= 0)
		{
			window.SelectedTab = TabIndex;
		}
		window.Show();
	}

	private static void ConfirmLeave()
	{
		try
		{
			MpConfirmDialogs.ShowLeaveParty(MpStrings.Get("mp_confirm_leave_body"), () =>
			{
				ModEntry.LeaveSession();
			});
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpSettingsTab leave failed: {ex.Message}");
		}
	}

	// coop -> separate тумблером: привязки гостей к главной компании сбрасываются так же,
	// как миграцией по кнопке в окне «Игроки». Без сброса AssignOrProvision возвращал игрока
	// coop-эры в живую компанию хоста — «раздельный» режим для него оставался фиктивным.
	// Хост в привязках не бывает: он играет главной компанией без записи
	private static void DropBindingsToMainForSplit()
	{
		string mainGuid = CompanyRegistry.MainRecord?.Guid;
		if (mainGuid == null)
		{
			return;
		}
		var bindings = CompanyRegistry.Bindings;
		for (int i = bindings.Count - 1; i >= 0; i--)
		{
			if (string.Equals(bindings[i].CompanyGuid, mainGuid, StringComparison.Ordinal))
			{
				MpLog.Info("PARTY split: привязка к главной компании сброшена — при входе игрок получит собственную");
				bindings.RemoveAt(i);
			}
		}
	}

	private static void TogglePartyMode()
	{
		try
		{
			if (Company.Current == null || SessionController.Role == SessionRole.Client)
			{
				return;
			}
			if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && ModEntry.Net.HasAudience())
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_mode_locked_client"));
				return;
			}
			foreach (var company in CompanyRegistry.Companies)
			{
				if (!company.IsMain)
				{
					ModEntry.ShowNotification(MpStrings.Get("mp_mode_locked_migration"));
					return;
				}
			}
			string targetMode = CompanyRegistry.IsSeparate ? "coop" : "separate";
			bool switchingToSeparate = targetMode == "separate" && !CompanyRegistry.IsSeparate;
			// coop -> separate: запись главной компании и сиды готовим ДО фиксации режима
			// (как MpSettingsWindow.SwitchPartyMode); при сбое выходим без смены режима
			// и без персиста
			if (switchingToSeparate && !TryPrepareSeparate())
			{
				return;
			}
			CompanyRegistry.Mode = targetMode;
			// контракты компаний, которых в мире нет, аннулируются без неустойки
			ContractRegistry.AnnulForVanishedCompanies();
			// Правила партии — из мета-файла этого мира: в соло их оттуда никто не читал, а
			// SaveCurrentRules записывает Current целиком, и файл получил бы статическую
			// заготовку (все права гостям, автосейв) вместо настроек хоста — либо правила
			// другого мира, в котором перед этим принимали гостей. Тот же порядок, что у
			// Permissions.PersistToMeta
			string saveFilename = Permissions.MetaSaveFilename;
			if (!string.IsNullOrEmpty(saveFilename))
			{
				MpMeta.LoadOrCreate(saveFilename);
			}
			try
			{
				MpMeta.Current.Mode = targetMode;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MpSettingsTab.TogglePartyMode failed: {ex.Message}");
			}
			if (targetMode == "coop")
			{
				// separate -> coop тумблером из системных настроек: наука главной компании
				// за separate-период жила только в CompanyResearch — сводим в ваниль тем же
				// путём, что и MpSettingsWindow.SwitchPartyMode (иначе она терялась навсегда)
				MergeResearchForCoopToggle();
			}
			MpLog.Info($"PARTY mode switched to {targetMode} (host, no clients, single company)");
			// персистим сразу, как MpSettingsWindow.SwitchPartyMode → PersistRules: иначе новый
			// Mode жил только в памяти, и первый же Permissions.PersistToMeta (смена любого
			// права) перечитывал мета-файл LoadOrCreate-ом и откатывал режим к диску
			if (!string.IsNullOrEmpty(saveFilename) && !MpMeta.SaveCurrentRules(saveFilename))
			{
				// false = мета-файл не записан (контракт SaveCurrentRules): без уведомления
				// переключение действовало бы до перезапуска и молча терялось
				ModEntry.ShowNotification(MpStrings.Get("mp_rules_save_failed"));
			}
			ModEntry.ShowNotification(MpStrings.Get("mp_mode_now",
				CompanyRegistry.IsSeparate ? MpStrings.Get("mp_mode_separate_short") : MpStrings.Get("mp_mode_coop_short")));
			Refresh();
		}
		catch (Exception ex)
		{
			MpLog.Error($"TogglePartyMode failed: {ex.Message}");
		}
	}

	// Подготовка перехода в separate до фиксации режима. false — сбой: без смены режима
	// и без персиста (SaveCurrentRules закрепил бы полуприменённое состояние в мета-файле)
	private static bool TryPrepareSeparate()
	{
		// запись главной компании нужна до посевов: в соло её никто не заводил (EnsureMain
		// зовут старт хостинга и вход гостя), и посевы науки и регионов на переключении не
		// находили в реестре ни одной компании — хост оставался в separate без науки
		// и лицензий до первого гостя
		CompanyRegistry.EnsureMain();
		if (!TrySeedSeparateRules())
		{
			return false;
		}
		DropBindingsToMainForSplit();
		return true;
	}

	// Сиды науки/регионов перед фиксацией separate: без них separate резал бы всё
	// строительство (пустые Licenses у AreaLicensed). false — сбой: без смены режима
	// и без персиста (SaveCurrentRules закрепил бы полуприменённое состояние в мета-файле)
	private static bool TrySeedSeparateRules()
	{
		try
		{
			CompanyResearch.SeedFromGlobalOnSeparation();
			CompanyRegions.SeedFromUnlocked();
			ResearchSync.SendCompanyResearchSync();
			return true;
		}
		catch (Exception exSeed)
		{
			MpLog.Error($"MpSettingsTab seed separate failed: {exSeed.Message}");
			ModEntry.ShowNotification(MpStrings.Get("mp_mode_switch_failed", exSeed.Message));
			Refresh();
			return false;
		}
	}

	// Свод науки главной компании из CompanyResearch в ваниль при возврате в coop
	private static void MergeResearchForCoopToggle()
	{
		try
		{
			string mergeError = ModeMigration.MergeResearchForUiToggle();
			if (mergeError != null)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_mode_switch_failed", MpStrings.Reason(mergeError)));
			}
		}
		catch (Exception exMerge)
		{
			MpLog.Error($"MpSettingsTab merge research: {exMerge.Message}");
		}
	}

	private static void ToggleSharing()
	{
		try
		{
			if (SessionController.Role == SessionRole.Host && SessionController.State == SessionState.Hosting)
			{
				if (ModEntry.Net != null && ModEntry.Net.HasAudience())
				{
					MpConfirmDialogs.ShowStopSharing(() =>
					{
						ModEntry.EndHosting();
					});
				}
				else
				{
					ModEntry.EndHosting();
				}
			}
			else
			{
				MpConfirmDialogs.ShowLanHostWarning(() => ModEntry.BeginHosting("settings toggle"));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MpSettingsTab toggle failed: {ex.Message}");
		}
	}
}

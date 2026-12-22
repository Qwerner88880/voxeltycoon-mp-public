using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вкладка «Контракты»: карточки активных контрактов, доступные к подписанию и чужие.
public partial class PlayersWindow
{
	private string _contractsSignature;

	private string _contractsSearch = "";

	private int _contractsExpandedCityId = -2;

	private int _contractsAutoExpandedCityId = -1;

	private Text _contractsCompanyCount;

	private InputField _contractsSearchInput;

	private static string ItemNameOf(int itemId)
	{
		try
		{
			var items = Manager<AssetLibrary>.Current.GetAll<Item>();
			for (int i = 0; i < items.Count; i++)
			{
				if (items[i] != null && items[i].AssetId == itemId)
				{
					return items[i].DisplayName.ToString();
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("PlayersWindow.ItemNameOf", swallowed);
		}
		return $"#{itemId}";
	}

	private static string CompanyNameOf(string guid)
	{
		return CompanyRegistry.ByGuid(guid)?.Name ?? "?";
	}

	private static string ReasonText(string reason)
	{
		return reason switch
		{
			"slow" => MpStrings.Get("mp_ct_reason_slow"),
			"empty_trucks" => MpStrings.Get("mp_ct_reason_empty_trucks"),
			"gap" => MpStrings.Get("mp_ct_reason_gap"),
			"schedule" => MpStrings.Get("mp_ct_reason_schedule"),
			"stock_low" => MpStrings.Get("mp_ct_reason_stock_low"),
			"stock_full" => MpStrings.Get("mp_ct_reason_stock_full"),
			_ => MpStrings.Get("mp_ct_reason_delivery_ok"),
		};
	}

	private void RebuildContractsTab()
	{
		var root = _contractsRoot;
		if (root == null)
		{
			return;
		}
		string myGuid = CurrentCompanyGuid();
		var contracts = ContractRegistry.Snapshot();
		double now = ContractRegistry.NowDays();
		var signable = string.IsNullOrEmpty(myGuid)
			? new List<(string CustomerGuid, int ItemId)>()
			: ContractRegistry.SignableFor(myGuid);
		var cityGroups = BuildContractsCityGroups(_contractsSearch);
		CountContractCityTotals(out int accessibleCities, out int worldCities, out int accessibleDeals);
		_contractsAutoExpandedCityId = _contractsExpandedCityId == -2 && cityGroups.Count == 1 && accessibleCities <= 1
			? cityGroups[0].City.Id : -1;
		var signature = new StringBuilder();
		signature.Append(myGuid).Append('|').Append(CompanyRegistry.Companies.Count).Append('|')
			.Append((int)now).Append('|').Append(_contractsSearch).Append('|').Append(_contractsExpandedCityId).Append('|')
			.Append(_contractsAutoExpandedCityId).Append('|')
			.Append(accessibleCities).Append(':').Append(worldCities).Append(':').Append(accessibleDeals).Append('|');
		foreach (var company in CompanyRegistry.Companies)
		{
			signature.Append(company.Guid).Append(':').Append(company.Name).Append(':').Append(company.ColorHex).Append('|');
		}
		foreach (var contract in contracts)
		{
			signature.Append(contract.Id).Append(':').Append(contract.Active ? 1 : 0).Append(':')
				.Append((int)contract.Satisfaction).Append(':').Append((int)contract.ExpiresAt).Append(':')
				.Append(contract.LastReason).Append('|');
		}
		foreach (var pair in signable)
		{
			signature.Append(pair.CustomerGuid).Append(':').Append(pair.ItemId).Append('|');
		}
		foreach (var group in cityGroups)
		{
			signature.Append("city:").Append(group.City.Id).Append(':').Append(group.City.Name).Append(':')
				.Append(RegionNameOf(group.City)).Append(':').Append(group.Demands.Count).Append('|');
			foreach (var deal in group.Demands)
			{
				signature.Append(deal.City.Id).Append(':').Append(deal.Item.AssetId).Append(':')
					.Append(deal.DeliveredCounter.Lifetime).Append(':')
					.Append(Mathf.RoundToInt(deal.Satisfaction * 100f)).Append(':')
					.Append(deal.Demand).Append(':').Append((int)(deal.Price * 100.0)).Append(':')
					.Append(ContractRegistry.CityClaimCompany(CityIdMap.ToHost(deal.City.Id), deal.Item.AssetId) ?? "").Append(':')
					.Append(deal.Store.DisplayName).Append('|');
			}
		}
		string sig = signature.ToString();
		if (sig == _contractsSignature && root.childCount > 0)
		{
			return;
		}
		_contractsSignature = null;
		for (int childIndex = root.childCount - 1; childIndex >= 0; childIndex--)
		{
			Destroy(root.GetChild(childIndex).gameObject);
		}
		if (!ContractRegistry.Active || string.IsNullOrEmpty(myGuid))
		{
			AddSessionCaption(root, MpStrings.Get("mp_ct_only_separate"));
			_contractsSignature = sig;
			return;
		}
		if (_contractsCompanyCount != null)
		{
			int companyCount = CompanyRegistry.Companies.Count;
			_contractsCompanyCount.text = MpStrings.Get(companyCount == 1
				? "mp_ct_world_company_one" : "mp_ct_world_companies", companyCount);
		}
		AddContractsCityDealsHeader(root, accessibleDeals, accessibleCities, worldCities);
		if (cityGroups.Count == 0)
		{
			AddContractsMutedCaption(root, MpStrings.Get(string.IsNullOrEmpty(_contractsSearch)
				? "mp_ct_city_none" : "mp_ct_city_search_empty"));
		}
		else
		{
			foreach (var group in cityGroups)
			{
				AddContractsCityCard(root, group,
					group.City.Id == _contractsExpandedCityId || group.City.Id == _contractsAutoExpandedCityId);
			}
			if (worldCities > accessibleCities)
			{
				AddContractsMutedCaption(root, MpStrings.Get("mp_ct_city_hidden_note", worldCities - accessibleCities));
			}
		}
		string penaltyText = UIFormat.Money.Format(LazyManager<InflationManager>.Current.InflateExpenses(ContractRegistry.PenaltyBase));
		var active = new List<ContractRecord>();
		var others = new List<ContractRecord>();
		foreach (var contract in contracts)
		{
			if (!contract.Active)
			{
				continue;
			}
			if (contract.SupplierGuid == myGuid || contract.CustomerGuid == myGuid)
			{
				active.Add(contract);
			}
			else
			{
				others.Add(contract);
			}
		}
		bool anyPlayer = false;
		if (signable.Count > 0)
		{
			anyPlayer = true;
			AddContractSection(root, "mp_ct_available", signable.Count);
			for (int i = 0; i < signable.Count; i++)
			{
				AddSignableCard(root, signable[i].CustomerGuid, signable[i].ItemId, myGuid);
			}
		}
		if (active.Count > 0)
		{
			anyPlayer = true;
			AddContractSection(root, "mp_ct_active", active.Count);
			foreach (var contract in active)
			{
				AddActiveContractCard(root, contract, now, contract.SupplierGuid == myGuid, penaltyText);
			}
		}
		if (others.Count > 0)
		{
			anyPlayer = true;
			AddContractSection(root, "mp_ct_all", others.Count);
			foreach (var contract in others)
			{
				AddOtherContractCard(root, contract, now);
			}
		}
		if (!anyPlayer)
		{
			AddContractSection(root, "mp_ct_players", 0);
			AddContractsNoPlayersCard(root, CompanyRegistry.Companies.Count <= 1);
		}
		_contractsSignature = sig;
	}

	private static void AddContractsMutedCaption(Transform root, string text)
	{
		var label = MakeContractsText(root, text, 9, PartyMuted);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private void AddContractSection(Transform root, string titleKey, int count)
	{
		var row = LayoutHelper.AddUIChild(root, "ContractSection");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f), 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = row.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(21f);
		layout.minHeight = layout.preferredHeight;
		var label = MakeContractsText(row.transform, $"{MpStrings.Get(titleKey).ToUpperInvariant()}  ·  {count}", 8, PartyMuted, bold: true);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void AddContractsNoPlayersCard(Transform root, bool solo)
	{
		var card = LayoutHelper.AddUIChild(root, "ContractPlayersEmpty");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(4f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var title = MakeContractsText(card.transform,
			MpStrings.Get(solo ? "mp_ct_solo_card_title" : "mp_ct_players_empty_title"), 12, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		var text = MakeContractsText(card.transform,
			MpStrings.Get(solo ? "mp_ct_solo_card_text" : "mp_ct_available_none"), 10, PartyMuted);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private static void AddContractParties(Transform parent, string supplierGuid, string customerGuid, int itemId)
	{
		var row = LayoutHelper.AddUIChild(parent, "ContractParties");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		string myGuid = CurrentCompanyGuid();
		bool supplierMine = supplierGuid == myGuid;
		bool customerMine = customerGuid == myGuid;
		string supplierName = MpUi.Ellipsis(CompanyNameOf(supplierGuid), 22);
		string customerName = MpUi.Ellipsis(CompanyNameOf(customerGuid), 22);
		if (supplierMine)
		{
			supplierName += " " + MpStrings.Get("mp_ct_you_marker");
		}
		if (customerMine)
		{
			customerName += " " + MpStrings.Get("mp_ct_you_marker");
		}
		var supplier = MakeContractsText(row.transform, supplierName, 13, supplierMine ? CityGreen : PartyText, bold: true);
		supplier.alignment = TextAnchor.MiddleLeft;
		supplier.horizontalOverflow = HorizontalWrapMode.Overflow;
		var arrow = MakeContractsText(row.transform, "→", 13, PartyMuted);
		arrow.alignment = TextAnchor.MiddleCenter;
		arrow.horizontalOverflow = HorizontalWrapMode.Overflow;
		var customer = MakeContractsText(row.transform, customerName, 13, customerMine ? CityGreen : PartyText, bold: true);
		customer.alignment = TextAnchor.MiddleLeft;
		customer.horizontalOverflow = HorizontalWrapMode.Overflow;

		var tag = LayoutHelper.AddUIChild(row.transform, "ContractItem");
		var tagPanel = tag.AddComponent<Panel>();
		tagPanel.CornersType = PanelCornerType.Round3;
		tagPanel.color = new Color32(0xfa, 0xfa, 0xfa, 0xff);
		LayoutHelper.MakeLayoutGroup(tag.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(6f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f)),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var itemText = MakeContractsText(tag.transform, MpUi.Ellipsis(ItemNameOf(itemId), 18), 10, PartyMuted);
		itemText.alignment = TextAnchor.MiddleCenter;
		itemText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddActiveContractCard(Transform root, ContractRecord contract, double now, bool mine, string penaltyText)
	{
		var card = LayoutHelper.AddUIChild(root, "ContractCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(12f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(3f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var top = LayoutHelper.AddUIChild(card.transform, "ContractCompactRow");
		LayoutHelper.MakeLayoutGroup(top.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var info = LayoutHelper.AddUIChild(top.transform, "ContractCompactInfo");
		LayoutHelper.MakeLayoutGroup(info.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		info.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string supplierText = MpUi.Ellipsis(CompanyNameOf(contract.SupplierGuid), 22);
		string customerText = MpUi.Ellipsis(CompanyNameOf(contract.CustomerGuid), 22);
		var parties = MakeContractsText(info.transform, $"{supplierText} → {customerText}", 9, PartyText, bold: true);
		parties.alignment = TextAnchor.MiddleLeft;
		parties.horizontalOverflow = HorizontalWrapMode.Overflow;
		int daysLeft = (int)Math.Ceiling(Math.Max(0.0, contract.ExpiresAt - now));
		float satisfaction = Mathf.Clamp(contract.Satisfaction, 0f, 100f);
		var sub = MakeContractsText(info.transform,
			$"{ItemNameOf(contract.ItemId)} · {MpStrings.Get("mp_ui_days_left", daysLeft)} · {Mathf.RoundToInt(satisfaction)}%",
			8, PartyMuted);
		sub.alignment = TextAnchor.MiddleLeft;
		sub.horizontalOverflow = HorizontalWrapMode.Overflow;
		AddContractReason(card.transform, contract);
		var actions = LayoutHelper.AddUIChild(top.transform, "ContractActions");
		LayoutHelper.MakeLayoutGroup(actions.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(8f), TextAnchor.MiddleRight,
			LayoutHelper.ChildSizing.ChildControlsSize);
		int contractId = contract.Id;
		if (mine)
		{
			if (contract.Satisfaction >= ContractRegistry.RenewMinSatisfaction)
			{
				var renew = AddContractsButton(actions.transform, "ContractRenew",
					MpStrings.Get("mp_ct_renew") + " →",
					() => ContractSync.Request(ContractSync.ActionRenew, contractId, 0, null),
					new Color(0f, 0f, 0f, 0f), CityGreen, bold: true, height: 22f, horizontalPadding: 0f, link: true);
				Tooltip.For(renew, MpStrings.Get("mp_ct_renew_tip"), null);
			}
			else
			{
				var low = MakeContractsText(actions.transform, MpStrings.Get("mp_ct_renew_low",
					((int)ContractRegistry.RenewMinSatisfaction).ToString()), 10, MpUi.WarnColor);
				low.alignment = TextAnchor.MiddleLeft;
				low.horizontalOverflow = HorizontalWrapMode.Overflow;
				low.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			}
		}
	}

	private static void AddSatisfactionRow(Transform parent, ContractRecord contract, double now)
	{
		int daysLeft = (int)Math.Ceiling(Math.Max(0.0, contract.ExpiresAt - now));
		float satisfaction = Mathf.Clamp(contract.Satisfaction, 0f, 100f);
		bool low = satisfaction < ContractRegistry.RenewMinSatisfaction;
		Color accent = low ? new Color32(0xff, 0xb3, 0x00, 0xff) : new Color32(0x83, 0xcf, 0x18, 0xff);

		var row = LayoutHelper.AddUIChild(parent, "ContractSatisfaction");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(7f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var label = MakeContractsText(row.transform, MpStrings.Get("mp_ui_satisfaction"), 10, PartyMuted);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;

		var track = LayoutHelper.AddUIChild(row.transform, "SatisfactionTrack");
		var trackPanel = track.AddComponent<Panel>();
		trackPanel.CornersType = PanelCornerType.Round3;
		trackPanel.color = new Color32(0xe9, 0xe9, 0xe9, 0xff);
		var trackLayout = track.AddComponent<LayoutElement>();
		trackLayout.flexibleWidth = 1f;
		trackLayout.preferredHeight = MpUi.Scaled(6f);
		trackLayout.minHeight = trackLayout.preferredHeight;
		var fill = LayoutHelper.AddUIChild(track.transform, "SatisfactionFill");
		var fillPanel = fill.AddComponent<Panel>();
		fillPanel.CornersType = PanelCornerType.Round3;
		fillPanel.color = accent;
		var fillRect = (RectTransform)fill.transform;
		fillRect.anchorMin = new Vector2(0f, 0f);
		fillRect.anchorMax = new Vector2(satisfaction / 100f, 1f);
		fillRect.offsetMin = Vector2.zero;
		fillRect.offsetMax = Vector2.zero;

		var percent = MakeContractsText(row.transform, $"{(int)satisfaction}%", 12, accent, bold: true);
		percent.alignment = TextAnchor.MiddleRight;
		percent.horizontalOverflow = HorizontalWrapMode.Overflow;
		percent.gameObject.AddComponent<LayoutElement>().preferredWidth = MpUi.Scaled(34f);
		var days = MakeContractsText(row.transform, MpStrings.Get("mp_ui_days_left", daysLeft), 10, PartyMuted);
		days.alignment = TextAnchor.MiddleRight;
		days.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static void AddContractReason(Transform parent, ContractRecord contract)
	{
		if (string.IsNullOrEmpty(contract.LastReason) || contract.LastReason == "delivery_ok")
		{
			return;
		}
		var reason = MakeContractsText(parent, MpStrings.Get("mp_ct_reason_line", ReasonText(contract.LastReason)), 10, MpUi.WarnColor);
		reason.alignment = TextAnchor.MiddleLeft;
		reason.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private void AddSignableCard(Transform root, string customerGuid, int itemId, string myGuid)
	{
		var card = LayoutHelper.AddUIChild(root, "SignableContract");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(6f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddContractParties(card.transform, myGuid, customerGuid, itemId);
		var note = MakeContractsText(card.transform, MpStrings.Get("mp_ct_sign_tip"), 10, PartyMuted);
		note.alignment = TextAnchor.MiddleLeft;
		note.horizontalOverflow = HorizontalWrapMode.Wrap;
		var actions = LayoutHelper.AddUIChild(card.transform, "SignableActions");
		LayoutHelper.MakeLayoutGroup(actions.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleRight, LayoutHelper.ChildSizing.ChildControlsSize);
		var spacer = LayoutHelper.AddUIChild(actions.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var sign = AddPartyButton(actions.transform, "ContractSign", MpStrings.Get("mp_ct_sign", ItemNameOf(itemId), CompanyNameOf(customerGuid)),
			PartyButtonKind.Primary, () => ContractSync.Request(ContractSync.ActionSign, 0, itemId, customerGuid));
		Tooltip.For(sign, MpStrings.Get("mp_ct_sign_tip"), null);
	}

	private static void AddOtherContractCard(Transform root, ContractRecord contract, double now)
	{
		var card = LayoutHelper.AddUIChild(root, "OtherContract");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(6f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddContractParties(card.transform, contract.SupplierGuid, contract.CustomerGuid, contract.ItemId);
		AddSatisfactionRow(card.transform, contract, now);
	}
}

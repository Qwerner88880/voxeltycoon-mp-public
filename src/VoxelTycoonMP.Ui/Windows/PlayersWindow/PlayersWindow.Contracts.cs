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
		var cityDeals = GetCityDeals();
		var signature = new StringBuilder();
		signature.Append(myGuid).Append('|').Append(CompanyRegistry.Companies.Count).Append('|').Append((int)now).Append('|');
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
		foreach (var deal in cityDeals)
		{
			signature.Append("city:").Append(deal.City.Id).Append(':').Append(deal.Item.AssetId).Append(':')
				.Append(deal.DeliveredCounter.Lifetime).Append(':')
				.Append(Mathf.RoundToInt(deal.Satisfaction * 100f)).Append(':')
				.Append(deal.Demand).Append('|');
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
		string penaltyText = UIFormat.Money.Format(LazyManager<InflationManager>.Current.InflateExpenses(ContractRegistry.PenaltyBase));
		var mine = new List<ContractRecord>();
		var withMe = new List<ContractRecord>();
		var others = new List<ContractRecord>();
		foreach (var contract in contracts)
		{
			if (!contract.Active)
			{
				continue;
			}
			if (contract.SupplierGuid == myGuid)
			{
				mine.Add(contract);
			}
			else if (contract.CustomerGuid == myGuid)
			{
				withMe.Add(contract);
			}
			else
			{
				others.Add(contract);
			}
		}
		bool any = false;
		if (cityDeals.Count > 0)
		{
			any = true;
			AddContractSection(root, "mp_ct_city_deals", cityDeals.Count);
			foreach (var deal in cityDeals)
			{
				AddCityDealCard(root, deal);
			}
		}
		if (mine.Count > 0)
		{
			any = true;
			AddContractSection(root, "mp_ct_mine", mine.Count);
			foreach (var contract in mine)
			{
				AddActiveContractCard(root, contract, now, true, penaltyText);
			}
		}
		if (withMe.Count > 0)
		{
			any = true;
			AddContractSection(root, "mp_ct_for_me", withMe.Count);
			foreach (var contract in withMe)
			{
				AddActiveContractCard(root, contract, now, false, penaltyText);
			}
		}
		if (signable.Count > 0)
		{
			any = true;
			AddContractSection(root, "mp_ct_available", signable.Count);
			for (int i = 0; i < signable.Count; i++)
			{
				AddSignableCard(root, signable[i].CustomerGuid, signable[i].ItemId, myGuid);
			}
		}
		if (others.Count > 0)
		{
			any = true;
			AddContractSection(root, "mp_ct_all", others.Count);
			foreach (var contract in others)
			{
				AddOtherContractCard(root, contract, now);
			}
		}
		bool solo = CompanyRegistry.Companies.Count <= 1;
		if (!any)
		{
			AddSessionCaption(root, MpStrings.Get("mp_ct_none"));
			if (!solo)
			{
				AddSessionCaption(root, MpStrings.Get("mp_ct_available_none"));
			}
		}
		if (solo)
		{
			AddSessionCaption(root, MpStrings.Get("mp_ct_solo_hint"));
		}
		_contractsSignature = sig;
	}

	private static List<CityDemand> GetCityDeals()
	{
		var result = new List<CityDemand>();
		var cityManager = Manager<CityManager>.Current;
		if (cityManager == null)
		{
			return result;
		}
		var cities = cityManager.Cities;
		for (int cityIndex = 0; cityIndex < cities.Count; cityIndex++)
		{
			var city = cities[cityIndex];
			if (city == null || city.Demands == null)
			{
				continue;
			}
			var demands = city.Demands;
			for (int demandIndex = 0; demandIndex < demands.Count; demandIndex++)
			{
				var demand = demands[demandIndex];
				if (demand == null || demand.Store == null || demand.Item == null
					|| demand.DeliveredCounter.Lifetime <= 0)
				{
					continue;
				}
				result.Add(demand);
			}
		}
		return result;
	}

	private static void AddCityDealCard(Transform root, CityDemand demand)
	{
		var card = LayoutHelper.AddUIChild(root, "CityDealCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(4f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var line = LayoutHelper.AddUIChild(card.transform, "CityDealHeader");
		LayoutHelper.MakeLayoutGroup(line.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var title = MpUi.MakeText(line.transform, $"{demand.City.Name} · {demand.Store.DisplayName}", 13, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		title.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var item = MpUi.MakeText(line.transform, demand.Item.DisplayName.ToString(), 10, PartyMuted);
		item.alignment = TextAnchor.MiddleRight;
		item.horizontalOverflow = HorizontalWrapMode.Overflow;
		string details = MpStrings.Get("mp_ct_city_line",
			Mathf.RoundToInt(Mathf.Clamp01(demand.Satisfaction) * 100f),
			demand.Demand,
			UIFormat.Money.Format(demand.Price));
		var info = MpUi.MakeText(card.transform, details, 10, PartyMuted);
		info.alignment = TextAnchor.MiddleLeft;
		info.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private void AddContractSection(Transform root, string titleKey, int count)
	{
		var row = LayoutHelper.AddUIChild(root, "ContractSection");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f), 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = row.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(18f);
		layout.minHeight = layout.preferredHeight;
		var label = MpUi.MakeText(row.transform, $"{MpStrings.Get(titleKey).ToUpperInvariant()} - {count}", 10, PartyMuted, bold: true);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private static void AddContractParties(Transform parent, string supplierGuid, string customerGuid, int itemId)
	{
		var row = LayoutHelper.AddUIChild(parent, "ContractParties");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var supplier = MpUi.MakeText(row.transform, MpUi.Ellipsis(CompanyNameOf(supplierGuid), 22), 13, PartyText, bold: true);
		supplier.alignment = TextAnchor.MiddleLeft;
		supplier.horizontalOverflow = HorizontalWrapMode.Overflow;
		var arrow = MpUi.MakeText(row.transform, "→", 13, PartyMuted);
		arrow.alignment = TextAnchor.MiddleCenter;
		arrow.horizontalOverflow = HorizontalWrapMode.Overflow;
		var customer = MpUi.MakeText(row.transform, MpUi.Ellipsis(CompanyNameOf(customerGuid), 22), 13, PartyText, bold: true);
		customer.alignment = TextAnchor.MiddleLeft;
		customer.horizontalOverflow = HorizontalWrapMode.Overflow;

		var tag = LayoutHelper.AddUIChild(row.transform, "ContractItem");
		var tagPanel = tag.AddComponent<Panel>();
		tagPanel.CornersType = PanelCornerType.Round3;
		tagPanel.color = new Color32(0xfa, 0xfa, 0xfa, 0xff);
		LayoutHelper.MakeLayoutGroup(tag.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(6f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f)),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var itemText = MpUi.MakeText(tag.transform, MpUi.Ellipsis(ItemNameOf(itemId), 18), 10, PartyMuted);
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
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(6f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddContractParties(card.transform, contract.SupplierGuid, contract.CustomerGuid, contract.ItemId);
		AddSatisfactionRow(card.transform, contract, now);
		AddContractReason(card.transform, contract);
		var actions = LayoutHelper.AddUIChild(card.transform, "ContractActions");
		LayoutHelper.MakeLayoutGroup(actions.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		int contractId = contract.Id;
		if (mine)
		{
			if (contract.Satisfaction >= ContractRegistry.RenewMinSatisfaction)
			{
				var renew = AddPartyButton(actions.transform, "ContractRenew", MpStrings.Get("mp_ct_renew"),
					PartyButtonKind.Secondary, () => ContractSync.Request(ContractSync.ActionRenew, contractId, 0, null));
				Tooltip.For(renew, MpStrings.Get("mp_ct_renew_tip"), null);
			}
			else
			{
				var low = MpUi.MakeText(actions.transform, MpStrings.Get("mp_ct_renew_low",
					((int)ContractRegistry.RenewMinSatisfaction).ToString()), 10, MpUi.WarnColor);
				low.alignment = TextAnchor.MiddleLeft;
				low.horizontalOverflow = HorizontalWrapMode.Overflow;
				low.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
			}
		}
		var terminate = AddPartyButton(actions.transform, "ContractTerminate", MpStrings.Get("mp_ct_terminate"),
			PartyButtonKind.SmallDanger, () => ContractSync.Request(ContractSync.ActionTerminate, contractId, 0, null));
		Tooltip.For(terminate, MpStrings.Get("mp_ct_terminate_tip", penaltyText), null);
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
		var label = MpUi.MakeText(row.transform, MpStrings.Get("mp_ui_satisfaction"), 10, PartyMuted);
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

		var percent = MpUi.MakeText(row.transform, $"{(int)satisfaction}%", 12, accent, bold: true);
		percent.alignment = TextAnchor.MiddleRight;
		percent.horizontalOverflow = HorizontalWrapMode.Overflow;
		percent.gameObject.AddComponent<LayoutElement>().preferredWidth = MpUi.Scaled(34f);
		var days = MpUi.MakeText(row.transform, MpStrings.Get("mp_ui_days_left", daysLeft), 10, PartyMuted);
		days.alignment = TextAnchor.MiddleRight;
		days.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static void AddContractReason(Transform parent, ContractRecord contract)
	{
		if (string.IsNullOrEmpty(contract.LastReason) || contract.LastReason == "delivery_ok")
		{
			return;
		}
		var reason = MpUi.MakeText(parent, MpStrings.Get("mp_ct_reason_line", ReasonText(contract.LastReason)), 10, MpUi.WarnColor);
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
		var note = MpUi.MakeText(card.transform, MpStrings.Get("mp_ct_sign_tip"), 10, PartyMuted);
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

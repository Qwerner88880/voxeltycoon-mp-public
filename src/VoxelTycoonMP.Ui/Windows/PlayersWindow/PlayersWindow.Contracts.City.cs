using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Городские договоры новой вкладки «Контракты»: города сворачиваются в строки,
// внутри города — сетка предприятий 2 колонки; предприятие показывает, кто его занял.
public partial class PlayersWindow
{
	private sealed class ContractsCityGroup
	{
		public City City;

		public List<CityDemand> Demands = new();
	}

	private static Color CityGreen => new Color32(0x4e, 0x8a, 0x10, 0xff);

	private static Color CityGreenSoft => new Color32(0xed, 0xf6, 0xe1, 0xff);

	private static Color CityTileBackground => new Color32(0xff, 0xff, 0xff, 0xff);

	private static Text MakeContractsText(Transform parent, string text, int size, Color color, bool bold = false)
	{
		var label = MpUi.MakeText(parent, text, size, color, bold);
		label.font = bold ? R.Fonts.OpenSans.OpenSansSemiBold : R.Fonts.OpenSans.OpenSansRegular;
		return label;
	}

	private string RegionNameOf(City city)
	{
		return city?.Region?.Name ?? "";
	}

	private string ClaimFor(CityDemand demand)
	{
		if (demand == null || demand.City == null || demand.Item == null)
		{
			return null;
		}
		// claim'ы записаны в нумерации городов хоста (RecordCitySupply на хосте), а
		// demand.City.Id у гостя локальный: после открытия региона номера расходятся,
		// и без ToHost «Взято» показывалось бы не тому городу
		string claim = ContractRegistry.CityClaimCompany(CityIdMap.ToHost(demand.City.Id), demand.Item.AssetId);
		if (string.IsNullOrEmpty(claim) && demand.DeliveredCounter.Lifetime > 0
			&& CompanyRegistry.Companies.Count == 1)
		{
			// Легаси-мир до появления учёта: при одной компании поставщик однозначен.
			claim = CompanyRegistry.Companies[0].Guid;
		}
		return claim;
	}

	private static bool IsTaken(CityDemand demand)
	{
		return demand.DeliveredCounter.Lifetime > 0 || !string.IsNullOrEmpty(ContractRegistry.CityClaimCompany(
			CityIdMap.ToHost(demand.City.Id), demand.Item.AssetId));
	}

	private List<ContractsCityGroup> BuildContractsCityGroups(string query)
	{
		var result = new List<ContractsCityGroup>();
		var manager = Manager<CityManager>.Current;
		if (manager == null)
		{
			return result;
		}
		string search = (query ?? "").Trim();
		var cities = manager.Cities;
		var sorted = new List<City>();
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city == null || city.Region == null || city.Region.State != RegionState.Unlocked
				|| city.Demands == null || city.Demands.Count == 0)
			{
				continue;
			}
			if (search.Length > 0
				&& (city.Name ?? "").IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0
				&& RegionNameOf(city).IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
			{
				continue;
			}
			sorted.Add(city);
		}
		sorted.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
		for (int i = 0; i < sorted.Count; i++)
		{
			var city = sorted[i];
			var group = new ContractsCityGroup { City = city };
			var demands = city.Demands;
			for (int d = 0; d < demands.Count; d++)
			{
				var demand = demands[d];
				if (demand != null && demand.Store != null && demand.Item != null)
				{
					group.Demands.Add(demand);
				}
			}
			if (group.Demands.Count > 0)
			{
				result.Add(group);
			}
		}
		return result;
	}

	private bool CountContractCityTotals(out int accessibleCities, out int worldCities, out int accessibleDeals)
	{
		accessibleCities = 0;
		worldCities = 0;
		accessibleDeals = 0;
		var manager = Manager<CityManager>.Current;
		if (manager == null)
		{
			return false;
		}
		var cities = manager.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city == null)
			{
				continue;
			}
			worldCities++;
			if (city.Region == null || city.Region.State != RegionState.Unlocked)
			{
				continue;
			}
			accessibleCities++;
			if (city.Demands == null)
			{
				continue;
			}
			for (int d = 0; d < city.Demands.Count; d++)
			{
				var demand = city.Demands[d];
				if (demand != null && demand.Store != null && demand.Item != null)
				{
					accessibleDeals++;
				}
			}
		}
		return true;
	}

	private void CreateContractsTab(string name)
	{
		var rows = CreateRawTab(name);
		if (rows == null)
		{
			return;
		}
		_contractsSearch = "";
		_contractsExpandedCityId = -2;
		_contractsAutoExpandedCityId = -1;
		var header = LayoutHelper.AddUIChild(rows, "ContractsHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.preferredHeight = MpUi.Scaled(28f);
		headerLayout.minHeight = headerLayout.preferredHeight;
		var title = MakeContractsText(header.transform, MpStrings.Get("mp_tab_contracts"), 18, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		var spacer = LayoutHelper.AddUIChild(header.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var companyBadge = AddContractsBadge(header.transform, "CompanyCount", true);
		_contractsCompanyCount = MakeContractsText(companyBadge.transform, "", 9,
			new Color32(0x55, 0x55, 0x55, 0xff));
		_contractsCompanyCount.alignment = TextAnchor.MiddleCenter;
		_contractsCompanyCount.horizontalOverflow = HorizontalWrapMode.Overflow;
		_contractsCompanyCount.raycastTarget = false;
		AddContractsSearchBox(header.transform);

		_contractsRoot = LayoutHelper.AddUIChild(rows, "ContractsRows").transform;
	LayoutHelper.MakeLayoutGroup(_contractsRoot, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(5f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
	}

	private void AddContractsSearchBox(Transform parent)
	{
		var box = LayoutHelper.AddUIChild(parent, "ContractsSearchBox");
		var boxPanel = box.AddComponent<Panel>();
		boxPanel.CornersType = PanelCornerType.Round3;
		boxPanel.color = PartyWhite;
		var boxLayout = box.AddComponent<LayoutElement>();
		boxLayout.preferredWidth = MpUi.Scaled(127f);
		boxLayout.minWidth = boxLayout.preferredWidth;
		boxLayout.preferredHeight = MpUi.Scaled(22f);
		boxLayout.minHeight = boxLayout.preferredHeight;
		var searchOutline = box.AddComponent<Outline>();
		searchOutline.effectColor = new Color32(0xcf, 0xcf, 0xcf, 0xff);
		searchOutline.effectDistance = new Vector2(1f, -1f);
		var icon = MakeContractsText(box.transform, "", 10, PartyMuted);
		FontIcon.Fa6Solid("\uf002").SetTo(icon);
		icon.alignment = TextAnchor.MiddleCenter;
		icon.horizontalOverflow = HorizontalWrapMode.Overflow;
		icon.raycastTarget = false;
		var iconRect = (RectTransform)icon.transform;
		iconRect.anchorMin = new Vector2(0f, 0.5f);
		iconRect.anchorMax = iconRect.anchorMin;
		iconRect.pivot = new Vector2(0.5f, 0.5f);
		iconRect.sizeDelta = new Vector2(MpUi.Scaled(10f), MpUi.Scaled(10f));
		iconRect.anchoredPosition = new Vector2(MpUi.Scaled(13f), 0f);
		var inputGo = LayoutHelper.AddUIChild(box.transform, "Input");
		var bg = inputGo.AddComponent<Image>();
		bg.color = new Color(0f, 0f, 0f, 0f);
		bg.raycastTarget = true;
		var input = inputGo.AddComponent<InputField>();
		var inputRect = (RectTransform)inputGo.transform;
		inputRect.anchorMin = Vector2.zero;
		inputRect.anchorMax = Vector2.one;
		inputRect.offsetMin = new Vector2(MpUi.Scaled(24f), 0f);
		inputRect.offsetMax = new Vector2(-MpUi.Scaled(5f), 0f);
		var text = MakeContractsText(inputGo.transform, "", 9, PartyText);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.raycastTarget = false;
		var textRect = (RectTransform)text.transform;
		textRect.anchorMin = Vector2.zero;
		textRect.anchorMax = Vector2.one;
		textRect.offsetMin = Vector2.zero;
		textRect.offsetMax = Vector2.zero;
		var placeholder = MakeContractsText(inputGo.transform, MpStrings.Get("mp_ct_city_search"), 9, PartyMuted);
		placeholder.alignment = TextAnchor.MiddleLeft;
		placeholder.horizontalOverflow = HorizontalWrapMode.Overflow;
		placeholder.raycastTarget = false;
		var placeholderRect = (RectTransform)placeholder.transform;
		placeholderRect.anchorMin = Vector2.zero;
		placeholderRect.anchorMax = Vector2.one;
		placeholderRect.offsetMin = Vector2.zero;
		placeholderRect.offsetMax = Vector2.zero;
		input.textComponent = text;
		input.placeholder = placeholder;
		input.targetGraphic = bg;
		input.characterLimit = 40;
		input.lineType = InputField.LineType.SingleLine;
		input.contentType = InputField.ContentType.Standard;
		input.customCaretColor = true;
		input.caretColor = PartyText;
		input.onValueChanged.AddListener(OnContractSearchChanged);
		_contractsSearchInput = input;
	}

	private void OnContractSearchChanged(string value)
	{
		_contractsSearch = value ?? "";
		_contractsSignature = null;
		_nextRefresh = 0f;
	}

	private void ToggleContractsCity(int cityId)
	{
		bool wasExpanded = _contractsExpandedCityId == cityId || _contractsAutoExpandedCityId == cityId;
		_contractsExpandedCityId = wasExpanded ? -1 : cityId;
		_contractsAutoExpandedCityId = -1;
		_contractsSignature = null;
		_nextRefresh = 0f;
	}

	private static Panel AddContractsBadge(Transform parent, string name, bool neutral = false)
	{
		var badge = LayoutHelper.AddUIChild(parent, name);
		var panel = badge.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = neutral ? new Color32(0xdc, 0xdc, 0xdc, 0xff) : new Color32(0xdf, 0xf0, 0xc9, 0xff);
		LayoutHelper.MakeLayoutGroup(badge.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f), 0, 0), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = badge.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(17f);
		layout.minHeight = layout.preferredHeight;
		return panel;
	}

	private void AddContractsCityDealsHeader(Transform root, int deals, int accessibleCities, int worldCities)
	{
		var row = LayoutHelper.AddUIChild(root, "CityDealsHeading");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var label = MakeContractsText(row.transform,
			$"{MpStrings.Get("mp_ct_city_deals").ToUpperInvariant()}  ·  {deals}", 8, PartyMuted, bold: true);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string cityCountText = accessibleCities == worldCities
			? MpStrings.Get(accessibleCities == 1 ? "mp_ct_city_count_one" : "mp_ct_city_count", accessibleCities)
			: MpStrings.Get("mp_ct_city_access_count", accessibleCities, worldCities);
		var cityCount = MakeContractsText(row.transform, cityCountText, 8, PartyMuted);
		cityCount.alignment = TextAnchor.MiddleRight;
		cityCount.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static void AddCityCompanyToken(Transform parent, string name, int count, Color color, bool mine)
	{
		var token = LayoutHelper.AddUIChild(parent, "CityCompany");
		LayoutHelper.MakeLayoutGroup(token.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(3f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var dot = LayoutHelper.AddUIChild(token.transform, "Dot");
		var dotPanel = dot.AddComponent<Panel>();
		dotPanel.CornersType = PanelCornerType.Round3;
		dotPanel.color = color;
		var dotLayout = dot.AddComponent<LayoutElement>();
		dotLayout.preferredWidth = MpUi.Scaled(5f);
		dotLayout.minWidth = dotLayout.preferredWidth;
		dotLayout.preferredHeight = MpUi.Scaled(5f);
		dotLayout.minHeight = dotLayout.preferredHeight;
		string upperName = (name ?? "?").ToUpperInvariant();
		string label = mine ? $"{upperName} {MpStrings.Get("mp_ct_you_marker")} {count}" : $"{upperName} {count}";
		var text = MakeContractsText(token.transform, label, 8, mine ? CityGreen : PartyText, bold: mine);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.raycastTarget = false;
	}

	private void AddCityMeta(
		Transform parent,
		ContractsCityGroup group,
		IReadOnlyList<(CompanyRecord Record, int Count)> companyCounts,
		int freeCount,
		int unknownCount,
		bool expanded)
	{
		var meta = LayoutHelper.AddUIChild(parent, "CityMeta");
		LayoutHelper.MakeLayoutGroup(meta.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		for (int i = 0; i < companyCounts.Count; i++)
		{
			var record = companyCounts[i].Record;
			if (record == null)
			{
				continue;
			}
			if (meta.transform.childCount > 0)
			{
				AddCityMetaSeparator(meta.transform);
			}
			AddCityCompanyToken(meta.transform, record.Name, companyCounts[i].Count,
				MpUi.ColorOf(record.ColorHex, record.Name), record.Guid == CurrentCompanyGuid());
		}
		if (unknownCount > 0)
		{
			if (meta.transform.childCount > 0)
			{
				AddCityMetaSeparator(meta.transform);
			}
			var unknown = MakeContractsText(meta.transform, MpStrings.Get("mp_ct_city_unknown_count", unknownCount), 8, PartyMuted);
			unknown.alignment = TextAnchor.MiddleLeft;
			unknown.horizontalOverflow = HorizontalWrapMode.Overflow;
			unknown.raycastTarget = false;
		}
		if (meta.transform.childCount > 0)
		{
			AddCityMetaSeparator(meta.transform);
		}
		var free = MakeContractsText(meta.transform, MpStrings.Get("mp_ct_city_free", freeCount), 8,
			freeCount > 0 ? CityGreen : PartyMuted);
		free.alignment = TextAnchor.MiddleLeft;
		free.horizontalOverflow = HorizontalWrapMode.Overflow;
		free.raycastTarget = false;
		if (expanded)
		{
			AddCityMetaSeparator(meta.transform);
			AddContractsButton(meta.transform, "CityOpen", MpStrings.Get("mp_ct_city_open"), () =>
			{
				CityWindow.ShowUnique(group.City);
			}, new Color(0f, 0f, 0f, 0f), CityGreen, bold: true, height: 22f, horizontalPadding: 0f, link: true);
		}
	}

	private static void AddCityMetaSeparator(Transform parent)
	{
		var separator = MakeContractsText(parent, "·", 8, PartyMuted);
		separator.alignment = TextAnchor.MiddleCenter;
		separator.horizontalOverflow = HorizontalWrapMode.Overflow;
		separator.raycastTarget = false;
	}

	private void AddCityStats(City city, List<CityDemand> demands, out List<(CompanyRecord Record, int Count)> companyCounts,
		out int freeCount, out int unknownCount)
	{
		var counts = new Dictionary<string, int>();
		freeCount = 0;
		unknownCount = 0;
		for (int i = 0; i < demands.Count; i++)
		{
			string claim = ClaimFor(demands[i]);
			if (!string.IsNullOrEmpty(claim) && CompanyRegistry.ByGuid(claim) != null)
			{
				counts.TryGetValue(claim, out int count);
				counts[claim] = count + 1;
			}
			else if (IsTaken(demands[i]))
			{
				unknownCount++;
			}
			else
			{
				freeCount++;
			}
		}
		companyCounts = new List<(CompanyRecord Record, int Count)>();
		foreach (var pair in counts)
		{
			companyCounts.Add((CompanyRegistry.ByGuid(pair.Key), pair.Value));
		}
		string myGuid = CurrentCompanyGuid();
		companyCounts.Sort((a, b) =>
		{
			bool aMine = a.Record != null && a.Record.Guid == myGuid;
			bool bMine = b.Record != null && b.Record.Guid == myGuid;
			if (aMine != bMine)
			{
				return bMine.CompareTo(aMine);
			}
			return b.Count.CompareTo(a.Count);
		});
	}

	private void AddContractsCityCard(Transform root, ContractsCityGroup group, bool expanded)
	{
		AddCityStats(group.City, group.Demands, out var companyCounts, out int freeCount, out int unknownCount);
		var card = LayoutHelper.AddUIChild(root, "CityCard");
		var cardPanel = card.AddComponent<Panel>();
		cardPanel.CornersType = PanelCornerType.Round10;
		cardPanel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(12f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(8f)), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var header = LayoutHelper.AddUIChild(card.transform, "CityHeader");
		var hit = header.AddComponent<Panel>();
		hit.color = new Color(0f, 0f, 0f, 0f);
		hit.raycastTarget = true;
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.preferredHeight = MpUi.Scaled(25f);
		headerLayout.minHeight = headerLayout.preferredHeight;
		headerLayout.flexibleWidth = 1f;
		int cityId = group.City.Id;
		var headerButton = header.AddComponent<ButtonEx>();
		headerButton.targetGraphic = hit;
		headerButton.onClick.AddListener(() => ToggleContractsCity(cityId));

		var info = LayoutHelper.AddUIChild(header.transform, "CityInfo");
		LayoutHelper.MakeLayoutGroup(info.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		info.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var title = MakeContractsText(info.transform, group.City.Name ?? "?", 12, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		title.raycastTarget = false;
		AddCityMeta(info.transform, group, companyCounts, freeCount, unknownCount, expanded);

		AddContractsButton(header.transform, "CityGo", MpStrings.Get("mp_ct_city_go"), () => GoToCity(group.City),
			CityGreenSoft, CityGreen, bold: true, height: 24f, horizontalPadding: 8f);
		var badge = AddContractsBadge(header.transform, "CityEnterpriseCount");
		string enterpriseText = group.Demands.Count == 1
			? MpStrings.Get("mp_ct_city_enterprise_one", group.Demands.Count)
			: MpStrings.Get("mp_ct_city_enterprises", group.Demands.Count);
		var badgeText = MakeContractsText(badge.transform, enterpriseText, 9, CityGreen, bold: true);
		badgeText.alignment = TextAnchor.MiddleCenter;
		badgeText.horizontalOverflow = HorizontalWrapMode.Overflow;
		badgeText.raycastTarget = false;
		var chevron = MakeContractsText(header.transform, "", 10, PartyMuted);
		FontIcon.Fa6Solid(expanded ? "\uf077" : "\uf054").SetTo(chevron);
		chevron.alignment = TextAnchor.MiddleCenter;
		chevron.horizontalOverflow = HorizontalWrapMode.Overflow;
		chevron.raycastTarget = false;

		if (expanded)
		{
			AddContractsCityGrid(card.transform, group);
		}
	}

	private void AddContractsCityGrid(Transform parent, ContractsCityGroup group)
	{
		var grid = LayoutHelper.AddUIChild(parent, "CityEnterprises");
		LayoutHelper.MakeLayoutGroup(grid.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(2f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		int half = (group.Demands.Count + 1) / 2;
		for (int i = 0; i < half; i++)
		{
			var row = LayoutHelper.AddUIChild(grid.transform, "CityEnterpriseRow");
			LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset(0, 0, 0, 0), MpUi.Scaled(8f), TextAnchor.MiddleLeft,
				LayoutHelper.ChildSizing.ChildControlsSize);
			AddContractsEnterpriseTile(row.transform, group.Demands[i]);
			if (i + half < group.Demands.Count)
			{
				AddContractsEnterpriseTile(row.transform, group.Demands[i + half]);
			}
		}
	}

	private void AddContractsEnterpriseTile(Transform row, CityDemand demand)
	{
		var tile = LayoutHelper.AddUIChild(row, "CityEnterprise");
		var panel = tile.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = CityTileBackground;
		var outline = tile.AddComponent<Outline>();
		outline.effectColor = new Color32(0xe2, 0xe2, 0xe2, 0xff);
		outline.effectDistance = new Vector2(1f, -1f);
		var layout = tile.AddComponent<LayoutElement>();
		layout.flexibleWidth = 1f;
		layout.preferredHeight = MpUi.Scaled(43f);
		layout.minHeight = layout.preferredHeight;
		LayoutHelper.MakeLayoutGroup(tile.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(2f), (int)MpUi.Scaled(2f)),
			0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		var titleRow = LayoutHelper.AddUIChild(tile.transform, "EnterpriseTitleRow");
		LayoutHelper.MakeLayoutGroup(titleRow.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var store = MakeContractsText(titleRow.transform, demand.Store.DisplayName.ToString(), 9, PartyText, bold: true);
		store.alignment = TextAnchor.MiddleLeft;
		store.horizontalOverflow = HorizontalWrapMode.Overflow;
		store.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		AddContractsEnterpriseStatus(titleRow.transform, demand);

		var infoRow = LayoutHelper.AddUIChild(tile.transform, "EnterpriseInfoRow");
		LayoutHelper.MakeLayoutGroup(infoRow.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var satisfactionLabel = MakeContractsText(infoRow.transform, MpStrings.Get("mp_ui_satisfaction"), 8, PartyMuted);
		satisfactionLabel.alignment = TextAnchor.MiddleLeft;
		satisfactionLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
		AddContractsSatisfaction(infoRow.transform, demand);

		var valuesRow = LayoutHelper.AddUIChild(tile.transform, "EnterpriseValuesRow");
		LayoutHelper.MakeLayoutGroup(valuesRow.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var resource = MakeContractsText(valuesRow.transform,
			MpStrings.Get("mp_ct_city_resource", demand.Item.DisplayName.ToString()), 8, PartyMuted);
		resource.alignment = TextAnchor.MiddleLeft;
		resource.horizontalOverflow = HorizontalWrapMode.Overflow;
		resource.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var demandText = MakeContractsText(valuesRow.transform, MpStrings.Get("mp_ct_city_demand", demand.Demand), 8, PartyMuted);
		demandText.alignment = TextAnchor.MiddleRight;
		demandText.horizontalOverflow = HorizontalWrapMode.Overflow;
		var priceText = MakeContractsText(valuesRow.transform, MpStrings.Get("mp_ct_city_price", UIFormat.Money.Format(demand.Price)), 8, PartyMuted);
		priceText.alignment = TextAnchor.MiddleRight;
		priceText.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private static void AddContractsSatisfaction(Transform parent, CityDemand demand)
	{
		float satisfaction = Mathf.Clamp01(demand.Satisfaction);
		bool low = satisfaction < 0.4f;
		Color accent = low ? new Color32(0xd8, 0x7f, 0x16, 0xff) : new Color32(0x6b, 0xa8, 0x2f, 0xff);
		var row = LayoutHelper.AddUIChild(parent, "EnterpriseSatisfaction");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(5f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var track = LayoutHelper.AddUIChild(row.transform, "SatisfactionTrack");
		var trackPanel = track.AddComponent<Panel>();
		trackPanel.CornersType = PanelCornerType.Round3;
		trackPanel.color = new Color32(0xe7, 0xe7, 0xe7, 0xff);
		var trackLayout = track.AddComponent<LayoutElement>();
		trackLayout.flexibleWidth = 1f;
		trackLayout.preferredHeight = MpUi.Scaled(3f);
		trackLayout.minHeight = trackLayout.preferredHeight;
		var fill = LayoutHelper.AddUIChild(track.transform, "SatisfactionFill");
		var fillPanel = fill.AddComponent<Panel>();
		fillPanel.CornersType = PanelCornerType.Round3;
		fillPanel.color = accent;
		var fillRect = (RectTransform)fill.transform;
		fillRect.anchorMin = new Vector2(0f, 0f);
		fillRect.anchorMax = new Vector2(satisfaction, 1f);
		fillRect.offsetMin = Vector2.zero;
		fillRect.offsetMax = Vector2.zero;
		var percent = MakeContractsText(row.transform, $"{Mathf.RoundToInt(satisfaction * 100f)}%", 8, accent, bold: true);
		percent.alignment = TextAnchor.MiddleRight;
		percent.horizontalOverflow = HorizontalWrapMode.Overflow;
		percent.gameObject.AddComponent<LayoutElement>().preferredWidth = MpUi.Scaled(31f);
	}

	private void AddContractsEnterpriseStatus(Transform parent, CityDemand demand)
	{
		string claim = ClaimFor(demand);
		var row = LayoutHelper.AddUIChild(parent, "EnterpriseStatus");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var record = !string.IsNullOrEmpty(claim) ? CompanyRegistry.ByGuid(claim) : null;
		if (record != null)
		{
			var dot = LayoutHelper.AddUIChild(row.transform, "CompanyDot");
			var dotPanel = dot.AddComponent<Panel>();
			dotPanel.CornersType = PanelCornerType.Round3;
			dotPanel.color = MpUi.ColorOf(record.ColorHex, record.Name);
			var dotLayout = dot.AddComponent<LayoutElement>();
			dotLayout.preferredWidth = MpUi.Scaled(5f);
			dotLayout.minWidth = dotLayout.preferredWidth;
			dotLayout.preferredHeight = MpUi.Scaled(5f);
			dotLayout.minHeight = dotLayout.preferredHeight;
			bool mine = record.Guid == CurrentCompanyGuid();
			var taken = MakeContractsText(row.transform,
				MpStrings.Get(mine ? "mp_ct_city_taken_mine" : "mp_ct_city_taken_by", record.Name),
				8, mine ? CityGreen : PartyMuted, bold: mine);
			taken.alignment = TextAnchor.MiddleLeft;
			taken.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		else if (IsTaken(demand))
		{
			var unknown = MakeContractsText(row.transform, MpStrings.Get("mp_ct_city_taken_unknown"), 8, PartyMuted);
			unknown.alignment = TextAnchor.MiddleLeft;
			unknown.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
		else
		{
			var free = MakeContractsText(row.transform, MpStrings.Get("mp_ct_city_free_line"), 8, CityGreen, bold: true);
			free.alignment = TextAnchor.MiddleLeft;
			free.horizontalOverflow = HorizontalWrapMode.Overflow;
		}
	}

	private static ButtonEx AddContractsButton(Transform parent, string name, string label, Action onClick,
		Color background, Color foreground, bool bold = false, float height = 24f, float horizontalPadding = 8f,
		bool link = false)
	{
		var go = LayoutHelper.AddUIChild(parent, name);
		var panel = go.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = background;
		LayoutHelper.MakeLayoutGroup(go.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(horizontalPadding), (int)MpUi.Scaled(horizontalPadding), 0, 0),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var layout = go.AddComponent<LayoutElement>();
		layout.preferredHeight = MpUi.Scaled(height);
		layout.minHeight = layout.preferredHeight;
		var text = MakeContractsText(go.transform, label, 9, foreground, bold);
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		text.verticalOverflow = VerticalWrapMode.Overflow;
		text.raycastTarget = false;
		text.gameObject.AddComponent<LayoutElement>();
		var button = go.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			try
			{
				onClick?.Invoke();
			}
			catch (Exception ex)
			{
				MpLog.Error($"PlayersWindow button {name} failed: {ex.Message}");
			}
		});
		return button;
	}

	private void GoToCity(City city)
	{
		if (city == null)
		{
			return;
		}
		try
		{
			MpUi.CloseIfOpen<PlayersWindow>();
			if (city.CityHall != null)
			{
				GameCameraViewHelper.TryGoTo(city.CityHall);
			}
			else
			{
				GameCameraViewHelper.TryGoTo(city.GetSurfacePosition());
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PlayersWindow.GoToCity failed: {ex.Message}");
		}
	}
}

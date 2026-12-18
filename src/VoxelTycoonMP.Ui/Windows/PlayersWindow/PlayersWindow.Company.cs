using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Окно игроков, вкладка компании: блоки компаний с деньгами и счётчиками.
public partial class PlayersWindow
{
	private string _companySignature;

	private static (int Buildings, int Vehicles, int Routes) CompanyCounts(Company company, Dictionary<Company, int> routeCounts)
	{
		try
		{
			int buildingCount = LazyManager<BuildingManager>.Current.GetAll(company).Count;
			int vehicleCount = 0;
			var companyUnits = LazyManager<TrackUnitManager>.Current.GetAll(company);
			for (int i = 0; i < companyUnits.Count; i++)
			{
				if (companyUnits[i] is Vehicle)
				{
					vehicleCount++;
				}
			}
			routeCounts.TryGetValue(company, out int routeCount);
			return (buildingCount, vehicleCount, routeCount);
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("PlayersWindow.CompanyCounts", ex);
			return (0, 0, 0);
		}
	}

	// маршруты по компаниям одним проходом на перестройку вкладки: раньше каждый
	// BuildCompanyOverview сканировал все маршруты заново — по полному проходу на
	// каждую компанию при каждой перестройке (~раз в секунду, пока вкладка открыта:
	// Money в сигнатуре меняется почти при каждом опросе). Маршрут относится к
	// компании первой своей машины — тот же признак, что и в исходном подсчёте
	private static Dictionary<Company, int> CountRoutesByCompany()
	{
		var routeCounts = new Dictionary<Company, int>();
		var routes = LazyManager<VehicleRouteManager>.Current.Routes;
		for (int i = 0; i < routes.Count; i++)
		{
			var vehicles = routes[i].Vehicles;
			if (vehicles.Count > 0)
			{
				var owner = vehicles[0].Company;
				if (owner != null)
				{
					routeCounts.TryGetValue(owner, out int owned);
					routeCounts[owner] = owned + 1;
				}
			}
		}
		return routeCounts;
	}

	private void RebuildCompanyTab()
	{
		var root = _companyRoot;
		if (root == null)
		{
			return;
		}
		string compSig = BuildCompanySignature();
		if (compSig == _companySignature && root.childCount > 0)
		{
			return;
		}
		_companySignature = null;
		MpLog.Dbg("UI rebuild PlayersWindow/Компания");
		for (int childIndex = root.childCount - 1; childIndex >= 0; childIndex--)
		{
			Destroy(root.GetChild(childIndex).gameObject);
		}
		try
		{
			var record = CurrentCompanyRecord();
			if (record == null)
			{
				AddSessionCaption(root, MpStrings.Get("mp_owner_awaiting"));
				_companySignature = compSig;
				return;
			}
			var routeCounts = CountRoutesByCompany();
			var selectedCompany = CompanyRegistry.GameCompany(record);
			if (selectedCompany != null)
			{
				AddCompanyBlock(root, record, selectedCompany, routeCounts, true);
			}
			for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
			{
				var otherRecord = CompanyRegistry.Companies[i];
				if (otherRecord == record)
				{
					continue;
				}
				var otherCompany = CompanyRegistry.GameCompany(otherRecord);
				if (otherCompany != null)
				{
					AddCompanyBlock(root, otherRecord, otherCompany, routeCounts, false);
				}
			}
			var foot = MpUi.MakeText(root, MpStrings.Get("mp_ui_company_foot"), 10, PartyMuted);
			foot.alignment = TextAnchor.MiddleLeft;
			foot.horizontalOverflow = HorizontalWrapMode.Wrap;
			_companySignature = compSig;
		}
		catch (Exception ex)
		{
			MpLog.Error($"RebuildCompanyTab failed: {ex.Message}");
		}
	}

	private void AddCompanyBlock(Transform root, CompanyRecord record, Company company, Dictionary<Company, int> routeCounts, bool yours)
	{
		var block = LayoutHelper.AddUIChild(root, "CompanyBlock");
		LayoutHelper.MakeLayoutGroup(block.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(3f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		var header = LayoutHelper.AddUIChild(block.transform, "CompanyHeader");
		var headerPanel = header.AddComponent<Panel>();
		headerPanel.CornersType = PanelCornerType.Round3;
		headerPanel.color = new Color32(0x30, 0x30, 0x30, 0xff);
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(5f), (int)MpUi.Scaled(5f)),
			MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.preferredHeight = MpUi.Scaled(28f);
		headerLayout.minHeight = headerLayout.preferredHeight;
		string titleText = MpStrings.Get(yours ? "mp_ui_your_company" : "mp_ui_other_company").ToUpperInvariant();
		var title = MpUi.MakeText(header.transform, titleText, 10, PartyWhite, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		title.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var tag = MpUi.MakeText(header.transform, record.Name, 10, new Color32(0xc3, 0xc3, 0xc3, 0xff));
		tag.alignment = TextAnchor.MiddleRight;
		tag.horizontalOverflow = HorizontalWrapMode.Overflow;

		var body = LayoutHelper.AddUIChild(block.transform, "CompanyBody");
		var bodyPanel = body.AddComponent<Panel>();
		bodyPanel.CornersType = PanelCornerType.Round3;
		bodyPanel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(body.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f)),
			MpUi.Scaled(8f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		var nameRow = LayoutHelper.AddUIChild(body.transform, "CompanyNameRow");
		LayoutHelper.MakeLayoutGroup(nameRow.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var name = MpUi.MakeText(nameRow.transform, record.Name, 17, PartyText, bold: true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var money = MpUi.MakeText(nameRow.transform, company.Money.ToString("N0"), 15, new Color32(0x94, 0xc5, 0x2c, 0xff), bold: true);
		money.alignment = TextAnchor.MiddleRight;
		money.horizontalOverflow = HorizontalWrapMode.Overflow;

		var counts = CompanyCounts(company, routeCounts);
		var stats = LayoutHelper.AddUIChild(body.transform, "CompanyStats");
		LayoutHelper.MakeLayoutGroup(stats.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddCompanyStat(stats.transform, "mp_co_buildings", counts.Buildings.ToString());
		AddCompanyStat(stats.transform, "mp_co_vehicles", counts.Vehicles.ToString());
		AddCompanyStat(stats.transform, "mp_co_routes", counts.Routes.ToString());
		AddCompanyStat(stats.transform, "mp_co_value", company.Value.ToString("N0"));
	}

	private static void AddCompanyStat(Transform parent, string labelKey, string value)
	{
		var tile = LayoutHelper.AddUIChild(parent, "CompanyStat");
		var panel = tile.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xfa, 0xfa, 0xfa, 0xff);
		var tileLayout = tile.AddComponent<LayoutElement>();
		tileLayout.flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(tile.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(7f), (int)MpUi.Scaled(7f), (int)MpUi.Scaled(5f), (int)MpUi.Scaled(5f)),
			0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var label = MpUi.MakeText(tile.transform, MpStrings.Get(labelKey).ToUpperInvariant(), 9, PartyMuted, bold: true);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		var number = MpUi.MakeText(tile.transform, value, 14, PartyText, bold: true);
		number.alignment = TextAnchor.MiddleLeft;
		number.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	// единая точка «своя компания» для UI: назначенная хостом (MyCompanyGuid),
	// до назначения — главная; null, если записи ещё нет. Вкладке компании нужна
	// сама запись, гуид-потребители (летопись, контракты) — CurrentCompanyGuid
	private static CompanyRecord CurrentCompanyRecord()
	{
		string myCompanyGuid = CompanyClient.MyCompanyGuid;
		return myCompanyGuid != null ? CompanyRegistry.ByGuid(myCompanyGuid) : CompanyRegistry.MainRecord;
	}

	private static string CurrentCompanyGuid()
	{
		try
		{
			return CurrentCompanyRecord()?.Guid;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("PlayersWindow.CurrentCompanyGuid", swallowed);
			return null;
		}
	}
}

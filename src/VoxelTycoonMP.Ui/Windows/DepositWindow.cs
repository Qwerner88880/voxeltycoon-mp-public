using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Окно месторождения в новом стиле: крупно остаток, полоса, три показателя
// зоны, серая поясняющая строка и кнопки внизу. Список компаний и покупка
// дополнительного места сохранены под основным блоком.
public class DepositWindow : RichWindow
{
	private bool _initialized;

	private Transform _body;

	private int _depositId;

	private string _signature;

	private float _purchaseLockUntil;

	private float _nextRefresh;

	private BorderedVoxelSelection _zoneSelection;

	private float _zoneHideAt;

	private const float PurchaseLockSeconds = 2f;

	public static void Open(int depositId)
	{
		var window = MpUi.Open<DepositWindow>(0);
		if (window == null)
		{
			return;
		}
		if (!window._initialized)
		{
			window.Initialize();
		}
		window._depositId = depositId;
		window._signature = null;
		window.Rebuild();
		window.Show();
	}

	private void Initialize()
	{
		_initialized = true;
		Draggable = true;
		Width = Constraint.Fixed(MpUi.Scaled(370f));
		Height = Constraint.FitContent(null);
		Title = MpStrings.Get("mp_dep_window");
		_body = MpUi.MakePanelBody(ContentContainer.transform, "DepositBody");
		var outer = _body.parent.GetComponent<Panel>();
		if (outer != null)
		{
			outer.color = Color.white;
		}
		LayoutHelper.MakeLayoutGroup(_body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		Closed += ClearZone;
	}

	protected override void OnUpdate()
	{
		base.OnUpdate();
		if (_zoneSelection != null && Time.unscaledTime >= _zoneHideAt)
		{
			ClearZone();
		}
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 1f;
		try
		{
			Rebuild();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DepositWindow.OnUpdate failed: {ex.Message}");
		}
	}

	private static Deposit FindDeposit(int id)
	{
		var manager = Manager<DepositManager>.Current;
		if (manager == null)
		{
			return null;
		}
		var all = manager.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] != null && all[i].Id == id)
			{
				return all[i];
			}
		}
		return null;
	}

	private void Rebuild()
	{
		if (_body == null)
		{
			return;
		}
		var deposit = FindDeposit(_depositId);
		string myGuid = CompanyClient.MyCompanyGuid ?? CompanyRegistry.MainRecord?.Guid;
		var counts = deposit != null ? DepositRules.ExtractorsByCompany(deposit.Id) : new Dictionary<int, int>();
		var mined = deposit != null ? DepositRules.MinedByCompany(deposit.Id) : new Dictionary<int, int>();
		var stock = deposit != null ? ReadStock(deposit, myGuid) : default;
		string signature = deposit == null
			? "none"
			: $"{deposit.Id}|{(int)deposit.Count}|{DepositClaims.SnapshotJson()}|{myGuid}|{DepositClaims.Active}|"
				+ $"{string.Join(",", counts)}|{string.Join(",", mined)}|{stock.Total}|{stock.HasWarehouse}|{stock.HasCompany}";
		if (signature == _signature)
		{
			return;
		}
		_signature = signature;
		Clear(_body);
		if (deposit == null)
		{
			AddGrayNote(MpStrings.Get("mp_dep_gone"));
			return;
		}
		Title = deposit.DisplayName;
		BuildTop(deposit, stock);
		BuildProgress(deposit);
		BuildStats(deposit);
		BuildZoneNote();
		BuildClaims(deposit, counts, mined, myGuid);
		var showZone = MpButtonFactory.AddWide(_body, MpStrings.Get("mp_dep_show_zone"),
			new Color32(0x56, 0x56, 0x56, 0xff), () => ShowZone(deposit));
		showZone.GetComponent<LayoutElement>().preferredHeight = RefPx(46f);
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private static void Clear(Transform parent)
	{
		for (int i = parent.childCount - 1; i >= 0; i--)
		{
			Destroy(parent.GetChild(i).gameObject);
		}
	}

	private static (int Total, bool HasWarehouse, bool HasCompany) ReadStock(Deposit deposit, string myGuid)
	{
		var company = CompanyRegistry.GameCompany(CompanyRegistry.ByGuid(myGuid));
		if (company == null)
		{
			return (0, false, false);
		}
		int total = 0;
		bool hasWarehouse = false;
		var warehouses = LazyManager<BuildingManager>.Current.GetAll<Warehouse>();
		for (int i = 0; i < warehouses.Count; i++)
		{
			var warehouse = warehouses[i];
			if (warehouse == null || warehouse.Company != company || warehouse.Storage == null
				|| warehouse.Storage.Item == null || warehouse.Storage.Item.AssetId != deposit.Item.AssetId)
			{
				continue;
			}
			hasWarehouse = true;
			total += warehouse.Storage.Count;
		}
		return (total, hasWarehouse, true);
	}

	private void BuildTop(Deposit deposit, (int Total, bool HasWarehouse, bool HasCompany) stock)
	{
		var top = LayoutHelper.AddUIChild(_body, "DepositTop");
		LayoutHelper.MakeLayoutGroup(top.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(20f), (int)RefPx(16f)), RefPx(16f),
			TextAnchor.LowerLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddFigure(top.transform, MpStrings.Get("mp_dep_left_cap"), 38f, ((int)deposit.Count).ToString("N0"), true);
		string storedText = !stock.HasCompany ? MpStrings.Get("mp_dep_no_data")
			: stock.HasWarehouse ? stock.Total.ToString("N0")
			: MpStrings.Get("mp_dep_no_storage");
		var storedColumn = AddFigure(top.transform, MpStrings.Get("mp_dep_storage_cap"), 20f, storedText, false);
		Tooltip.For(storedColumn, MpStrings.Get("mp_dep_storage_tip"), null);
	}

	private static Transform AddFigure(Transform parent, string caption, float numberSize, string number, bool flexible)
	{
		var column = LayoutHelper.AddUIChild(parent, "DepositFigure");
		LayoutHelper.MakeLayoutGroup(column.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.LowerLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		if (flexible)
		{
			column.AddComponent<LayoutElement>().flexibleWidth = 1f;
		}
		var cap = RefText(column.transform, caption.ToUpperInvariant(), 10f, new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
		cap.alignment = TextAnchor.MiddleLeft;
		cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		var value = RefText(column.transform, number, numberSize, new Color32(0x33, 0x33, 0x33, 0xff));
		value.alignment = TextAnchor.MiddleLeft;
		value.horizontalOverflow = HorizontalWrapMode.Overflow;
		return column.transform;
	}

	private void BuildProgress(Deposit deposit)
	{
		float fraction = deposit.Capacity > 0f ? Mathf.Clamp01(deposit.Count / deposit.Capacity) : 0f;
		var wrap = LayoutHelper.AddUIChild(_body, "DepositProgressWrap");
		LayoutHelper.MakeLayoutGroup(wrap.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), 0, (int)RefPx(18f)), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var bar = LayoutHelper.AddUIChild(wrap.transform, "DepositProgressBg");
		var bg = bar.AddComponent<Image>();
		bg.color = new Color32(0xe6, 0xe6, 0xe6, 0xff);
		var barLayout = bar.AddComponent<LayoutElement>();
		barLayout.preferredHeight = RefPx(6f);
		barLayout.minHeight = barLayout.preferredHeight;
		barLayout.flexibleWidth = 1f;
		var fillGo = LayoutHelper.AddUIChild(bar.transform, "DepositProgressFill");
		var fill = fillGo.AddComponent<Image>();
		fill.color = new Color32(0x84, 0xcc, 0x16, 0xff);
		var rect = (RectTransform)fillGo.transform;
		rect.anchorMin = Vector2.zero;
		rect.anchorMax = new Vector2(fraction, 1f);
		rect.offsetMin = Vector2.zero;
		rect.offsetMax = Vector2.zero;
	}

	private void BuildStats(Deposit deposit)
	{
		var stats = LayoutHelper.AddUIChild(_body, "DepositStats");
		var panel = stats.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		LayoutHelper.MakeLayoutGroup(stats.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(14f), (int)RefPx(14f)), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		AddStat(stats.transform, MpStrings.Get("mp_dep_l_radius"), deposit.Radius.ToString(), false);
		AddStat(stats.transform, MpStrings.Get("mp_dep_l_zone"), DepositClaims.ForbiddenRadius(deposit).ToString("0"), true);
		AddStat(stats.transform, MpStrings.Get("mp_dep_l_bought"), DepositClaims.TotalPurchases(deposit.Id).ToString(), true);
	}

	private static void AddStat(Transform parent, string label, string value, bool separator)
	{
		var block = LayoutHelper.AddUIChild(parent, "DepositStat");
		var blockLayout = block.AddComponent<LayoutElement>();
		blockLayout.flexibleWidth = 1f;
		if (separator)
		{
			var border = LayoutHelper.AddUIChild(parent, "DepositStatBorder");
			var image = border.AddComponent<Image>();
			image.color = new Color32(0xe4, 0xe4, 0xe4, 0xff);
			var borderLayout = border.AddComponent<LayoutElement>();
			borderLayout.preferredWidth = RefPx(1f);
			borderLayout.minWidth = borderLayout.preferredWidth;
			borderLayout.preferredHeight = RefPx(68f);
			borderLayout.minHeight = borderLayout.preferredHeight;
			border.transform.SetAsLastSibling();
		}
		LayoutHelper.MakeLayoutGroup(block.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(separator ? (int)RefPx(16f) : (int)RefPx(26f), 0, 0, 0), RefPx(2f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var cap = RefText(block.transform, label, 10f, new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
		cap.alignment = TextAnchor.MiddleLeft;
		cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		var number = RefText(block.transform, value, 30f, new Color32(0x33, 0x33, 0x33, 0xff));
		number.alignment = TextAnchor.MiddleLeft;
		number.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void BuildZoneNote()
	{
		var wrap = LayoutHelper.AddUIChild(_body, "DepositZoneNote");
		LayoutHelper.MakeLayoutGroup(wrap.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(10f), (int)RefPx(10f)), RefPx(10f),
			TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(wrap.transform, MpStrings.Get("mp_dep_zone_note"), 12f, new Color32(0x88, 0x88, 0x88, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
		text.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
	}

	private void BuildClaims(Deposit deposit, Dictionary<int, int> counts, Dictionary<int, int> mined, string myGuid)
	{
		if (!DepositClaims.Active)
		{
			AddGrayNote(MpStrings.Get("mp_dep_only_separate"));
			return;
		}
		var section = LayoutHelper.AddUIChild(_body, "DepositCompanies");
		LayoutHelper.MakeLayoutGroup(section.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), 0, (int)RefPx(8f)), RefPx(4f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var cap = RefText(section.transform, MpStrings.Get("mp_dep_companies"), 10f, new Color32(0xa8, 0xa8, 0xa8, 0xff), bold: true);
		cap.alignment = TextAnchor.MiddleLeft;
		cap.horizontalOverflow = HorizontalWrapMode.Overflow;
		bool any = false;
		for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
		{
			var record = CompanyRegistry.Companies[i];
			var company = CompanyRegistry.GameCompany(record);
			int used = company != null && counts.TryGetValue(company.Id, out int c) ? c : 0;
			int minedTotal = company != null && mined.TryGetValue(company.Id, out int m) ? m : 0;
			int bought = DepositClaims.PurchasesOf(deposit.Id, record.Guid);
			if (used == 0 && bought == 0 && record.Guid != myGuid)
			{
				continue;
			}
			any = true;
			string mark = record.Guid == myGuid ? $" ({MpStrings.Get("mp_owner_yours")})" : "";
			var row = RefText(section.transform, MpStrings.Get("mp_dep_row", record.Name + mark, used.ToString(),
				DepositClaims.SlotsOf(deposit.Id, record.Guid).ToString(), StringHelper.Simplify(minedTotal)), 12f,
				new Color32(0x55, 0x55, 0x55, 0xff));
			row.alignment = TextAnchor.UpperLeft;
			row.horizontalOverflow = HorizontalWrapMode.Wrap;
			row.lineSpacing = 1.1f;
		}
		if (!any)
		{
			AddGrayNote(MpStrings.Get("mp_dep_none"));
		}
		var last = DepositClaims.LastOf(deposit.Id);
		if (last != null)
		{
			AddGrayNote(MpStrings.Get("mp_dep_last", CompanyRegistry.ByGuid(last.CompanyGuid)?.Name ?? "?",
				UIFormat.Money.Format(last.Price)));
		}
		if (string.IsNullOrEmpty(myGuid))
		{
			return;
		}
		if (!DepositClaims.CanPurchase(deposit.Id, myGuid))
		{
			AddGrayNote(MpStrings.Get("mp_dep_max", DepositClaims.MaxPurchases.ToString()));
			return;
		}
		double price = DepositClaims.NextPrice(deposit.Id, myGuid);
		string priceText = UIFormat.Money.Format(price);
		int depositId = deposit.Id;
		MpButtonFactory.AddWide(section.transform,
			MpStrings.Get("mp_dep_buy", priceText, DepositClaims.RadiusStep.ToString()),
			new Color32(0x5b, 0x8f, 0x24, 0xff), () => Purchase(depositId));
	}

	private void Purchase(int depositId)
	{
		if (Time.unscaledTime < _purchaseLockUntil)
		{
			return;
		}
		_purchaseLockUntil = Time.unscaledTime + PurchaseLockSeconds;
		EconomyIntents.PurchaseDepositSlot(depositId);
		Rebuild();
	}

	private void AddGrayNote(string text)
	{
		var box = LayoutHelper.AddUIChild(_body, "DepositNote");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(26f), (int)RefPx(26f), (int)RefPx(10f), (int)RefPx(10f)), 0f,
			TextAnchor.UpperLeft, LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var note = RefText(box.transform, text, 12f, new Color32(0x77, 0x77, 0x77, 0xff));
		note.alignment = TextAnchor.UpperLeft;
		note.horizontalOverflow = HorizontalWrapMode.Wrap;
		note.lineSpacing = 1.15f;
	}

	private static void FocusDeposit(Deposit deposit)
	{
		try
		{
			var camera = GameCameraView.Current;
			if (camera != null)
			{
				camera.SetTarget(new Vector3(deposit.Position.X, deposit.Position.Y, deposit.Position.Z), true);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DepositWindow.FocusDeposit failed: {ex.Message}");
		}
	}

	private void ShowZone(Deposit deposit)
	{
		FocusDeposit(deposit);
		MoveAsideForZone();
		ClearZone();
		try
		{
			int radius = Mathf.Max(1, Mathf.CeilToInt(DepositClaims.ForbiddenRadius(deposit)));
			var selection = new BorderedVoxelSelection(new Material(R.Materials.RegionSelection))
			{
				ColorOverride = Color.black
			};
			selection.SelectCircleSurface(deposit.Position, radius, Color.white);
			_zoneSelection = selection;
			_zoneHideAt = Time.unscaledTime + 4f;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DepositWindow.ShowZone failed: {ex.Message}");
			ClearZone();
		}
	}

	// Окно по центру перекрывало бы круг зоны: сдвигаем его к правому краю на время показа.
	private void MoveAsideForZone()
	{
		try
		{
			var rect = (RectTransform)transform;
			var canvas = rect.GetComponentInParent<Canvas>();
			float scale = canvas != null && canvas.scaleFactor > 0.01f ? canvas.scaleFactor : 1f;
			float shift = Screen.width * 0.32f / scale;
			rect.anchoredPosition += new Vector2(shift, 0f);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DepositWindow.MoveAsideForZone failed: {ex.Message}");
		}
	}

	private void ClearZone()
	{
		if (_zoneSelection == null)
		{
			return;
		}
		try
		{
			_zoneSelection.Destroy();
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("DepositWindow.ClearZone", ex);
		}
		_zoneSelection = null;
	}
}

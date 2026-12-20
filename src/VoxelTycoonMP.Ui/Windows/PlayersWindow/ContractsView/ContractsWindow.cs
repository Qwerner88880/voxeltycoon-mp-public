using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using VoxelTycoon;

namespace VoxelTycoonMP.Ui.ContractsView
{
	public class City
	{
		public string Id;
		public string Name;
		public bool Expanded = true;
		public List<Enterprise> Enterprises = new List<Enterprise>();
	}

	public class Enterprise
	{
		public string Name;
		public string Resource;
		public int Demand;
		public int Price;
		public int Satisfaction;
		public string Owner;
	}

	public class PlayerContract
	{
		public int ContractId;
		public string From;
		public string To;
		public string Resource;
		public int DaysLeft;
		public int Satisfaction;
		public bool CanRenew;
	}

	public class ContractsModel
	{
		public string Me;
		public Dictionary<string, Color> PlayerColors = new Dictionary<string, Color>();
		public int TotalCities;
		public List<City> Cities = new List<City>();
		public List<PlayerContract> PlayerContracts = new List<PlayerContract>();
		public int PlayerContractsTotal = -1;
		public int LowSatisfaction = 40;
	}

	public static class Theme
	{
		public static readonly Color WindowBg = Ui.Hex("#e8e8e8");
		public static readonly Color HeaderBg = Ui.Hex("#2d2d2d");
		public static readonly Color TabBg = Ui.Hex("#3b3b3b");
		public static readonly Color TabText = Ui.Hex("#e6e6e6");
		public static readonly Color Title = Ui.Hex("#f2f2f2");
		public static readonly Color CloseIcon = Ui.Hex("#6f6f6f");
		public static readonly Color Text = Ui.Hex("#222222");
		public static readonly Color Text2 = Ui.Hex("#555555");
		public static readonly Color Muted = Ui.Hex("#777777");
		public static readonly Color Muted2 = Ui.Hex("#8a8a8a");
		public static readonly Color Card = Color.white;
		public static readonly Color Border = Ui.Hex("#e2e2e2");
		public static readonly Color Chip = Ui.Hex("#dcdcdc");
		public static readonly Color Green = Ui.Hex("#4e8a10");
		public static readonly Color GreenText = Ui.Hex("#3f7d0b");
		public static readonly Color GreenBg = Ui.Hex("#edf6e1");
		public static readonly Color GreenLine = Ui.Hex("#c6e2a6");
		public static readonly Color GreenPill = Ui.Hex("#dff0c9");
		public static readonly Color SatGood = Ui.Hex("#5e9a1c");
		public static readonly Color SatLow = Ui.Hex("#d07a17");
		public static readonly Color Track = Ui.Hex("#e2e2e2");
		public static readonly Color Input = Ui.Hex("#cfcfcf");
	}

	public class ContractsWindow : MonoBehaviour, IDragHandler
	{
		public event Action<City> GoToCity;
		public event Action<City> OpenCity;
		public event Action<PlayerContract> Renew;
		public event Action<int> TabSelected;
		public event Action Closed;

		const int ContractsTab = 4;

		ContractsModel model;
		RectTransform content;
		string query = "";
		Text companiesChip;

		public static ContractsWindow Create(Transform parent, ContractsModel model)
		{
			var root = Ui.Rect("ContractsWindow", parent);
			root.anchorMin = root.anchorMax = root.pivot = new Vector2(0.5f, 0.5f);
			root.sizeDelta = new Vector2(783, 544);
			var w = root.gameObject.AddComponent<ContractsWindow>();
			w.model = model;
			w.Build(root);
			w.Render();
			Canvas.ForceUpdateCanvases();
			LayoutRebuilder.ForceRebuildLayoutImmediate(root);
			return w;
		}

		public void SetModel(ContractsModel m)
		{
			model = m;
			Render();
		}

		public void OnDrag(PointerEventData eventData)
		{
			var rt = (RectTransform)transform;
			var canvas = GetComponentInParent<Canvas>();
			float scale = canvas != null ? canvas.scaleFactor : 1f;
			var position = rt.anchoredPosition + eventData.delta / Mathf.Max(0.01f, scale);
			var parent = rt.parent as RectTransform;
			if (parent != null)
			{
				float maxX = Mathf.Max(0f, (parent.rect.width - rt.rect.width) * 0.5f);
				float maxY = Mathf.Max(0f, (parent.rect.height - rt.rect.height) * 0.5f);
				position.x = Mathf.Clamp(position.x, -maxX, maxX);
				position.y = Mathf.Clamp(position.y, -maxY, maxY);
			}
			rt.anchoredPosition = position;
		}

		void Build(RectTransform root)
		{
			var bg = Ui.Image(root, Theme.WindowBg, 10);
			root.gameObject.AddComponent<Mask>().showMaskGraphic = true;
			bg.raycastTarget = true;
			Ui.V(root, 0, new RectOffset(0, 0, 0, 0), TextAnchor.UpperLeft);

			var header = Ui.Rect("Header", root);
			Ui.Image(header, Theme.HeaderBg);
			Ui.Size(header, h: 52);
			var title = Ui.Label(header, MpStrings.Get("mp_party_title"), 14, Theme.Title);
			title.alignment = TextAnchor.MiddleCenter;
			Ui.Stretch(title.rectTransform);
			var close = Ui.Rect("Close", header);
			close.anchorMin = close.anchorMax = new Vector2(1, 0.5f);
			close.pivot = new Vector2(1, 0.5f);
			close.anchoredPosition = new Vector2(-12, 0);
			close.sizeDelta = new Vector2(26, 26);
			var closeHit = Ui.Image(close, new Color(0, 0, 0, 0));
			Ui.Cross(close, 11, 1.3f, Theme.CloseIcon);
			Ui.Button(close.gameObject, closeHit, () => { if (Closed != null) Closed(); });

			var tabs = Ui.Rect("Tabs", root);
			Ui.Image(tabs, Theme.HeaderBg);
			Ui.Size(tabs, h: 30);
			var tl = Ui.H(tabs, 0, new RectOffset(3, 3, 0, 0), TextAnchor.LowerLeft);
			tl.childForceExpandWidth = true;
			string[] tabNames =
			{
				MpStrings.Get("mp_tab_players"), MpStrings.Get("mp_tab_game"), MpStrings.Get("mp_tab_rights"),
				MpStrings.Get("mp_tab_company"), MpStrings.Get("mp_tab_contracts"), MpStrings.Get("mp_tab_history")
			};
			for (int i = 0; i < tabNames.Length; i++)
			{
				int index = i;
				bool active = i == ContractsTab;
				var tab = Ui.Rect("Tab_" + i, tabs);
				Ui.Size(tab, h: 30, flexW: 1);
				var tabImg = Ui.Image(tab, active ? Theme.WindowBg : Theme.TabBg, active ? 10 : 0);
				if (active)
				{
					var patch = Ui.Rect("Bottom", tab);
					patch.anchorMin = Vector2.zero;
					patch.anchorMax = new Vector2(1, 0.5f);
					patch.offsetMin = patch.offsetMax = Vector2.zero;
					Ui.Image(patch, Theme.WindowBg).raycastTarget = false;
				}
				var label = Ui.Label(tab, tabNames[i], 14, active ? Theme.Text : Theme.TabText);
				label.alignment = TextAnchor.MiddleCenter;
				Ui.Stretch(label.rectTransform);
				Ui.Button(tab.gameObject, tabImg, () => { if (TabSelected != null) TabSelected(index); });
			}

			var body = Ui.Rect("Body", root);
			Ui.Size(body, h: 462, flexH: 1, flexW: 1);
			var scroll = body.gameObject.AddComponent<ScrollRect>();
			scroll.horizontal = false;
			scroll.movementType = ScrollRect.MovementType.Clamped;
			scroll.scrollSensitivity = 30;
			var viewport = Ui.Rect("Viewport", body);
			Ui.Stretch(viewport);
			viewport.gameObject.AddComponent<RectMask2D>();
			Ui.Image(viewport, new Color(0, 0, 0, 0));
			content = Ui.Rect("Content", viewport);
			content.anchorMin = new Vector2(0, 1);
			content.anchorMax = new Vector2(1, 1);
			content.pivot = new Vector2(0.5f, 1);
			content.offsetMin = content.offsetMax = Vector2.zero;
			Ui.V(content, 0, new RectOffset(20, 20, 18, 16), TextAnchor.UpperLeft);
			content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
			scroll.viewport = viewport;
			scroll.content = content;

			BuildTopRow();
		}

		RectTransform topRow;

		void BuildTopRow()
		{
			topRow = Ui.Rect("TopRow", content);
			Ui.H(topRow, 14, new RectOffset(0, 0, 0, 8), TextAnchor.MiddleLeft);
			var t = Ui.Label(topRow, MpStrings.Get("mp_tab_contracts"), 24, Theme.Text, bold: true);
			Ui.Size(t, flexW: 1);

			var chip = Ui.Rect("Companies", topRow);
			Ui.Image(chip, Theme.Chip, 12);
			Ui.H(chip, 0, new RectOffset(9, 9, 0, 0), TextAnchor.MiddleCenter);
			Ui.Size(chip, h: 24);
			companiesChip = Ui.Label(chip, "", 11, Theme.Text2);

			var search = Ui.BorderBox(topRow, Theme.Input, Color.white, 10, out var inner);
			Ui.Size(search, w: 165, h: 28);
			Ui.H(inner, 7, new RectOffset(9, 9, 0, 0), TextAnchor.MiddleLeft);
			Ui.Magnifier(inner, Theme.Muted);
			var field = Ui.Input(inner, MpStrings.Get("mp_ct_city_search"), 11);
			Ui.Size(field, flexW: 1, h: 26);
			field.onValueChanged.AddListener(v =>
			{
				query = (v ?? "").Trim().ToLowerInvariant();
				Render();
			});
		}

		public void Render()
		{
			if (model == null) return;
			for (int i = content.childCount - 1; i >= 0; i--)
			{
				var child = content.GetChild(i);
				if (child != topRow) Destroy(child.gameObject);
			}

			int companies = model.Cities.SelectMany(c => c.Enterprises).Select(e => e.Owner)
				.Where(o => !string.IsNullOrEmpty(o)).Distinct().Count();
			companiesChip.text = MpStrings.Get(companies == 1 ? "mp_ct_world_company_one" : "mp_ct_world_companies", companies);

			var cities = model.Cities.Where(c => c.Name.ToLowerInvariant().Contains(query)).ToList();
			int deals = cities.Sum(c => c.Enterprises.Count);
			SectionLabel(MpStrings.Get("mp_ct_city_deals").ToUpperInvariant() + " · " + deals,
				MpStrings.Get("mp_ct_city_access_count", model.Cities.Count, model.TotalCities));

			foreach (var c in cities) CityCard(c);

			int hidden = model.TotalCities - model.Cities.Count;
			if (hidden > 0)
			{
				var note = Ui.Label(content, MpStrings.Get("mp_ct_city_hidden_note", hidden), 11, Theme.Muted);
				note.GetComponent<LayoutElement>().minHeight = 30;
			}

			int pcTotal = model.PlayerContractsTotal >= 0 ? model.PlayerContractsTotal : model.PlayerContracts.Count;
			SectionLabel(MpStrings.Get("mp_ct_players").ToUpperInvariant() + " · " + pcTotal, null);
			foreach (var pc in model.PlayerContracts) PlayerContractCard(pc);
		}

		void SectionLabel(string left, string right)
		{
			var row = Ui.Rect("Label", content);
			Ui.H(row, 0, new RectOffset(3, 0, 0, 6), TextAnchor.LowerLeft);
			var l = Ui.Label(row, left, 10, Theme.Muted, bold: true);
			Ui.Size(l, flexW: 1);
			if (right != null)
			{
				var rightLabel = Ui.Label(row, right, 11, Theme.Muted);
				rightLabel.alignment = TextAnchor.LowerRight;
			}
		}

		void CityCard(City c)
		{
			var card = Ui.Rect("City_" + c.Name, content);
			Ui.Image(card, Theme.Card, 10);
			Ui.V(card, 6, new RectOffset(12, 12, 8, 8), TextAnchor.UpperLeft);
			Ui.Spacer(content, 7);

			var head = Ui.Rect("Head", card);
			Ui.H(head, 8, new RectOffset(6, 4, 0, 0), TextAnchor.MiddleLeft);
			var titleCol = Ui.Rect("Title", head);
			Ui.V(titleCol, 1, new RectOffset(0, 0, 0, 0), TextAnchor.UpperLeft);
			Ui.Size(titleCol, flexW: 1);
			Ui.Label(titleCol, c.Name, 15, Theme.Text, bold: true);

			var legend = Ui.Rect("Legend", titleCol);
			Ui.H(legend, 7, new RectOffset(0, 0, 0, 0), TextAnchor.MiddleLeft);
			BuildCityLegend(legend, c);

			var go = Ui.Rect("GoToCity", head);
			Ui.Image(go, Theme.GreenBg, 10);
			var goOutline = go.gameObject.AddComponent<Outline>();
			goOutline.effectColor = Theme.GreenLine;
			goOutline.effectDistance = new Vector2(1f, -1f);
			Ui.H(go, 0, new RectOffset(15, 15, 0, 0), TextAnchor.MiddleCenter);
			Ui.Size(go, h: 28);
			Ui.Label(go, MpStrings.Get("mp_ct_city_go"), 12, Theme.GreenText, bold: true);
			Ui.Button(go.gameObject, go.GetComponent<Image>(), () => { if (GoToCity != null) GoToCity(c); });

			var pill = Ui.Rect("Count", head);
			Ui.Image(pill, Theme.GreenPill, 11);
			Ui.H(pill, 0, new RectOffset(9, 9, 0, 0), TextAnchor.MiddleCenter);
			Ui.Size(pill, h: 22);
			Ui.Label(pill, MpStrings.Get(c.Enterprises.Count == 1 ? "mp_ct_city_enterprise_one" : "mp_ct_city_enterprises",
				c.Enterprises.Count), 12, Theme.GreenText, bold: true);

			var toggle = Ui.Rect("Collapse", head);
			Ui.Size(toggle, w: 18, h: 22);
			var hit = Ui.Image(toggle, new Color(0, 0, 0, 0));
			Ui.Chevron(toggle, c.Expanded, Theme.Text2);
			Ui.Button(toggle.gameObject, hit, () =>
			{
				c.Expanded = !c.Expanded;
				Render();
			});

			if (!c.Expanded) return;

			var grid = Ui.Rect("Enterprises", card);
			var gl = Ui.H(grid, 10, new RectOffset(0, 0, 0, 0), TextAnchor.UpperLeft);
			gl.childForceExpandWidth = true;
			int half = (c.Enterprises.Count + 1) / 2;
			var left = Ui.Rect("Left", grid);
			var right = Ui.Rect("Right", grid);
			foreach (var col in new[] { left, right })
			{
				Ui.V(col, 3, new RectOffset(0, 0, 0, 0), TextAnchor.UpperLeft);
				Ui.Size(col, w: 0, flexW: 1);
			}
			for (int i = 0; i < c.Enterprises.Count; i++)
				EnterpriseCell(i < half ? left : right, c.Enterprises[i]);
		}

		void BuildCityLegend(RectTransform legend, City c)
		{
			var counts = new Dictionary<string, int>();
			foreach (var e in c.Enterprises)
			{
				string k = string.IsNullOrEmpty(e.Owner) ? "" : e.Owner;
				int n;
				counts.TryGetValue(k, out n);
				counts[k] = n + 1;
			}
			bool first = true;
			foreach (var p in model.PlayerColors.Keys.Where(counts.ContainsKey))
			{
				if (!first) Ui.Label(legend, "·", 10, Theme.Muted2);
				first = false;
				var it = Ui.Rect("Item", legend);
				Ui.H(it, 3, new RectOffset(0, 0, 0, 0), TextAnchor.MiddleLeft);
				Ui.Dot(it, model.PlayerColors[p], 6);
				var legendLabel = Ui.Label(it, p.ToUpperInvariant() + (p == model.Me ? " " + MpStrings.Get("mp_ct_you_marker") : "")
					+ " <b>" + counts[p] + "</b>", 10, Theme.Text2);
				legendLabel.supportRichText = true;
			}
			int free;
			if (counts.TryGetValue("", out free) && free > 0)
			{
				if (!first) Ui.Label(legend, "·", 10, Theme.Muted2);
				first = false;
				Ui.Label(legend, MpStrings.Get("mp_ct_city_free", free), 10, Theme.Green);
			}
			if (!first) Ui.Label(legend, "·", 10, Theme.Muted2);
			var open = Ui.Label(legend, MpStrings.Get("mp_ct_city_open"), 10, Theme.Green, bold: true);
			Ui.Button(open.gameObject, open, () => { if (OpenCity != null) OpenCity(c); });
		}

		void EnterpriseCell(RectTransform parent, Enterprise e)
		{
			Ui.BorderBox(parent, Theme.Border, Theme.Card, 8, out var inner);
			Ui.V(inner, 0, new RectOffset(10, 10, 3, 3), TextAnchor.UpperLeft);

			var head = Ui.Rect("Head", inner);
			Ui.H(head, 4, new RectOffset(0, 0, 0, 0), TextAnchor.MiddleLeft);
			Ui.Size(head, h: 18);
			var name = Ui.Label(head, e.Name, 12, Theme.Text, bold: true);
			Ui.Size(name, flexW: 1);
			if (e.Owner == model.Me)
			{
				Ui.Dot(head, model.PlayerColors[model.Me], 6);
				Ui.Label(head, MpStrings.Get("mp_ct_city_taken_mine", model.Me), 11, Theme.Green, bold: true);
			}
			else if (!string.IsNullOrEmpty(e.Owner))
			{
				Color oc;
				if (!model.PlayerColors.TryGetValue(e.Owner, out oc)) oc = Color.gray;
				Ui.Dot(head, oc, 6);
				Ui.Label(head, MpStrings.Get("mp_ct_city_taken_by", e.Owner), 11, Ui.Hex("#666666"));
			}
			else
			{
				Ui.Label(head, MpStrings.Get("mp_ct_city_free_line"), 11, Theme.Green);
			}

			var sat = Ui.Rect("Satisfaction", inner);
			Ui.H(sat, 8, new RectOffset(0, 0, 0, 0), TextAnchor.MiddleLeft);
			Ui.Size(sat, h: 17);
			var sl = Ui.Label(sat, MpStrings.Get("mp_ui_satisfaction"), 11, Theme.Muted2);
			Ui.Size(sl, w: 62);
			Color c = e.Satisfaction < model.LowSatisfaction ? Theme.SatLow : Theme.SatGood;
			Ui.Bar(sat, new Vector2(73, 4), e.Satisfaction / 100f, Theme.Track, c);
			Ui.Label(sat, e.Satisfaction + "%", 11, c, bold: true);

			var meta = Ui.Rect("Meta", inner);
			Ui.H(meta, 0, new RectOffset(0, 0, 0, 0), TextAnchor.MiddleLeft);
			Ui.Size(meta, h: 17);
			Ui.Size(Ui.Label(meta, MpStrings.Get("mp_ct_city_resource", e.Resource), 11, Theme.Text2), flexW: 1.25f);
			Ui.Size(Ui.Label(meta, MpStrings.Get("mp_ct_city_demand", e.Demand), 11, Ui.Hex("#666666")), flexW: 1);
			var priceLabel = Ui.Label(meta, MpStrings.Get("mp_ct_city_price", "$" + e.Price), 11, Ui.Hex("#666666"));
			priceLabel.alignment = TextAnchor.MiddleRight;
		}

		void PlayerContractCard(PlayerContract pc)
		{
			var card = Ui.Rect("PlayerContract", content);
			Ui.Image(card, Theme.Card, 10);
			Ui.H(card, 0, new RectOffset(15, 15, 9, 10), TextAnchor.MiddleLeft);
			var col = Ui.Rect("Text", card);
			Ui.V(col, 2, new RectOffset(0, 0, 0, 0), TextAnchor.UpperLeft);
			Ui.Size(col, flexW: 1);
			Ui.Label(col, pc.From + " → " + pc.To, 12, Theme.Text, bold: true);
			Ui.Label(col, pc.Resource + " · " + MpStrings.Get("mp_ui_days_left", pc.DaysLeft) + " · " + pc.Satisfaction + "%",
				11, Theme.Muted);
			if (pc.CanRenew)
			{
				var renew = Ui.Label(card, MpStrings.Get("mp_ct_renew") + " →", 12, Theme.Green, bold: true);
				Ui.Button(renew.gameObject, renew, () => { if (Renew != null) Renew(pc); });
			}
			Ui.Spacer(content, 6);
		}
	}

	public static class Ui
	{
		public static Font Font => R.Fonts.OpenSans.OpenSansRegular;
		public static Font BoldFont => R.Fonts.OpenSans.OpenSansSemiBold;

		public static Color Hex(string hex)
		{
			Color c;
			ColorUtility.TryParseHtmlString(hex, out c);
			return c;
		}

		public static RectTransform Rect(string name, Transform parent)
		{
			var go = new GameObject(name, typeof(RectTransform));
			go.layer = parent.gameObject.layer;
			go.transform.SetParent(parent, false);
			return (RectTransform)go.transform;
		}

		public static void Stretch(RectTransform rt)
		{
			rt.anchorMin = Vector2.zero;
			rt.anchorMax = Vector2.one;
			rt.offsetMin = rt.offsetMax = Vector2.zero;
		}

		public static Image Image(RectTransform rt, Color color, int radius = 0)
		{
			var img = rt.gameObject.AddComponent<Image>();
			img.color = color;
			if (radius > 0)
			{
				img.sprite = RoundedSprite.Get(radius);
				img.type = UnityEngine.UI.Image.Type.Sliced;
			}
			return img;
		}

		public static Text Label(Transform parent, string text, int size, Color color, bool bold = false)
		{
			var rt = Rect("Text", parent);
			var t = rt.gameObject.AddComponent<Text>();
			t.font = bold ? BoldFont : Font;
			t.text = text;
			t.fontSize = size;
			t.color = color;
			t.fontStyle = FontStyle.Normal;
			t.alignment = TextAnchor.MiddleLeft;
			t.horizontalOverflow = HorizontalWrapMode.Overflow;
			t.verticalOverflow = VerticalWrapMode.Overflow;
			t.raycastTarget = false;
			rt.gameObject.AddComponent<LayoutElement>();
			return t;
		}

		public static HorizontalLayoutGroup H(RectTransform rt, float spacing, RectOffset pad, TextAnchor align)
		{
			var g = rt.gameObject.AddComponent<HorizontalLayoutGroup>();
			g.spacing = spacing;
			g.padding = pad;
			g.childAlignment = align;
			g.childControlWidth = true;
			g.childControlHeight = true;
			g.childForceExpandWidth = false;
			g.childForceExpandHeight = false;
			return g;
		}

		public static VerticalLayoutGroup V(RectTransform rt, float spacing, RectOffset pad, TextAnchor align)
		{
			var g = rt.gameObject.AddComponent<VerticalLayoutGroup>();
			g.spacing = spacing;
			g.padding = pad;
			g.childAlignment = align;
			g.childControlWidth = true;
			g.childControlHeight = true;
			g.childForceExpandWidth = true;
			g.childForceExpandHeight = false;
			return g;
		}

		public static LayoutElement Size(Component c, float w = -1, float h = -1, float flexW = -1, float flexH = -1)
		{
			var le = c.GetComponent<LayoutElement>();
			if (le == null) le = c.gameObject.AddComponent<LayoutElement>();
			if (w >= 0) { le.preferredWidth = w; le.minWidth = w; }
			if (h >= 0) { le.preferredHeight = h; le.minHeight = h; }
			if (flexW >= 0) le.flexibleWidth = flexW;
			if (flexH >= 0) le.flexibleHeight = flexH;
			return le;
		}

		public static void Spacer(RectTransform parent, float h)
		{
			Size(Rect("Space", parent), h: h);
		}

		public static RectTransform BorderBox(RectTransform parent, Color border, Color fill, int radius, out RectTransform inner)
		{
			var outer = Rect("Box", parent);
			Image(outer, border, radius);
			V(outer, 0, new RectOffset(1, 1, 1, 1), TextAnchor.UpperLeft).childForceExpandHeight = true;
			inner = Rect("Inner", outer);
			Image(inner, fill, Mathf.Max(1, radius - 1));
			Size(inner, flexW: 1, flexH: 1);
			return outer;
		}

		public static Button Button(GameObject go, Graphic target, Action onClick)
		{
			target.raycastTarget = true;
			var b = go.GetComponent<Button>();
			if (b == null) b = go.AddComponent<Button>();
			b.targetGraphic = target;
			var cb = b.colors;
			cb.highlightedColor = new Color(0.94f, 0.94f, 0.94f, 1);
			cb.pressedColor = new Color(0.85f, 0.85f, 0.85f, 1);
			b.colors = cb;
			b.onClick.AddListener(() => onClick());
			return b;
		}

		public static Image Dot(RectTransform parent, Color color, float size)
		{
			var rt = Rect("Dot", parent);
			Size(rt, w: size, h: size);
			var img = Image(rt, color, Mathf.Max(1, Mathf.RoundToInt(size / 2)));
			img.raycastTarget = false;
			return img;
		}

		public static void Bar(RectTransform parent, Vector2 size, float value, Color track, Color fill)
		{
			var rt = Rect("Bar", parent);
			Size(rt, w: size.x, h: size.y);
			Image(rt, track, 2).raycastTarget = false;
			var f = Rect("Fill", rt);
			f.anchorMin = Vector2.zero;
			f.anchorMax = new Vector2(Mathf.Clamp01(value), 1);
			f.offsetMin = f.offsetMax = Vector2.zero;
			Image(f, fill, 2).raycastTarget = false;
		}

		public static InputField Input(RectTransform parent, string placeholder, int size)
		{
			var rt = Rect("Input", parent);
			var field = rt.gameObject.AddComponent<InputField>();
			var hit = Image(rt, new Color(0, 0, 0, 0));
			field.targetGraphic = hit;
			var text = Label(rt, "", size, Hex("#333333"));
			Stretch(text.rectTransform);
			text.supportRichText = false;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			var ph = Label(rt, placeholder, size, Hex("#8a8a8a"));
			Stretch(ph.rectTransform);
			field.textComponent = text;
			field.placeholder = ph;
			field.lineType = InputField.LineType.SingleLine;
			return field;
		}

		public static void Cross(RectTransform parent, float size, float thickness, Color color)
		{
			Line(parent, size * 1.3f, 45, color, Vector2.zero);
			Line(parent, size * 1.3f, -45, color, Vector2.zero);
		}

		public static void Chevron(RectTransform parent, bool up, Color color)
		{
			float dir = up ? 1 : -1;
			Line(parent, 6, 45 * dir, color, new Vector2(-2, 0));
			Line(parent, 6, -45 * dir, color, new Vector2(2, 0));
		}

		public static void Magnifier(RectTransform parent, Color color)
		{
			var box = Rect("Magnifier", parent);
			Size(box, w: 12, h: 12);
			var ring = Rect("Ring", box);
			ring.anchorMin = ring.anchorMax = new Vector2(0.42f, 0.58f);
			ring.sizeDelta = new Vector2(8, 8);
			Image(ring, color, 4).raycastTarget = false;
			var hole = Rect("Hole", ring);
			hole.anchorMin = hole.anchorMax = new Vector2(0.5f, 0.5f);
			hole.sizeDelta = new Vector2(5.4f, 5.4f);
			Image(hole, Color.white, 3).raycastTarget = false;
			Line(box, 4.5f, -45, color, new Vector2(3.2f, -3.2f));
		}

		static void Line(RectTransform parent, float length, float angle, Color color, Vector2 offset)
		{
			var rt = Rect("Line", parent);
			rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
			rt.sizeDelta = new Vector2(length, 1.3f);
			rt.anchoredPosition = offset;
			rt.localRotation = Quaternion.Euler(0, 0, angle);
			var img = rt.gameObject.AddComponent<Image>();
			img.color = color;
			img.raycastTarget = false;
			var le = rt.gameObject.AddComponent<LayoutElement>();
			le.ignoreLayout = true;
		}
	}

	public static class RoundedSprite
	{
		public static Sprite Get(int radius)
		{
			int size = radius * 2 + 2;
			var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
			tex.wrapMode = TextureWrapMode.Clamp;
			tex.filterMode = FilterMode.Bilinear;
			var px = new Color32[size * size];
			for (int y = 0; y < size; y++)
			{
				for (int x = 0; x < size; x++)
				{
					float cx = x + 0.5f, cy = y + 0.5f;
					float dx = cx < radius ? radius - cx : cx > size - radius ? cx - (size - radius) : 0;
					float dy = cy < radius ? radius - cy : cy > size - radius ? cy - (size - radius) : 0;
					float a = Mathf.Clamp01(radius - Mathf.Sqrt(dx * dx + dy * dy) + 0.5f);
					px[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
				}
			}
			tex.SetPixels32(px);
			tex.Apply(false, true);
			return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100, 0,
				SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));
		}
	}
}

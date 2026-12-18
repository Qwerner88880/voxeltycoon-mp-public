using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вкладка «История»: слева кто, справа фильтры действий и карточки «игрок за сессию».
// Геометрия и шрифты взяты из присланного HTML-референса: окно 780, сайдбар 190,
// шрифты 11–14, строки действий 34, сессия объединяет действия с паузой до 10 минут.
public partial class PlayersWindow
{
	private string _chronicleExpandedSession = "";

	private int _chronicleActorFilter = int.MinValue;

	private int _chronicleActionMask = 15;

	private string _chronicleSignature;

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private static Color HistText => new Color32(0x33, 0x33, 0x33, 0xff);

	private static Color HistMuted => new Color32(0x77, 0x77, 0x77, 0xff);

	private static Color HistDay => new Color32(0x55, 0x55, 0x55, 0xff);

	private static Color HistSelected => new Color32(0x2b, 0x2b, 0x2b, 0xff);

	private static Color HistSelectedMuted => new Color32(0xbb, 0xbb, 0xbb, 0xff);

	private void RebuildChronicle()
	{
		var chronicleRoot = _chronicleRoot;
		if (chronicleRoot == null)
		{
			return;
		}
		string chronicleSignature = $"{Chronicle.Revision}|{_chronicleActorFilter}|{_chronicleActionMask}|{_chronicleExpandedSession}";
		if (chronicleSignature == _chronicleSignature && chronicleRoot.childCount > 0)
		{
			return;
		}
		_chronicleSignature = null;
		MpLog.Dbg("UI rebuild PlayersWindow/История");
		for (int childIndex = chronicleRoot.childCount - 1; childIndex >= 0; childIndex--)
		{
			Destroy(chronicleRoot.GetChild(childIndex).gameObject);
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			AddCaption(chronicleRoot, MpStrings.Get("mp_solo_notice"));
			_chronicleSignature = chronicleSignature;
			return;
		}
		var all = Chronicle.Snapshot();
		var actors = BuildChronicleActors(all, _chronicleActionMask);
		if (_chronicleActorFilter != int.MinValue && !ChronicleActorExists(actors, _chronicleActorFilter))
		{
			_chronicleActorFilter = int.MinValue;
			chronicleSignature = $"{Chronicle.Revision}|{_chronicleActorFilter}|{_chronicleActionMask}|{_chronicleExpandedSession}";
		}
		int total = 0;
		for (int i = 0; i < actors.Count; i++)
		{
			total += actors[i].Count;
		}
		var filtered = new List<Chronicle.Event>();
		for (int i = all.Count - 1; i >= 0 && filtered.Count < 160; i--)
		{
			var ev = all[i];
			if ((_chronicleActionMask & (1 << (int)ev.Action)) == 0)
			{
				continue;
			}
			if (_chronicleActorFilter != int.MinValue && ev.ActorPlayerId != _chronicleActorFilter)
			{
				continue;
			}
			filtered.Add(ev);
		}
		filtered.Sort((a, b) =>
		{
			int byTime = b.HostTimeUtcTicks.CompareTo(a.HostTimeUtcTicks);
			return byTime != 0 ? byTime : b.EventId.CompareTo(a.EventId);
		});

		var content = LayoutHelper.AddUIChild(chronicleRoot, "ChronicleContent");
		content.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(content.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), RefPx(10f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddChronicleSidebar(content.transform, actors, total);
		var main = LayoutHelper.AddUIChild(content.transform, "ChronicleMain");
		main.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(main.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(16f), 0, 0, (int)RefPx(20f)), RefPx(6f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddChronicleActionFilters(main.transform);
		var sessions = BuildChronicleSessions(filtered);
		if (sessions.Count == 0)
		{
			AddChronicleEmpty(main.transform);
		}
		else
		{
			FillChronicleSessions(main.transform, sessions);
		}
		_chronicleSignature = chronicleSignature;
	}

	private static List<(int Id, string Name, int Count)> BuildChronicleActors(List<Chronicle.Event> events, int mask)
	{
		var map = new Dictionary<int, (string Name, int Count)>();
		for (int i = 0; i < events.Count; i++)
		{
			var ev = events[i];
			if ((mask & (1 << (int)ev.Action)) == 0)
			{
				continue;
			}
			int count = Math.Max(1, ev.Count);
			string name = string.IsNullOrEmpty(ev.ActorName) ? "?" : ev.ActorName;
			if (map.TryGetValue(ev.ActorPlayerId, out var current))
			{
				map[ev.ActorPlayerId] = (name == "?" ? current.Name : name, current.Count + count);
			}
			else
			{
				map[ev.ActorPlayerId] = (name, count);
			}
		}
		var actors = new List<(int Id, string Name, int Count)>();
		foreach (var pair in map)
		{
			actors.Add((pair.Key, pair.Value.Name, pair.Value.Count));
		}
		actors.Sort((a, b) =>
		{
			int byCount = b.Count.CompareTo(a.Count);
			return byCount != 0 ? byCount : a.Id.CompareTo(b.Id);
		});
		return actors;
	}

	private static bool ChronicleActorExists(List<(int Id, string Name, int Count)> actors, int actorId)
	{
		for (int i = 0; i < actors.Count; i++)
		{
			if (actors[i].Id == actorId)
			{
				return true;
			}
		}
		return false;
	}

	private static List<(DateTime Day, int ActorId, string ActorName, List<Chronicle.Event> Events)> BuildChronicleSessions(List<Chronicle.Event> events)
	{
		var sessions = new List<(DateTime Day, int ActorId, string ActorName, List<Chronicle.Event> Events)>();
		for (int i = 0; i < events.Count; i++)
		{
			var ev = events[i];
			var local = new DateTime(ev.HostTimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
			if (sessions.Count > 0)
			{
				var last = sessions[sessions.Count - 1];
				if (last.Day == local.Date && last.ActorId == ev.ActorPlayerId)
				{
					var lastEvent = last.Events[last.Events.Count - 1];
					var previous = new DateTime(lastEvent.HostTimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
					if ((previous - local).TotalMinutes <= 10.0)
					{
						last.Events.Add(ev);
						sessions[sessions.Count - 1] = last;
						continue;
					}
				}
			}
			string name = string.IsNullOrEmpty(ev.ActorName) ? "?" : ev.ActorName;
			sessions.Add((local.Date, ev.ActorPlayerId, name, new List<Chronicle.Event> { ev }));
		}
		return sessions;
	}

	private void FillChronicleSessions(Transform main, List<(DateTime Day, int ActorId, string ActorName, List<Chronicle.Event> Events)> sessions)
	{
		DateTime currentDay = DateTime.MinValue;
		for (int i = 0; i < sessions.Count; i++)
		{
			var session = sessions[i];
			if (session.Day != currentDay)
			{
				currentDay = session.Day;
				AddChronicleDayHeader(main, currentDay);
			}
			var rows = GroupChronicleEvents(session.Events);
			AddChronicleCard(main, session.ActorId, session.ActorName, ChronicleEventRange(session.Events), rows);
		}
	}

	private static void AddChronicleDayHeader(Transform main, DateTime day)
	{
		string label;
		if (day == DateTime.Today)
		{
			label = $"{MpStrings.Get("mp_ui_today")}, {day.ToString("dd.MM", CultureInfo.InvariantCulture)}";
		}
		else if (day == DateTime.Today.AddDays(-1))
		{
			label = $"{MpStrings.Get("mp_ui_yesterday")}, {day.ToString("dd.MM", CultureInfo.InvariantCulture)}";
		}
		else
		{
			label = day.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
		}
		var row = LayoutHelper.AddUIChild(main, "ChronicleDay");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(2f), (int)RefPx(2f), (int)RefPx(8f), (int)RefPx(2f)), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var text = RefText(row.transform, label, 12f, HistDay, bold: true);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddChronicleEmpty(Transform main)
	{
		var box = LayoutHelper.AddUIChild(main, "ChronicleEmpty");
		var panel = box.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(box.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)RefPx(20f), (int)RefPx(20f), (int)RefPx(28f), (int)RefPx(28f)), 0f, TextAnchor.MiddleCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var text = RefText(box.transform, MpStrings.Get("mp_hist_empty"), 13f, new Color32(0x66, 0x66, 0x66, 0xff));
		text.alignment = TextAnchor.MiddleCenter;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
	}

	private static string ChronicleEventRange(List<Chronicle.Event> events)
	{
		if (events.Count == 0)
		{
			return "";
		}
		var latest = new DateTime(events[0].HostTimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
		var earliest = new DateTime(events[events.Count - 1].HostTimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
		string latestText = latest.ToString("HH:mm", CultureInfo.InvariantCulture);
		string earliestText = earliest.ToString("HH:mm", CultureInfo.InvariantCulture);
		return latestText == earliestText ? latestText : $"{earliestText}-{latestText}";
	}

	private void AddChronicleSidebar(Transform parent, List<(int Id, string Name, int Count)> actors, int total)
	{
		var sidebar = LayoutHelper.AddUIChild(parent, "ChronicleSidebar");
		var layout = sidebar.AddComponent<LayoutElement>();
		layout.preferredWidth = RefPx(160f);
		layout.flexibleWidth = 0f;
		LayoutHelper.MakeLayoutGroup(sidebar.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), RefPx(2f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var whoRow = LayoutHelper.AddUIChild(sidebar.transform, "ChronicleWhoLabel");
		LayoutHelper.MakeLayoutGroup(whoRow.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), 0, 0, (int)RefPx(8f)), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var who = RefText(whoRow.transform, MpStrings.Get("mp_ui_who"), 11f, new Color32(0x66, 0x66, 0x66, 0xff), bold: true);
		who.alignment = TextAnchor.MiddleLeft;
		who.horizontalOverflow = HorizontalWrapMode.Overflow;
		AddChronicleSidebarRow(sidebar.transform, int.MinValue, MpStrings.Get("mp_ui_everyone"), total, _chronicleActorFilter == int.MinValue);
		for (int i = 0; i < actors.Count; i++)
		{
			AddChronicleSidebarRow(sidebar.transform, actors[i].Id, actors[i].Name, actors[i].Count, _chronicleActorFilter == actors[i].Id);
		}
	}

	private void AddChronicleSidebarRow(Transform parent, int actorId, string label, int count, bool selected)
	{
		var row = LayoutHelper.AddUIChild(parent, "ChronicleWhoRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = selected ? HistSelected : new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), RefPx(8f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(34f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		if (actorId != int.MinValue)
		{
			AddChronicleActorAvatar(row.transform, actorId, label, 20f);
		}
		var name = RefText(row.transform, MpUi.Ellipsis(label, 20), 13f, selected ? PartyWhite : HistText, selected);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var counter = RefText(row.transform, count.ToString(), 12f, selected ? HistSelectedMuted : HistMuted);
		counter.alignment = TextAnchor.MiddleRight;
		counter.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = row.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			if (_chronicleActorFilter != actorId)
			{
				_chronicleActorFilter = actorId;
				_chronicleExpandedSession = "";
				RebuildChronicle();
			}
		});
	}

	private void AddChronicleActionFilters(Transform parent)
	{
		var row = LayoutHelper.AddUIChild(parent, "ChronicleActionFilters");
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, (int)RefPx(12f)), RefPx(4f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		for (int verb = 0; verb < 4; verb++)
		{
			int actionIndex = verb;
			var v = (Chronicle.Verb)actionIndex;
			bool on = (_chronicleActionMask & (1 << actionIndex)) != 0;
			var chip = LayoutHelper.AddUIChild(row.transform, $"ActionFilter{actionIndex}");
			var bg = chip.AddComponent<Image>();
			bg.color = on ? PartyWhite : new Color32(0xd6, 0xd6, 0xd6, 0xff);
			var chipLayout = chip.AddComponent<LayoutElement>();
			chipLayout.minHeight = RefPx(28f);
			chipLayout.preferredHeight = chipLayout.minHeight;
			LayoutHelper.MakeLayoutGroup(chip.transform, LayoutHelper.Orientation.Vertical,
				new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var labelBox = LayoutHelper.AddUIChild(chip.transform, "ActionLabel");
			LayoutHelper.MakeLayoutGroup(labelBox.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset((int)RefPx(10f), (int)RefPx(10f), 0, 0), 0f, TextAnchor.MiddleCenter,
				LayoutHelper.ChildSizing.ChildControlsSize);
			var text = RefText(labelBox.transform, DescribeChronicleVerb(v), 13f, on ? ChronicleActionColor(v) : HistMuted);
			text.alignment = TextAnchor.MiddleCenter;
			text.horizontalOverflow = HorizontalWrapMode.Overflow;
			var underline = LayoutHelper.AddUIChild(chip.transform, "Underline");
			var underlineBg = underline.AddComponent<Image>();
			underlineBg.color = on ? ChronicleActionColor(v) : new Color(0f, 0f, 0f, 0f);
			var underlineLayout = underline.AddComponent<LayoutElement>();
			underlineLayout.preferredHeight = RefPx(2f);
			underlineLayout.minHeight = underlineLayout.preferredHeight;
			underlineLayout.flexibleWidth = 1f;
			var button = chip.AddComponent<ButtonEx>();
			button.targetGraphic = bg;
			button.onClick.AddListener(() =>
			{
				_chronicleActionMask ^= 1 << actionIndex;
				_chronicleExpandedSession = "";
				RebuildChronicle();
			});
		}
	}

	private void AddChronicleActorAvatar(Transform parent, int actorId, string name, float size)
	{
		Color color = ChronicleActorColor(actorId);
		var avatarGo = LayoutHelper.AddUIChild(parent, "ChronicleAvatar");
		var avatarPanel = avatarGo.AddComponent<Panel>();
		avatarPanel.CornersType = PanelCornerType.Round3;
		avatarPanel.color = color;
		var avatarLayout = avatarGo.AddComponent<LayoutElement>();
		avatarLayout.preferredWidth = RefPx(size);
		avatarLayout.preferredHeight = RefPx(size);
		avatarLayout.minWidth = avatarLayout.preferredWidth;
		avatarLayout.minHeight = avatarLayout.preferredHeight;
		string safeName = string.IsNullOrEmpty(name) || name == "?" ? "?" : name;
		var letter = RefText(avatarGo.transform, safeName.Substring(0, 1).ToUpperInvariant(), 11f, Color.white, bold: true);
		letter.alignment = TextAnchor.MiddleCenter;
		letter.horizontalOverflow = HorizontalWrapMode.Overflow;
		letter.verticalOverflow = VerticalWrapMode.Overflow;
		var letterRect = (RectTransform)letter.transform;
		letterRect.anchorMin = Vector2.zero;
		letterRect.anchorMax = Vector2.one;
		letterRect.offsetMin = Vector2.zero;
		letterRect.offsetMax = Vector2.zero;
	}

	private static Color ChronicleActorColor(int actorId)
	{
		return actorId switch
		{
			0 => new Color32(0x3a, 0x3a, 0x3a, 0xff),
			1 => new Color32(0x5b, 0x6b, 0x7c, 0xff),
			2 => new Color32(0xc8, 0x4a, 0x3c, 0xff),
			_ => ParsePartyColor((ulong)(actorId + 16)),
		};
	}

	private static Color ChronicleActionColor(Chronicle.Verb verb)
	{
		return verb switch
		{
			Chronicle.Verb.Built => new Color32(0x3d, 0x8a, 0x0a, 0xff),
			Chronicle.Verb.Removed => new Color32(0xc3, 0x5a, 0x00, 0xff),
			Chronicle.Verb.Electrified => new Color32(0x2a, 0x66, 0xb8, 0xff),
			_ => new Color32(0x7d, 0x5a, 0x28, 0xff),
		};
	}

	private void AddChronicleCard(Transform main, int actorId, string actorName, string timeRange, List<(Chronicle.Event First, string Detail, string Tail, int EventCount, int X, int Z, bool Jump)> rows)
	{
		var card = LayoutHelper.AddUIChild(main, "ChronicleCard");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);

		var header = LayoutHelper.AddUIChild(card.transform, "ChronicleCardHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(12f), (int)RefPx(8f), 0, 0), RefPx(10f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var headerLayout = header.AddComponent<LayoutElement>();
		headerLayout.minHeight = RefPx(38f);
		headerLayout.preferredHeight = headerLayout.minHeight;
		AddChronicleActorAvatar(header.transform, actorId, actorName, 22f);
		var name = RefText(header.transform, MpUi.Ellipsis(actorName, 24), 14f, HistText, bold: true);
		name.alignment = TextAnchor.MiddleLeft;
		name.horizontalOverflow = HorizontalWrapMode.Overflow;
		name.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var time = RefText(header.transform, timeRange, 12f, new Color32(0x66, 0x66, 0x66, 0xff));
		time.alignment = TextAnchor.MiddleRight;
		time.horizontalOverflow = HorizontalWrapMode.Overflow;
		AddChronicleSeparator(card.transform);

		string key = $"{actorId}|{rows[0].First.HostTimeUtcTicks}";
		bool expanded = _chronicleExpandedSession == key;
		int visible = expanded ? rows.Count : Math.Min(3, rows.Count);
		for (int i = 0; i < visible; i++)
		{
			AddChronicleEventRow(card.transform, rows[i], rows.Count > 1);
		}
		if (rows.Count > 3)
		{
			AddChronicleSeparator(card.transform);
			AddChronicleMoreRow(card.transform, rows.Count - 3, key, expanded);
		}
	}

	private void AddChronicleEventRow(Transform card, (Chronicle.Event First, string Detail, string Tail, int EventCount, int X, int Z, bool Jump) entry, bool showTime)
	{
		var first = entry.First;
		bool jumpable = entry.Jump;
		var row = LayoutHelper.AddUIChild(card, "ChronicleEventRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(44f), (int)RefPx(8f), 0, 0), RefPx(10f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(34f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		var action = RefText(row.transform, DescribeChronicleVerb(first.Action), 14f, ChronicleActionColor(first.Action), bold: true);
		action.alignment = TextAnchor.MiddleLeft;
		action.horizontalOverflow = HorizontalWrapMode.Overflow;
		action.gameObject.AddComponent<LayoutElement>();
		if (entry.Detail.Length > 0)
		{
			var detail = RefText(row.transform, entry.Detail, 14f, HistText);
			detail.alignment = TextAnchor.MiddleLeft;
			detail.horizontalOverflow = HorizontalWrapMode.Overflow;
			detail.gameObject.AddComponent<LayoutElement>();
		}
		if (entry.Tail.Length > 0)
		{
			var tail = RefText(row.transform, entry.Tail, 12f, HistText);
			tail.alignment = TextAnchor.MiddleLeft;
			tail.horizontalOverflow = HorizontalWrapMode.Overflow;
			tail.gameObject.AddComponent<LayoutElement>();
		}
		var spacer = LayoutHelper.AddUIChild(row.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		if (showTime)
		{
			var localTime = new DateTime(first.HostTimeUtcTicks, DateTimeKind.Utc).ToLocalTime();
			var time = RefText(row.transform, localTime.ToString("HH:mm", CultureInfo.InvariantCulture), 12f, new Color32(0x88, 0x88, 0x88, 0xff));
			time.alignment = TextAnchor.MiddleRight;
			time.horizontalOverflow = HorizontalWrapMode.Overflow;
			time.gameObject.AddComponent<LayoutElement>();
		}
		if (jumpable)
		{
			var show = RefText(row.transform, "⌖ " + MpStrings.Get("mp_ui_show"), 12f, new Color32(0x6b, 0x6b, 0x6b, 0xff));
			show.alignment = TextAnchor.MiddleRight;
			show.horizontalOverflow = HorizontalWrapMode.Overflow;
			show.gameObject.AddComponent<LayoutElement>();
			int x = entry.X;
			int z = entry.Z;
			var button = row.AddComponent<ButtonEx>();
			button.targetGraphic = panel;
			button.onClick.AddListener(() => JumpToChronicleEvent(x, z));
		}
	}

	private void AddChronicleMoreRow(Transform card, int hidden, string key, bool expanded)
	{
		var row = LayoutHelper.AddUIChild(card, "ChronicleMore");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color(0f, 0f, 0f, 0f);
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)RefPx(44f), (int)RefPx(8f), 0, 0), 0f, TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = row.AddComponent<LayoutElement>();
		rowLayout.minHeight = RefPx(30f);
		rowLayout.preferredHeight = rowLayout.minHeight;
		string label = expanded ? MpStrings.Get("mp_ui_show_less") : MpStrings.Get("mp_ui_more_events", hidden);
		var text = RefText(row.transform, label, 12f, new Color32(0x66, 0x66, 0x66, 0xff));
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Overflow;
		var button = row.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			_chronicleExpandedSession = expanded ? "" : key;
			RebuildChronicle();
		});
	}

	private static void AddChronicleSeparator(Transform card)
	{
		var separator = LayoutHelper.AddUIChild(card, "Separator");
		var panel = separator.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = new Color32(0xec, 0xec, 0xec, 0xff);
		var layout = separator.AddComponent<LayoutElement>();
		layout.preferredHeight = RefPx(1f);
		layout.minHeight = layout.preferredHeight;
	}

	private static List<(Chronicle.Event First, string Detail, string Tail, int EventCount, int X, int Z, bool Jump)> GroupChronicleEvents(List<Chronicle.Event> events)
	{
		var rows = new List<(Chronicle.Event First, string Detail, string Tail, int EventCount, int X, int Z, bool Jump)>();
		int i = 0;
		while (i < events.Count)
		{
			var first = events[i];
			var items = new List<(string Name, int Count)>();
			int extra = 0;
			int eventCount = 0;
			bool partial = false;
			int jumpX = first.X;
			int jumpZ = first.Z;
			bool jump = jumpX != int.MinValue && jumpZ != int.MinValue;
			int j = i;
			while (j < events.Count && events[j].ActorPlayerId == first.ActorPlayerId && events[j].Action == first.Action)
			{
				var ev = events[j];
				int count = Math.Max(1, ev.Count);
				eventCount += count;
				partial |= ev.Partial;
				if (!jump && ev.X != int.MinValue && ev.Z != int.MinValue)
				{
					jump = true;
					jumpX = ev.X;
					jumpZ = ev.Z;
				}
				string what = DescribeChronicleWhat(ev.What ?? "");
				if (what.Length == 0)
				{
					extra += count;
				}
				else
				{
					int found = -1;
					for (int k = 0; k < items.Count; k++)
					{
						if (items[k].Name == what)
						{
							found = k;
							break;
						}
					}
					if (found >= 0)
					{
						items[found] = (items[found].Name, items[found].Count + count);
					}
					else
					{
						items.Add((what, count));
					}
				}
				j++;
			}
			var detail = new StringBuilder();
			for (int k = 0; k < items.Count; k++)
			{
				if (detail.Length > 0)
				{
					detail.Append(", ");
				}
				detail.Append(items[k].Name);
				if (items[k].Count > 1)
				{
					detail.Append(' ').Append(MpStrings.Get("mp_hist_count", items[k].Count));
				}
			}
			string tail = "";
			if (extra > 1)
			{
				tail = MpStrings.Get("mp_hist_count", extra);
			}
			if (partial)
			{
				tail += (tail.Length > 0 ? " " : "") + MpStrings.Get("mp_hist_partial");
			}
			rows.Add((first, detail.ToString(), tail, eventCount, jumpX, jumpZ, jump));
			i = j;
		}
		return rows;
	}

	private void JumpToChronicleEvent(int x, int z)
	{
		try
		{
			int y = WorldManagerHeightHelper.HeightAt(x, z);
			PresenceMarkers.MoveCameraTo(new Vector3(x, y, z));
			Close();
		}
		catch (Exception ex)
		{
			MpLog.Error($"JumpToChronicleEvent failed: {ex.Message}");
		}
	}

	private static string DescribeChronicleVerb(Chronicle.Verb verb)
	{
		return verb switch
		{
			Chronicle.Verb.Built => MpStrings.Get("mp_hist_verb_built"),
			Chronicle.Verb.Removed => MpStrings.Get("mp_hist_verb_removed"),
			Chronicle.Verb.Electrified => MpStrings.Get("mp_hist_verb_electrified"),
			Chronicle.Verb.Terrain => MpStrings.Get("mp_hist_verb_terrain"),
			_ => "?",
		};
	}

	// Предмет действия: What пишут продюсеры машинными токенами, показываем имя.
	private static string DescribeChronicleWhat(string what)
	{
		try
		{
			if (what.StartsWith("asset:", StringComparison.Ordinal) || what.StartsWith("object:", StringComparison.Ordinal))
			{
				if (int.TryParse(what.Substring(what.IndexOf(':') + 1), out var assetId)
					&& Manager<AssetLibrary>.Current.TryGet<Building>(assetId, out var asset)
					&& asset != null)
				{
					return asset.DisplayName.ToString();
				}
				return what;
			}
			return what.ToLowerInvariant() switch
			{
				"rail" => MpStrings.Get("mp_preview_rail"),
				"road" => MpStrings.Get("mp_preview_road"),
				"conveyor" => MpStrings.Get("mp_preview_conveyor"),
				"pipe" => MpStrings.Get("mp_preview_pipe"),
				"track" => MpStrings.Get("mp_preview_track"),
				"tnt" => S.ToolbarTerraformingTnt.ToString(),
				"objects" => MpStrings.Get("mp_map_f_buildings"),
				"wire" or "terrain" => "",
				_ => what,
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("PlayersWindow.DescribeChronicleWhat", swallowed);
		}
		return what;
	}
}

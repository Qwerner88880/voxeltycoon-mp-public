using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вкладка «Права»: группы строительства, экономики и ограничений владения.
public partial class PlayersWindow
{
	private void RebuildPermissions()
	{
		var root = _permissionsRoot;
		if (root == null)
		{
			return;
		}
		string permSig = BuildPermissionsSignature();
		if (permSig == _permissionsSignature && root.childCount > 0)
		{
			return;
		}
		_permissionsSignature = null;
		MpLog.Dbg("UI rebuild PlayersWindow/Права");
		for (int childIndex = root.childCount - 1; childIndex >= 0; childIndex--)
		{
			Destroy(root.GetChild(childIndex).gameObject);
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			AddSoloNotice(root);
			_permissionsSignature = permSig;
			return;
		}
		bool editable = net.IsHost;
		AddRightsIntro(root);
		AddRightsSection(root, "mp_ui_group_build",
			new[] { "buildings", "tracks", "demolish", "terrain", "electrification" }, editable, 2);
		AddRightsSection(root, "mp_ui_group_economy",
			new[] { "vehicles", "research", "region_license", "finance" }, editable, 2);
		AddRightsSection(root, "mp_ui_group_ownership",
			new[] { "own_company", "personal_authorship" }, editable, 1);
		_permissionsSignature = permSig;
	}

	private void AddRightsIntro(Transform root)
	{
		var card = LayoutHelper.AddUIChild(root, "RightsIntro");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(14f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(10f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var col = LayoutHelper.AddUIChild(card.transform, "RightsIntroText");
		col.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(col.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var title = MpUi.MakeText(col.transform, MpStrings.Get("mp_ui_permissions_title"), 13, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		var lead = MpUi.MakeText(col.transform, MpStrings.Get("mp_ui_rights_lead"), 10, PartyMuted);
		lead.alignment = TextAnchor.MiddleLeft;
		lead.horizontalOverflow = HorizontalWrapMode.Wrap;
		var badge = LayoutHelper.AddUIChild(card.transform, "RightsCountBadge");
		var badgePanel = badge.AddComponent<Panel>();
		badgePanel.CornersType = PanelCornerType.Round10;
		badgePanel.color = new Color32(0xe9, 0xf1, 0xdc, 0xff);
		LayoutHelper.MakeLayoutGroup(badge.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(9f), (int)MpUi.Scaled(9f), (int)MpUi.Scaled(5f), (int)MpUi.Scaled(5f)),
			0f, TextAnchor.MiddleCenter, LayoutHelper.ChildSizing.ChildControlsSize);
		var count = MpUi.MakeText(badge.transform, MpStrings.Get("mp_ui_rights_allowed", CountAllowedPermissions(), 11),
			10, new Color32(0x3f, 0x60, 0x20, 0xff), bold: true);
		count.alignment = TextAnchor.MiddleCenter;
		count.horizontalOverflow = HorizontalWrapMode.Overflow;
	}

	private void AddRightsSection(Transform root, string titleKey, string[] keys, bool editable, int columns)
	{
		var card = LayoutHelper.AddUIChild(root, "RightsSection");
		var panel = card.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round10;
		panel.color = PartyWhite;
		LayoutHelper.MakeLayoutGroup(card.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset((int)MpUi.Scaled(12f), (int)MpUi.Scaled(12f), (int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f)),
			MpUi.Scaled(5f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var header = LayoutHelper.AddUIChild(card.transform, "RightsSectionHeader");
		LayoutHelper.MakeLayoutGroup(header.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var title = MpUi.MakeText(header.transform, MpStrings.Get(titleKey), 12, PartyText, bold: true);
		title.alignment = TextAnchor.MiddleLeft;
		title.horizontalOverflow = HorizontalWrapMode.Overflow;
		title.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		int allowed = 0;
		for (int i = 0; i < keys.Length; i++)
		{
			if (PermissionValue(keys[i]))
			{
				allowed++;
			}
		}
		var count = MpUi.MakeText(header.transform, $"{allowed} / {keys.Length}", 10, PartyMuted);
		count.alignment = TextAnchor.MiddleRight;
		count.horizontalOverflow = HorizontalWrapMode.Overflow;
		for (int i = 0; i < keys.Length; i += columns)
		{
			var line = LayoutHelper.AddUIChild(card.transform, "RightsLine");
			LayoutHelper.MakeLayoutGroup(line.transform, LayoutHelper.Orientation.Horizontal,
				new RectOffset(0, 0, 0, 0), MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
			for (int j = 0; j < columns; j++)
			{
				if (i + j < keys.Length)
				{
					AddPermissionItem(line.transform, keys[i + j], editable);
				}
				else
				{
					LayoutHelper.AddUIChild(line.transform, "RightsFiller").AddComponent<LayoutElement>().flexibleWidth = 1f;
				}
			}
		}
	}

	private void AddPermissionItem(Transform parent, string key, bool editable)
	{
		bool ownership = key == "own_company" || key == "personal_authorship";
		bool value = PermissionValue(key);
		var item = LayoutHelper.AddUIChild(parent, "PermissionItem_" + key);
		var panel = item.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = new Color32(0xf3, 0xf3, 0xf3, 0xff);
		var layout = item.AddComponent<LayoutElement>();
		layout.flexibleWidth = 1f;
		layout.minHeight = MpUi.Scaled(ownership ? 44f : 28f);
		layout.preferredHeight = layout.minHeight;
		LayoutHelper.MakeLayoutGroup(item.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(4f), (int)MpUi.Scaled(4f)),
			MpUi.Scaled(6f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var textCol = LayoutHelper.AddUIChild(item.transform, "PermissionText");
		textCol.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(textCol.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var label = MpUi.MakeText(textCol.transform, PermissionLabel(key), ownership ? 12 : 11, PartyText, ownership);
		label.alignment = TextAnchor.MiddleLeft;
		label.horizontalOverflow = HorizontalWrapMode.Overflow;
		label.verticalOverflow = VerticalWrapMode.Overflow;
		if (ownership)
		{
			string descKey = key == "own_company" ? "mp_ui_own_company_desc" : "mp_ui_personal_desc";
			var desc = MpUi.MakeText(textCol.transform, MpStrings.Get(descKey), 9, PartyMuted);
			desc.alignment = TextAnchor.UpperLeft;
			desc.horizontalOverflow = HorizontalWrapMode.Wrap;
			desc.verticalOverflow = VerticalWrapMode.Overflow;
		}
		AddToggleSwitch(item.transform, value);
		if (editable)
		{
			var button = item.AddComponent<ButtonEx>();
			button.targetGraphic = panel;
			button.onClick.AddListener(() => TogglePermission(key));
		}
	}

	private void TogglePermission(string key)
	{
		if (_dialogOpen)
		{
			return;
		}
		_dialogOpen = true;
		try
		{
			ApplyPermission(key, !PermissionValue(key));
			BroadcastPermissions();
			RebuildPermissions();
		}
		finally
		{
			_dialogOpen = false;
		}
	}

	private static bool PermissionValue(string key)
	{
		return key switch
		{
			"buildings" => Permissions.Buildings,
			"tracks" => Permissions.Tracks,
			"demolish" => Permissions.Demolish,
			"vehicles" => Permissions.Vehicles,
			"terrain" => Permissions.Terrain,
			"electrification" => Permissions.Electrification,
			"research" => Permissions.Research,
			"region_license" => Permissions.RegionLicense,
			"finance" => Permissions.Finance,
			"own_company" => Permissions.OwnCompanyOnly,
			"personal_authorship" => Permissions.PersonalAuthorshipOnly,
			_ => false,
		};
	}

	private static string PermissionLabel(string key)
	{
		return key switch
		{
			"buildings" => MpStrings.Get("mp_perm_buildings"),
			"tracks" => MpStrings.Get("mp_perm_tracks"),
			"demolish" => MpStrings.Get("mp_perm_demolish"),
			"vehicles" => MpStrings.Get("mp_perm_vehicles"),
			"terrain" => MpStrings.Get("mp_perm_terrain"),
			"electrification" => MpStrings.Get("mp_perm_electrification"),
			"research" => MpStrings.Get("mp_perm_research"),
			"region_license" => MpStrings.Get("mp_perm_region_license"),
			"finance" => MpStrings.Get("mp_perm_finance"),
			"own_company" => MpStrings.Get("mp_perm_own_company"),
			"personal_authorship" => MpStrings.Get("mp_perm_personal_authorship"),
			_ => "",
		};
	}

	private static void ApplyPermission(string key, bool value)
	{
		switch (key)
		{
			case "buildings":
				Permissions.Buildings = value;
				break;
			case "tracks":
				Permissions.Tracks = value;
				break;
			case "demolish":
				Permissions.Demolish = value;
				break;
			case "vehicles":
				Permissions.Vehicles = value;
				break;
			case "terrain":
				Permissions.Terrain = value;
				break;
			case "electrification":
				Permissions.Electrification = value;
				break;
			case "research":
				Permissions.Research = value;
				break;
			case "region_license":
				Permissions.RegionLicense = value;
				break;
			case "finance":
				Permissions.Finance = value;
				break;
			case "own_company":
				Permissions.OwnCompanyOnly = value;
				break;
			case "personal_authorship":
				Permissions.PersonalAuthorshipOnly = value;
				break;
		}
	}

	private static int CountAllowedPermissions()
	{
		int count = 0;
		string[] keys =
		{
			"buildings", "tracks", "demolish", "vehicles", "terrain", "electrification",
			"research", "region_license", "finance", "own_company", "personal_authorship",
		};
		for (int i = 0; i < keys.Length; i++)
		{
			if (PermissionValue(keys[i]))
			{
				count++;
			}
		}
		return count;
	}
}

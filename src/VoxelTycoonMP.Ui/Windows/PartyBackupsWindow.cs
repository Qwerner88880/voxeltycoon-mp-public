using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Запасные копии партий хоста: список и возврат к выбранной.</summary>
internal sealed class PartyBackupsWindow : TabbedRichWindow
{
	private Transform _rows;

	private string _onlySlot;

	/// <summary>onlySlot — копии одной партии (её файл пропал); null — всех.</summary>
	internal static void Open(string onlySlot = null)
	{
		MpUiRoute.Route("OpenPartyBackups", onlySlot, null, (slot, _) => OpenCore(slot));
	}

	internal static void OpenCore(string onlySlot)
	{
		var window = MpUi.Open<PartyBackupsWindow>(0);
		if (window == null)
		{
			return;
		}
		window._onlySlot = onlySlot;
		if (window._rows == null)
		{
			window.Initialize();
		}
		window.Rebuild();
		window.Show();
	}

	private void Initialize()
	{
		Title = MpStrings.Get("mp_backups_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(480f));
		Height = Constraint.Fixed(MpUi.Scaled(340f));
		var page = MpUi.MakePage(this, S.Overview, background: PlayersWindow.PartyBackground);
		if (page == null)
		{
			return;
		}
		_rows = LayoutHelper.AddUIChild(page, "BackupRows").transform;
		LayoutHelper.MakeLayoutGroup(_rows, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.UpperLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this);
	}

	private void Rebuild()
	{
		if (_rows == null)
		{
			return;
		}
		for (int i = _rows.childCount - 1; i >= 0; i--)
		{
			Destroy(_rows.GetChild(i).gameObject);
		}
		AddText(_rows, MpStrings.Get(_onlySlot == null ? "mp_backups_hint" : "mp_backups_lost_hint"), PlayersWindow.PartyMuted);
		var backups = Load();
		foreach (var backup in backups)
		{
			AddRow(backup);
		}
		if (backups.Count == 0)
		{
			AddText(_rows, MpStrings.Get("mp_backups_none"), PlayersWindow.PartyText);
		}
	}

	private List<PartyBackups.Backup> Load()
	{
		try
		{
			return _onlySlot == null
				? PartyBackups.List(MpWorldSave.BackupsDirectory)
				: PartyBackups.ListFor(MpWorldSave.BackupsDirectory, _onlySlot);
		}
		catch (Exception ex)
		{
			MpLog.Error($"PARTY-BACKUP: the list is unavailable: {ex.Message}");
			return new List<PartyBackups.Backup>();
		}
	}

	private void AddRow(PartyBackups.Backup backup)
	{
		ExtendedSaveMetadata metadata;
		try
		{
			metadata = SaveSerializer.ReadMetadata<ExtendedSaveMetadata>(backup.Path);
		}
		catch (Exception ex)
		{
			// нечитаемая копия мир не вернёт: показывать её незачем
			MpLog.Error($"PARTY-BACKUP: {backup.Path} is unreadable: {ex.Message}");
			return;
		}
		var row = LayoutHelper.AddUIChild(_rows, "BackupRow");
		var panel = row.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round5;
		panel.color = Color.white;
		row.AddComponent<LayoutElement>().flexibleWidth = 1f;
		LayoutHelper.MakeLayoutGroup(row.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(10f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(6f), (int)MpUi.Scaled(6f)),
			MpUi.Scaled(8f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var column = LayoutHelper.AddUIChild(row.transform, "BackupText");
		LayoutHelper.MakeLayoutGroup(column.transform, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, 0, 0), 0f, TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		column.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string when = LocalTime(backup);
		AddText(column.transform, when, PlayersWindow.PartyText, bold: true);
		AddText(column.transform, $"{metadata.Name} · {metadata.FormattedMoney}", PlayersWindow.PartyMuted);
		PlayersWindow.AddPartyButton(row.transform, "RestoreBackup", MpStrings.Get("mp_backups_restore"),
			PlayersWindow.PartyButtonKind.Secondary,
			() => MpConfirmDialogs.ShowRestoreBackup(metadata.Name, when, () => Restore(backup)));
	}

	private static string LocalTime(PartyBackups.Backup backup)
	{
		return backup.SavedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
	}

	private void Restore(PartyBackups.Backup backup)
	{
		try
		{
			string restored = PartyBackups.Restore(backup, SaveManager.SavesDirectory);
			MpLog.Info($"PARTY-BACKUP: restored {backup.Slot} of {backup.SavedAtUtc:u} as {restored}");
			MultiplayerState.ResumeHostSlot = restored;
			MpSettings.Data.ResumeSlot = restored;
			MpSettings.Save();
			Close();
			ModEntry.ResumeParty();
		}
		catch (Exception ex)
		{
			MpLog.Error($"PARTY-BACKUP: restore failed: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_backups_failed", ex.Message));
		}
	}

	private static void AddText(Transform parent, string value, Color color, bool bold = false)
	{
		var text = MpUi.MakeText(parent, value, 11, color, bold);
		text.alignment = TextAnchor.MiddleLeft;
		text.horizontalOverflow = HorizontalWrapMode.Wrap;
	}
}

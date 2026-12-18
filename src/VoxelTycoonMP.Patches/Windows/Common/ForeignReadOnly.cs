using System;
using System.Reflection;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний на клиенте: окна чужих объектов открываются только для просмотра.
public static class ForeignReadOnly
{
	public static bool Active
	{
		get
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				return CompanyRegistry.IsSeparate;
			}
			return false;
		}
	}

	public static bool OnlyMine
	{
		get => MpSettings.Data.FleetOnlyMine;
		set
		{
			MpSettings.Data.FleetOnlyMine = value;
			MpSettings.Save();
		}
	}

	public static bool IsForeignRoute(VehicleRoute route)
	{
		try
		{
			if (Active && route != null)
			{
				// Vehicles в игре — это _vehicles.ToImmutableList(), одно чтение вместо трёх копий списка
				var vehicles = route.Vehicles;
				if (vehicles.Count != 0)
				{
					var vehicle = vehicles[0];
					return IsForeign(vehicle.OrNull()?.Company);
				}
			}
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ForeignReadOnly.IsForeignRoute", swallowed);
			return false;
		}
	}

	public static void DisableRenameEditing(RichWindow window)
	{
		try
		{
			object titleObj =
				typeof(RichWindow).GetProperty("TitleElement", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window, null);
			var title = titleObj as Text;
			if (title != null)
			{
				var button = title.GetComponent<Button>();
				if (button != null)
				{
					UnityEngine.Object.Destroy(button);
				}
				var clickable = title.GetComponent("ClickableDecorator");
				if (clickable != null)
				{
					UnityEngine.Object.Destroy(clickable);
				}
				// игра вешает тултип «ClickToRename» на тот же заголовок рядом с MakeTextEditable
				// (Tooltip.For → TooltipTarget): без его снятия заголовок не кликается, но тултип
				// по-прежнему обещает переименование
				var tooltip = title.GetComponent<TooltipTarget>();
				if (tooltip != null)
				{
					UnityEngine.Object.Destroy(tooltip);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DisableRenameEditing failed: {ex.Message}");
		}
	}

	public static bool IsForeign(Company owner)
	{
		try
		{
			return Active && owner != null && Company.Current != null && owner != Company.Current;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ForeignReadOnly.IsForeign", swallowed);
			return false;
		}
	}
}

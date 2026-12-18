using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Окно машины не открывается клиенту без права на транспорт и для машины чужой компании.
[HarmonyPatch(typeof(VehicleWindow), "Initialize")]
public static class VehicleWindow_Initialize_Patch
{
	private static bool Prefix(VehicleWindow __instance, Vehicle vehicle)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				if (!Permissions.Check(Permissions.Vehicles, "mp_act_edit_vehicles"))
				{
					try
					{
						__instance.Close();
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"VehicleWindow_Initialize_Patch.Prefix: __instance.Close failed (#2): {ex.Message}");
					}
					return false;
				}
				if (CompanyRegistry.IsSeparate
					&& vehicle != null
					&& vehicle.Company != null
					&& Company.Current != null
					&& vehicle.Company != Company.Current)
				{
					ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
					try
					{
						__instance.Close();
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"VehicleWindow_Initialize_Patch.Prefix: __instance.Close failed: {ex.Message}");
					}
					return false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleWindow_Initialize_Patch.Prefix failed: {ex.Message}");
		}
		return true;
	}
}

// Close() внутри Prefix выше не отменяет ShowOrHighlight, который VehicleWindow.ShowFor
// вызывает следом за Initialize (VehicleWindow.cs:23–33): Frame.Show заново прицепляет и
// показывает уже закрытое окно (Frame.cs:193 → UIManager.Attach: _frames.Add +
// FrameAttached, затем SetActive(true)), и до отложенного Destroy (UIManager.Detach →
// Object.Destroy) окно остаётся видимым, а в UIManager._frames попадает «зомби».
// Поэтому показ только что закрытого окна машины подавляем целиком. В ванилле сюда
// IsClosing-окно попасть не может: Detach синхронно убирает окно из _frames, FindWindow
// ищет только там, а свежесозданное окно не IsClosing — правило срабатывает только
// после Close() из соседнего Prefix'а.
[HarmonyPatch(typeof(Window), nameof(Window.ShowOrHighlight))]
public static class Window_ShowOrHighlight_Patch
{
	private static bool Prefix(Window __instance)
	{
		return !(__instance is VehicleWindow { IsClosing: true });
	}
}

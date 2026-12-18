using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Изменение состава машины: клиент не меняет сам, а шлёт хосту новый состав.
[HarmonyPatch(typeof(EditVehicleWindow), "DoPrimaryAction")]
public static class EditVehicleWindow_DoPrimaryAction_Patch
{
	private static readonly FieldInfo VehicleToEditField = typeof(EditVehicleWindow).GetField("_vehicleToEdit",
		BindingFlags.Instance | BindingFlags.NonPublic);

	// Чужую машину в раздельном режиме не правит никто — ни гость (интентом), ни хост
	// (окном игры): ванильный путь списал бы разницу цен с компании того, кто открыл окно,
	// а не с компании-владельца. Тот же гейт, что у копирования машины в депо
	internal static bool ForeignVehicleBlocked(VehicleEditorWindow window)
	{
		// Complete() приходит и от покупки, и от замены машины: у их окон поля _vehicleToEdit
		// нет, и чтение по FieldInfo бросало ArgumentException — тело Complete() (списание
		// цены и закрытие окна) пропускалось, покупка на хосте и в соло была бесплатной
		if (!CompanyRegistry.IsSeparate || !(window is EditVehicleWindow))
		{
			return false;
		}
		var vehicleToEdit = VehicleToEditField?.GetValue(window) as Vehicle;
		return Company.Current != null
			&& vehicleToEdit != null
			&& vehicleToEdit.Company != null
			&& vehicleToEdit.Company != Company.Current;
	}

	private static bool Prefix(VehicleEditorWindow __instance)
	{
		VehicleEditorPrimaryAction.Blocked = false;
		if (ForeignVehicleBlocked(__instance))
		{
			VehicleEditorPrimaryAction.Blocked = true;
			ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
			return false;
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		if (!Permissions.Check(Permissions.Vehicles, "mp_act_edit_vehicles"))
		{
			VehicleEditorPrimaryAction.Blocked = true;
			return false;
		}
		try
		{
			var vehicle = __instance.Vehicle;
			var vehicleToEdit = vehicle != null ? VehicleToEditField?.GetValue(__instance) as Vehicle : null;
			if (vehicleToEdit == null)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			var draft = VehicleSync.CaptureVehicle(vehicle);
			if (draft == null || draft.Consist == null || draft.Consist.Length == 0)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			draft.Id = vehicleToEdit.Id;
			MpLog.Info($"Action: edit vehicle {vehicleToEdit.Id} (consist={draft.Consist.Length}) -> host");
			var intent = new NetMessage
			{
				Type = MsgType.VehicleEditIntent,
				Vehicle = draft
			};
			if (!SessionController.CanSubmitCommands)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			net.SendToHost(MpJson.Serialize(intent));
		}
		catch (Exception ex)
		{
			VehicleEditorPrimaryAction.Blocked = true;
			MpLog.Error($"EditVehicleWindow patch failed: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
		}
		return false;
	}
}

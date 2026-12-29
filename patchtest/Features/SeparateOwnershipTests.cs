using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game.UI.VehicleReplacement;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Раздельный режим: деньги на обслуживание, депо, автозамена и списки машин — у каждой компании свои
internal static class SeparateOwnershipTests
{
	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

	private static T Owned<T>(Company company) where T : class
	{
		var item = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
		for (var type = typeof(T); type != null; type = type.BaseType)
		{
			var field = type.GetField("_company", Any | BindingFlags.DeclaredOnly)
				?? type.GetField("<Company>k__BackingField", Any | BindingFlags.DeclaredOnly);
			if (field != null)
			{
				EconRegionLabTests.SetInstanceField(field, item, company);
				return item;
			}
		}
		throw new MissingFieldException(typeof(T).Name, "Company");
	}

	public static void Run(Action<string, bool> check)
	{
		var host = new Company { Id = 1 };
		var guest = new Company { Id = 2 };
		var hostCar = Owned<Car>(host);
		var guestCar = Owned<Car>(guest);
		KeyValuePair<Vehicle, VehicleMaintenanceManager.MaintenanceInfo> Plan(Vehicle vehicle, double money) =>
			new(vehicle, new VehicleMaintenanceManager.MaintenanceInfo(VehicleMaintenanceManager.MaintenanceType.Service, money));
		var planned = new[] { Plan(hostCar, 100.0), Plan(guestCar, 30.0) };
		check("обслуживание: отложенные деньги считаются у каждой компании отдельно",
			MaintenanceOwnership.ReservedFor(host, planned) == 100.0
			&& MaintenanceOwnership.ReservedFor(guest, planned) == 30.0);

		var hostDepot = Owned<RoadDepot>(host);
		var guestDepot = Owned<RoadDepot>(guest);
		var own = MaintenanceOwnership.OwnDepotsOnly(guest, null);
		var narrowed = MaintenanceOwnership.OwnDepotsOnly(guest, _ => false);
		check("обслуживание: подходит только своё депо, условие игры сохраняется",
			own(guestDepot) && !own(hostDepot) && !narrowed(guestDepot));

		CheckVehicleListsAreSubstituted(check);
		CheckLifeInDebt(check);
	}

	// Правило игры: счёт растёт, когда долг длится дольше (счёт + 1) месяцев
	private static void CheckLifeInDebt(Action<string, bool> check)
	{
		const float month = 100f;
		int months = 2;
		float? since = 0f;
		check("долг: до конца третьего месяца ничего не происходит",
			DebtRules.Advance(ref months, ref since, 300f, month) == DebtRules.Step.None && months == 2 && since == 0f);
		check("долг: срок банкротства наступает один раз",
			DebtRules.Advance(ref months, ref since, 301f, month) == DebtRules.Step.Bankruptcy
			&& DebtRules.Advance(ref months, ref since, 302f, month) == DebtRules.Step.None);
		int reminders = 0;
		int bankruptcies = 0;
		for (float now = 303f; now <= 1301f; now += 1f)
		{
			var step = DebtRules.Advance(ref months, ref since, now, month);
			reminders += step == DebtRules.Step.Reminder ? 1 : 0;
			bankruptcies += step == DebtRules.Step.Bankruptcy ? 1 : 0;
		}
		check("долг: дальше только напоминание раз в месяц",
			bankruptcies == 0 && months == DebtRules.LivesInDebt && reminders >= 9 && reminders <= 10);
	}

	private static void CheckVehicleListsAreSubstituted(Action<string, bool> check)
	{
		var all = AccessTools.Method(typeof(VehicleManager), "GetAll", new[] { typeof(VehicleType) });
		var targets = new[]
		{
			AccessTools.Method(typeof(CompanyHelper), "GetCarCount"),
			AccessTools.Method(typeof(CompanyHelper), "GetTrainCount"),
			AccessTools.Method(typeof(CreateVehicleReplacementRecipeWindowPickReplaceeStep), "GetConsists"),
			AccessTools.Method(typeof(CreateVehicleReplacementRecipeWindowPickRoutesStep), "FillItems")
		};
		foreach (var target in targets)
		{
			byte[] il = target.GetMethodBody().GetILAsByteArray();
			bool asksForAll = false;
			for (int i = 0; i + 4 < il.Length; i++)
			{
				if (il[i] != OpCodes.Call.Value && il[i] != OpCodes.Callvirt.Value)
				{
					continue;
				}
				try
				{
					asksForAll |= target.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1),
						target.DeclaringType.GetGenericArguments(), null) == all;
				}
				catch (Exception ex) when (ex is ArgumentException || ex is BadImageFormatException)
				{
					// байт совпал с кодом вызова случайно — это не инструкция
					continue;
				}
			}
			check($"списки машин: {target.DeclaringType.Name}.{target.Name} берёт список, который подменяет мод", asksForAll);
		}
		var substitute = typeof(NotificationManager_Push_Owner_Patch).Assembly
			.GetType("VoxelTycoonMP.Patches.OwnVehiclesOnly").GetMethod("Substitute", BindingFlags.Static | BindingFlags.NonPublic);
		var source = new List<CodeInstruction> { new(OpCodes.Ldarg_0), new(OpCodes.Callvirt, all), new(OpCodes.Ret) };
		var result = ((IEnumerable<CodeInstruction>)substitute.Invoke(null, new object[] { source, targets[0] })).ToList();
		check("списки машин: вызов заменён на список своей компании",
			result.Count == 3 && ((MethodInfo)result[1].operand).Name == "GetOwn");
	}
}

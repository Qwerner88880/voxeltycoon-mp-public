using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Транспорт двигает только хост; клиент ставит машины по присланным позициям.
// Но глотать тик целиком нельзя: вместе с движением замерзают анимация колёс,
// наработка, индикатор и уведомления, поэтому клиенту оставлена
// презентационная часть Vehicle.OnUpdate (см. UpdateClientVisuals).
[HarmonyPatch(typeof(Vehicle), "OnUpdate")]
public static class Vehicle_OnUpdate_Patch
{
	// Делегаты, а не MethodInfo.Invoke: у гостя это каждый вагон каждой машины каждый кадр, и вызов через
	// рефлексию стоил дороже самой анимации. У виртуального метода делегат тоже зовёт метод наследника
	private static readonly Action<VehicleUnit> UnitOnUpdate = CallOf<VehicleUnit>("OnUpdate");

	private static readonly Action<Vehicle> UpdateWarningIndicator = CallOf<Vehicle>("UpdateWarningIndicator");

	private static readonly Action<Vehicle> PushNotifications = CallOf<Vehicle>("PushNotifications");

	private static Action<T> CallOf<T>(string method) where T : class
	{
		return typeof(T).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
			?.CreateDelegate(typeof(Action<T>)) as Action<T>;
	}

	internal static void RefreshWarningIndicator(Vehicle vehicle)
	{
		UpdateWarningIndicator?.Invoke(vehicle);
	}

	// Наработку машины клиент копит тем же выражением, что и хост (RunningTime += deltaTime,
	// Vehicle.cs:762), но сеттер приватный. Типизированные делегаты вместо PropertyInfo.
	// GetValue/SetValue: рефлексия боксовала бы два float на машину каждый кадр.
	// Универсального CreateDelegate<T>() в net48 нет — CreateDelegate(Type), как в SignalSync.
	private static readonly Func<Vehicle, float> RunningTimeGetter = typeof(Vehicle).GetProperty(nameof(Vehicle.RunningTime))
		?.GetGetMethod(nonPublic: true)?.CreateDelegate(typeof(Func<Vehicle, float>)) as Func<Vehicle, float>;

	private static readonly Action<Vehicle, float> RunningTimeSetter = typeof(Vehicle).GetProperty(nameof(Vehicle.RunningTime))
		?.GetSetMethod(nonPublic: true)?.CreateDelegate(typeof(Action<Vehicle, float>)) as Action<Vehicle, float>;

	private static readonly Action<Vehicle, float> PowerSetter = SetterOf(nameof(Vehicle.Power01));

	private static readonly Action<Vehicle, float> BrakeSetter = SetterOf(nameof(Vehicle.Brake01));

	private static Action<Vehicle, float> SetterOf(string property)
	{
		return typeof(Vehicle).GetProperty(property)?.GetSetMethod(nonPublic: true)
			?.CreateDelegate(typeof(Action<Vehicle, float>)) as Action<Vehicle, float>;
	}

	private static bool Prefix(Vehicle __instance, float ____rawPower01, float ____instantPower01,
		float ____rawBrake01, float ____instantBrake01)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			if (__instance.IsAttached)
			{
				// как в Vehicle.OnUpdate; сами величины считает VehicleEffort по потоку позиций
				PowerSetter?.Invoke(__instance, Mathf.Lerp(____rawPower01, ____instantPower01, Time.smoothDeltaTime));
				BrakeSetter?.Invoke(__instance, Mathf.Lerp(____rawBrake01, ____instantBrake01, Time.smoothDeltaTime));
			}
			UpdateClientVisuals(__instance);
			return false;
		}
		return true;
	}

	// Клиентская часть тика Vehicle.OnUpdate (Vehicle.cs:727-767) без
	// хост-авторитетных кусков: юниты (анимация колёс по WorldVelocity из потока
	// позиций, звук, дым, наработка юнита), наработка машины, индикатор и
	// уведомления. Износ между снимками клиент копит по той же мощности, что и
	// игра, а WearTime приезжает от хоста снапшотами ProductionSync и поправляет его. Задачи/депо/переворот/деньги не
	// трогаем: их присылают TaskStateSync, VehicleDepotMembership, Flipped
	// в позициях и MoneySync.
	private static void UpdateClientVisuals(Vehicle vehicle)
	{
		if (!vehicle.IsAttached)
		{
			return;
		}
		try
		{
			var units = vehicle.Units;
			for (int i = 0; i < units.Count; i++)
			{
				UnitOnUpdate?.Invoke(units[i]);
			}
			if (vehicle.IsEnabled && !vehicle.IsWrecked && RunningTimeGetter != null && RunningTimeSetter != null)
			{
				RunningTimeSetter(vehicle, RunningTimeGetter(vehicle) + Time.deltaTime);
			}
			if (vehicle is Train train)
			{
				LevelCrossings.WarnAhead(train);
			}
			UpdateWarningIndicator?.Invoke(vehicle);
			PushNotifications?.Invoke(vehicle);
		}
		catch (Exception ex)
		{
			// кадровый путь: повторные сбои глушатся Swallowed (первое вхождение в лог)
			MpLog.Swallowed("Vehicle_OnUpdate_Patch.UpdateClientVisuals", ex);
		}
	}
}

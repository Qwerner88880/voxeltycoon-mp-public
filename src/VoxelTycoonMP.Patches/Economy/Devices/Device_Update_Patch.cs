using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Производство в устройствах идёт только на хосте.
[HarmonyPatch(typeof(Device), "Update")]
public static class Device_Update_Patch
{
	// типизированный ref-делегат _elapsedTime: SmoothProgress идёт каждый кадр на клиенте — без упаковки float
	private static AccessTools.FieldRef<Device, float> _elapsedRef;

	// поиск поля делается один раз, даже если он ничего не нашёл (поле переименовано обновлением игры)
	private static bool _elapsedResolved;

	private static bool Prefix(Device __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive)
		{
			if (!net.IsHost)
			{
				SmoothProgress(__instance);
			}
			return net.IsHost;
		}
		return true;
	}

	// Клиент получает _elapsedTime снимками, и полоска устройства дёргалась: между снимками двигаем её по времени кадра,
	// не доводя до конца цикла (95%) — завершение остаётся за хостом, снимок поправит значение.
	private static void SmoothProgress(Device device)
	{
		try
		{
			// выключенное устройство игра держит в Working с замороженным временем — не двигаем
			// С 25.12 затопленное устройство хост держит в Working, но с _updateState=null:
			// прогресс и анимация стоят. Клиент не должен дорисовывать движение сам.
			if (!device.IsBuilt || !device.IsEnabled || device.IsFlooded
				|| device.Recipe == null || device.State != DeviceState.Working)
			{
				return;
			}
			if (!_elapsedResolved)
			{
				var field = typeof(Device).GetField("_elapsedTime", BindingFlags.Instance | BindingFlags.NonPublic);
				_elapsedRef = field != null ? AccessTools.FieldRefAccess<Device, float>(field) : null;
				_elapsedResolved = true;
			}
			float progress = device.Progress;
			if (_elapsedRef == null || progress >= 0.95f)
			{
				return;
			}
			// длинный кадр не должен перебросить полоску за 95%: элапсед растёт пропорционально прогрессу
			float elapsed = _elapsedRef(device);
			float perUnit = progress > 0.0001f ? elapsed / progress : 0f;
			float next = elapsed + UnityEngine.Time.deltaTime;
			if (perUnit > 0f)
			{
				next = Math.Min(next, perUnit * 0.95f);
			}
			_elapsedRef(device) = next;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Device_Update_Patch.SmoothProgress failed: {ex.Message}");
		}
	}
}

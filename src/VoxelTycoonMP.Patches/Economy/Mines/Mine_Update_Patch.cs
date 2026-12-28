using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Шахты добывают только на хосте; клиент лишь доинициализирует шахту, построенную по сети.
[HarmonyPatch(typeof(Mine), "Update")]
public static class Mine_Update_Patch
{
	private static MethodInfo _initializeMethod;

	private static bool Prefix(Mine __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		TryClientInitialize(__instance);
		SmoothProgress(__instance);
		Lab_Update_Patch.RefreshConnectors(__instance);
		return false;
	}

	// типизированный ref-делегат _elapsedTime: SmoothProgress идёт каждый кадр на клиенте — без упаковки float
	private static AccessTools.FieldRef<Mine, float> _elapsedRef;

	// поиск поля/метода делается один раз, даже если он ничего не нашёл (поле переименовано обновлением игры)
	private static bool _elapsedResolved;

	private static bool _initializeResolved;

	// Клиент получает _elapsedTime снимками раз в секунды, и полоска добычи «прыгала». Между снимками двигаем её сами
	// по времени кадра, но не до конца цикла (95%): завершение цикла и счёт — только у хоста, снимок поправит значение.
	private static void SmoothProgress(Mine mine)
	{
		try
		{
			if (!mine.IsBuilt || !mine.IsEnabled || mine.State != MineState.Mining)
			{
				return;
			}
			if (!_elapsedResolved)
			{
				var field = typeof(Mine).GetField("_elapsedTime", BindingFlags.Instance | BindingFlags.NonPublic);
				_elapsedRef = field != null ? AccessTools.FieldRefAccess<Mine, float>(field) : null;
				_elapsedResolved = true;
			}
			float interval = mine.SharedData.OutputInterval;
			if (_elapsedRef == null || interval <= 0f)
			{
				return;
			}
			float elapsed = _elapsedRef(mine);
			float limit = interval * 0.95f;
			if (elapsed < limit)
			{
				_elapsedRef(mine) = Math.Min(limit, elapsed + UnityEngine.Time.deltaTime);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Mine_Update_Patch.SmoothProgress failed: {ex.Message}");
		}
	}

	private static void TryClientInitialize(Mine mine)
	{
		try
		{
			if (mine.IsBuilt && mine.Storage == null && mine.Deposit == null)
			{
				if (!_initializeResolved)
				{
					_initializeMethod = typeof(Mine).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic);
					_initializeResolved = true;
				}
				if (_initializeMethod != null)
				{
					_initializeMethod.Invoke(mine, null);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Mine_Update_Patch.TryClientInitialize failed: {ex.Message}");
		}
	}
}

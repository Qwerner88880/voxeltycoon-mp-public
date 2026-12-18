using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Клиент: при открытии окна города или здания запрашивает у хоста его статистику.
public static class StatsWindowRequestHooks
{
	private static Building BuildingOf(object window, string prop)
	{
		try
		{
			object buildingObject = AccessTools.Property(window.GetType(), prop)?.GetValue(window, null);
			return buildingObject as Building;
		}
		catch (System.Exception swallowed)
		{
			// чтение здания из окна статистики отражением: без него запрос просто не уйдёт
			MpLog.Swallowed("StatsWindowRequestHooks.BuildingOf", swallowed);
			return null;
		}
	}

	private static City CityOf(object window)
	{
		try
		{
			object cityObject = AccessTools.Property(window.GetType(), "City")?.GetValue(window, null);
			return cityObject as City;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("StatsWindowRequestHooks.CityOf", swallowed);
			return null;
		}
	}

	public static void OnCityWindow(object window)
	{
		var city = CityOf(window);
		if (city != null)
		{
			StatsSync.Request(StatsRequestScope.City, city.Id);
		}
	}

	public static void OnBuildingWindow(object window, string prop, StatsRequestScope scope)
	{
		var building = BuildingOf(window, prop);
		if (building != null)
		{
			StatsSync.Request(scope, building.Id);
		}
	}
}

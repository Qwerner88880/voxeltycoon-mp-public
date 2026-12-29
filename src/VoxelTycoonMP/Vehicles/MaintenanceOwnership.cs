using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Обслуживание и автозамена в раздельном режиме: у каждой компании свои деньги, депо и
// правила замены. Игра рассчитана на одну компанию и смешивает их.
public static class MaintenanceOwnership
{
	// Деньги, отложенные на уже назначенное обслуживание машин этой компании
	internal static double ReservedFor(Company company,
		IEnumerable<KeyValuePair<Vehicle, VehicleMaintenanceManager.MaintenanceInfo>> planned)
	{
		double reserved = 0.0;
		foreach (var pair in planned)
		{
			if (ReferenceEquals(pair.Key.Company, company))
			{
				reserved += pair.Value.ReservedMoney;
			}
		}
		return reserved;
	}

	// То же правило, что в игре при выборе депо вручную: чужое депо не подходит
	internal static Func<VehicleDepot, bool> OwnDepotsOnly(Company owner, Func<VehicleDepot, bool> filter)
	{
		return depot => ReferenceEquals(depot.Company, owner) && (filter == null || filter(depot));
	}

	// Правила автозамены создаёт только хост, поэтому и действуют они на машины его компании
	internal static bool RecipeAppliesTo(Vehicle vehicle)
	{
		if (!CompanyRegistry.IsSeparate || vehicle.Company == null)
		{
			return true;
		}
		var main = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
		return main == null || ReferenceEquals(vehicle.Company, main);
	}
}

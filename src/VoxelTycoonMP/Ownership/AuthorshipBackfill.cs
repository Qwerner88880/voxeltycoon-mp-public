using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Хост: старые миры (сейв до мода/до реестра авторства) не знают, кто поставил здания.
// Бейдж «кто построил» и правила личного авторства читают AuthorshipRegistry; объекты
// без записи показывали «Автор не записан» (живой прогон basic 15.12: станция из старого
// сейва). При старте хозяина недостающие записи заполняются владельцем компании:
// главная компания — личность хоста, отдельная компания — привязанный к ней игрок.
// Заполняются только объекты сверки (WorldZones.IsTracked) и машины компаний; уже
// известные авторы (включая общего и гостей) не трогаются, поэтому повтор безопасен.
internal static class AuthorshipBackfill
{
	public static void Run()
	{
		try
		{
			string hostGuid = MpSettings.IdentityGuid;
			if (string.IsNullOrEmpty(hostGuid))
			{
				return;
			}
			var authorByCompany = BuildCompanyAuthors(hostGuid);
			if (authorByCompany.Count == 0)
			{
				return;
			}
			int buildings = BackfillBuildings(authorByCompany);
			int vehicles = BackfillVehicles(authorByCompany);
			if (buildings > 0 || vehicles > 0)
			{
				MpLog.Info($"AUTHORSHIP: backfilled {buildings} building(s), {vehicles} vehicle(s) from company ownership");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"AuthorshipBackfill failed: {ex.Message}");
		}
	}

	private static Dictionary<string, string> BuildCompanyAuthors(string hostGuid)
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		var hostBinding = CompanyRegistry.BindingOf(hostGuid);
		string hostCompany = hostBinding != null && !string.IsNullOrEmpty(hostBinding.CompanyGuid)
			? hostBinding.CompanyGuid
			: CompanyRegistry.MainRecord?.Guid;
		if (!string.IsNullOrEmpty(hostCompany))
		{
			result[hostCompany] = hostGuid;
		}
		var companies = CompanyRegistry.Companies;
		for (int i = 0; i < companies.Count; i++)
		{
			var company = companies[i];
			if (company == null || string.IsNullOrEmpty(company.Guid) || result.ContainsKey(company.Guid))
			{
				continue;
			}
			var bindings = CompanyRegistry.Bindings;
			for (int b = 0; b < bindings.Count; b++)
			{
				var binding = bindings[b];
				if (binding != null && !string.IsNullOrEmpty(binding.PlayerGuid)
					&& string.Equals(binding.CompanyGuid, company.Guid, StringComparison.Ordinal))
				{
					result[company.Guid] = binding.PlayerGuid;
					break;
				}
			}
		}
		return result;
	}

	private static int BackfillBuildings(Dictionary<string, string> authorByCompany)
	{
		int added = 0;
		var all = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var building = all[i];
			if (building == null || !WorldZones.IsTracked(building))
			{
				continue;
			}
			var owner = CompanyRegistry.OwnerOf(building);
			if (owner == null || !authorByCompany.TryGetValue(owner.Guid, out string author))
			{
				continue;
			}
			if (AuthorshipRegistry.AuthorOf(building) != null)
			{
				continue;
			}
			AuthorshipRegistry.SetAuthor(building, author);
			added++;
		}
		return added;
	}

	private static int BackfillVehicles(Dictionary<string, string> authorByCompany)
	{
		int added = 0;
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle == null || vehicle.Id == 0)
			{
				continue;
			}
			var owner = CompanyRegistry.OwnerOf((TrackUnit)vehicle);
			if (owner == null || !authorByCompany.TryGetValue(owner.Guid, out string author))
			{
				continue;
			}
			if (AuthorshipRegistry.AuthorOfVehicle(vehicle.Id) != null)
			{
				continue;
			}
			AuthorshipRegistry.RecordVehicle(vehicle.Id, author);
			added++;
		}
		return added;
	}
}

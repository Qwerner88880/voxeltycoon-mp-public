using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: можно ли компании строить на этих клетках (куплен ли ею регион).
public static class RegionLicensePolicy
{
	public static bool AreaLicensed(IEnumerable<Xyz> cells, string actorGuid)
	{
		try
		{
			if (!CompanyRegions.IsSeparateActive)
			{
				return true;
			}
			if (string.IsNullOrEmpty(actorGuid))
			{
				// fail-CLOSED — пустой guid не даёт лицензию
				return false;
			}
			var regionManager = Manager<RegionManager>.Current;
			var checkedRegionIds = new HashSet<int>();
			foreach (var cell in cells)
			{
				// Без поклеточного try/catch: GetRegion кидает исключение только когда мир
				// не готов (Manager<RegionManager>.Current == null, NRE), и оно уходит во
				// внешний catch с fail-closed — та же политика отказа, что и везде тут.
				// null-регион (клетка вне сгенерированных) — не ошибка: там лицензия не нужна.
				var region = regionManager.GetRegion(new Xz(cell.X, cell.Z));
				if (region != null)
				{
					int id = region.Id;
					if (checkedRegionIds.Add(id) && region.State == RegionState.Unlocked && !CompanyRegions.HasLicense(actorGuid, id))
					{
						return false;
					}
				}
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RegionLicensePolicy.AreaLicensed", swallowed);
			return false;
		}
	}
}

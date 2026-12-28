using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Чья штаб-квартира. Игра рассчитана на одну компанию: построенную или загруженную
// штаб-квартиру она записывает текущей компании (Company.Current), а не владельцу здания.
// В раздельном режиме последняя штаб-квартира мира доставалась тому, кто за компьютером:
// хост улучшал здание гостя, а у компании гостя штаб-квартиры не было вовсе.
public static class HeadquartersOwnership
{
	// Ссылки всех компаний заново по владельцам зданий. Звать после постройки, загрузки,
	// сноса и переноса имущества между компаниями
	public static void Refresh()
	{
		var companyManager = Manager<CompanyManager>.Current;
		if (companyManager == null)
		{
			return;
		}
		var headquarters = new List<Headquarters>();
		var all = LazyManager<BuildingManager>.Current.GetAll<Headquarters>();
		for (int i = 0; i < all.Count; i++)
		{
			headquarters.Add(all[i]);
		}
		var setter = AccessTools.PropertySetter(typeof(Company), nameof(Company.Headquarters));
		var companies = companyManager.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			var main = MainOf(companies[i], headquarters);
			if (!ReferenceEquals(companies[i].Headquarters, main))
			{
				setter.Invoke(companies[i], new object[] { main });
			}
		}
	}

	// После слияния компаний у общей их несколько: главной считается самая высокая по уровню.
	// При равенстве решает место на карте — оно одинаково у хоста и гостей, а Id построенного
	// в сессии здания у них разный
	internal static Headquarters MainOf(Company company, List<Headquarters> headquarters)
	{
		Headquarters best = null;
		for (int i = 0; i < headquarters.Count; i++)
		{
			var candidate = headquarters[i];
			if (candidate.IsBuilt && ReferenceEquals(candidate.Company, company)
				&& (best is null || IsBefore(candidate, best)))
			{
				best = candidate;
			}
		}
		return best;
	}

	private static bool IsBefore(Headquarters left, Headquarters right)
	{
		if (left.Level != right.Level)
		{
			return left.Level > right.Level;
		}
		if (left.Position.X != right.Position.X)
		{
			return left.Position.X < right.Position.X;
		}
		return left.Position.Z < right.Position.Z;
	}

	public static bool IsLinked(Headquarters headquarters)
	{
		var companyManager = Manager<CompanyManager>.Current;
		if (companyManager == null)
		{
			return false;
		}
		var companies = companyManager.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			if (ReferenceEquals(companies[i].Headquarters, headquarters))
			{
				return true;
			}
		}
		return false;
	}
}

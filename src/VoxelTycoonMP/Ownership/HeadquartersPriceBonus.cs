using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Бонус штаб-квартиры к ценам города. Игра хранит одну цену на всех — с бонусом той
// штаб-квартиры, что стоит в городе первой. В раздельном режиме бонус получает только её
// владелец: общий бонус вынимается из цены, и подставляется бонус самой компании.
// Решение владельца мода от 28.12.2026. В общей игре цена остаётся игровой.
public static class HeadquartersPriceBonus
{
	public static double PriceFor(Company company, CityDemand demand, double storedPrice)
	{
		return NeutralPrice(demand, storedPrice) * BonusIn(demand, company);
	}

	// Цена без бонуса — в таком виде она уходит гостю: какая из нескольких штаб-квартир
	// города «первая», у хоста и гостя может не совпадать
	public static double NeutralPrice(CityDemand demand, double storedPrice)
	{
		return storedPrice / CityBonus(demand);
	}

	// Обратно в вид, в котором цену хранит игра на этом компьютере
	public static double StoredPrice(CityDemand demand, double neutralPrice)
	{
		return neutralPrice * CityBonus(demand);
	}

	private static double CityBonus(CityDemand demand)
	{
		var headquarters = CompanyRegistry.IsSeparate ? demand.City.Headquarters : null;
		return headquarters is null ? 1.0 : headquarters.DemandPriceMultiplier;
	}

	private static double BonusIn(CityDemand demand, Company company)
	{
		// города без штаб-квартир — почти все: здания не перебираем
		if (!CompanyRegistry.IsSeparate || demand.City.Headquarters is null)
		{
			return 1.0;
		}
		return BestBonus(company, demand.City.GetBuildings());
	}

	internal static double BestBonus(Company company, ImmutableList<Building> cityBuildings)
	{
		double best = 1.0;
		if (company == null)
		{
			return best;
		}
		for (int i = 0; i < cityBuildings.Count; i++)
		{
			if (cityBuildings[i] is Headquarters headquarters && ReferenceEquals(headquarters.Company, company)
				&& headquarters.DemandPriceMultiplier > best)
			{
				best = headquarters.DemandPriceMultiplier;
			}
		}
		return best;
	}
}

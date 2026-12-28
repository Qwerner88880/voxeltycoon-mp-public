using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Компания того, кто за этим компьютером. Не Company.Current: пока хост выполняет операцию
// за гостя (ScopedCompany), «текущей» игра считает компанию гостя.
public static class OwnCompany
{
	public static Company Get()
	{
		return CompanyRegistry.GameCompany(
			CompanyRegistry.ByGuid(CompanyClient.MyCompanyGuid) ?? CompanyRegistry.MainRecord);
	}

	// Только в раздельном режиме; если своя компания ещё не известна, чужих нет
	public static bool IsForeign(Company owner)
	{
		if (owner == null || !CompanyRegistry.IsSeparate)
		{
			return false;
		}
		var own = Get();
		return own != null && !ReferenceEquals(own, owner);
	}
}

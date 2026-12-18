using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Реестр компаний — всем гостям, когда его состав меняется на хосте.
internal static class CompanySync
{
	/// <summary>Хост: входящему игроку выдана новая компания — записи компаний уходят каждому
	/// гостю. Гость, вошедший раньше этого игрока, иначе навсегда оставался без его компании:
	/// постройки не применялись, пути уходили в отложенные, машины появлялись без компании.
	/// Привязки «игрок — компания» не входят: каждый гость получает только свою при входе
	/// (AssignCompanyOnJoin)</summary>
	internal static void AnnounceProvisioned(bool created)
	{
		var net = ModEntry.Net;
		if (!created || net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		net.Broadcast(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.CompanySnapshot,
			CompaniesJson = CompanyRegistry.SerializeCompanies()
		}));
	}
}

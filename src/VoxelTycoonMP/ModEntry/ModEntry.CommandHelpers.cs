using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Общее для обработчиков команд: компания актора, хватает ли денег, поиск постройки и предмета.
public partial class ModEntry
{
	internal static Company CompanyOfActorOrFallback(byte dtoCompanyId)
	{
		try
		{
			var actor = MpOpContext.ActorCompany();
			if (actor != null)
			{
				var registeredCompany = CompanyRegistry.GameCompany(actor);
				if (registeredCompany != null)
				{
					return registeredCompany;
				}
			}
			// Краш-реплей без доверенного актора из заголовка журнала — fail-closed:
			// CompanyId/Vehicle.CompanyId из клиентского JSON плательщика не называют.
			if (ReplayingJournal)
			{
				return null;
			}
			// separate — fail-closed: актор неизвестен, компании не будет. История
			// (FIX_LOG): фолбэк на Company.Current превращал все проверки val==null
			// выше по потоку в мёртвые, а доверие dtoCompanyId вне реплея брало
			// компанию из сообщения клиента. Отдельного реплейного фолбэка на
			// Resolve(dtoCompanyId) больше нет: реплей берёт компанию только из заголовка.
			if (CompanyRegistry.IsSeparate)
			{
				return null;
			}
			return CompanyResolver.Resolve(dtoCompanyId) ?? Company.Current;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.CompanyOfActorOrFallback", swallowed);
			return null;
		}
	}

	// В краш-реплее цена не проверяется: операция уже прошла проверку до краха,
	// а баланс сейва старее заработанного после него дохода
	internal static bool CanAfford(Company company, double price)
	{
		if (!BalanceChecked || company == null || price <= 0.0)
		{
			return true;
		}
		return company.Money >= price;
	}

	internal static Building ResolveBuildingRefMsg(NetMessage msg)
	{
		if (msg == null)
		{
			return null;
		}
		return BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = msg.AssetId,
			X = msg.X,
			Y = msg.Y,
			Z = msg.Z,
			Rotation = msg.Rotation
		});
	}

	// Lookup предмета по числовому AssetId для cargo/demand-интентов из
	// ModEntry.Intents (фильтры конвейеров, склады, фондирование городов) —
	// build-путь этого файла его не зовёт. Тот же игровой словарь _assets
	// (O(1), без List-аллокации на вызов), что и в копиях StatsSync /
	// WorldStateSync; TryGet развязывает и легаси-id (RegisterBinding);
	// по отсутствующему id — null, прежний контракт.
	internal static Item FindItemById(int assetId)
	{
		try
		{
			return Manager<AssetLibrary>.Current.TryGet<Item>(assetId, out var item) ? item : null;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.FindItemById failed: {ex.Message}");
		}
		return null;
	}
}

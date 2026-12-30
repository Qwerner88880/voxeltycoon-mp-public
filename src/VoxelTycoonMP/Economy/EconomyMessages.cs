using System;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Обработчики сообщений экономики и производства: деньги, займы, статистика, устройства, хранилища, конвейеры.
internal sealed class EconomyMessages
{
	private readonly ProductionSync _productionSync;

	private readonly ConveyorSync _conveyorSync;

	internal EconomyMessages(ProductionSync productionSync, ConveyorSync conveyorSync)
	{
		_productionSync = productionSync;
		_conveyorSync = conveyorSync;
	}

	// MsgType.StatsSync
	internal void HandleCase_StatsSync(NetMessage msg, int senderPeerKey)
	{
		StatsSync.Apply(msg.StatsJson);
	}

	// MsgType.WorldStateSync
	internal void HandleCase_WorldStateSync(NetMessage msg, int senderPeerKey)
	{
		WorldStateSync.Apply(msg.StatsJson);
	}

	// MsgType.CityFundIntent
	internal void HandleCase_CityFundIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			MoneyIntents.HandleCityFundIntent(msg, senderPeerKey);
		}
	}

	// MsgType.StatsRequest
	internal void HandleCase_StatsRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			// адресные скоупы (город/здание) дешёвые и идут пачкой по открытым окнам —
			// лимит только на полный снимок (~95 КБ)
			if (msg.StatsScope == StatsRequestScope.FullSnapshot && !HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.StatsFull, 10f))
			{
				return;
			}
			if (msg.StatsScope != StatsRequestScope.FullSnapshot
				&& !HostRequestThrottle.AllowBurst(senderPeerKey, HostRequestThrottle.StatsTargeted, 0.5f,
					HostRequestThrottle.StatsTargetedBurst))
			{
				return;
			}
			StatsSync.SendTargeted(msg, senderPeerKey);
		}
	}

	// MsgType.HqUpgradeIntent
	internal void HandleCase_HqUpgradeIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			MoneyIntents.HandleHqUpgradeIntent(msg, senderPeerKey);
		}
	}

	// MsgType.StorageLinkIntent
	internal void HandleCase_StorageLinkIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			StorageLinkIntents.HandleStorageLinkIntent(msg, senderPeerKey);
		}
	}

	// MsgType.LoanIntent
	internal void HandleCase_LoanIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			MoneyIntents.HandleLoanIntent(msg, senderPeerKey);
		}
	}

	// MsgType.DeviceRecipeIntent
	internal void HandleCase_DeviceRecipeIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			DeviceIntents.HandleDeviceIntent(msg, senderPeerKey, recipeMode: true);
		}
	}

	// MsgType.DeviceEnabledIntent
	internal void HandleCase_DeviceEnabledIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			// X1: массовая замена Net.IsHost -> HostApplySide зацепила
			// и вызовы — тоггл устройства шёл в recipe-ветку и затирал рецепт (RecipeId=0)
			DeviceIntents.HandleDeviceIntent(msg, senderPeerKey, recipeMode: false);
		}
	}

	// MsgType.DeviceSwapIntent
	internal void HandleCase_DeviceSwapIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			DeviceIntents.HandleDeviceSwapIntent(msg, senderPeerKey);
		}
	}

	// MsgType.FilterIntent
	internal void HandleCase_FilterIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			DeviceIntents.HandleFilterIntent(msg, senderPeerKey);
		}
	}

	// MsgType.MineEnabledIntent
	internal void HandleCase_MineEnabledIntent(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.HostApplySide)
		{
			DeviceIntents.HandleMineEnabledIntent(msg, senderPeerKey);
		}
	}

	// MsgType.CompanyResearchSync
	internal void HandleCase_CompanyResearchSync(NetMessage msg, int senderPeerKey)
	{
		if (!string.IsNullOrEmpty(msg.PlayerName))
		{
			ResearchSync.ApplyCompanyResearchSync(msg);
		}
	}

	// MsgType.ContractSync
	internal void HandleCase_ContractSync(NetMessage msg, int senderPeerKey)
	{
		ContractSync.Apply(msg);
	}

	// MsgType.CompanySnapshot
	internal void HandleCase_CompanySnapshot(NetMessage msg, int senderPeerKey)
	{
		CompanyClient.ApplySnapshot(msg);
	}

	// MsgType.AuthorshipSync
	internal void HandleCase_AuthorshipSync(NetMessage msg, int senderPeerKey)
	{
		AuthorshipSync.Apply(msg);
	}

	// MsgType.CitySync
	internal void HandleCase_CitySync(NetMessage msg, int senderPeerKey)
	{
		// единственный формат CitySync — батчевый (шлёт Update); пустой батч ApplyBatch отсеивает сам
		CitySync.ApplyBatch(msg);
	}

	// MsgType.StorageSnapshot
	internal void HandleCase_StorageSnapshot(NetMessage msg, int senderPeerKey)
	{
		ProductionSync.ApplyStorages(msg);
	}

	// MsgType.DeviceStatesSync
	internal void HandleCase_DeviceStatesSync(NetMessage msg, int senderPeerKey)
	{
		ProductionSync.ApplyDevices(msg);
		if (msg.StorageSnapshot != null)
		{
			ProductionSync.ApplyStorages(msg);
		}
	}

	// Клиент увидел расхождение отпечатков данных мода и просит прислать эти данные заново
	// (лицензии/места — вместе с наукой, контракты, авторство).
	// MsgType.StateHealRequest
	internal void HandleCase_StateHealRequest(NetMessage msg, int senderPeerKey)
	{
		if (!ModEntry.Net.IsHost || string.IsNullOrEmpty(msg.StateHealGroups))
		{
			return;
		}
		const int MaxStateHealGroupsLength = 512;
		const int MaxStateHealGroupsCount = 16;
		if (msg.StateHealGroups.Length > MaxStateHealGroupsLength)
		{
			return;
		}
		int commas = 0;
		for (int i = 0; i < msg.StateHealGroups.Length; i++)
		{
			if (msg.StateHealGroups[i] != ',')
			{
				continue;
			}
			commas++;
			if (commas >= MaxStateHealGroupsCount)
			{
				return;
			}
		}
		if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.StateHeal, 10f))
		{
			return;
		}
		var groups = new System.Collections.Generic.HashSet<string>(msg.StateHealGroups.Split(','));
		bool research = false;
		if (groups.Contains("lic") || groups.Contains("dep"))
		{
			ResearchSync.SendCompanyResearchSync();
			research = true;
		}
		if (groups.Contains("ctr"))
		{
			ContractSync.SendFull(senderPeerKey);
		}
		if (groups.Contains("aut"))
		{
			AuthorshipSync.SendFull(senderPeerKey);
		}
		MpLog.Info($"STATE-HEAL: peer {senderPeerKey} asked [{msg.StateHealGroups}] — resent{(research ? " (lic/dep with research sync)" : "")}");
	}

	// MsgType.ProductionResyncRequest
	internal void HandleCase_ProductionResyncRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.Production, msg.VehicleId != 0 ? 1f : 10f))
			{
				return;
			}
			if (msg.VehicleId != 0)
			{
				MpLog.Info($"Production resync requested by peer {senderPeerKey} (точечный: машина {msg.VehicleId})");
				_productionSync?.SendVehicleSnapshot(msg.VehicleId, senderPeerKey);
			}
			else
			{
				MpLog.Info($"Production resync requested by peer {senderPeerKey}");
				// адресный полный снимок запрашивавшему (как ResyncWorldFor при входе):
				// ForceFullSnapshot сбрасывал кэши дельт, и следующий такт разносил
				// полный срез производства ВСЕМ пирам из-за одного отстающего клиента
				_productionSync?.ForceFullSnapshotForPeer(senderPeerKey);
			}
		}
	}

	// MsgType.StorageItemIntent
	internal void HandleCase_StorageItemIntent(NetMessage msg, int senderPeerKey)
	{
		DeviceIntents.HandleStorageItemIntent(msg, senderPeerKey);
	}

	// MsgType.VehicleUnitStorageIntent
	internal void HandleCase_VehicleUnitStorageIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: применение — только хост; краш-реплей тоже идёт как хост
		if (ModEntry.HostApplySide)
		{
			VehicleIntents.HandleVehicleUnitStorageIntent(msg, senderPeerKey);
		}
	}

	// MsgType.ConveyorCargoSpawned / ConveyorCargoDespawned / ConveyorCargoBatch / ConveyorReset / ConveyorCargoCensus / ConveyorSegments /
	// ConveyorSegmentSnapshot
	internal void HandleCase_ConveyorCargo(NetMessage msg, int senderPeerKey)
	{
		_conveyorSync.Handle(msg);
	}

	// MsgType.ConveyorResyncRequest
	internal void HandleCase_ConveyorResyncRequest(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost)
		{
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.Conveyor, 10f))
			{
				return;
			}
			MpLog.Info(
				$"Conveyor cargo resync requested by peer {senderPeerKey}{(msg.CargoLegacyResync ? " (LEGACY)" : " (v2 segments)")}");
			_conveyorSync.HandleResyncRequest(ModEntry.Net, senderPeerKey, msg.CargoLegacyResync);
		}
	}

	// MsgType.RouteUnlinkIntent / LabResearchIntent / RegionUnlockIntent / DepositSlotIntent / ContractIntent
	internal void HandleCase_EconomyIntent(NetMessage msg, int senderPeerKey)
	{
		// HostApplySide: как TerrainEditIntent — краш-реплей должен идти хостовой
		// веткой (заряд лицензии), Net в реплее может быть null
		// свои права — наука и лицензии (в таблице: Research / RegionLicense / Vehicles).
		// RouteUnlinkIntent — только клиент -> хост: до клиента он не доходит (ToHost)
		EconomyIntents.Handle(msg);
	}

	// MsgType.ResearchDone
	internal void HandleCase_ResearchDone(NetMessage msg, int senderPeerKey)
	{
		ResearchSync.ApplyResearchCompleted(msg);
	}

	// сеттер LoanCount в игре непубличный: ищем отражением один раз, а не на каждом
	// периодическом MoneySync (тот же приём, что _setMoneyMethod в MoneySync);
	// наличие сеттера охраняет ReflectionSmoke (цель set_LoanCount)
	private static readonly MethodInfo SetLoanCountMethod = typeof(Company).GetProperty("LoanCount",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);

	// MsgType.MoneySync
	internal void HandleCase_MoneySync(NetMessage msg, int senderPeerKey)
	{
		// MoneySync — авторитарный broadcast ХОСТА (ToClient в таблице): на хосте чужой
		// MoneySync не применяется — клиент мог бы выставить хостовой компании
		// произвольный LoanCount.
		MoneySync.ApplyAuthoritativeMoney(msg);
		try
		{
			// LoanCount — тоже авторитарное поле хоста; ранний return при отрицательном
			// значении (E-02) применял деньги, но не счётчик займов, и клиент навсегда
			// оставался со старым LoanCount. Хост — источник истины: применяем значение
			// как есть (исправленный хост отрицательного не формирует, а уже испорченное
			// состояние/старый сейв синхронизируется, а не залипает).
			// fail-close как деньги выше в ApplyAuthoritativeMoney: при неразрешимом id
			// фолбэк ?? Company.Current записывал чужой LoanCount в локальную компанию;
			// пропущенное число доношу́т следующие периодические MoneySync
			var company = CompanyResolver.Resolve(msg.CompanyId);
			if (company != null)
			{
				SetLoanCountMethod?.Invoke(company, new object[] { msg.LoanCount });
			}
			return;
		}
		catch (Exception swallowed)
		{
			// клиент: LoanCount отражением; следующий периодический MoneySync доначислит
			MpLog.Swallowed("ModEntry.HandleCase_MoneySync", swallowed);
			return;
		}
	}
}

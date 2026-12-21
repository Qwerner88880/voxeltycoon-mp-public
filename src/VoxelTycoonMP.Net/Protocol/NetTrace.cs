using System;

namespace VoxelTycoonMP.Net;

// Короткое описание сообщения одной строкой для лога (TX/RX) и список «шумных» типов, которые в лог не пишутся.
public static class NetTrace
{
	public static bool IsNoisy(MsgType type)
	{
		switch (type)
		{
			// VT205-19: RX LogShare логируется только в Dbg (в общий лог не попадает) —
			// иначе при ShareLogs=true у обеих сторон RX-строка сама уходила в ShareQueue
			// и отправлялась обратно бесконечной петлёй.
			case MsgType.LogShare:
			case MsgType.MoneySync:
			case MsgType.SaveChunk:
			case MsgType.TimeSync:
			case MsgType.CursorPosition:
			case MsgType.CameraPosition:
			case MsgType.BuildGhostSync:
			case MsgType.CitySync:
			case MsgType.VehiclePositions:
			case MsgType.StorageSnapshot:
			case MsgType.DeviceStatesSync:
			case MsgType.CityBuildingBuilt:
			case MsgType.CityTrackBuilt:
			case MsgType.ConveyorCargoSpawned:
			case MsgType.ConveyorCargoDespawned:
			case MsgType.SignalStatesSync:
				return true;
			default:
				return false;
		}
	}

	// VT205-28: строка трейса строится из полей сетевого сообщения (PlayerName, Reason,
	// RenameName…) и раньше могла быть произвольно длинной и содержать CR/LF/ESC —
	// одна строка лога забивала Player.log/общий лог и подделывала записи. Обрезаем
	// и вычищаем управляющие символы в единственной точке выхода.
	public static string Describe(NetMessage m)
	{
		string text;
		try
		{
			text = DescribeCore(m);
		}
		catch (Exception ex)
		{
			text = (m != null ? m.Type.ToString() : "<null>") + " <describe failed: " + ex.Message + ">";
		}
		return SanitizeTrace(text);
	}

	private const int MaxTraceLength = 512;

	private static string SanitizeTrace(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return text ?? "";
		}
		int length = Math.Min(text.Length, MaxTraceLength);
		var sb = new System.Text.StringBuilder(length + 8);
		for (int i = 0; i < length; i++)
		{
			char c = text[i];
			if (c == '\r' || c == '\n' || c == '\t' || char.IsControl(c) || c == '\u2028' || c == '\u2029')
			{
				sb.Append(' ');
			}
			else
			{
				sb.Append(c);
			}
		}
		if (text.Length > MaxTraceLength)
		{
			sb.Append("…[trace truncated]");
		}
		return sb.ToString();
	}

	private static string DescribeCore(NetMessage m)
	{
		if (m == null)
		{
			return "<null>";
		}
		try
		{
			switch (m.Type)
			{
				case MsgType.Hello:
					return $"Hello name='{m.PlayerName}' proto={m.ProtocolVersion}";
				case MsgType.BuildIntent:
				case MsgType.BuildConfirmed:
					string obstaclesText = m.Obstacles != null ? $" obstacles={m.Obstacles.Length}" : "";
					string extraText = m.Extra != null ? " +extra" : "";
					return $"{m.Type} asset={m.AssetId} @ {m.X},{m.Y},{m.Z} rot={m.Rotation} company={m.CompanyId} "
						+ $"price={m.BuildPrice:0.#}{obstaclesText}{extraText}";
				case MsgType.TrackBuildConfirmed:
					return $"TrackBuild {m.TrackKind} build={Len(m.TrackSegments)} remove={Len(m.RemovedSegments)} "
						+ $"bridges={Len(m.Bridges)} price={m.BuildPrice:0.#} company={m.CompanyId}";
				case MsgType.DemolishConfirmed:
					return $"Demolish n={Len(m.Obstacles)}{Ref1(m.Obstacles)}";
				case MsgType.VehicleLifecycle:
					return "VehicleLifecycle "
						+ $"id={SafeId(m.Vehicle)}{(m.VehicleRemoved ? " REMOVED" : $" consist={m.Vehicle?.Consist?.Length ?? 0}")}";
				case MsgType.VehicleAttach:
					return $"VehicleAttach id={SafeId(m.Vehicle)} attached={m.VehicleAttach}";
				case MsgType.VehicleDepotMembership:
					return $"DepotMembership id={m.VehicleId} added={m.DepotMembershipAdded}";
				case MsgType.VehiclePurchaseIntent:
					return $"VehiclePurchase depot={Ref1(m.DepotRef)} "
						+ $"consist={(m.Vehicle?.Consist != null ? m.Vehicle.Consist.Length : 0)}";
				case MsgType.VehicleEditIntent:
					return $"VehicleEdit id={SafeId(m.Vehicle)} consist={(m.Vehicle?.Consist != null ? m.Vehicle.Consist.Length : 0)}";
				case MsgType.VehicleSetEnabledIntent:
					return $"VehicleSetEnabled id={m.VehicleId} enabled={m.VehicleEnabled}";
				case MsgType.VehicleFleet:
					return $"VehicleFleet n={Len(m.VehicleIds)}";
				case MsgType.VehicleResyncRequest:
					return $"VehicleResyncRequest ids=[{JoinIds(m.VehicleIds)}]";
				case MsgType.RouteSyncMsg:
					{
						var route = m.Route;
						return $"RouteSync id={m.Route?.Id}{((route != null && route.Removed) ? " REMOVED" : "")} "
							+ $"tasks={Len(m.Route?.Tasks)} vehicles=[{JoinIds(m.Route?.VehicleIds)}]";
					}
				case MsgType.RouteEditIntent:
					return $"RouteEditIntent route={m.Route?.Id} vehicle={FirstId(m.Route?.VehicleIds)} tasks={Len(m.Route?.Tasks)}";
				case MsgType.RouteUnlinkIntent:
					return $"RouteUnlink vehicle={m.VehicleId}";
				case MsgType.LabResearchIntent:
					return $"LabResearch {Ref1(m.LabRef)} research={m.ResearchId}";
				case MsgType.RegionUnlockIntent:
					return $"RegionUnlock id={m.RegionId}";
				case MsgType.ContractIntent:
					return $"Contract action={m.ContractAction} id={m.ContractId} item={m.ContractItemId}";
				case MsgType.RenameIntent:
				case MsgType.Renamed:
					return $"Rename {Ref1(m.RenameBuilding)} name={m.RenameName}";
				case MsgType.DepositSlotIntent:
					return $"DepositSlot deposit={m.DepositSlotDepositId}";
				case MsgType.SignalSyncMsg:
					return $"Signal asset={m.SignalAssetId} removed={m.SignalRemoved} conn=[{m.SignalConnection?.AssetId} "
						+ $"c{m.SignalConnection?.ConnectionIndex}]";
				case MsgType.TerrainEditIntent:
					return $"TerrainEdit points={Len(m.FlattenTargets)} price={m.BuildPrice:0.#}";
				case MsgType.TNTIntent:
					return $"TNT @ {m.X},{m.Y},{m.Z}";
				case MsgType.RailElectrificationIntent:
					return $"RailElectrification mode={m.ElectrificationMode} {Ref1(m.RailRef)}";
				case MsgType.ConveyorFlipIntent:
					return $"ConveyorFlip n={Len(m.RailRefs)}";
				case MsgType.PermissionSync:
					return $"Permissions b={m.PermBuildings} t={m.PermTracks} d={m.PermDemolish} v={m.PermVehicles}";
				case MsgType.SaveOffer:
					return $"SaveOffer '{m.SaveFilename}' {m.SaveSize}B";
				case MsgType.SaveRequest:
					return $"SaveRequest '{m.SaveFilename}'";
				case MsgType.NoSaveAvailable:
					return "NoSaveAvailable";
				case MsgType.ClientReady:
					return "ClientReady";
				case MsgType.ResearchDone:
					return $"ResearchDone id={m.ResearchId}";
				case MsgType.ConveyorReset:
					return "ConveyorReset";
				case MsgType.SaveChunk:
					return $"SaveChunk {m.ChunkIndex + 1}/{m.ChunkCount}";
				case MsgType.VehiclePositions:
					return $"VehiclePositions n={Len(m.VehiclePositions)}";
				case MsgType.MoneySync:
					return $"MoneySync company={m.CompanyId} money={m.Money:0.#}";
				case MsgType.TimeSync:
					return $"TimeSync scale={m.TimeScale} pause={m.ForcedPause} world={m.WorldTime:0.#}";
				case MsgType.CitySync:
					return $"CitySync id={m.CityId} pop={m.CityPopulation}";
				case MsgType.CursorPosition:
					return $"Cursor @ {m.X},{m.Y},{m.Z}";
				case MsgType.StorageSnapshot:
					return $"StorageSnapshot n={Len(m.StorageSnapshot)}";
				case MsgType.DeviceStatesSync:
					return $"DeviceStates n={Len(m.DeviceStates)}";
				case MsgType.CityBuildingBuilt:
					return $"CityBuilding asset={m.AssetId} @ {m.X},{m.Y},{m.Z}";
				case MsgType.CityTrackBuilt:
					return $"CityTrack asset={m.CityTrack?.AssetId ?? 0} @ {m.X},{m.Y},{m.Z}";
				case MsgType.ConveyorCargoSpawned:
					return $"CargoSpawn seq={m.CargoSeqId} item={m.CargoItemId}";
				case MsgType.ConveyorCargoDespawned:
					return $"CargoDespawn seq={m.CargoSeqId}";
				default:
					return m.Type.ToString();
			}
		}
		catch (Exception ex)
		{
			return $"{m.Type} <describe failed: {ex.Message}>";
		}
	}

	private static int Len(Array a)
	{
		return a?.Length ?? 0;
	}

	private static string Ref1(BuildingRefDto[] refs)
	{
		return Ref1(refs != null && refs.Length > 0 ? refs[0] : null);
	}

	private static string Ref1(BuildingRefDto r)
	{
		if (r == null)
		{
			return "";
		}
		return $" ref={r.AssetId}@{r.X},{r.Y},{r.Z}";
	}

	private static string JoinIds(int[] ids)
	{
		if (ids == null || ids.Length == 0)
		{
			return "";
		}
		return string.Join(",", ids);
	}

	private static int FirstId(int[] ids)
	{
		if (ids == null || ids.Length == 0)
		{
			return 0;
		}
		return ids[0];
	}

	private static int SafeId(VehicleDto v)
	{
		return v?.Id ?? 0;
	}
}

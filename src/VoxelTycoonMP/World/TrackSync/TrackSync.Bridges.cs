using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Стройка путей: мосты и тоннели.
public static partial class TrackSync
{
	private static double BuildBridges(BridgeSegmentDto[] bridges, TrackKind kind, Company company)
	{
		if (bridges == null || bridges.Length == 0)
		{
			return 0.0;
		}
		// ИДЕМПОТЕНТНОСТЬ МОСТОВ: сегменты
		// проходят FindByRef+SegmentMatches в BuildSegmentsInner, мосты —
		// нет; повторная доставка (окно эвикции дедупа/реплей) строила
		// мост дважды. Существующие по ref мосты — скип. Резолв одним
		// батчем до цикла: FindByRef на каждый мост делал полную копию
		// списка зданий мира (BuildingManager.GetAll); мосты одной операции
		// уникальны по ref — захват строит один DTO на построенное здание
		// (TrackBuildSync.CaptureBridgeList), дубли внутри сообщения не производятся
		var refs = new BuildingRefDto[bridges.Length];
		for (int i = 0; i < bridges.Length; i++)
		{
			if (bridges[i] == null)
			{
				continue;
			}
			refs[i] = new BuildingRefDto
			{
				AssetId = bridges[i].AssetId,
				X = bridges[i].X,
				Y = bridges[i].Y,
				Z = bridges[i].Z,
				Rotation = bridges[i].Rotation
			};
		}
		var existing = BuildCapture.FindByRefs(refs);
		double totalPrice = 0.0;
		for (int b = 0; b < bridges.Length; b++)
		{
			var bridge = bridges[b];
			try
			{
				if (kind is not TrackKind.Road and not TrackKind.Rail and not TrackKind.Conveyor and not TrackKind.Pipe)
				{
					continue;
				}
				string dtoProblem = BridgeDtoProblem(bridge, kind);
				if (dtoProblem != null)
				{
					MpLog.Error($"TrackSync: bridge dto @ {bridge.X},{bridge.Y},{bridge.Z} invalid {dtoProblem} — skipped");
					MpOpContext.NotePartialApply($"bridge_invalid_{dtoProblem}");
					continue;
				}
				if (existing[b] != null)
				{
					MpLog.Dbg($"TrackSync: bridge already exists @ {bridge.X},{bridge.Y},{bridge.Z}, skipping (duplicate)");
					continue;
				}
				var building = bridge.IsTunnel
					? InstantiateTunnel(bridge, kind)
					: InstantiateBridge(bridge, kind);
				var position = new Xyz(bridge.X, bridge.Y, bridge.Z);
				building.Place(position, true);
				building.Company = company;
				building.Build(position, null);
				// мосты/туннели — в журнал мутаций: без записи rollback рапортовал
				// успех, возвращал деньги и ОСТАВЛЯЛ построенные мосты (бесплатные активы)
				MutationJournal.NoteBuiltBuilding(new BuildingRefDto
				{
					AssetId = bridge.AssetId,
					X = bridge.X,
					Y = bridge.Y,
					Z = bridge.Z,
					Rotation = bridge.Rotation
				});
				if (company != null)
				{
					try
					{
						totalPrice += building.Price;
					}
					catch (Exception ex)
					{
						// цена одного моста не добавлена к возврату: сбой сегмента репортится наружным catch ниже
						MpLog.Swallowed("TrackSync.BuildBridges: price add", ex);
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"BuildBridges failed for one segment: {ex.Message}");
				// как у сегментов (segment_build_failed): без пометки операция
				// репортится полностью применённой при непостроенном мосте —
				// VerifyApplied мосты не проверяет, рассинхрон иначе невидим
				MpOpContext.NotePartialApply($"bridge_build_failed: {ex.Message}");
			}
		}
		return totalPrice;
	}

	// null = поля DTO в допустимых диапазонах, иначе имя проблемы. Всё приходит из
	// сети: посторонний int в BridgeType — тихий no-op в SetType (switch без default:
	// мост без меша, навсегда скипается по FindByRef), вне-диапазонный TrackType —
	// исключение в ValueFactory мешей, абсурдная высота опоры — гигантский PierMesh
	private static string BridgeDtoProblem(BridgeSegmentDto bridge, TrackKind kind)
	{
		// поворот — у обоих видов: SetRotation → Rotate(Substract(...)), у свежего
		// инстанса delta = (Rotation+4)%4 и при Rotation ≤ −5 она отрицательна
		// (C# % сохраняет знак) — Xyz.Rotate (switch без default) молча не вращает
		// Size, а Rotation.Add нормализует хранимый поворот: мост с неконсистентными
		// Size/Rotation (кривой футпринт). BuildingRotation: Rotate0..Rotate270
		if ((uint)bridge.Rotation > 3u)
		{
			return "rotation";
		}
		if (bridge.IsTunnel)
		{
			// у туннеля в BridgeType лежит TrackTunnelType (Default..InOut)
			return (uint)bridge.BridgeType > 3u ? "bridge_type" : null;
		}
		if ((uint)bridge.BridgeType > 2u)
		{
			return "bridge_type"; // TrackBridgeType: Body..Pier
		}
		if (bridge.BridgeType == 2
			&& (bridge.Height < 1 || bridge.Height > WorldManager.MaxHeight - WorldManager.MinHeight))
		{
			// опора: GetPierMesh бросает на height<=0, выше вертикального размаха
			// мира (31-(-32)=63) опор не бывает — гигантский height собирал огромный меш
			return "height";
		}
		switch (kind)
		{
			case TrackKind.Road:
				return Enum.IsDefined(typeof(RoadType), bridge.TrackType) ? null : "track_type";
			case TrackKind.Rail:
				return Enum.IsDefined(typeof(RailType), bridge.TrackType) ? null : "track_type";
			case TrackKind.Conveyor:
				return Enum.IsDefined(typeof(ConveyorType), bridge.TrackType) ? null : "track_type";
			default:
				return null; // у моста трубы своего типа нет
		}
	}

	// Экземпляр моста нужного вида с типом, высотой и поворотом из DTO (ещё не поставлен).
	private static Building InstantiateBridge(BridgeSegmentDto dto, TrackKind kind)
	{
		TrackBridge bridge;
		switch (kind)
		{
			case TrackKind.Road:
				{
					var roadBridge = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<RoadBridge>(dto.AssetId));
					roadBridge.SetType((TrackBridgeType)dto.BridgeType, (RoadType)dto.TrackType, dto.Height);
					bridge = roadBridge;
					break;
				}
			case TrackKind.Rail:
				{
					var railBridge = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<RailBridge>(dto.AssetId));
					railBridge.SetType((TrackBridgeType)dto.BridgeType, (RailType)dto.TrackType, dto.Height);
					bridge = railBridge;
					break;
				}
			case TrackKind.Conveyor:
				{
					var conveyorBridge = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<ConveyorBridge>(dto.AssetId));
					conveyorBridge.SetType((TrackBridgeType)dto.BridgeType, (ConveyorType)dto.TrackType, dto.Height);
					bridge = conveyorBridge;
					break;
				}
			default:
				// мост трубы: своего типа/высоты нет
				bridge = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<PipeBridge>(dto.AssetId));
				break;
		}
		bridge.SetRotation((BuildingRotation)dto.Rotation);
		return bridge;
	}

	// Экземпляр туннеля нужного вида (у туннеля в BridgeType лежит TrackTunnelType).
	private static Building InstantiateTunnel(BridgeSegmentDto dto, TrackKind kind)
	{
		switch (kind)
		{
			case TrackKind.Road:
				{
					var roadTunnel = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<RoadTunnel>(dto.AssetId));
					roadTunnel.SetType((TrackTunnelType)dto.BridgeType);
					roadTunnel.SetRotation((BuildingRotation)dto.Rotation);
					return roadTunnel;
				}
			case TrackKind.Rail:
				{
					var railTunnel = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<RailTunnel>(dto.AssetId));
					railTunnel.SetType((TrackTunnelType)dto.BridgeType);
					railTunnel.SetRotation((BuildingRotation)dto.Rotation);
					return railTunnel;
				}
			case TrackKind.Conveyor:
				{
					// раньше любой не-дорожный туннель строился как RailTunnel
					var conveyorTunnel = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<ConveyorTunnel>(dto.AssetId));
					conveyorTunnel.SetType((TrackTunnelType)dto.BridgeType);
					conveyorTunnel.SetRotation((BuildingRotation)dto.Rotation);
					return conveyorTunnel;
				}
			default:
				{
					var pipeTunnel = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<PipeTunnel>(dto.AssetId));
					pipeTunnel.SetRotation((BuildingRotation)dto.Rotation);
					return pipeTunnel;
				}
		}
	}
}

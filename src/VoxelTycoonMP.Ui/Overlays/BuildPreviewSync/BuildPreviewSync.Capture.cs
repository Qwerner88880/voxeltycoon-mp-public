using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Локальный захват: превью своих строек/путей, отправка плана и стадий, цена тула.
public partial class BuildPreviewSync
{
	private float _lastSend;

	private float _lastTrackSend;

	private bool _lastTrackSent;

	private float _trackNullSince = -1f;

	private int _lastTrackId;

	private float _trackCommittedAt = -999f;

	private int _lastPlanCount = -1;

	private int _previewSeq;

	private float _nullGhostSince = -1f;

	private static MethodInfo _canBuildMethod;

	private static MethodInfo _getPriceMethod;

	private static PropertyInfo _displayNameProp;

	private static string _lastDiag;

	public void CaptureLocal(object ghostBuilding, object tool)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || Time.unscaledTime - _lastSend < SendIntervalSeconds)
		{
			return;
		}
		// Без слушателей снимок превью никому не нужен, а стоит дорого: рефлексия, BuildingExtraSync.Capture,
		// повторный вызов CanBuild инструмента (он сам считает клетки под зданием) — каждые 0,15 с, пока
		// игрок водит превью. Хост в одиночку (никто не подключён) раньше платил за это зря — лаг при постройке.
		if (!net.HasAudience())
		{
			_lastSend = Time.unscaledTime;
			return;
		}
		_lastSend = Time.unscaledTime;
		// Кадр клика: MarkAwaiting уже отправил StageAwaiting, а призрак уничтожается
		// ПОСЛЕ CaptureLocal — повторная отправка StagePlacing поверх Awaiting прятала
		// у зрителей «ждёт подтверждения» (и ClearMine затем не слал StageClosed).
		// Грейс 0,45 с: если призрак жив дольше (клик отменён) — превью возвращается
		// к обычному StagePlacing.
		if (_lastSentStage == 1 && Time.unscaledTime - _awaitingSentAt < 0.45f)
		{
			return;
		}
		if (!TryGetGhostBounds(ghostBuilding, out var _, out var size))
		{
			// ДЕБАУНС ЖИВОЙ: сначала метка первого пустого кадра, ТОЛЬКО ПОТОМ проверка
			// «пусто дольше 0,4 с». Раньше проверка шла до инициализации: unscaledTime-(-1)
			// всегда > 0,4 — отмена улетала немедленно, дебаунс был мёртв
			if (_nullGhostSince < 0f)
			{
				_nullGhostSince = Time.unscaledTime;
				return;
			}
			if (_lastSentStage == 0 && Time.unscaledTime - _nullGhostSince > 0.4f)
			{
				SendStageMessage(StageCancelled);
				_lastSentStage = -1;
				_lastPlan = null;
			}
			return;
		}
		_nullGhostSince = -1f;
		var building = ghostBuilding as Building;
		int assetId = 0;
		string assetName = null;
		int rotation = 0;
		double buildPrice = 0.0;
		try
		{
			if (building != null)
			{
				assetId = building.AssetId;
				rotation = (int)building.Rotation;
				assetName = TryGetDisplayName(building);
				buildPrice = TryGetToolPrice(tool);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.CaptureLocal failed: {ex.Message}");
		}
		int footprintW = Mathf.Max(1, Mathf.RoundToInt(size.x));
		int footprintD = Mathf.Max(1, Mathf.RoundToInt(size.z));
		var segments = TryCaptureTrackSegments(tool);
		if (segments != null && segments.Length != 0)
		{
			footprintW = segments.Length;
			footprintD = 1;
		}
		int previewId = (_lastPlan == null || _lastSentStage == 1 || _lastSentStage == -1)
			? ((_lastPlan?.PreviewId ?? 0) + 1)
			: _lastPlan.PreviewId;
		_lastPlan = new NetMessage
		{
			TrackSegments = segments,
			Type = MsgType.BuildGhostSync,
			GhostCenterX = building.transform.position.x,
			GhostCenterY = building.transform.position.y,
			GhostCenterZ = building.transform.position.z,
			GhostSizeX = Mathf.Max(size.x, 0.5f),
			GhostSizeZ = Mathf.Max(size.z, 0.5f),
			GhostValid = true,
			ActorPlayerId = MultiplayerState.MyPlayerId,
			PlayerName = MpSettings.DisplayName,
			PreviewId = previewId,
			PreviewSeq = ++_previewSeq,
			PreviewStage = StagePlacing,
			FootprintW = footprintW,
			FootprintD = footprintD,
			AssetId = assetId,
			AssetName = assetName,
			Rotation = rotation,
			Extra = BuildingExtraSync.Capture(building),
			BuildPrice = buildPrice,
			PlacementIllegal = IsPlacementBlocked(tool)
		};
		_lastSentStage = 0;
		SendCurrentPlan(net);
	}

	private void SendCurrentPlan(NetSession net)
	{
		_lastPlan.ActorPlayerId = MultiplayerState.MyPlayerId;
		string json = MpJson.Serialize(_lastPlan);
		if (net.IsHost)
		{
			net.Broadcast(json);
		}
		else
		{
			net.SendToHost(json);
		}
	}

	private static bool IsPlacementBlocked(object tool)
	{
		try
		{
			var builder = tool as BuilderTool;
			if (builder == null)
			{
				return false;
			}
			var canBuildMethod =
				_canBuildMethod ??= typeof(BuilderTool).GetMethod("CanBuild", BindingFlags.Instance | BindingFlags.NonPublic);
			if (canBuildMethod == null)
			{
				return false;
			}
			return !(bool)canBuildMethod.Invoke(builder, null);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildPreviewSync.IsPlacementBlocked", swallowed);
			return false;
		}
	}

	public void MarkAwaiting(double price)
	{
		if (_lastPlan == null || _lastSentStage != 0)
		{
			return;
		}
		try
		{
				var net = ModEntry.Net;
				if (net != null && net.IsActive)
				{
					_lastPlan.PreviewStage = StageAwaiting;
					_lastPlan.BuildPrice = price > 0.0 ? price : _lastPlan.BuildPrice;
					_lastPlan.PreviewSeq = ++_previewSeq;
					SendCurrentPlan(net);
					_lastSentStage = 1;
					_awaitingSentAt = Time.unscaledTime;
					MpLog.Info($"PREVIEW: pinned awaiting confirmation (id={_lastPlan.PreviewId})");
				}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.MarkAwaiting failed: {ex.Message}");
		}
	}

	public void ClearMine()
	{
		if (_lastPlan != null && _lastSentStage == 1)
		{
			try
			{
				SendStageMessage(StageClosed);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuildPreviewSync.ClearMine: SendStageMessage failed: {ex.Message}");
			}
			_lastPlan = null;
			_lastSentStage = -1;
		}
	}

	// Инструмент закрыт (Esc, смена инструмента): BuilderTool.OnUpdate и NoteTrackPlanGone больше не вызываются,
	// поэтому отмену по «пустому призраку» здесь не поймать — призрак у гостей оставался навсегда. Отменяем явно.
	public void CancelOnToolClosed()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			// обычная постройка: план ещё «ставится» (стадия 0). Стадию 1 (ожидание подтверждения) не трогаем —
			// её закроет подтверждение/отказ сервера через ClearMine
			if (_lastPlan != null && _lastSentStage == 0)
			{
				SendStageMessage(StageCancelled);
				_lastPlan = null;
				_lastSentStage = -1;
			}
			// пути: превью по сегментам, которое уже уходило сетью
			if (_lastTrackSent)
			{
				_lastTrackSent = false;
				SendPreview(net, new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostValid = false,
					ActorPlayerId = MultiplayerState.MyPlayerId,
					PlayerName = MpSettings.DisplayName,
					PreviewId = _lastTrackId,
					PreviewSeq = ++_previewSeq,
					PreviewStage = StageCancelled
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.CancelOnToolClosed failed: {ex.Message}");
		}
	}

	private void SendStageMessage(byte stage)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && _lastPlan != null)
		{
			var message = new NetMessage
			{
				Type = MsgType.BuildGhostSync,
				GhostValid = false,
				ActorPlayerId = MultiplayerState.MyPlayerId,
				PlayerName = MpSettings.DisplayName,
				PreviewId = _lastPlan.PreviewId,
				PreviewSeq = ++_previewSeq,
				PreviewStage = stage
			};
			if (net.IsHost)
			{
				net.Broadcast(MpJson.Serialize(message));
			}
			else
			{
				net.SendToHost(MpJson.Serialize(message));
			}
		}
	}

	private static string TryGetDisplayName(Building building)
	{
		try
		{
			var displayNameProp = _displayNameProp ??= typeof(Building).GetProperty("DisplayName");
			if (displayNameProp != null)
			{
				object nameValue = displayNameProp.GetValue(building, null);
				if (nameValue != null)
				{
					return nameValue.ToString();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.TryGetDisplayName failed: {ex.Message}");
		}
		return null;
	}

	public void OnBuildingPlaced()
	{
		try
		{
			if (_lastSentStage is not 0 and not 1)
			{
				return;
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && _lastPlan != null)
			{
				string json = MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostValid = false,
					ActorPlayerId = MultiplayerState.MyPlayerId,
					PlayerName = MpSettings.DisplayName,
					PreviewId = _lastPlan.PreviewId,
					PreviewSeq = ++_previewSeq,
					PreviewStage = StageClosed
				});
				if (net.IsHost)
				{
					net.Broadcast(json);
				}
				else
				{
					net.SendToHost(json);
				}
			}
			_lastPlan = null;
			_lastSentStage = -1;
			MpLog.Dbg("PREVIEW: building placed — preview cleared immediately");
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnBuildingPlaced failed: {ex.Message}");
		}
	}

	public void OnTrackCommitStart(object tool)
	{
		try
		{
			var segments = TryCaptureTrackSegments(tool);
			if (segments == null || segments.Length == 0)
			{
				LogDiag("commit: план пуст в Prefix (неожиданно)");
				return;
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				_lastTrackId = _lastTrackId == 0 ? 1 : _lastTrackId;
				// awaiting-кадр коммита раньше шёл с центром (0,0) — подпись превью
				// у зрителей улетала в мировой ноль; центр/габариты — по bbox плана,
				// как в обычных кадрах CaptureTrackPlan
				TrackPlanBounds(segments, out float centerX, out float centerZ, out float sizeX, out float sizeZ);
				string json = MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostCenterX = centerX,
					GhostCenterY = segments[0].Y + 0.4f,
					GhostCenterZ = centerZ,
					GhostSizeX = sizeX,
					GhostSizeZ = sizeZ,
					GhostValid = true,
					ActorPlayerId = MultiplayerState.MyPlayerId,
					PlayerName = MpSettings.DisplayName,
					PreviewId = _lastTrackId,
					PreviewSeq = ++_previewSeq,
					PreviewStage = StageAwaiting,
					FootprintW = segments.Length,
					FootprintD = 1,
					AssetName = TrackKindNameOf(tool),
					TrackKind = TrackKindOf(tool),
					Bridges = CaptureBridgePlan(tool),
					TrackSegments = segments,
					BuildPrice = TryGetToolPrice(tool)
				});
				if (net.IsHost)
				{
					net.Broadcast(json);
				}
				else
				{
					net.SendToHost(json);
				}
				_trackCommittedAt = Time.unscaledTime;
				LogDiag($"commit: закреп {segments.Length} сегм. ({TrackKindNameOf(tool)})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnTrackCommitStart failed: {ex.Message}");
		}
	}

	public void OnTrackCommitted()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && _lastTrackId != 0)
			{
				string json = MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostValid = false,
					ActorPlayerId = MultiplayerState.MyPlayerId,
					PlayerName = MpSettings.DisplayName,
					PreviewId = _lastTrackId,
					PreviewSeq = ++_previewSeq,
					PreviewStage = StageClosed
				});
				if (net.IsHost)
				{
					net.Broadcast(json);
				}
				else
				{
					net.SendToHost(json);
				}
				// закреп закрыт сетью — сбрасываем ПОСЛЕ отправки: при сбое отправки флаг
				// останется и NoteTrackPlanGone позже закроет превью как страховка.
				// Без сброса тот же NoteTrackPlanGone (грейс 1,5 с + дебаунс 0,4 с) шлёт
				// лишний StageCancelled по уже закрытому превью ~2 с после коммита
				_lastTrackSent = false;
				LogDiag("commit: завершено, закреп снят");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnTrackCommitted failed: {ex.Message}");
		}
	}

	private static void LogDiag(string message)
	{
		if (!string.Equals(_lastDiag, message, StringComparison.Ordinal))
		{
			_lastDiag = message;
			MpLog.Info($"PREVIEW-DIAG: {message}");
		}
	}

	// Свой инструмент постройки путей: не чаще раза в 0.15 с отправить остальным текущий план
	// сегментов; план пропал — отправить отмену превью.
	public void CaptureTrackPlan(object tool)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || Time.unscaledTime - _lastTrackSend < SendIntervalSeconds)
		{
			return;
		}
		if (!net.HasAudience())
		{
			_lastTrackSend = Time.unscaledTime;
			return;
		}
		_lastTrackSend = Time.unscaledTime;
		var trackSegments = TryCaptureTrackSegments(tool);
		if (trackSegments == null || trackSegments.Length == 0)
		{
			NoteTrackPlanGone(net);
			return;
		}
		_trackNullSince = -1f;
		bool planCountChanged = trackSegments.Length != _lastPlanCount;
		if (planCountChanged)
		{
			_lastPlanCount = trackSegments.Length;
			LogDiag($"план: {trackSegments.Length} сегм. ({TrackKindNameOf(tool)})");
		}
		TrackPlanBounds(trackSegments, out float centerX, out float centerZ, out float sizeX, out float sizeZ);
		string assetName = TrackKindNameOf(tool);
		_lastTrackId = _lastTrackId == 0 ? 1 : _lastTrackId;
		var planMessage = new NetMessage
		{
			Type = MsgType.BuildGhostSync,
			GhostCenterX = centerX,
			GhostCenterY = trackSegments[0].Y + 0.4f,
			GhostCenterZ = centerZ,
			GhostSizeX = sizeX,
			GhostSizeZ = sizeZ,
			GhostValid = true,
			ActorPlayerId = MultiplayerState.MyPlayerId,
			PlayerName = MpSettings.DisplayName,
			PreviewId = _lastTrackId,
			PreviewSeq = ++_previewSeq,
			PreviewStage = StagePlacing,
			FootprintW = trackSegments.Length,
			FootprintD = 1,
			AssetName = assetName,
			TrackKind = TrackKindOf(tool),
			Bridges = CaptureBridgePlan(tool),
			TrackSegments = trackSegments,
			BuildPrice = TryGetToolPrice(tool)
		};
		_lastTrackSent = true;
		// «TX»-строка меняется только числом сегментов (id = _lastTrackId постоянен): интерполяция
		// строится лишь при смене плана — в остальных кадрах LogDiag всё равно отбросил бы повтор
		if (planCountChanged)
		{
			LogDiag($"TX: {trackSegments.Length} сегм. id={planMessage.PreviewId}");
		}
		SendPreview(net, planMessage);
	}

	// bbox плана путей: центр/габариты для GhostCenter/GhostSize — по ним позиционируется
	// подпись превью у зрителей. Выделено из CaptureTrackPlan: тот же расчёт нужен
	// и awaiting-кадру коммита в OnTrackCommitStart
	private static void TrackPlanBounds(TrackSegmentDto[] segments, out float centerX, out float centerZ, out float sizeX, out float sizeZ)
	{
		int minX = int.MaxValue;
		int maxX = int.MinValue;
		int minZ = int.MaxValue;
		int maxZ = int.MinValue;
		foreach (var segment in segments)
		{
			if (segment.X < minX)
			{
				minX = segment.X;
			}
			if (segment.X > maxX)
			{
				maxX = segment.X;
			}
			if (segment.Z < minZ)
			{
				minZ = segment.Z;
			}
			if (segment.Z > maxZ)
			{
				maxZ = segment.Z;
			}
		}
		centerX = (minX + maxX) / 2f + 0.5f;
		centerZ = (minZ + maxZ) / 2f + 0.5f;
		sizeX = Mathf.Max(maxX - minX + 1, 1f);
		sizeZ = Mathf.Max(maxZ - minZ + 1, 1f);
	}

	// План пуст. Сразу после постройки (1.5 с) молчим; иначе, если пусто дольше 0.4 с, — отмена превью.
	private void NoteTrackPlanGone(NetSession net)
	{
		if (Time.unscaledTime - _trackCommittedAt < 1.5f)
		{
			return;
		}
		// ДЕБАУНС ЖИВОЙ: метка первого пустого кадра — ДО проверки «пусто дольше 0,4 с»
		// (раньше проверка шла первой и unscaledTime-(-1) > 0,4 отменяло немедленно)
		if (_trackNullSince < 0f)
		{
			_trackNullSince = Time.unscaledTime;
			return;
		}
		if (_lastTrackSent && Time.unscaledTime - _trackNullSince > 0.4f)
		{
			_lastTrackSent = false;
			SendPreview(net, new NetMessage
			{
				Type = MsgType.BuildGhostSync,
				GhostValid = false,
				ActorPlayerId = MultiplayerState.MyPlayerId,
				PlayerName = MpSettings.DisplayName,
				PreviewId = _lastTrackId,
				PreviewSeq = ++_previewSeq,
				PreviewStage = StageCancelled
			});
		}
	}

	// Хост рассылает превью всем сам; клиент отдаёт хосту, тот ретранслирует.
	private static void SendPreview(NetSession net, NetMessage preview)
	{
		string json = MpJson.Serialize(preview);
		if (net.IsHost)
		{
			net.Broadcast(json);
		}
		else
		{
			net.SendToHost(json);
		}
	}

	private static TrackKind TrackKindOf(object tool)
	{
		try
		{
			var type = tool?.GetType();
			while (type != null)
			{
				string name = type.Name;
				if (name.Contains("Road"))
				{
					return TrackKind.Road;
				}
				if (name.Contains("Rail"))
				{
					return TrackKind.Rail;
				}
				if (name.Contains("Conveyor"))
				{
					return TrackKind.Conveyor;
				}
				if (name.Contains("Pipe"))
				{
					return TrackKind.Pipe;
				}
				type = type.BaseType;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.TrackKindOf failed: {ex.Message}");
		}
		return TrackKind.Road;
	}

	private static BridgeSegmentDto[] CaptureBridgePlan(object tool)
	{
		try
		{
			if (tool == null)
			{
				return null;
			}
			var type = tool.GetType();
			PropertyInfo bridgesProp = null;
			while (type != null && bridgesProp == null)
			{
				bridgesProp = type.GetProperty("BridgesToBuild", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				type = type.BaseType;
			}
			if (bridgesProp == null)
			{
				return null;
			}
			if (bridgesProp.GetValue(tool, null) is not IEnumerable bridges)
			{
				return null;
			}
			List<BridgeSegmentDto> captured = null;
			foreach (object bridgeItem in bridges)
			{
				var building = bridgeItem as Building;
				if (building == null)
				{
					continue;
				}
				var bridge = new BridgeSegmentDto
				{
					AssetId = building.AssetId,
					X = building.Position.X,
					Y = building.Position.Y,
					Z = building.Position.Z,
					Rotation = (int)building.Rotation,
					IsTunnel = false
				};
				try
				{
					bridge.BridgeType = (int)bridgeItem.GetType().GetProperty("Type")?.GetValue(bridgeItem, null);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"BuildPreviewSync.CaptureBridgePlan: bridgeItem.GetType failed (#2): {ex.Message}");
				}
				try
				{
					bridge.Height = (int)(bridgeItem.GetType().GetProperty("Height")?.GetValue(bridgeItem, null) ?? 0);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"BuildPreviewSync.CaptureBridgePlan: bridgeItem.GetType failed: {ex.Message}");
				}
				try
				{
					var roadBridge = bridgeItem as RoadBridge;
					if (roadBridge != null)
					{
						bridge.TrackType = (int)roadBridge.RoadType;
					}
					else
					{
						var railBridge = bridgeItem as RailBridge;
						if (railBridge != null)
						{
							bridge.TrackType = (int)railBridge.RailType;
						}
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"BuildPreviewSync.CaptureBridgePlan failed: {ex.Message}");
				}
				captured ??= new List<BridgeSegmentDto>();
				captured.Add(bridge);
				if (captured.Count > 100)
				{
					break;
				}
			}
			return captured?.ToArray();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildPreviewSync.CaptureBridgePlan", swallowed);
			return null;
		}
	}

	private static string TrackKindNameOf(object tool)
	{
		try
		{
			var type = tool.GetType();
			while (type != null)
			{
				string name = type.Name;
				if (name.Contains("Road"))
				{
					return MpStrings.Get("mp_preview_road");
				}
				if (name.Contains("Rail"))
				{
					return MpStrings.Get("mp_preview_rail");
				}
				if (name.Contains("Conveyor"))
				{
					return MpStrings.Get("mp_preview_conveyor");
				}
				if (name.Contains("Pipe"))
				{
					return MpStrings.Get("mp_preview_pipe");
				}
				type = type.BaseType;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.TrackKindNameOf failed: {ex.Message}");
		}
		return MpStrings.Get("mp_preview_track");
	}

	private static TrackSegmentDto[] TryCaptureTrackSegments(object tool)
	{
		try
		{
			if (tool == null)
			{
				return null;
			}
			var type = tool.GetType();
			PropertyInfo tracksProp = null;
			while (type != null && tracksProp == null)
			{
				tracksProp = type.GetProperty("TracksToBuild", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				type = type.BaseType;
			}
			if (tracksProp == null)
			{
				return null;
			}
			if (tracksProp.GetValue(tool, null) is not IEnumerable tracks)
			{
				return null;
			}
			List<TrackSegmentDto> segments = null;
			foreach (object trackItem in tracks)
			{
				var building = trackItem as Building;
				if (building != null)
				{
					segments ??= new List<TrackSegmentDto>();
					var segmentList = segments;
					var segment = new TrackSegmentDto
					{
						AssetId = building.AssetId,
						X = building.Position.X,
						Y = building.Position.Y,
						Z = building.Position.Z,
						Rotation = (int)building.Rotation,
						TrackType = TrackTypeOf(building)
					};
					var road = building as Road;
					segment.WithEmbankment = road != null && road.WithEmbankment;
					segmentList.Add(segment);
					// 400 — тот же потолок, которым релей хоста клампит чужие планы
					// (ModEntry.Handlers.Build.cs): собственный Broadcast хоста кламп не проходит
					if (segments.Count >= 400)
					{
						break;
					}
				}
			}
			return segments?.ToArray();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildPreviewSync.TryCaptureTrackSegments", swallowed);
			return null;
		}
	}

	private static int TrackTypeOf(Building b)
	{
		try
		{
			var road = b as Road;
			if (road != null)
			{
				return (int)road.Type;
			}
			var rail = b as Rail;
			if (rail != null)
			{
				return (int)rail.Type;
			}
			// Conveyor/Pipe: 0 = Unknown ломает выбор ассета на зрителях (KeyNotFoundException
			// в _info менеджера, откат превью на плитки) — как у Road/Rail, снимаем реальный тип
			var conveyor = b as Conveyor;
			if (conveyor != null)
			{
				return (int)conveyor.Type;
			}
			var pipe = b as Pipe;
			if (pipe != null)
			{
				return (int)pipe.Type;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.TrackTypeOf failed: {ex.Message}");
		}
		return 0;
	}

	private static double TryGetToolPrice(object tool)
	{
		try
		{
			var getPriceMethod = _getPriceMethod ??= typeof(BuilderTool).GetMethod("GetPrice", BindingFlags.Instance | BindingFlags.NonPublic);
			if (getPriceMethod != null)
			{
				var builder = tool as BuilderTool;
				if (builder != null)
				{
					return Convert.ToDouble(getPriceMethod.Invoke(builder, null));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildPreviewSync.TryGetToolPrice failed: {ex.Message}");
		}
		return 0.0;
	}
}

using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Предпросмотр чужой стройки: план путей, мостов и линия оси дороги.
public partial class BuildPreviewSync
{
	private sealed partial class RemotePreview
	{
		// План путей (с моделью здания, если пути строятся вместе с ним, например коннектор).
		private void ShowTrackPlan(NetMessage msg, bool isAwaiting)
		{
			if (msg.AssetId != 0)
			{
				var color = isAwaiting ? new Color(1f, 0.8f, 0.25f, 0.5f) : Translucent(ColorOf(_playerName), 0.45f);
				try
				{
					TryAttachAssetModel(msg.AssetId, color, msg.Extra, msg.Rotation);
					ApplyExtraToPreview(msg);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"Connector preview model: {ex.Message}");
					DestroyBuildingVisuals();
				}
				AlignConnectorRoot(msg);
			}
			else
			{
				DestroyBuildingVisuals();
			}
			if (SameTrackPlan(msg, isAwaiting))
			{
				// контент плана не изменился: полное пересоздание до 400 сегментов
				// (Instantiate+CopyVisualHierarchy) на каждое сообщение 0.15с было
				// главным аллокатором превью — пропускаем
				return;
			}
			UpdateRoadVisuals(msg, isAwaiting);
			StoreTrackPlan(msg, isAwaiting);
		}

		// Коннекторный кадр переиспользует _root из зданиевой ветки (только ShowBuildingGhost
		// создаёт его): позицию/поворот ставит тоже она — без этого модель коннектора
		// рендерилась на месте прежнего призрака. GhostCenter коннекторных кадров —
		// позиция призрака здания отправителя (Capture.cs:117). Заодно гасим зданиевые
		// подпись/периметр/коробку: EnsureRoadRoot перезаписывает _label своим, и старая
		// подпись с последним текстом здания оставалась видна, пока жив _root
		private void AlignConnectorRoot(NetMessage msg)
		{
			if (_root == null)
			{
				return;
			}
			_root.transform.position = new Vector3(msg.GhostCenterX, msg.GhostCenterY + PreviewLiftY, msg.GhostCenterZ);
			_root.transform.rotation = Quaternion.Euler(0f, msg.Rotation * 90f, 0f);
			if (_box != null)
			{
				_box.SetActive(false);
			}
			if (_perimeter != null)
			{
				UnityEngine.Object.Destroy(_perimeter.gameObject);
				_perimeter = null;
			}
			// гасим только зданиевую подпись (дочь _root): дорожная живёт под _roadRoot
			// и ещё нужна этой ветке (UpdateRoadVisuals пишет в неё текст)
			if (_label != null && _label.transform.parent == _root.transform)
			{
				UnityEngine.Object.Destroy(_label.gameObject);
				_label = null;
			}
		}

		private void UpdateRoadVisuals(NetMessage msg, bool awaiting)
		{
			// настоящие куски из пула игры не уничтожаем — переиспользуем в SyncLiveTracks
			DestroyRoadVisuals(keepLiveTracks: true);
			EnsureRoadRoot();
			if (_roadRoot == null)
			{
				return;
			}
			var color = awaiting ? new Color(1f, 0.8f, 0.25f, 0.5f) : Translucent(ColorOf(_playerName), 0.45f);
			// null не проверяем: единственный путь сюда — UpdateFrom → ShowTrackPlan,
			// который пускает дорожную ветку только при непустых TrackSegments
			var trackSegments = msg.TrackSegments;
			// как свой призрак в игре: настоящие модели, окраска цветом игрока (жёлтый — ждёт подтверждения)
			var liveTint = awaiting ? new Color(1f, 0.8f, 0.25f, 1f) : ColorOf(_playerName);
			bool live = SyncLiveTracks(trackSegments, msg.TrackKind, liveTint);
			foreach (var seg in live ? Array.Empty<TrackSegmentDto>() : trackSegments)
			{
				try
				{
					var trackVisual = CreateTrackVisual(seg, msg.TrackKind, color);
					if (trackVisual != null)
					{
						trackVisual.transform.SetParent(_roadRoot.transform, false);
						_roadPieces.Add(trackVisual);
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"RoadPreview seg: {ex.Message}");
				}
			}
			if (msg.Bridges != null)
			{
				var bridges = msg.Bridges;
				foreach (var bridge in bridges)
				{
					try
					{
						var bridgeVisual = CreateBridgeVisual(bridge, msg.TrackKind, color);
						if (bridgeVisual != null)
						{
							bridgeVisual.transform.SetParent(_roadRoot.transform, false);
							_roadPieces.Add(bridgeVisual);
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"RemotePreview.UpdateRoadVisuals failed: {ex.Message}");
					}
				}
			}
			if (!live)
			{
				// откат: модели не взялись — плоские плитки и линия оси, как раньше
				UpdateRoadLine(msg, color);
			}
			// ПОДПИСЬ ДОРОЖНОГО ПРЕВЬЮ: текст
			// заполнялся только в зданиевой ветке — дорожные превью были безымянны,
			// а TextMesh стоял у мирового нуля. GhostCenter — bbox-центр плана
			if (_label != null)
			{
				SetLabelText(BuildLabelText(msg, awaiting));
				_label.transform.localPosition = new Vector3(msg.GhostCenterX, Mathf.Max(1.2f, msg.GhostCenterY + 1.2f), msg.GhostCenterZ);
			}
		}

		private void UpdateRoadLine(NetMessage msg, Color color)
		{
			try
			{
				var pathCells = BuildPathCells(msg.TrackSegments);
				if (pathCells.Count >= 2)
				{
					var lineObject = new GameObject("VTMP_RoadAxis");
					lineObject.transform.SetParent(_roadRoot.transform, false);
					lineObject.layer = 2;
					_roadLine = lineObject.AddComponent<LineRenderer>();
					_roadLine.useWorldSpace = true;
					_roadLine.loop = false;
					_roadLine.positionCount = pathCells.Count;
					for (int i = 0; i < pathCells.Count; i++)
					{
						_roadLine.SetPosition(i, pathCells[i] + new Vector3(0f, 0.12f, 0f));
					}
					_roadLine.widthMultiplier = 0.16f;
					// тот же инвариант, что у периметра: sharedMaterial — материал уже
					// собственный инстанс превью, .material плодил бы рендерер-клоны
					_roadLine.sharedMaterial = LineMaterial(color);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"RoadAxis: {ex.Message}");
			}
		}

		private Material LineMaterial(Color color)
		{
			var opaqueColor = color;
			opaqueColor.a = 1f;
			if (_lineMaterial == null)
			{
				var shader = Shader.Find("Legacy Shaders/Diffuse") ?? Shader.Find("Standard");
				_lineMaterial = new Material(shader);
			}
			_lineMaterial.color = opaqueColor;
			return _lineMaterial;
		}

		private GameObject CreateTrackVisual(TrackSegmentDto seg, TrackKind kind, Color tint)
		{
			GameObject tile = null;
			try
			{
				var xyz = new Xyz(seg.X, seg.Y, seg.Z);
				// Габарит читаем прямо с кешированного ассета менеджера: GetAsset возвращает
				// общий прототип (Size уже повёрнут под ключ запроса), а раньше ради одного
				// Size инстанцировали полный Building и уничтожали его в finally — до 400
				// Instantiate/Destroy на смену плана в фолбэк-режиме. Ассет не наш — не Destroy'им
				Building asset = null;
				switch (kind)
				{
					case TrackKind.Road:
						asset = LazyManager<RoadManager>.Current.GetAsset(seg.AssetId,
							(BuildingRotation)seg.Rotation, (RoadType)seg.TrackType, seg.WithEmbankment);
						break;
					case TrackKind.Rail:
						asset = LazyManager<RailManager>.Current.GetAsset(seg.AssetId,
							(BuildingRotation)seg.Rotation, (RailType)seg.TrackType, seg.WithEmbankment);
						break;
					case TrackKind.Conveyor:
						asset = LazyManager<ConveyorManager>.Current.GetAsset(seg.AssetId,
							(BuildingRotation)seg.Rotation, (ConveyorType)seg.TrackType, seg.WithEmbankment);
						break;
					case TrackKind.Pipe:
						asset = LazyManager<PipeManager>.Current.GetAsset(seg.AssetId,
							(BuildingRotation)seg.Rotation, (PipeType)seg.TrackType, seg.WithEmbankment);
						break;
				}
				if (asset == null)
				{
					return null;
				}
				// Плоская лента по клеткам куска вместо копии модели: копия с чужим шейдером игры рисовалась
				// пурпурными глыбами не по месту («предпросмотр кривой»). Лента — простой полупрозрачный
				// материал Sprites/Default (есть всегда), размер — габарит куска, позиция — клетка куска.
				var size = asset.Size;
				int width = Mathf.Max(1, size.X);
				int depth = Mathf.Max(1, size.Z);
				tile = GameObject.CreatePrimitive(PrimitiveType.Cube);
				tile.name = "VTMP_RoadPreviewSeg";
				tile.layer = 2;
				var collider = tile.GetComponent<Collider>();
				if (collider != null)
				{
					UnityEngine.Object.Destroy(collider);
				}
				tile.transform.localScale = new Vector3(width * 0.92f, 0.1f, depth * 0.92f);
				tile.transform.position = new Vector3(seg.X + width * 0.5f, seg.Y + 0.12f, seg.Z + depth * 0.5f);
				var tileRenderer = tile.GetComponent<MeshRenderer>();
				tileRenderer.sharedMaterial = FlatTileMaterial(tint);
				tileRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
				tileRenderer.receiveShadows = false;
				return tile;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("RemotePreview.CreateTrackVisual", swallowed);
				// плитка ещё не запарентена вызывающим (UpdateRoadVisuals парентит
				// только non-null результат) — полусозданная не должна осиротеть в сцене
				if (tile != null)
				{
					UnityEngine.Object.Destroy(tile);
				}
				return null;
			}
		}

		private Material FlatTileMaterial(Color tint)
		{
			if (_flatTileMaterial == null)
			{
				var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Legacy Shaders/Transparent/Diffuse");
				_flatTileMaterial = new Material(shader);
				_flatTileMaterial.renderQueue = 3400;
			}
			_flatTileMaterial.color = tint;
			return _flatTileMaterial;
		}

		private GameObject CreateBridgeVisual(BridgeSegmentDto bridge, TrackKind kind, Color tint)
		{
			GameObject segmentObject = null;
			try
			{
				Building building = null;
				switch (kind)
				{
					case TrackKind.Road:
						building = Manager<AssetLibrary>.Current.Get<RoadBridge>(bridge.AssetId);
						break;
					case TrackKind.Rail:
						building = Manager<AssetLibrary>.Current.Get<RailBridge>(bridge.AssetId);
						break;
				}
				if (building == null)
				{
					return null;
				}
				segmentObject = new GameObject("VTMP_BridgePreviewSeg");
				CopyVisualHierarchy(building.transform, segmentObject.transform);
				segmentObject.transform.position = new Vector3(bridge.X, bridge.Y, bridge.Z);
				segmentObject.transform.rotation = Quaternion.Euler(0f, bridge.Rotation * 90f, 0f);
				ApplyTintedMaterials(segmentObject.transform, tint);
				return segmentObject;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("RemotePreview.CreateBridgeVisual", swallowed);
				// сегмент ещё не запарентен вызывающим (UpdateRoadVisuals парентит
				// только non-null результат) — полусозданный не должен осиротеть в сцене
				if (segmentObject != null)
				{
					UnityEngine.Object.Destroy(segmentObject);
				}
				return null;
			}
		}

		private static List<Vector3> BuildPathCells(TrackSegmentDto[] segments)
		{
			var pathCells = new List<Vector3>();
			if (segments == null || segments.Length == 0)
			{
				return pathCells;
			}
			for (int i = 0; i < segments.Length; i++)
			{
				if (pathCells.Count >= 400)
				{
					break;
				}
				var segment = segments[i];
				AddCell(pathCells, segment.X, segment.Y, segment.Z);
				if (i + 1 >= segments.Length)
				{
					break;
				}
				var nextSegment = segments[i + 1];
				int deltaX = nextSegment.X - segment.X;
				int deltaZ = nextSegment.Z - segment.Z;
				int stepCount = Mathf.Max(Mathf.Abs(deltaX), Mathf.Abs(deltaZ));
				if (stepCount is <= 1 or > 400)
				{
					continue;
				}
				for (int j = 1; j < stepCount; j++)
				{
					if (pathCells.Count >= 400)
					{
						break;
					}
					float stepFraction = j / (float)stepCount;
					AddCell(pathCells, Mathf.RoundToInt(segment.X + deltaX * stepFraction),
						Mathf.RoundToInt(Mathf.Lerp(segment.Y, nextSegment.Y, stepFraction)),
						Mathf.RoundToInt(segment.Z + deltaZ * stepFraction));
				}
			}
			return pathCells;
		}

		private static void AddCell(List<Vector3> cells, float x, float y, float z)
		{
			var cell = new Vector3(x, y, z);
			if (cells.Count <= 0 || !(cells[cells.Count - 1] == cell))
			{
				cells.Add(cell);
			}
		}

		private void EnsureRoadRoot()
		{
			if (_roadRoot != null)
			{
				return;
			}
			try
			{
				_roadRoot = new GameObject($"VTMP_RemoteRoadPreview_{_playerName}")
				{
					layer = 2
				};
				_roadRoot.transform.position = new Vector3(0f, PreviewLiftY, 0f);
				var labelObject = new GameObject("VTMP_RoadPreviewLabel");
				labelObject.transform.SetParent(_roadRoot.transform, false);
				labelObject.transform.localScale = new Vector3(0.05f, 0.05f, 0.05f);
				_label = labelObject.AddComponent<TextMesh>();
				_label.fontSize = 48;
				_label.characterSize = 0.5f;
				_label.anchor = TextAnchor.LowerCenter;
				_label.alignment = TextAlignment.Center;
				_label.color = Color.white;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("RemotePreview.EnsureRoadRoot", swallowed);
				// тот же паттерн, что в Create(): полусозданный корень не должен
				// осиротеть в сцене (label — его ребёнок, умрёт вместе с ним)
				if (_roadRoot != null)
				{
					UnityEngine.Object.Destroy(_roadRoot);
					_roadRoot = null;
				}
				_label = null;
			}
		}

		private void DestroyRoadVisuals(bool keepLiveTracks = false)
		{
			if (!keepLiveTracks)
			{
				ReleaseLiveTracks();
				// кэш тонированных материалов сбрасываем только при полном сносе: при
				// keepLiveTracks прикреплённая модель коннектора (тонированная в этом же
				// сообщении, ДО UpdateRoadVisuals) всё ещё использует эти материалы —
				// Destroy оставлял её магентой/пустой до следующего сообщения
				ResetTintCache(default);
			}
			_planSegCount = -1;
			if (_roadRoot != null)
			{
				UnityEngine.Object.Destroy(_roadRoot);
				_roadRoot = null;
				_roadPieces.Clear();
			}
		}

		private bool SameTrackPlan(NetMessage msg, bool awaiting)
		{
			if (_planSegCount < 0
				|| _planAwaiting != awaiting
				|| _planAssetId != msg.AssetId
				|| _planKind != msg.TrackKind
				|| _planSegments == null
				|| msg.TrackSegments == null
				|| _planSegments.Length != msg.TrackSegments.Length)
			{
				return false;
			}
			for (int i = 0; i < _planSegments.Length; i++)
			{
				var current = _planSegments[i];
				var incoming = msg.TrackSegments[i];
				// TrackType/WithEmbankment входят в ключ выбора ассета GetAsset(...)
				// — без них смена покрытия/насыпи при той же геометрии не перерисовывала
				// визуал
				if (current == null
					|| incoming == null
					|| current.AssetId != incoming.AssetId
					|| current.X != incoming.X
					|| current.Y != incoming.Y
					|| current.Z != incoming.Z
					|| current.Rotation != incoming.Rotation
					|| current.TrackType != incoming.TrackType
					|| current.WithEmbankment != incoming.WithEmbankment)
				{
					return false;
				}
			}
			int bridgeCount = msg.Bridges?.Length ?? 0;
			int planBridgeCount = _planBridges?.Length ?? 0;
			if (bridgeCount != planBridgeCount)
			{
				return false;
			}
			for (int i = 0; i < bridgeCount; i++)
			{
				var previousBridge = _planBridges[i];
				var incomingBridge = msg.Bridges[i];
				// мосты: ключ — AssetId/X/Y/Z/Rotation + Height/IsTunnel (смена высоты или
				// туннеля пересоздаёт визуал — это строже необходимого: CreateBridgeVisual
				// их не читает, но мостов в плане мало и цена пересоздания ничтожна).
				// BridgeType/TrackType в ключ НЕ входят — копируется дефолтный визуал ассета,
				// эти поля на рендер не влияют. Сегменты — см. выше, те используют
				if (previousBridge == null
					|| incomingBridge == null
					|| previousBridge.AssetId != incomingBridge.AssetId
					|| previousBridge.X != incomingBridge.X
					|| previousBridge.Y != incomingBridge.Y
					|| previousBridge.Z != incomingBridge.Z
					|| previousBridge.Rotation != incomingBridge.Rotation
					|| previousBridge.Height != incomingBridge.Height
					|| previousBridge.IsTunnel != incomingBridge.IsTunnel)
				{
					return false;
				}
			}
			return true;
		}

		private void StoreTrackPlan(NetMessage msg, bool awaiting)
		{
			_planAwaiting = awaiting;
			_planAssetId = msg.AssetId;
			_planKind = msg.TrackKind;
			_planSegments = msg.TrackSegments;
			_planBridges = msg.Bridges;
			_planSegCount = msg.TrackSegments?.Length ?? 0;
		}
	}
}

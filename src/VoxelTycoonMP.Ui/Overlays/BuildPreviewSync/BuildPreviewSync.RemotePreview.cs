using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Вложенный класс RemotePreview: визуальное превью стройки одного удалённого игрока (дороги/здания/цена/стадии).
public partial class BuildPreviewSync
{
	private sealed partial class RemotePreview
	{
		private const float PreviewLiftY = 0.06f;

		private GameObject _root;

		private GameObject _roadRoot;

		private readonly List<GameObject> _roadPieces = new();

		private GameObject _modelRoot;

		private GameObject _box;

		private int _modelAttachedFor;

		private int _modelAttachedDims;

		private int _modelAttachedRotation;

		private Material _ghostMaterial;

		private Color _tintApplied;

		private readonly Dictionary<Material, Material> _tintCache = new();

		private readonly Dictionary<Renderer, Material[]> _originalMats = new();

		private LineRenderer _perimeter;

		private LineRenderer _roadLine;

		private Material _lineMaterial;

		private Material _boxMaterial;

		private Material _flatTileMaterial;

		private int _terminatedPreviewId;

		private int _terminatedSeq;

		private TextMesh _label;

		private readonly string _playerName;

		public float LastUpdate;

		public bool Awaiting;

		private int _lastPreviewId;

		private int _lastSeq;

		// диф превью треков: план сравнивается по содержимому (AssetId/X/Y/Z/Rotation
		// каждого сегмента + мосты + флаг awaiting, влияющий на цвет) — неизменный
		// план больше не пересоздаётся
		private int _planSegCount = -1;

		private bool _planAwaiting;

		private int _planAssetId;

		private TrackKind _planKind;

		private TrackSegmentDto[] _planSegments;

		private BridgeSegmentDto[] _planBridges;

		public bool IsNull
		{
			get
			{
				if (_root == null)
				{
					return _roadRoot == null;
				}
				return false;
			}
		}

		public RemotePreview(string playerName)
		{
			_playerName = playerName;
		}

		// Превью чужого игрока обновилось: убрать (невалидно или завершено), показать план путей
		// либо призрак здания.
		public void UpdateFrom(NetMessage msg)
		{
			bool isTerminal = msg.PreviewStage is StageClosed or StageCancelled;
			if (_terminatedPreviewId != 0 && msg.PreviewId == _terminatedPreviewId && msg.GhostValid && !isTerminal)
			{
				// запоздалый start после cancel/commit не воскрешает превью — но только если
				// он старее терминала по seq: отправитель переиспользует PreviewId (треки
				// всегда 1, здания сбрасываются в 1 после очистки), и без сверки seq свежий
				// план с тем же id подавлялся до экспирации превью
				if (msg.PreviewSeq == 0 || _terminatedSeq == 0 || msg.PreviewSeq <= _terminatedSeq)
				{
					return;
				}
				_terminatedPreviewId = 0;
			}
			if (msg.GhostValid && msg.PreviewId != 0 && msg.PreviewId != _terminatedPreviewId)
			{
				_terminatedPreviewId = 0;
			}
			if (!msg.GhostValid || isTerminal)
			{
				if (_lastPreviewId != 0 && msg.PreviewId != 0 && msg.PreviewId != _lastPreviewId)
				{
					MpLog.Dbg($"Preview: stale terminal (id {msg.PreviewId} != current {_lastPreviewId}) ignored for {_playerName}");
					_terminatedPreviewId = 0;
					return;
				}
				// терминальная стадия запоминается: последующий запоздалый start
				// (тот же PreviewId) не воскрешает уже закрытое превью
				_terminatedPreviewId = msg.PreviewId;
				_terminatedSeq = msg.PreviewSeq;
				if (_lastSeq != 0 && msg.PreviewSeq != 0 && msg.PreviewSeq < _lastSeq)
				{
					MpLog.Dbg($"Preview: stale terminal (seq {msg.PreviewSeq} < {_lastSeq}) ignored for {_playerName}");
					return;
				}
			}
			if (msg.PreviewId != 0)
			{
				_lastPreviewId = msg.PreviewId;
			}
			if (msg.PreviewSeq != 0)
			{
				_lastSeq = msg.PreviewSeq;
			}
			LastUpdate = Time.unscaledTime;
			bool isAwaiting = Awaiting = msg.PreviewStage == StageAwaiting;
			if (!msg.GhostValid || msg.GhostSizeX <= 0f && msg.GhostSizeZ <= 0f || isTerminal)
			{
				Destroy();
				return;
			}
			if (msg.TrackSegments != null && msg.TrackSegments.Length != 0)
			{
				ShowTrackPlan(msg, isAwaiting);
				return;
			}
			ShowBuildingGhost(msg, isAwaiting);
		}

		// Призрак здания: модель ассета, а если её нет — коробка по габаритам; подпись и периметр.
		// Цвет: жёлтый — ждёт подтверждения хоста, красный — ставить нельзя, иначе цвет игрока.
		private void ShowBuildingGhost(NetMessage msg, bool isAwaiting)
		{
			DestroyRoadVisuals();
			if (_root == null)
			{
				Create();
			}
			if (_root == null)
			{
				return;
			}
			var modelTint = isAwaiting
				? new Color(1f, 0.8f, 0.25f, 0.5f)
				: (msg.PlacementIllegal ? new Color(1f, 0.25f, 0.2f, 0.5f) : Translucent(ColorOf(_playerName), 0.45f));
			TryAttachAssetModel(msg.AssetId, modelTint, msg.Extra, msg.Rotation);
			ApplyExtraToPreview(msg);
			_root.transform.position = new Vector3(msg.GhostCenterX, msg.GhostCenterY + PreviewLiftY, msg.GhostCenterZ);
			_root.transform.rotation = Quaternion.Euler(0f, msg.Rotation * 90f, 0f);
			_root.transform.localScale = Vector3.one;
			bool hasModel = _modelRoot != null;
			if (_box != null)
			{
				_box.SetActive(!hasModel);
				if (!hasModel)
				{
					LocalGhostFootprint(msg, out float sizeX, out float sizeZ);
					_box.transform.localScale = new Vector3(sizeX, 0.3f, sizeZ);
					var boxRenderer = _box.GetComponent<Renderer>();
					if (boxRenderer != null && boxRenderer.sharedMaterial != null)
					{
						boxRenderer.sharedMaterial.color = modelTint;
					}
				}
			}
			if (_label != null)
			{
				_label.transform.localPosition = new Vector3(0f, Mathf.Max(1.2f, ModelHeight() + 0.6f), 0f);
			}
			UpdatePerimeter(msg, modelTint);
			if (_label != null)
			{
				SetLabelText(BuildLabelText(msg, isAwaiting));
			}
		}

		// Габариты призрака в ЛОКАЛЬНЫХ осях _root: GhostSizeX/Z — мировой AABB уже
		// повёрнутого призрака отправителя (renderer.bounds при захвате), а периметр
		// и коробка-фолбэк рисуются под _root, который поворачивается на Rotation*90.
		// При нечётном повороте неквадратного здания оси меняются местами — без свапа
		// рамка выходит повёрнутой относительно модели. Своп по общей нечётности, а не
		// по литеральным 1/3 (как у кусков путей в TrackSync): здесь поворот осей
		// делает собственный Quaternion.Euler корня, он вертит и на 5·90°, и на −90°
		private static void LocalGhostFootprint(NetMessage msg, out float sizeX, out float sizeZ)
		{
			sizeX = Mathf.Max(msg.GhostSizeX, 0.5f);
			sizeZ = Mathf.Max(msg.GhostSizeZ, 0.5f);
			if ((msg.Rotation & 1) == 1)
			{
				(sizeX, sizeZ) = (sizeZ, sizeX);
			}
		}

		private void UpdatePerimeter(NetMessage msg, Color color)
		{
			try
			{
				LocalGhostFootprint(msg, out float sizeX, out float sizeZ);
				float halfWidth = sizeX * 0.5f;
				float halfLength = sizeZ * 0.5f;
				if (_perimeter == null)
				{
					var perimeterObject = new GameObject("VTMP_Perimeter");
					perimeterObject.transform.SetParent(_root.transform, false);
					perimeterObject.layer = 2;
					_perimeter = perimeterObject.AddComponent<LineRenderer>();
					_perimeter.useWorldSpace = false;
					_perimeter.loop = true;
					_perimeter.positionCount = 4;
					_perimeter.widthMultiplier = 0.14f;
				}
				float lineHeight = PreviewLiftY;
				_perimeter.SetPosition(0, new Vector3(0f - halfWidth, lineHeight, 0f - halfLength));
				_perimeter.SetPosition(1, new Vector3(halfWidth, lineHeight, 0f - halfLength));
				_perimeter.SetPosition(2, new Vector3(halfWidth, lineHeight, halfLength));
				_perimeter.SetPosition(3, new Vector3(0f - halfWidth, lineHeight, halfLength));
				// sharedMaterial, а не .material: LineMaterial возвращает собственный инстанс
				// превью, а присвоение в instance-свойство плодит рендерер-клон материала
				// на каждое сообщение (клон не умирает вместе с рендерером — течка до смены сцены)
				_perimeter.sharedMaterial = LineMaterial(color);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"Perimeter: {ex.Message}");
			}
		}

		private static string BuildLabelText(NetMessage msg, bool awaiting)
		{
			string playerName = string.IsNullOrEmpty(msg.PlayerName) ? MpStrings.Get("mp_preview_player") : msg.PlayerName;
			string trackSummary = (msg.TrackSegments != null && msg.TrackSegments.Length != 0)
				? $"{MpStrings.Get("mp_preview_road")} · {MpStrings.Get("mp_preview_segments", msg.TrackSegments.Length)}"
				: (string.IsNullOrEmpty(msg.AssetName) ? $"#{msg.AssetId}" : msg.AssetName);
			var sb = new StringBuilder();
			sb.Append(playerName).Append(" · ").Append(trackSummary)
				.Append("\n");
			sb.Append(MpStrings.Get("mp_preview_cells", Mathf.Max(1, msg.FootprintW), Mathf.Max(1, msg.FootprintD)));
			if (msg.BuildPrice > 0.0)
			{
				sb.Append(" · ≈").Append(FormatPrice(msg.BuildPrice));
			}
			sb.Append("\n").Append(awaiting ? MpStrings.Get("mp_preview_awaiting") : MpStrings.Get("mp_preview_choosing"));
			if (msg.PlacementIllegal && !awaiting)
			{
				sb.Append("\n").Append(MpStrings.Get("mp_preview_illegal"));
			}
			return sb.ToString();
		}

		// Кадры превью идут каждые 0.15 с, а текст подписи почти всегда не меняется,
		// но каждое присвоение .text заставляет TextMesh пересобрать меш — ставим
		// только при изменении. Сравниваем с фактическим .text живой подписи, а не
		// с кэш-полем: подпись пересоздаётся в нескольких местах (Create,
		// EnsureRoadRoot), кэш было бы легко рассинхронизировать
		private void SetLabelText(string text)
		{
			if (_label.text == text)
			{
				return;
			}
			_label.text = text;
		}

		private static string FormatPrice(double price)
		{
			try
			{
				return UIFormat.Money.SimplifyFormat(price);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("RemotePreview.FormatPrice: Money.SimplifyFormat", swallowed);
				return Mathf.RoundToInt((float)price).ToString();
			}
		}

		private void Create()
		{
			try
			{
				_root = new GameObject($"VTMP_RemotePreview_{_playerName}")
				{
					layer = 2
				};
				_box = GameObject.CreatePrimitive(PrimitiveType.Cube);
				_box.name = "Fallback";
				UnityEngine.Object.Destroy(_box.GetComponent("BoxCollider"));
				_box.layer = 2;
				_box.transform.SetParent(_root.transform, false);
				_box.SetActive(false);
				var boxRenderer = _box.GetComponent<Renderer>();
				if (boxRenderer != null)
				{
					_boxMaterial = MakeGhostMaterial(new Color(0.4f, 0.8f, 1f, 0.35f));
					boxRenderer.sharedMaterial = _boxMaterial;
				}
				var labelObject = new GameObject("VTMP_RemotePreviewLabel");
				labelObject.transform.SetParent(_root.transform, false);
				labelObject.transform.localPosition = new Vector3(0f, 1.2f, 0f);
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
				MpLog.Swallowed("RemotePreview.Create", swallowed);
				// уже созданные объекты не должны осиротеть в сцене: все пути очистки
				// гейтятся на _root != null, простое обнуление ссылок их не убирает
				if (_root != null)
				{
					UnityEngine.Object.Destroy(_root);
					_root = null;
				}
				_box = null;
				_label = null;
			}
		}

		private void DestroyBuildingVisuals()
		{
			_originalMats.Clear();
			ResetTintCache(default);
			if (_root != null)
			{
				UnityEngine.Object.Destroy(_root);
				_root = null;
				_modelRoot = null;
				_box = null;
				_label = null;
				_modelAttachedFor = 0;
				_modelAttachedDims = 0;
				_modelAttachedRotation = 0;
			}
		}

		public void Destroy()
		{
			if (_root != null)
			{
				UnityEngine.Object.Destroy(_root);
				_root = null;
			}
			if (_roadRoot != null)
			{
				UnityEngine.Object.Destroy(_roadRoot);
				_roadRoot = null;
			}
			_roadPieces.Clear();
			ReleaseLiveTracks();
			_modelRoot = null;
			_box = null;
			_label = null;
			_modelAttachedFor = 0;
			_modelAttachedDims = 0;
			_modelAttachedRotation = 0;
			_originalMats.Clear();
			ResetTintCache(default);
			if (_ghostMaterial != null)
			{
				UnityEngine.Object.Destroy(_ghostMaterial);
				_ghostMaterial = null;
			}
			if (_lineMaterial != null)
			{
				UnityEngine.Object.Destroy(_lineMaterial);
				_lineMaterial = null;
			}
			if (_boxMaterial != null)
			{
				UnityEngine.Object.Destroy(_boxMaterial);
				_boxMaterial = null;
			}
			if (_flatTileMaterial != null)
			{
				UnityEngine.Object.Destroy(_flatTileMaterial);
				_flatTileMaterial = null;
			}
		}

		private static Color Translucent(Color color, float alpha)
		{
			return new Color(color.r, color.g, color.b, alpha);
		}

		private static Color ColorOf(string name)
		{
			return MpPalette.ForName(name);
		}
	}
}

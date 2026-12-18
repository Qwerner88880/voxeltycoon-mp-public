using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tools.Builder;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Предпросмотр чужой стройки: полупрозрачная модель здания и её окраска в цвет игрока.
public partial class BuildPreviewSync
{
	private sealed partial class RemotePreview
	{
		// Модель, к которой уже применена видимость из Extra (ApplyExtraToPreview).
		// Видимость определяется ключом модели (assetId + StationWidth/Length +
		// поворот): CityId/StationPlatforms на не-построенном эталоне меняют только
		// данные, не иерархию, — поэтому, пока модель не пересоздана (экземпляр тот
		// же), повторная сборка эталона не нужна
		private GameObject _extraAppliedModel;

		private static Material MakeGhostMaterial(Color color)
		{
			var material = new Material(Shader.Find("Legacy Shaders/Transparent/Diffuse") ?? Shader.Find("Standard"))
			{
				color = color
			};
			SetTransparentMode(material);
			return material;
		}

		private static void SetTransparentMode(Material material)
		{
			material.renderQueue = 3400;
			if (material.HasProperty("_Mode"))
			{
				material.SetFloat("_Mode", 3f);
				material.DisableKeyword("_ALPHATEST_ON");
				material.EnableKeyword("_ALPHABLEND_ON");
			}
			material.SetInt("_SrcBlend", 5);
			material.SetInt("_DstBlend", 10);
			material.SetInt("_ZWrite", 0);
			material.SetInt("_ZTest", 4);
		}

		private float ModelHeight()
		{
			if (_modelRoot == null)
			{
				return 0f;
			}
			float maxHeight = 0f;
			var renderers = _modelRoot.GetComponentsInChildren<Renderer>();
			for (int i = 0; i < renderers.Length; i++)
			{
				if (renderers[i] != null)
				{
					float previousMaxHeight = maxHeight;
					var bounds = renderers[i].bounds;
					maxHeight = Mathf.Max(previousMaxHeight, bounds.size.y);
				}
			}
			return maxHeight;
		}

		private void ApplyExtraToPreview(NetMessage msg)
		{
			try
			{
				if (msg.Extra == null || _modelRoot == null || _modelRoot.transform.childCount == 0)
				{
					return;
				}
				if (_extraAppliedModel == _modelRoot)
				{
					// видимость из Extra уже применена к этой модели и меняется только
					// вместе с ней (смена ключа пересоздаёт модель в TryAttachAssetModel);
					// раньше эталонное здание собиралось и разбиралось на каждое сообщение 0.15 с
					return;
				}
				var recipe = BuildingExtraSync.ResolveRecipe(msg.AssetId, msg.Extra, out var problem);
				if (problem != null || recipe == null || recipe.Building == null)
				{
					return;
				}
				var building = recipe.Instantiate();
				if (building == null)
				{
					return;
				}
				try
				{
					building.SetRotation((BuildingRotation)msg.Rotation);
					BuildingExtraSync.ApplyVisualOnly(building, msg.Extra);
					CopyGhostVisibility(_modelRoot.transform.GetChild(0), building.transform);
					_extraAppliedModel = _modelRoot;
				}
				finally
				{
					UnityEngine.Object.Destroy(building.gameObject);
				}
			}
			catch (Exception ex)
			{
				// клиент: предпросмотр чужой постройки; модель уничтожается в finally, следующий кадр перестроит
				MpLog.Swallowed("BuildPreviewSync.ApplyExtraToPreview", ex);
			}
		}

		private static void CopyGhostVisibility(Transform model, Transform ghost)
		{
			for (int i = 0; i < ghost.childCount; i++)
			{
				var child = ghost.GetChild(i);
				var modelChild = FindChildByName(model, child.name);
				if (modelChild != null)
				{
					modelChild.gameObject.SetActive(child.gameObject.activeSelf);
					var childRenderer = child.GetComponent<MeshRenderer>();
					var targetRenderer = modelChild.GetComponent<MeshRenderer>();
					if (childRenderer != null && targetRenderer != null)
					{
						targetRenderer.enabled = childRenderer.enabled;
					}
					CopyGhostVisibility(modelChild, child);
				}
			}
		}

		private static Transform FindChildByName(Transform parent, string name)
		{
			for (int i = 0; i < parent.childCount; i++)
			{
				var child = parent.GetChild(i);
				if (child.name == name)
				{
					return child;
				}
				var found = FindChildByName(child, name);
				if (found != null)
				{
					return found;
				}
			}
			return null;
		}

		private void TryAttachAssetModel(int assetId, Color color, BuildingExtraDto extra, int rotation)
		{
			// Трековый поток зовёт без ShowBuildingGhost: _root ещё/уже нет — вешать
			// модель некуда. Раньше SetParent падал NRE, а уже созданный GameObject
			// осиротел (утечка на каждое сообщение, модель коннектора не показывалась)
			if (_root == null)
			{
				return;
			}
			// StationWidth/Length приходят из сети без клампов, а свёртка Width*10007+Length
			// коллидирует при выходе значения за [0..10006] (например, Length=10008 у Width=1
			// даёт ключ пары (2,1)) — ложный cache-hit и устаревшая модель. Вне [0..10006]
			// габариты бессмысленны: ResolveRecipe отвергает их (station_size_out_of_range,
			// у игровых ассетов максимум 50), поэтому им отведён ключ -1, свёрткой
			// недостижимый (легитимные ключи: 0 «без габаритов» и ≥ 10007 при Width ≥ 1)
			int stationWidth = extra?.StationWidth ?? 0;
			int stationLength = extra?.StationLength ?? 0;
			bool dimsWithinFoldRange = stationWidth >= 0 && stationWidth <= 10006 && stationLength >= 0 && stationLength <= 10006;
			int stationDimensionsKey = dimsWithinFoldRange ? stationWidth * 10007 + stationLength : -1;
			// Rotation — часть ключа: станционные рецепты запекают поворот в иерархию при
			// создании (SetRotation), и без Rotation в ключе поворот (R) того же ассета
			// давал cache-hit — модель оставалась в старой ориентации
			if (_modelRoot != null && _modelAttachedFor == assetId && _modelAttachedDims == stationDimensionsKey && _modelAttachedRotation == rotation)
			{
				TintModel(color);
			}
			else
			{
				if (assetId == 0)
				{
					return;
				}
				_modelAttachedFor = assetId;
				_modelAttachedDims = stationDimensionsKey;
				_modelAttachedRotation = rotation;
				if (_modelRoot != null)
				{
					UnityEngine.Object.Destroy(_modelRoot);
					_modelRoot = null;
				}
				_originalMats.Clear();
				GameObject previewModel = null;
				try
				{
					var recipe = BuildingExtraSync.ResolveRecipe(assetId, extra, out var problem);
					if (problem != null || recipe == null || recipe.Building == null)
					{
						return;
					}
					previewModel = new GameObject("VTMP_PreviewModel");
					previewModel.transform.SetParent(_root.transform, false);
					if (recipe is RailStationRecipe)
					{
						var building = recipe.Instantiate();
						if (building == null)
						{
							UnityEngine.Object.Destroy(previewModel);
							return;
						}
						try
						{
							building.SetRotation((BuildingRotation)rotation);
							for (int i = 0; i < building.transform.childCount; i++)
							{
								CopyVisualHierarchy(building.transform.GetChild(i), previewModel.transform);
							}
						}
						finally
						{
							UnityEngine.Object.Destroy(building.gameObject);
						}
					}
					else
					{
						CopyVisualHierarchy(recipe.Building.transform, previewModel.transform);
					}
					if (previewModel.GetComponentsInChildren<MeshRenderer>().Length == 0)
					{
						UnityEngine.Object.Destroy(previewModel);
						return;
					}
					_modelRoot = previewModel;
					TintModel(color);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("RemotePreview.TryAttachAssetModel", swallowed);
					// частично созданная модель не должна осиротеть
					if (previewModel != null && _modelRoot != previewModel)
					{
						UnityEngine.Object.Destroy(previewModel);
					}
					_modelRoot = null;
				}
			}
		}

		private static void CopyVisualHierarchy(Transform src, Transform dst)
		{
			var childVisual = new GameObject(src.name)
			{
				layer = 2
			};
			childVisual.transform.SetParent(dst, false);
			childVisual.transform.localPosition = src.localPosition;
			childVisual.transform.localRotation = src.localRotation;
			childVisual.transform.localScale = src.localScale;
			childVisual.SetActive(src.gameObject.activeSelf);
			var sourceFilter = src.GetComponent<MeshFilter>();
			var sourceRenderer = src.GetComponent<MeshRenderer>();
			if (sourceFilter != null && sourceFilter.sharedMesh != null && sourceRenderer != null)
			{
				childVisual.AddComponent<MeshFilter>().sharedMesh = sourceFilter.sharedMesh;
				var targetRenderer = childVisual.AddComponent<MeshRenderer>();
				targetRenderer.sharedMaterials = sourceRenderer.sharedMaterials;
				targetRenderer.shadowCastingMode = 0;
				targetRenderer.receiveShadows = false;
			}
			for (int i = 0; i < src.childCount; i++)
			{
				CopyVisualHierarchy(src.GetChild(i), childVisual.transform);
			}
		}

		private void TintModel(Color color)
		{
			if (_modelRoot == null)
			{
				return;
			}
			var renderers = _modelRoot.GetComponentsInChildren<Renderer>();
			foreach (var renderer in renderers)
			{
				if (renderer != null)
				{
					if (!_originalMats.TryGetValue(renderer, out var originalMaterials))
					{
						originalMaterials = renderer.sharedMaterials;
						_originalMats[renderer] = originalMaterials;
					}
					var tintedMaterials = new Material[Mathf.Max(1, originalMaterials.Length)];
					for (int i = 0; i < tintedMaterials.Length; i++)
					{
						tintedMaterials[i] = (originalMaterials != null && i < originalMaterials.Length)
							? TintedFor(originalMaterials[i], color)
							: GhostFor(color);
					}
					renderer.sharedMaterials = tintedMaterials;
				}
			}
		}

		private Material TintedFor(Material src, Color tint)
		{
			if (src == null)
			{
				return GhostFor(tint);
			}
			if (_tintApplied != tint)
			{
				ResetTintCache(tint);
			}
			if (!_tintCache.TryGetValue(src, out var tinted) || tinted == null)
			{
				tinted = MakeTintedCopy(src, tint);
				_tintCache[src] = tinted;
			}
			return tinted;
		}

		private void ResetTintCache(Color tint)
		{
			foreach (var pair in _tintCache)
			{
				if (pair.Value != null)
				{
					UnityEngine.Object.Destroy(pair.Value);
				}
			}
			_tintCache.Clear();
			_tintApplied = tint;
		}

		private static Material MakeTintedCopy(Material src, Color tint)
		{
			var material = new Material(src);
			SetTransparentMode(material);
			var baseColor = material.HasProperty("_Color") ? material.color : Color.white;
			material.color = new Color(baseColor.r * tint.r, baseColor.g * tint.g, baseColor.b * tint.b, tint.a);
			return material;
		}

		private Material GhostFor(Color color)
		{
			if (_ghostMaterial == null || _ghostMaterial.color != color)
			{
				if (_ghostMaterial != null)
				{
					UnityEngine.Object.Destroy(_ghostMaterial);
				}
				_ghostMaterial = MakeGhostMaterial(color);
			}
			return _ghostMaterial;
		}

		private void ApplyTintedMaterials(Transform root, Color tint)
		{
			var renderers = root.GetComponentsInChildren<Renderer>();
			for (int i = 0; i < renderers.Length; i++)
			{
				if (renderers[i] != null)
				{
					var sharedMaterials = renderers[i].sharedMaterials;
					var tintedMaterials = new Material[Mathf.Max(1, sharedMaterials.Length)];
					for (int j = 0; j < tintedMaterials.Length; j++)
					{
						tintedMaterials[j] = (sharedMaterials != null && j < sharedMaterials.Length)
							? TintedFor(sharedMaterials[j], tint)
							: GhostFor(tint);
					}
					renderers[i].sharedMaterials = tintedMaterials;
				}
			}
		}
	}
}

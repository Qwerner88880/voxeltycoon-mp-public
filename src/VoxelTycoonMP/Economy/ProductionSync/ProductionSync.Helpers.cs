using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Storages;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Утилиты: сравнение/клонирование DTO, reflection по ассетам и буферам, анимация устройств, поиск рецептов.
public partial class ProductionSync
{
	private static readonly FieldInfo DeviceAnimationField = typeof(Device).GetField("_animation",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceSmokeField = typeof(Device).GetField("_smokes", BindingFlags.Instance | BindingFlags.NonPublic);

	private static bool DeviceEquals(DeviceStateDto a, DeviceStateDto b)
	{
		if (a.State != b.State || a.IsEnabled != b.IsEnabled || a.RecipeId != b.RecipeId || Math.Abs(a.ElapsedTime - b.ElapsedTime) > 0.25f)
		{
			return false;
		}
		if (!ArraysEqual(a.InputCounts, b.InputCounts) || !ArraysEqual(a.OutputCounts, b.OutputCounts))
		{
			return false;
		}
		if (ArraysEqual(a.InputAssignments, b.InputAssignments) && ArraysEqual(a.OutputAssignments, b.OutputAssignments))
		{
			return a.FilterItemId == b.FilterItemId;
		}
		return false;
	}

	private static bool ArraysEqual(int[] a, int[] b)
	{
		if (a == null || b == null)
		{
			return a == b;
		}
		if (a.Length != b.Length)
		{
			return false;
		}
		for (int i = 0; i < a.Length; i++)
		{
			if (a[i] != b[i])
			{
				return false;
			}
		}
		return true;
	}

	private static DeviceStateDto CloneDto(DeviceStateDto dto)
	{
		return new DeviceStateDto
		{
			RecipeId = dto.RecipeId,
			State = dto.State,
			ElapsedTime = dto.ElapsedTime,
			IsEnabled = dto.IsEnabled,
			InputCounts = dto.InputCounts != null ? ((int[])dto.InputCounts.Clone()) : null,
			OutputCounts = dto.OutputCounts != null ? ((int[])dto.OutputCounts.Clone()) : null,
			InputAssignments = dto.InputAssignments != null ? ((int[])dto.InputAssignments.Clone()) : null,
			OutputAssignments = dto.OutputAssignments != null ? ((int[])dto.OutputAssignments.Clone()) : null,
			FilterItemId = dto.FilterItemId
		};
	}

	// кэш отражения: резолв PropertyInfo раз на тип, а не каждый вызов (~2.5с тик)
	private static readonly Dictionary<Type, PropertyInfo> AssetIdProps = new();

	private static int AssetIdOf(object asset)
	{
		if (asset == null)
		{
			return 0;
		}
		var type = asset.GetType();
		if (!AssetIdProps.TryGetValue(type, out var property))
		{
			property = type.GetProperty("AssetId");
			if (property == null || property.PropertyType != typeof(int))
			{
				property = null;
			}
			AssetIdProps[type] = property;
		}
		if (property != null)
		{
			return (int)property.GetValue(asset, null);
		}
		return 0;
	}

	private static readonly Dictionary<Type, PropertyInfo> BufferElemProps = new();

	private static void RestoreCargoSnapshot(System.Collections.IList list, List<Cargo> snapshot)
	{
		try
		{
			list.Clear();
			foreach (var cargo in snapshot)
			{
				list.Add(cargo);
			}
		}
		catch (Exception ex)
		{
			// клиент: восстановление груза в список; перепись конвейеров пересчитает
			MpLog.Swallowed("ProductionSync.RestoreCargoSnapshot", ex);
		}
	}

	private static Storage ResolveEntryStorage(StorageEntryDto entry)
	{
		try
		{
			return LazyManager<StorageManager>.Current.GetStorage(new StorageAssetId(entry.StorageTargetId, entry.ItemId));
		}
		catch
		{
			try
			{
				return LazyManager<StorageManager>.Current.GetStorage(entry.StorageTargetId, entry.ItemId);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ProductionSync.ResolveEntryStorage failed: {ex.Message}");
				return null;
			}
		}
	}

	private static void KickDeviceAnimation(Device device, int state, bool flooded = false)
	{
		try
		{
			bool active = !flooded && IsActiveState(device, state);
			TickMineLabAnimation(device, active);
			object building = DeviceAnimationField?.GetValue(device);
			var animation = building as Animation;
			if (animation != null)
			{
				if (active)
				{
					if (!animation.isPlaying)
					{
						animation.Play("Default");
					}
				}
				else if (animation.isPlaying)
				{
					animation.Stop();
				}
			}
			if (DeviceSmokeField?.GetValue(device) is not Smoke[] smokes)
			{
				return;
			}
			for (int i = 0; i < smokes.Length; i++)
			{
				if (smokes[i] == null || smokes[i].ParticleSystem == null)
				{
					continue;
				}
				if (active)
				{
					if (!smokes[i].ParticleSystem.isPlaying)
					{
						smokes[i].ParticleSystem.Play();
					}
				}
				else if (smokes[i].ParticleSystem.isPlaying)
				{
					smokes[i].ParticleSystem.Stop();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.KickDeviceAnimation failed: {ex.Message}");
		}
	}

	// int в DTO — значение собственного енума типа (MineState для Mine, LabState для Lab,
	// DeviceState для фабрик — захват HostCapture.CollectMineLab/CaptureDevice), поэтому
	// «активная» стадия сравнивается в родном енуме, а не через числовое совпадение порядков
	// трёх разных енумов (сегодня Mining=1≡WaitingForConsumeItem, Researching=2≡Working).
	private static bool IsActiveState(Building device, int state)
	{
		if (device is Mine)
		{
			return (MineState)state == MineState.Mining;
		}
		if (device is Lab)
		{
			return (LabState)state == LabState.Researching;
		}
		return (DeviceState)state == DeviceState.Working;
	}

	private static void TickMineLabAnimation(Device device, bool active)
	{
		try
		{
			var field = device.GetType().GetField("_animationState", BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				object raw = field.GetValue(device);
				var animation = raw as AnimationState;
				if (animation != null)
				{
					animation.speed = active ? 1f : 0f;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.TickMineLabAnimation failed: {ex.Message}");
		}
	}

	private static object FindRecipe(int recipeId)
	{
		if (recipeId == 0)
		{
			return null;
		}
		try
		{
			var recipes = Manager<RecipeManager>.Current.GetRecipes();
			for (int i = 0; i < recipes.Count; i++)
			{
				if (recipes[i].AssetId == recipeId)
				{
					return recipes[i];
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.FindRecipe failed: {ex.Message}");
		}
		return null;
	}
}

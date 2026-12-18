using System;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon.Researches;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Вызов событий менеджера исследований игры (они приватные), чтобы интерфейс обновился.
internal static class ResearchEventHelper
{
	private static readonly Dictionary<string, FieldInfo> _cache = new();

	internal static void Fire(string fieldName, ResearchManager rm, object arg)
	{
		try
		{
			FieldInfo eventField;
			lock (_cache)
			{
				if (!_cache.TryGetValue(fieldName, out eventField))
				{
					eventField = typeof(ResearchManager).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
					_cache[fieldName] = eventField;
				}
			}
			if (eventField != null && eventField.GetValue(rm) is Delegate delegateValue)
			{
				if (arg != null)
				{
					delegateValue.DynamicInvoke(arg);
				}
				else
				{
					delegateValue.DynamicInvoke();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ResearchEventHelper.Fire failed: {ex.Message}");
		}
	}
}

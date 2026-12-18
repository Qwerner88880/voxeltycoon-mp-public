using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Игровая компания по её id (null, если такой нет).
public static class CompanyResolver
{
	public static Company Resolve(byte id)
	{
		if (id == 0)
		{
			return null;
		}
		try
		{
			return Manager<CompanyManager>.Current.Get(id);
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompanyResolver: unknown company id {id} ({ex.GetType().Name})");
			return null;
		}
	}
}

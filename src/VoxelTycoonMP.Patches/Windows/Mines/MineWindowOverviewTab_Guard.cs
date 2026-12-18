using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Окно шахты можно показывать, только когда её данные уже пришли с хоста.
public static class MineWindowOverviewTab_Guard
{
	private static FieldInfo _mineField;

	// поиск поля делается один раз, даже если он ничего не нашёл (поле переименовано обновлением игры)
	private static bool _mineFieldResolved;

	internal static bool DataOk(MineWindowOverviewTab tab)
	{
		try
		{
			if (!_mineFieldResolved)
			{
				_mineField = AccessTools.Field(typeof(MineWindowOverviewTab), "_mine");
				_mineFieldResolved = true;
			}
			object mineObj = _mineField?.GetValue(tab);
			var mine = mineObj as Mine;
			return mine != null && mine.Storage != null;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("MineWindowOverviewTab_Guard.DataOk", swallowed);
			return false;
		}
	}
}

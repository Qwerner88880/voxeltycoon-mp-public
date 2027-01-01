using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.UI;

namespace VoxelTycoonMP;

// Чего нет в игре 0.89: методы с именами из 0.90, чтобы общий код собирался без разветвлений.
internal static class MissingIn089
{
	// в 0.89 открыть можно любой видимый регион
	public static bool CanUnlock(this RegionManager regions, Region region) => true;

	// воды нет, высота грунта и есть высота колонки
	public static int GetGroundHeight(this WorldManager world, Xz xz, bool preview = false) => world.GetHeight(xz, preview);

	public static void DrainWater(this WorldManager world, Xz xz, bool preview)
	{
	}

	public static void SetIsEnabled(this Vehicle vehicle, bool value) => vehicle.SetIsEnabled(value, default(HornMode));
}

// Окна карты игры в 0.89 нет: проверки «это окно карты» всегда отвечают «нет».
internal abstract class WorldMapFrame : Frame
{
}

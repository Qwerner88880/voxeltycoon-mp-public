using HarmonyLib;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;

namespace VoxelTycoonMP.Patches;

// В главном меню игра считает загруженные моды неотключаемыми: CanToggle смотрит
// MainMenuLoadedPackTracker.Contains(id) и блокирует переключатель. Для нашего пака снимаем
// этот запрет. Toggle умеет писать EnabledPacksPerSaveHelper и DisabledByDefaultPacks, так что
// выключение сработает после перезагрузки - как и у игры при ToggleAllPacks.
[HarmonyPatch(typeof(MainMenuLoadedPackTracker), nameof(MainMenuLoadedPackTracker.Contains))]
public static class MainMenuLoadedPackTracker_Patch
{
	private const string LocalPackName = "multiplayer_poc";

	private const ulong WorkshopId = 3821840070UL;

	private static bool Prefix(PackId packId, ref bool __result)
	{
		if (IsMultiplayerPackId(packId))
		{
			__result = false;
			return false;
		}
		return true;
	}

	public static bool IsMultiplayerPackId(PackId packId)
	{
		if (packId is LocalPackId local)
		{
			return local.PackName == LocalPackName;
		}
		if (packId is SteamPackId steam)
		{
			return steam.PublishedFileId == WorkshopId;
		}
		return false;
	}
}

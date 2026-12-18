namespace VoxelTycoonMP.Patches;

// Канал между патчами редактора состава: Prefix'ы DoPrimaryAction (покупка/правка) сбрасывают
// флаг в начале и поднимают при любом отказе (права/валидация/гейт/исключение), а Prefix Complete
// по флагу решает — закрыть окно без списания (интент ушёл хосту) или оставить открытым.
internal static class VehicleEditorPrimaryAction
{
	internal static bool Blocked;
}

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Текущая партия для классов вне ModEntry. Только здесь видно, кто хранит связь и передачу сейвов:
// остальные классы партии о точке входа мода не знают.
internal static class SessionContext
{
	internal static NetSession Net => ModEntry.Net;

	internal static SaveSync SaveSync => ModEntry.HostSaveSync;

	/// <summary>Мир мода создан и ещё не закрыт.</summary>
	internal static bool IsRunning => ModEntry.IsRunning;

	/// <summary>Идёт повтор журнала после вылета хоста: операции уже проверены и оплачены.</summary>
	internal static bool ReplayingJournal => ModEntry.ReplayingJournal;
}

using System;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Игра перезагружает мод Assembly.Load(bytes) на КАЖДОЙ постройке меню (ModLoader.LoadAssembly).
// Оконные типы последующих копий движок создать не может: AddComponent кидает NRE на любой
// загрузке меню со второй загрузки, при этом первая копия работает всегда (мировую копию NRE
// не касается — её окна создаются нормально, FIX_LOG v99). Поэтому через Route идут ТОЛЬКО окна,
// открываемые из копий МЕНЮ (NetworkHomeWindow, JoinFlowWindow: кнопки патчей главного меню,
// Steam-колбэки), — в ПЕРВУЮ копию через AppDomain-слоты (делегаты
// нейтральны — mscorlib Action, слоты переживают перезагрузки сборки). Окна, открываемые только
// мировой копией или самой первой копией (ChatWindow, PlayersWindow, MpSettingsWindow,
// DepositWindow — напрямую через MpUi.Open<T>), в маршрутизации не нуждаются. Оверлей
// реконнекта тоже не маршрутизируется: его открывает мировая копия, а логика окна (драйвер,
// ModEntry._instance) живёт только в ней. Новое окно
// подключайте к Route тогда и только тогда, когда его можно открыть из кода копии меню.
//
// ВАЖНО (урок прошлой ошибки): в слоте лежит делегат на *Core-метод первой копии, который сам НЕ
// маршрутизируется. Никаких сравнений MethodInfo у делегатов — Mono создаёт MethodInfo
// по запросу не-ссылочно-равным, сравнение всегда даёт «разные» → бесконечная рекурсия →
// StackOverflow (не перехватывается, процесс умирает без логов).
internal static class MpUiRoute
{
	private static readonly string Prefix = "VTMP.UI.";

	public static void InstallFromFirstCopy()
	{
		if (SharedState.Raw(Prefix + "Installed") != null)
		{
			return;
		}
		SharedState.Set(Prefix + "Installed", true);
		SharedState.Set(Prefix + "OpenHome", (Action)NetworkHomeWindow.OpenCore);
		SharedState.Set(Prefix + "OpenJoinFlow", (Action<string, string>)JoinFlowWindow.OpenCore);
		SharedState.Set(Prefix + "OpenPartyBackups", (Action<string, string>)((slot, _) => PartyBackupsWindow.OpenCore(slot)));
		MpLog.Info("UI route installed from first assembly copy (windows always spawn from copy #1)");
	}

	// self — делегат на *Core-метод ЭТОЙ копии (сам не маршрутизируется):
	// слот есть → всегда уходит в первую копию (рекурсия невозможна by construction);
	// слота нет (до установки) → выполняем себя.
	public static void Route(string key, Action self)
	{
		if (SharedState.Raw(Prefix + key) is Action routed)
		{
			routed();
			return;
		}
		self();
	}

	public static void Route(string key, string arg1, string arg2, Action<string, string> self)
	{
		if (SharedState.Raw(Prefix + key) is Action<string, string> routed)
		{
			routed(arg1, arg2);
			return;
		}
		self(arg1, arg2);
	}
}

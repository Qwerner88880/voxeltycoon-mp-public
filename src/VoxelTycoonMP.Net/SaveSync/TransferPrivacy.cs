using System;

namespace VoxelTycoonMP.Net;

/// <summary>Запасной путь снимка для гостя: обычно он делается из файла хоста (GuestCopy).
/// Ограниченный по времени переключатель для ОДНОГО синхронного SaveManager.Save,
/// которым пишется снимок мира для передачи гостю (TransferCopies). Пока он активен:
///  - WorldExtension.Write не кладёт в сейв привязки «личность — компания» (сырой
///    PlayerIdentityGuid — креденшал личности, VT205-01);
///  - SaveManager_Save_Patch.Postfix не считает этот сейв проверенным сейвом партии,
///    не переключает на него журнал операций и не пишет ему мету.
/// Хост-слот при этом остаётся полным: его пишет первый, обычный вызов MpWorldSave.Save.</summary>
internal static class TransferPrivacy
{
	/// <summary>Идёт запись санитизированного снимка для передачи. Авто-свойство:
	/// единственный писатель — Begin() в TransferCopies.Create на главном потоке.</summary>
	private sealed class State
	{
		public bool Active;
	}

	private static readonly SessionData<State> Session = new();

	public static bool Active
	{
		get => Session.Current.Active;
		private set => Session.Current.Active = value;
	}

	public static IDisposable Begin()
	{
		bool previous = Active;
		Active = true;
		return new Scope(previous);
	}

	public static void Reset() => Session.Reset();

	private sealed class Scope : IDisposable
	{
		private readonly bool _previous;

		private bool _disposed;

		public Scope(bool previous)
		{
			_previous = previous;
		}

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			Active = _previous;
		}
	}
}

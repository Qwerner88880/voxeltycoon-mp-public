using System;
using System.Threading;

namespace VoxelTycoonMP.Net;

/// <summary>Файл сейва не читают в фоне, пока игра его перезаписывает.
///
/// Игра пишет мир в новый файл рядом, удаляет прежний и ставит новый вместо него. Открытый в этот миг
/// на чтение файл не удаляется, и сохранение падает. Запись мира держит этот замок от начала до конца,
/// фоновые читатели — только на время чтения.</summary>
internal static class SaveFileGate
{
	// читатель держит замок доли секунды; дольше ждёт только зависший диск, и мир важнее
	private const int MaxWaitMs = 15000;

	private static readonly object Gate = new();

	internal static bool EnterSave()
	{
		bool entered = Monitor.TryEnter(Gate, MaxWaitMs);
		if (!entered)
		{
			MpLog.Error("SAVE-GATE: a background reader still holds the save file, saving anyway");
		}
		return entered;
	}

	internal static void ExitSave(bool entered)
	{
		if (entered)
		{
			Monitor.Exit(Gate);
		}
	}

	internal static T Read<T>(Func<T> read)
	{
		lock (Gate)
		{
			return read();
		}
	}
}

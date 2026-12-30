using System;
using System.IO;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Уборка временной сетевой копии мира на стороне гостя.
internal static class NetSaveCleanup
{
	/// <summary>Убирает сетевой суффикс сетевой копии («_net», «_net2», «_net_638…») перед
	/// расширением, оставляя имя слота хоста. Форматы — FreeNetworkCopyName (SaveSync.Receive).</summary>
	private static string StripNetworkSuffix(string fileName)
	{
		try
		{
			string extension = Path.GetExtension(fileName);
			string stem = Path.GetFileNameWithoutExtension(fileName);
			int markerAt = stem.LastIndexOf("_net", StringComparison.Ordinal);
			if (markerAt > 0 && IsNetworkTail(stem.Substring(markerAt + 4)))
			{
				return stem.Substring(0, markerAt) + extension;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.StripNetworkSuffix", swallowed);
		}
		return fileName;
	}

	private static bool IsNetworkTail(string tail)
	{
		if (tail.Length == 0)
		{
			return true;
		}
		int digitsStart = tail[0] == '_' ? 1 : 0;
		if (digitsStart >= tail.Length)
		{
			return false;
		}
		for (int i = digitsStart; i < tail.Length; i++)
		{
			if (!char.IsDigit(tail[i]))
			{
				return false;
			}
		}
		return true;
	}

	internal static void CleanupTempNetSave()
	{
		try
		{
			string pendingNetSavePath = MultiplayerState.PendingNetSavePath;
			if (string.IsNullOrEmpty(pendingNetSavePath))
			{
				return;
			}
			MultiplayerState.PendingNetSavePath = null;
			string fileName = Path.GetFileName(pendingNetSavePath);
			if (fileName.Contains("_net") && File.Exists(pendingNetSavePath))
			{
				try
				{
					// сетевой маркер — только суффикс «_net»/«_netN»/«_net_<ticks>» перед
					// расширением: Replace("_net","") вырезал подстроку по всему имени
					// (слот «my_net_world_net3» превращался в «myworld»), и кэш с overwrite:true
					// мог затереть посторонний сейв, а точное сравнение имён в Offer ломало реконнект
					string path = StripNetworkSuffix(MultiplayerState.CachedSaveFilename ?? fileName);
					string cachePath = Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(path));
					if (MultiplayerState.ClientCacheEnabled && (!File.Exists(cachePath) || MultiplayerState.CachedSaveWorldSeq > 0))
					{
						File.Copy(pendingNetSavePath, cachePath, overwrite: true);
						MultiplayerState.CachedSaveFilename = Path.GetFileName(cachePath);
						MpLog.Info(
							$"SAVE-CLEANUP: кэш-копия сохранена для мгновенного реконнекта ({Path.GetFileName(cachePath)}, "
								+ $"worldSeq={MultiplayerState.CachedSaveWorldSeq})");
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SAVE-CLEANUP cache keep failed: {ex.Message}");
				}
				File.Delete(pendingNetSavePath);
				MpLog.Info($"SAVE-CLEANUP: временный сетевой сейв удалён ({fileName})");
			}
			if (fileName.Contains("_net"))
			{
				// маркер снимаем и когда файла уже нет: запись в mp_pending_net.txt
				// иначе доживала бы до SweepStale на следующем старте процесса
				NetCopyMarker.Remove(fileName);
			}
			else
			{
				// имя без «_net» текущим кодом недостижимо (FreeNetworkCopyName всегда
				// добавляет маркер), но при регрессе путь мог указывать на чужой сейв:
				// удалять чужой файл хуже, чем сирота (SweepStale такие файлы тоже не
				// трогает), поэтому не молчим, а фиксируем оставленный файл в логе
				MpLog.Info($"SAVE-CLEANUP: имя без маркера «_net» — файл оставлен без удаления ({fileName})");
			}
			try
			{
				string metaPath = $"{pendingNetSavePath}.mpmeta.json";
				if (fileName.Contains("_net") && File.Exists(metaPath))
				{
					File.Delete(metaPath);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.CleanupTempNetSave failed: {ex.Message}");
			}
			MultiplayerState.LastMpSaveFilename = null;
			MultiplayerState.LastMpSaveHash = null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CleanupTempNetSave failed: {ex.Message}");
		}
	}
}

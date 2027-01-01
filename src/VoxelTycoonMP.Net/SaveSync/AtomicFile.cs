using System;
using System.IO;

namespace VoxelTycoonMP.Net;

/// <summary>Замена файла целиком: по этому имени всегда лежит либо прежний файл, либо новый.
/// Раньше прежний удалялся до переименования, и сбой между шагами оставлял пустое место.</summary>
internal static class AtomicFile
{
	public static void Write(string path, byte[] bytes)
	{
		string temp = path + ".tmp";
		try
		{
			using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				stream.Write(bytes, 0, bytes.Length);
				// прежний файл уйдёт сразу после этого: новый обязан уже лежать на диске, а не в памяти
				stream.Flush(flushToDisk: true);
			}
			Replace(temp, path);
		}
		catch
		{
			try
			{
				File.Delete(temp);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("AtomicFile.Write: File.Delete", swallowed);
			}
			throw;
		}
	}

	public static void Replace(string temp, string path)
	{
		if (File.Exists(path))
		{
			File.Replace(temp, path, null);
		}
		else
		{
			File.Move(temp, path);
		}
	}
}

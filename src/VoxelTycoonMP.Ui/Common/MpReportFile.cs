using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Кнопка «Собрать отчёт»: один zip со сведениями и последними логами, который игрок отправляет сам.
// Мод никуда его не отсылает. Из каждой строки вычищены пути, IP и номера (MpLog.RedactSharedText).
public static class MpReportFile
{
	private const int MaxModLogs = 3;

	private const int KeepReports = 3;

	// начало лога — версия, моды и вход в мир, конец — сама ошибка; середина длинной партии не нужна
	internal const int HeadBytes = 256 * 1024;

	internal const int TailBytes = 4 * 1024 * 1024;

	/// <summary>Собирает архив в папке логов и возвращает его путь. Долго (мегабайты логов) — звать
	/// с фонового потока; Unity не трогает.</summary>
	public static string Build(string folder, string summary, string playerLog)
	{
		Directory.CreateDirectory(folder);
		string path = Path.Combine(folder, $"report-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
		string unfinished = $"{path}.tmp";
		try
		{
			using (var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write))
			using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
			{
				using (var writer = NewEntry(zip, "info.txt"))
				{
					WriteClean(writer, new StringReader(summary ?? ""));
				}
				AddNewest(zip, folder, "mp-*.log", MaxModLogs);
				AddNewest(zip, folder, "shared-*.log", 1);
				AddNewest(zip, folder, "metrics-*.csv", 1);
				if (!string.IsNullOrEmpty(playerLog) && File.Exists(playerLog))
				{
					AddLog(zip, playerLog);
				}
			}
			File.Move(unfinished, path);
		}
		finally
		{
			// после переименования удалять нечего: остаётся только недописанный файл сбоя
			File.Delete(unfinished);
		}
		DeleteOldReports(folder);
		return path;
	}

	private static StreamWriter NewEntry(ZipArchive zip, string name)
	{
		return new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
	}

	// имена логов начинаются с даты: последние по имени — самые новые
	private static FileInfo[] ByName(string folder, string mask)
	{
		var files = new DirectoryInfo(folder).GetFiles(mask);
		Array.Sort(files, (a, b) => string.CompareOrdinal(a.Name, b.Name));
		return files;
	}

	private static void AddNewest(ZipArchive zip, string folder, string mask, int count)
	{
		var files = ByName(folder, mask);
		for (int i = Math.Max(0, files.Length - count); i < files.Length; i++)
		{
			AddLog(zip, files[i].FullName);
		}
	}

	// один недоступный файл не отменяет отчёт: вместо него в архиве остаётся причина
	private static void AddLog(ZipArchive zip, string path)
	{
		using var writer = NewEntry(zip, Path.GetFileName(path));
		try
		{
			// лог открыт на запись самой игрой
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			long length = stream.Length;
			if (length <= HeadBytes + TailBytes)
			{
				WriteClean(writer, new StreamReader(stream, Encoding.UTF8));
				return;
			}
			WriteClean(writer, ReadPart(stream, 0, HeadBytes, dropFirstLine: false));
			writer.WriteLine($"... пропущено {(length - HeadBytes - TailBytes) / 1024} КБ ...");
			WriteClean(writer, ReadPart(stream, length - TailBytes, TailBytes, dropFirstLine: true));
		}
		catch (Exception ex)
		{
			MpLog.Info($"REPORT: {Path.GetFileName(path)} not added: {ex.Message}");
			writer.WriteLine(MpLog.RedactSharedText($"файл не прочитан: {ex.Message}"));
		}
	}

	// с середины файла первая строка обрезана: по обрывку пути или номера чистка его бы не узнала
	private static StringReader ReadPart(FileStream stream, long from, int count, bool dropFirstLine)
	{
		stream.Seek(from, SeekOrigin.Begin);
		byte[] buffer = new byte[count];
		int read = 0;
		while (read < count)
		{
			int got = stream.Read(buffer, read, count - read);
			if (got <= 0)
			{
				break;
			}
			read += got;
		}
		string text = Encoding.UTF8.GetString(buffer, 0, read);
		if (dropFirstLine)
		{
			return new StringReader(text.Substring(text.IndexOf('\n') + 1));
		}
		return new StringReader(text.Substring(0, text.LastIndexOf('\n') + 1));
	}

	private static void WriteClean(TextWriter writer, TextReader reader)
	{
		string line;
		while ((line = reader.ReadLine()) != null)
		{
			writer.WriteLine(MpLog.RedactSharedText(line));
		}
	}

	private static void DeleteOldReports(string folder)
	{
		try
		{
			var files = ByName(folder, "report-*.zip");
			for (int i = 0; i < files.Length - KeepReports; i++)
			{
				files[i].Delete();
			}
		}
		catch (Exception ex)
		{
			MpLog.Info($"REPORT: old reports not removed: {ex.Message}");
		}
	}
}

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Файл показателей metrics-<время>-<host|guest>.csv рядом с логами мода. Пишет фоновый поток:
// диск не должен задерживать кадр. Мод файл никуда не отправляет.
internal sealed class MetricsFile
{
	internal const int KeepFiles = 10;

	internal const long MaxBytes = 2 * 1024 * 1024;

	private readonly ConcurrentQueue<string> _rows = new();

	private readonly object _gate = new();

	private readonly string _folder;

	private readonly string _role;

	private readonly string _comment;

	private readonly long _maxBytes;

	private string _path;

	private long _bytes;

	public MetricsFile(string folder, string role, string comment, long maxBytes = MaxBytes)
	{
		_folder = folder;
		_role = role;
		_comment = comment;
		_maxBytes = maxBytes;
	}

	public string CurrentPath => _path;

	public void Append(string row)
	{
		_rows.Enqueue(row);
		ThreadPool.QueueUserWorkItem(_ => Flush());
	}

	internal void Flush()
	{
		lock (_gate)
		{
			try
			{
				while (_rows.TryDequeue(out string row))
				{
					string line = row + "\n";
					if (_path == null || _bytes + line.Length > _maxBytes)
					{
						StartFile();
					}
					File.AppendAllText(_path, line, new UTF8Encoding(false));
					_bytes += line.Length;
				}
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("MetricsFile.Flush", ex);
			}
		}
	}

	private void StartFile()
	{
		Directory.CreateDirectory(_folder);
		string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
		string path = Path.Combine(_folder, $"metrics-{stamp}-{_role}.csv");
		// два файла в одну миллисекунду не должны слиться в один
		for (int i = 2; File.Exists(path); i++)
		{
			path = Path.Combine(_folder, $"metrics-{stamp}{i}-{_role}.csv");
		}
		string head = $"# {_comment}\n{MetricsCsv.Header}\n";
		File.WriteAllText(path, head, new UTF8Encoding(false));
		_path = path;
		_bytes = head.Length;
		DeleteOld();
	}

	private void DeleteOld()
	{
		var files = new DirectoryInfo(_folder).GetFiles("metrics-*.csv");
		Array.Sort(files, (a, b) => string.CompareOrdinal(a.Name, b.Name));
		for (int i = 0; i < files.Length - KeepFiles; i++)
		{
			files[i].Delete();
		}
	}
}

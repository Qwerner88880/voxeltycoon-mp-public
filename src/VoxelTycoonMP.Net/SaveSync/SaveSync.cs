using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace VoxelTycoonMP.Net;

// Ядро: вложенные типы (Checkpoint/BinaryFrame), состояние приёма/препресса, ctor/Start/Stop, хеш/размер-утилиты.
public partial class SaveSync
{
	private sealed class Checkpoint
	{
		public string Path;

		public long FileTicks;

		public long OriginalLength;

		public string OriginalHash;

		public byte[] Packed;
	}

	private struct BinaryFrame
	{
		public byte[] Bytes;

		public int Generation;

		public int TransferId;
	}

	private static readonly string KeyRunning = "VTMP.SaveSync.Running";

	private static readonly string KeyStatusMessages = "VTMP.SaveSync.StatusMessages";

	private readonly NetSession _net;

	private MemoryStream _incoming;

	private string _incomingFilename;

	private string _incomingHash;

	private bool _incomingCompressed;

	private int _expectedChunkIndex;

	private bool _incomingIsExport;

	private bool _exportApplyInProgress;

	private string _incomingAttemptId;

	private int _incomingChunkCount;

	private bool _loggedDropCancelled;

	private bool _loggedDropStale;

	private int _joiningPeerKey;

	// файлы, которые хост сам предложил в этой сессии (оффер входа, экспорт по запросу):
	// SaveRequest отдаёт только их + текущий слот мира. Раньше — любой файл из папки
	// сохранений (одиночные сейвы хоста тоже), лишь бы путь был внутри неё
	private readonly HashSet<string> _servableFiles = new(StringComparer.OrdinalIgnoreCase);

	private void NoteServable(string filename)
	{
		if (!string.IsNullOrEmpty(filename))
		{
			lock (_servableFiles)
			{
				_servableFiles.Add(filename);
			}
		}
	}

	private bool IsServable(string filename)
	{
		if (string.IsNullOrEmpty(filename))
		{
			return false;
		}
		lock (_servableFiles)
		{
			if (_servableFiles.Contains(filename))
			{
				return true;
			}
		}
		string slot = MpWorldSave.CurrentSlotFilename;
		return !string.IsNullOrEmpty(slot)
			&& (string.Equals(filename, slot, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(filename, $"{slot}.sav", StringComparison.OrdinalIgnoreCase));
	}

	private static SaveSync _instance;

	private const long BinaryQueueByteCap = 67108864;

	private volatile bool _pumpOwnsInbox;

	/// <summary>Владение общим Inbox и бинарными чанками. Пока флаг поднят (джойн,
	/// State &lt; LoadingWorld), их разбирает ТОЛЬКО pump-поток: раньше главный поток
	/// параллельно кормил тот же автомат передачи (_expectedChunkIndex/_incoming),
	/// что давало спорадические out-of-order/corrupt при джойне. Флаг ставит и снимает
	/// сам pump при смене режима; главный поток перечитывает его на каждой итерации.</summary>
	public bool PumpOwnsInbox => _pumpOwnsInbox;

	public ConcurrentQueue<string> StatusMessages => GetSharedQueue(KeyStatusMessages);

	private static readonly string KeyPumpBeat = "VTMP.SaveSync.PumpBeat";

	/// <summary>Метка «pump жив»: его цикл обновляет её каждые ≤50 мс. Нужна, чтобы клиент перед входом
	/// мог проверить не флаг, а реальную работу потока: после выхода из мира Stop() гасит Running, а
	/// MainMenuEntry.SaveSyncInstance (статик копии сборки) остаётся не-null — повторный вход не
	/// запускал pump заново, и SaveOffer хоста лежал в Inbox без читателя («SNS no save timeout»).</summary>
	public static bool PumpActive
	{
		get
		{
			if (!Running)
			{
				return false;
			}
			int beat = SharedState.Get<int>(KeyPumpBeat);
			return unchecked(Environment.TickCount - beat) < 3000;
		}
	}

	private static void NotePumpBeat()
	{
		SharedState.Set(KeyPumpBeat, Environment.TickCount);
	}

	private static bool Running
	{
		get => SharedState.Get<bool>(KeyRunning);
		set => SharedState.Set(KeyRunning, value);
	}

	private bool IsStaleTransfer()
	{
		if (!_incomingIsExport && _incoming != null && !string.IsNullOrEmpty(_incomingAttemptId))
		{
			return _incomingAttemptId != MultiplayerState.JoinAttemptId;
		}
		return false;
	}

	public SaveSync(NetSession net)
	{
		NetSession.SaveChunkHandler = EnqueueBinaryChunk;
		// тот же приёмник — в слоте AppDomain: join-времённые соединения читает код
		// копии меню, а после входа в мир кадры ждёт инстанция мировой копии (каждый
		// кадр дренирует ModEntry.Update); per-copy static одну копию от другой не видит
		SharedChunkSink = EnqueueBinaryChunk;
		_instance = this;
		_net = net;
	}

	/// <summary>Приёмник kind-3 чанков для ВСЕХ копий сборки (регистрируется конструктором
	/// последней созданной инстанции). Делегат BCL-типа — межкопийный вызов в одном
	/// AppDomain корректен; читает NetSession.Receive с фолбэком на per-copy static.</summary>
	internal static Action<byte[], int> SharedChunkSink
	{
		get => SharedState.Get<Action<byte[], int>>("VTMP.SaveSync.ChunkSink");
		private set => SharedState.Set("VTMP.SaveSync.ChunkSink", value);
	}

	// Поколение pump-потока ОБЩЕЕ для всех копий сборки (слот AppDomain): сборка мода перезагружается
	// на каждой постройке меню, и у новой копии статическое поле начиналось бы заново — старый pump
	// (копия №1) продолжал бы жить и красть сообщения нового входа (повторный вход «sns no save timeout»).
	private static readonly int[] _pumpGenerationSlot =
		SharedState.GetOrCreate("VTMP.SaveSync.PumpGeneration", () => new int[1]);

	public void Start()
	{
		Running = true;
		NotePumpBeat();
		// поколение параметром: Running — AppDomain-статик, и быстрый Stop->Start
		// (<50мс) мог оставить старый pump живым — два потока драили один Inbox
		int gen = Interlocked.Increment(ref _pumpGenerationSlot[0]);
		var pumpThread = new Thread(PumpLoop)
		{
			IsBackground = true,
			Name = "VTMP-SaveSync"
		};
		pumpThread.Start(gen);
	}

	public void Stop()
	{
		Running = false;
	}

	private static ConcurrentQueue<string> GetSharedQueue(string key)
	{
		// typeof(SaveSync) у каждой копии сборки свой — блокировка не общая;
		// общая только у AppDomain внутри SharedState.GetOrCreate
		return SharedState.GetOrCreate(key, () => new ConcurrentQueue<string>());
	}

	private static string ComputeHash(byte[] bytes)
	{
		using var md5 = MD5.Create();
		byte[] digest = md5.ComputeHash(bytes);
		var hex = new StringBuilder(digest.Length * 2);
		foreach (byte b in digest)
		{
			hex.Append(b.ToString("x2"));
		}
		return hex.ToString();
	}

	private static string FormatSize(long bytes)
	{
		return $"{bytes / 1024.0 / 1024.0:0.#} MB";
	}
}

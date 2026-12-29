using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using UnityEngine;
using VoxelTycoon.Modding;
using VoxelTycoon.Serialization;
using VoxelTycoon.UI.Windows;

namespace VoxelTycoonMP.Loader;

// Один DLL на две версии игры. Обе реализации — embedded resources этой сборки; наружу
// торчит только VoxelTycoonMP.dll, которую без лишних файлов можно загрузить в Workshop.
// Игра сканирует только *.dll и сама создаёт все типы Mod / MainMenuMod из пака, поэтому
// реализации вшиты ресурсами и вручную загружается только подходящая.
public sealed class VersionedMainMenuEntry : MainMenuMod
{
	private Action _initialize;
	private Action _onUpdate;
	private Action _deinitialize;

	protected override void Initialize()
	{
		try
		{
			object impl = Implementation.Create(typeof(MainMenuMod));
			if (impl == null)
			{
				return;
			}
			_initialize = Implementation.Bind<Action>(impl, "Initialize");
			_onUpdate = Implementation.Bind<Action>(impl, "OnUpdate");
			_deinitialize = Implementation.Bind<Action>(impl, "Deinitialize");
			_initialize();
		}
		catch (Exception ex)
		{
			Implementation.Report("main menu Initialize", ex);
		}
	}

	protected override void OnUpdate()
	{
		try
		{
			_onUpdate?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("main menu OnUpdate", ex);
		}
	}

	protected override void OnMainMenuLoaded()
	{
		string message = Implementation.ConsumePendingMessage();
		if (message == null)
		{
			return;
		}
		try
		{
			Dialog.ShowMessage(message);
		}
		catch (Exception ex)
		{
			Implementation.Report("unsupported-version dialog", ex);
		}
	}

	protected override void Deinitialize()
	{
		try
		{
			_deinitialize?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("main menu Deinitialize", ex);
		}
		finally
		{
			_initialize = null;
			_onUpdate = null;
			_deinitialize = null;
		}
	}
}

public sealed class VersionedModEntry : Mod
{
	private Action _initialize;
	private Action _onUpdate;
	private Action _onGameStarting;
	private Action _onGameStarted;
	private Action _deinitialize;
	private Action<StateBinaryReader> _read;
	private Action<StateBinaryWriter> _write;

	protected override void Initialize()
	{
		try
		{
			object impl = Implementation.Create(typeof(Mod));
			if (impl == null)
			{
				return;
			}
			_initialize = Implementation.Bind<Action>(impl, "Initialize");
			_onUpdate = Implementation.Bind<Action>(impl, "OnUpdate");
			_onGameStarting = Implementation.Bind<Action>(impl, "OnGameStarting");
			_onGameStarted = Implementation.Bind<Action>(impl, "OnGameStarted");
			_deinitialize = Implementation.Bind<Action>(impl, "Deinitialize");
			_read = Implementation.Bind<Action<StateBinaryReader>>(impl, "Read");
			_write = Implementation.Bind<Action<StateBinaryWriter>>(impl, "Write");
			_initialize();
		}
		catch (Exception ex)
		{
			Implementation.Report("world Initialize", ex);
		}
	}

	protected override void OnUpdate()
	{
		try
		{
			_onUpdate?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("world OnUpdate", ex);
		}
	}

	protected override void OnGameStarting()
	{
		try
		{
			_onGameStarting?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("world OnGameStarting", ex);
		}
	}

	protected override void OnGameStarted()
	{
		try
		{
			_onGameStarted?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("world OnGameStarted", ex);
		}
	}

	protected override void Read(StateBinaryReader reader)
	{
		_read?.Invoke(reader);
	}

	protected override void Write(StateBinaryWriter writer)
	{
		_write?.Invoke(writer);
	}

	protected override void Deinitialize()
	{
		try
		{
			_deinitialize?.Invoke();
		}
		catch (Exception ex)
		{
			Implementation.Report("world Deinitialize", ex);
		}
		finally
		{
			_initialize = null;
			_onUpdate = null;
			_onGameStarting = null;
			_onGameStarted = null;
			_deinitialize = null;
			_read = null;
			_write = null;
		}
	}
}

internal static class Implementation
{
	// Этот же ключ читает AntiTamper.FindAssemblyFile выбранной реализации: она вшита в DLL
	// ресурсом, поэтому для anti-tamper рядом с игрой нужна её точная временная копия.
	private const string PathKey = "VTMP.Universal.ImplPath";

	private const string File090 = "VoxelTycoonMP.game-0.90.bin";

	private const string File089 = "VoxelTycoonMP.game-0.89.bin";

	private static Assembly _assembly;

	private static bool _failed;

	private static string _pendingMessage;

	private static bool _messageShown;

	internal static object Create(Type entryBase)
	{
		Assembly assembly = EnsureLoaded();
		if (assembly == null)
		{
			return null;
		}
		// Имена entry-классов загрузчику не известны: реализация 0.89 до v207.1 обфусцирована.
		// Ищем единственный неабстрактный класс-наследник базового типа игры.
		Type found = null;
		foreach (Type type in assembly.GetTypes())
		{
			if (!type.IsAbstract && entryBase.IsAssignableFrom(type))
			{
				if (found != null)
				{
					throw new InvalidOperationException(
						$"Multiple {entryBase.Name} implementations in payload: {found.FullName}, {type.FullName}");
				}
				found = type;
			}
		}
		if (found == null)
		{
			throw new InvalidOperationException($"No {entryBase.Name} implementation found in payload");
		}
		return Activator.CreateInstance(found, nonPublic: true);
	}

	internal static T Bind<T>(object target, string methodName) where T : Delegate
	{
		Type type = target.GetType();
		MethodInfo method = type.GetMethod(methodName,
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (method == null)
		{
			throw new MissingMethodException(type.FullName, methodName);
		}
		return (T)Delegate.CreateDelegate(typeof(T), target, method);
	}

	internal static void Report(string stage, Exception ex)
	{
		Debug.LogError($"[VoxelTycoonMP.Loader] {stage} failed: {ex}");
	}

	internal static string ConsumePendingMessage()
	{
		if (_messageShown)
		{
			return null;
		}
		_messageShown = true;
		string message = _pendingMessage;
		_pendingMessage = null;
		return message;
	}

	private static Assembly EnsureLoaded()
	{
		if (_assembly != null || _failed)
		{
			return _assembly;
		}
		try
		{
			string gameVersion = Application.version ?? "";
			string fileName;
			if (gameVersion.StartsWith("0.90", StringComparison.Ordinal))
			{
				fileName = File090;
			}
			else if (gameVersion.StartsWith("0.89", StringComparison.Ordinal))
			{
				fileName = File089;
			}
			else
			{
				_failed = true;
				_pendingMessage = $"VoxelTycoonMP: версия игры {gameVersion} не поддерживается. "
					+ "Поддерживаются 0.89 и 0.90 / supported versions: 0.89, 0.90.";
				Debug.LogError($"[VoxelTycoonMP.Loader] {_pendingMessage}");
				return null;
			}
			byte[] bytes = ReadEmbeddedPayload(fileName);
			string path = MaterializePayload(fileName, bytes);
			AppDomain.CurrentDomain.SetData(PathKey, path);
			_assembly = Assembly.Load(bytes);
			Debug.Log($"[VoxelTycoonMP.Loader] game {gameVersion}: loaded embedded {fileName}");
			return _assembly;
		}
		catch (Exception ex)
		{
			_failed = true;
			Report("implementation selection", ex);
			return null;
		}
	}

	private static byte[] ReadEmbeddedPayload(string fileName)
	{
		using (Stream stream = typeof(Implementation).Assembly.GetManifestResourceStream(fileName))
		{
			if (stream == null)
			{
				throw new InvalidOperationException($"Embedded implementation '{fileName}' was not found in VoxelTycoonMP.dll");
			}
			using (var buffer = new MemoryStream())
			{
				stream.CopyTo(buffer);
				return buffer.ToArray();
			}
		}
	}

	private static string MaterializePayload(string fileName, byte[] bytes)
	{
		// Anti-tamper сверяет SHA-256 байтов своей release-сборки, поэтому даём ему точную
		// временную копию выбранного payload. Имя с хэшем не пересекается с копией другой версии.
		string directory = Path.Combine(Path.GetTempPath(), "VoxelTycoonMP");
		Directory.CreateDirectory(directory);
		byte[] expectedDigest;
		string hash;
		using (var sha = SHA256.Create())
		{
			expectedDigest = sha.ComputeHash(bytes);
			var chars = new char[16];
			const string digits = "0123456789abcdef";
			for (int i = 0; i < 8; i++)
			{
				chars[i * 2] = digits[expectedDigest[i] >> 4];
				chars[i * 2 + 1] = digits[expectedDigest[i] & 0xF];
			}
			hash = new string(chars);
		}
		string path = Path.Combine(directory, $"impl-{hash}.dll");
		if (!FileMatches(path, bytes.Length, expectedDigest))
		{
			try
			{
				File.WriteAllBytes(path, bytes);
			}
			catch (IOException)
			{
				// Другая копия игры держит тот же файл; пишем отдельную копию для этого процесса.
				path = Path.Combine(directory, $"impl-{hash}-{System.Diagnostics.Process.GetCurrentProcess().Id}.dll");
				File.WriteAllBytes(path, bytes);
			}
		}
		return path;
	}

	private static bool FileMatches(string path, int expectedLength, byte[] expectedDigest)
	{
		if (!File.Exists(path) || new FileInfo(path).Length != expectedLength)
		{
			return false;
		}
		try
		{
			using (var sha = SHA256.Create())
			using (var stream = File.OpenRead(path))
			{
				byte[] actual = sha.ComputeHash(stream);
				if (actual.Length != expectedDigest.Length)
				{
					return false;
				}
				for (int i = 0; i < actual.Length; i++)
				{
					if (actual[i] != expectedDigest[i])
					{
						return false;
					}
				}
				return true;
			}
		}
		catch (IOException)
		{
			return false;
		}
	}
}

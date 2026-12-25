using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Loader;

// Один DLL на две версии игры. Игра сканирует только *.dll и сама создаёт все типы Mod /
// MainMenuMod из пака, поэтому две реализации лежат рядом как *.bin и вручную загружается
// только подходящая. Эта сборка ссылается лишь на API, общие для 0.89 и 0.90.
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
			_onGameStarted = null;
			_deinitialize = null;
			_read = null;
			_write = null;
		}
	}
}

internal static class Implementation
{
	// Этот же ключ читает AntiTamper.FindAssemblyFile выбранной реализации: она лежит в .bin,
	// а не под именем VoxelTycoonMP.dll, по которому её искала бы старая логика.
	private const string PathKey = "VTMP.Universal.ImplPath";

	private const string File090 = "VoxelTycoonMP.game-0.90.bin";

	private const string File089 = "VoxelTycoonMP.game-0.89.bin";

	private static Assembly _assembly;

	private static bool _failed;

	internal static object Create(Type entryBase)
	{
		Assembly assembly = EnsureLoaded();
		if (assembly == null)
		{
			return null;
		}
		// Релизная реализация обфусцирована: имена MainMenuEntry/ModEntry в ней заменены.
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
				throw new NotSupportedException($"Unsupported game version: '{gameVersion}'");
			}
			string path = FindImplementationFile(fileName);
			byte[] bytes = File.ReadAllBytes(path);
			AppDomain.CurrentDomain.SetData(PathKey, path);
			_assembly = Assembly.Load(bytes);
			Debug.Log($"[VoxelTycoonMP.Loader] game {gameVersion}: loaded {Path.GetFileName(path)} ({path})");
			return _assembly;
		}
		catch (Exception ex)
		{
			_failed = true;
			Report("implementation selection", ex);
			return null;
		}
	}

	private static string FindImplementationFile(string fileName)
	{
		string found = null;
		foreach (Pack pack in LazyManager<PackManager>.Current.GetPacks())
		{
			if (pack?.Directory == null)
			{
				continue;
			}
			string candidate = Path.Combine(pack.Directory.FullName, fileName);
			if (!File.Exists(candidate))
			{
				continue;
			}
			if (found != null)
			{
				throw new InvalidOperationException(
					"Multiple enabled VoxelTycoonMP universal packs found — disable all but one.");
			}
			found = candidate;
		}
		if (found == null)
		{
			throw new FileNotFoundException($"VoxelTycoonMP loader payload '{fileName}' was not found in an enabled pack");
		}
		return found;
	}
}

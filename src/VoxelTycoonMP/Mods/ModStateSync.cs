using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Состояние модов с кодом. Такой мод (`Mod`) хранит свои данные в сейве через
/// `Write`/`Read`; пока идёт игра, они меняются только на хосте, и без передачи клиент остаётся
/// с состоянием на момент входа. Хост раз в несколько секунд снимает `Write` каждого мода (так же,
/// как игра при сохранении) и рассылает пакеты, которые изменились; клиент применяет их через
/// `Read`. Моды без состояния (чистые патчи) ничего не пишут и не рассылаются: их влияние идёт через
/// то, что мод уже синхронизирует (деньги, здания, машины и т. д.).
/// Сбой применения на клиенте отключает синхронизацию этого пака до конца сессии.</summary>
internal static class ModStateSync
{
	private const int MaxBytesPerPack = 512 * 1024;

	private const float IntervalSeconds = 5f;

	private static readonly MethodInfo WriteMethod =
		typeof(Mod).GetMethod("Write", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo ReadMethod =
		typeof(Mod).GetMethod("Read", BindingFlags.Instance | BindingFlags.NonPublic);

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal readonly Dictionary<string, ulong> SentHash = new();

		internal readonly HashSet<string> FailedKeys = new();

		internal readonly HashSet<string> OversizedKeys = new();

		// пак -> сколько раз запись состояния (Mod.Write в Capture) не удалась. Error пишется
		// только первый раз за сессию: постоянно падающий пак иначе печатал бы MpLog.Error
		// каждые IntervalSeconds до конца сессии — файл-журнал, консоль Unity и собеседник
		// при ShareLogs, у Error троттлинга нет (F1; как _snapshotFailures/F7 в ModFieldSync).
		// Каденс повторов при этом не трогаем (M-72). Накопленные повторы видны в Describe
		internal readonly Dictionary<string, int> WriteFailures = new();

		internal float LastTickAt;
	}

	private static readonly SessionData<State> Session = new();

	public static ulong HashOf(byte[] data)
	{
		unchecked
		{
			ulong hash = 14695981039346656037UL;
			foreach (byte value in data)
			{
				hash ^= value;
				hash *= 1099511628211UL;
			}
			return hash;
		}
	}

	/// <summary>Хост: раз в IntervalSeconds разослать изменившееся состояние модов.</summary>
	public static void TickHost()
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		float now = UnityEngine.Time.unscaledTime;
		if (now - Session.Current.LastTickAt < IntervalSeconds)
		{
			return;
		}
		Session.Current.LastTickAt = now;
		var changed = Capture(onlyChanged: true);
		if (changed.Count > 0)
		{
			net.Broadcast(MpJson.Serialize(ToMessage(changed)));
			MpLog.Dbg($"MOD-STATE: разослано паков: {changed.Count}");
		}
	}

	/// <summary>Хост: полное состояние только что вошедшему клиенту (поверх состояния из сейва).</summary>
	public static void SendFull(int peerKey)
	{
		try
		{
			var all = Capture(onlyChanged: false);
			if (all.Count > 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(ToMessage(all)));
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModStateSync.SendFull", swallowed);
		}
	}

	private static NetMessage ToMessage(Dictionary<string, byte[]> states)
	{
		var keys = new List<string>(states.Count);
		var data = new List<string>(states.Count);
		foreach (var pair in states)
		{
			keys.Add(pair.Key);
			data.Add(Convert.ToBase64String(pair.Value));
		}
		return new NetMessage
		{
			Type = MsgType.ModStateSync,
			ModStateKeys = keys.ToArray(),
			ModStateData = data.ToArray()
		};
	}

	private static Dictionary<string, byte[]> Capture(bool onlyChanged)
	{
		var result = new Dictionary<string, byte[]>();
		if (WriteMethod == null)
		{
			return result;
		}
		try
		{
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks())
			{
				if (pack is BasePack || pack.Directory == null || ActivePackResolver.IsMultiplayerPack(pack))
				{
					continue;
				}
				string key = ActivePackResolver.SlotKeyOf(pack.Id);
				if (Session.Current.FailedKeys.Contains(key) || Session.Current.OversizedKeys.Contains(key))
				{
					continue;
				}
				var mods = LazyManager<ModManager>.Current.GetModsForPack(pack.Id);
				if (mods == null || mods.Count == 0)
				{
					continue;
				}
				byte[] bytes;
				try
				{
					using var stream = new MemoryStream();
					using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
					{
						for (int modIndex = 0; modIndex < mods.Count; modIndex++)
						{
							WriteMethod.Invoke(mods[modIndex], new object[] { writer });
						}
					}
					bytes = stream.ToArray();
				}
				catch (Exception ex)
				{
					// без _failedKeys — как M-72 в ModFieldSync.TickHost: transient-сбой
					// записи (например, при инициализации мода) не должен отключать синхронизацию
					// состояния пака до конца сессии — снимок повторится через IntervalSeconds.
					// Сам лог — раз на пак за сессию (F1, как F7 там же): повтор каждые
					// IntervalSeconds заливал бы журнал/консоль/ShareLogs; повторы считает Describe
					NoteWriteFailure(key, pack.Title, ex);
					continue;
				}
				if (bytes.Length == 0)
				{
					continue;
				}
				if (bytes.Length > MaxBytesPerPack)
				{
					Session.Current.OversizedKeys.Add(key);
					MpLog.Error($"MOD-STATE: состояние мода {pack.Title} слишком велико ({bytes.Length} Б), не синхронизируется");
					continue;
				}
				ulong hash = HashOf(bytes);
				if (onlyChanged && Session.Current.SentHash.TryGetValue(key, out ulong previous) && previous == hash)
				{
					continue;
				}
				// Базлайн продвигаем только при broadcast-рассылке (TickHost): SendFull (onlyChanged: false)
				// доставляет блоб одному входящему пиру, и старые пиры должны получить то же состояние
				// следующим TickHost, а не ждать следующего изменения хеша.
				if (onlyChanged)
				{
					Session.Current.SentHash[key] = hash;
				}
				result[key] = bytes;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModStateSync.Capture", swallowed);
		}
		return result;
	}

	/// <summary>Клиент: применить состояние модов хоста.</summary>
	public static void Apply(NetMessage msg)
	{
		if (ReadMethod == null || msg?.ModStateKeys == null || msg.ModStateData == null)
		{
			return;
		}
		var installed = new Dictionary<string, Pack>(StringComparer.Ordinal);
		foreach (var pack in LazyManager<PackManager>.Current.GetPacks(PacksQuery.IncludeDisabled))
		{
			installed[ActivePackResolver.SlotKeyOf(pack.Id)] = pack;
		}
		int count = Math.Min(msg.ModStateKeys.Length, msg.ModStateData.Length);
		for (int i = 0; i < count; i++)
		{
			string key = msg.ModStateKeys[i];
			if (Session.Current.FailedKeys.Contains(key) || !installed.TryGetValue(key, out var pack))
			{
				continue;
			}
			try
			{
				byte[] data = Convert.FromBase64String(msg.ModStateData[i]);
				var mods = LazyManager<ModManager>.Current.GetModsForPack(pack.Id);
				if (mods == null || mods.Count == 0)
				{
					continue;
				}
				using var stream = new MemoryStream(data);
				using var reader = new StateBinaryReader(stream, leaveOpen: true);
				for (int modIndex = 0; modIndex < mods.Count; modIndex++)
				{
					ReadMethod.Invoke(mods[modIndex], new object[] { reader });
				}
			}
			catch (Exception ex)
			{
				Session.Current.FailedKeys.Add(key);
				MpLog.Error($"MOD-STATE: не удалось применить состояние мода {pack.Title}, синхронизация пака отключена: "
					+ $"{ex.InnerException?.Message ?? ex.Message}");
			}
		}
	}

	/// <summary>Сбой записи состояния пака: счётчик растёт всегда, а Error в лог идёт только
	/// первый раз за сессию — повтор каждые IntervalSeconds не должен заливать
	/// журнал/консоль/ShareLogs (F1). Формулировка «дальше тихо» — как у
	/// ModFieldSync.NoteSnapshotFailure (F7).</summary>
	private static void NoteWriteFailure(string key, string title, Exception error)
	{
		Session.Current.WriteFailures.TryGetValue(key, out int count);
		Session.Current.WriteFailures[key] = count + 1;
		if (count == 0)
		{
			MpLog.Error($"MOD-STATE: мод {title} не отдал состояние, попытка будет повторена (дальше тихо): {error.InnerException?.Message ?? error.Message}");
		}
	}

	private static string WriteFailureNote(string key)
	{
		return Session.Current.WriteFailures.TryGetValue(key, out int count) ? $", сбоев записи: {count}" : "";
	}

	/// <summary>Для отчёта сведений: у каких модов есть состояние и синхронизируется ли оно.</summary>
	public static string Describe()
	{
		var text = new StringBuilder();
		try
		{
			int stateful = 0;
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks())
			{
				if (pack is BasePack || pack.Directory == null || ActivePackResolver.IsMultiplayerPack(pack))
				{
					continue;
				}
				var mods = LazyManager<ModManager>.Current.GetModsForPack(pack.Id);
				if (mods == null || mods.Count == 0)
				{
					continue;
				}
				string key = ActivePackResolver.SlotKeyOf(pack.Id);
				// стабильно падающий по Write пак — не «состояния нет»: его сбои видны
				// счётчиком WriteFailureNote, как сбои съёмки в ModFieldSync.Describe (F1)
				string status = Session.Current.FailedKeys.Contains(key) ? "ОТКЛЮЧЕНО после сбоя"
					: Session.Current.OversizedKeys.Contains(key) ? "слишком велико, не синхронизируется"
					: Session.Current.SentHash.ContainsKey(key) ? "синхронизируется"
					: Session.Current.WriteFailures.ContainsKey(key) ? "состояние не снимается"
					: "состояния нет (чистый патч) или ещё не снималось";
				stateful++;
				text.AppendLine($"  {pack.Title}: кодовых модов {mods.Count}, {status}{WriteFailureNote(key)}");
			}
			if (stateful == 0)
			{
				text.AppendLine("  (модов с кодом нет)");
			}
		}
		catch (Exception swallowed)
		{
			text.AppendLine($"(состояние модов не собрано: {swallowed.Message})");
		}
		return text.ToString();
	}
}

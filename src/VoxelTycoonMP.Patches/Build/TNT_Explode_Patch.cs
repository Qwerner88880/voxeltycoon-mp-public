using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Взрыв TNT: клиент не взрывает сам, а шлёт просьбу хосту (нужно право сносить).
[HarmonyPatch(typeof(TNT), "Explode")]
public static class TNT_Explode_Patch
{
	public static bool Applying;

	private static bool Prefix(Xyz center, ref int radius, bool isRealExplosion,
		out UnityEngine.Random.State? __state)
	{
		__state = null;
		if (Applying || !isRealExplosion)
		{
			return true;
		}
		radius = ClampRadius(radius);
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			// В одиночной игре не трогаем общий UnityEngine.Random.
			return true;
		}
		if (net.IsHost)
		{
			// Локальный взрыв хоста стартует с того же seed, что получат клиенты
			// в ApplyTnt; Finalizer возвращает прежний Random.state после взрыва.
			__state = MiscIntents.SeedTntRandom(center.X, center.Y, center.Z, radius);
			return true;
		}
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		try
		{
			if (!Permissions.Check(Permissions.Demolish, "mp_act_demolish"))
			{
				return false;
			}
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TNTIntent,
				X = center.X,
				Y = center.Y,
				Z = center.Z,
				BuildPrice = radius
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"TNT patch failed: {ex.Message}");
		}
		return false;
	}

	[HarmonyFinalizer]
	private static Exception Finalizer(Exception __exception, UnityEngine.Random.State? __state)
	{
		if (__state.HasValue)
		{
			UnityEngine.Random.state = __state.Value;
		}
		return __exception;
	}

	private static void Postfix(Xyz center, ref int radius, bool isRealExplosion)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || Applying || !isRealExplosion)
		{
			return;
		}
		radius = ClampRadius(radius);
		// журнал — всегда на хосте (solo-краш раньше терял взрывы);
		// broadcast/летопись — только с аудиторией
		try
		{
			var message = new NetMessage
			{
				Type = MsgType.TNTIntent,
				X = center.X,
				Y = center.Y,
				Z = center.Z,
				BuildPrice = radius
			};
			// ЖУРНАЛ ХОСТ-ЛОКАЛЬНОГО ДЕЙСТВИЯ:
			// как у FlipAll — иначе взрывы самого хоста не переживали краш-реплей.
			// Реплей записи: HandleCase_TNTIntent по HostApplySide (Net==null) зовёт
			// ApplyTnt, тот взрывает без повторного бродкаста
			OperationStreams.BumpWorldSeq();
			// WorldSeq в кадр ДО сериализации — эталон TrackBuildSync: инвариант
			// свежести требует seq в каждом host-local бродкасте, не только в журнале
			TrackBuildSync.InjectWorldSeq(message, OperationStreams.WorldSeq);
			string json = MpJson.Serialize(message);
			OpJournal.Append(OperationStreams.WorldSeq, json);
			try
			{
				Chronicle.RecordHost(Chronicle.Verb.Terrain, "tnt", radius, center.X, center.Z, 0, partial: false);
				// событие пишем всегда (полная летопись уходит джойну в SendChronicleSnapshot),
				// а рассылаем — тем же гейтом аудитории, что и TNTIntent ниже
				if (net.HasAudience())
				{
					ChronicleBroadcast();
				}
			}
			catch (Exception exChron)
			{
				MpLog.Dbg($"TNT chronicle: {exChron.Message}");
			}
			if (net.HasAudience())
			{
				net.Broadcast(json);
			}
		}
			catch (Exception ex)
			{
				MpLog.Error($"TNT broadcast failed: {ex.Message}");
			}
	}

	// Потолок радиуса — тот же, что в применяющей ветке для гостей и краш-реплея
	// (MiscIntents.ApplyTnt). Инструмент растёт без предела, и взрыв самого хоста
	// радиусом больше потолка расходился с тем, что применили гости
	private static int ClampRadius(int radius)
	{
		return Math.Max(1, Math.Min(48, radius));
	}

	/// <summary>Одно событие — один бродкаст всем (клиенты применяют с дедупом по EventId).</summary>
	private static void ChronicleBroadcast()
	{
		try
		{
			long lastEventId = Chronicle.LastEventId;
			string json = Chronicle.SnapshotJsonAfter(lastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(json))
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = json
				}));
			}
		}
		catch (Exception exChron)
		{
			MpLog.Dbg($"TNT_Explode_Patch.ChronicleBroadcast failed: {exChron.Message}");
		}
	}
}

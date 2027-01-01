using System;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Электрификация рельсов: клиент шлёт хосту ОДИН пакет на выделение, хост применяет
// и рассылает его же одной записью журнала (паттерн ConveyorFlipperTool_FlipAll_Patch).
[HarmonyPatch(typeof(Rail), "set_ElectrificationMode")]
public static class Rail_SetElectrificationMode_Patch
{
	public static bool Applying;

	// Пакет одного действия. RailElectrificationTool ставит режим ЦИКЛОМ на каждый
	// рельс выделения (RailElectrificationTool.OnUpdate), и без буфера один клик по N
	// рельсам порождал N интентов — N записей журнала, N бампов WorldSeq и N бродкастов
	// (тот же анти-паттерн «N конвейеров = N одинаковых broadcast'ов», устранённый
	// в ConveyorFlipperTool_FlipAll_Patch). Наполняется буфер только из вызовов сеттера
	// вне Applying/TrackCapture.Current, а единственный такой источник — цикл инструмента
	// (применение по сети идёт под Applying, стройка — под TrackCapture, сейв читает
	// поле напрямую), поэтому сброса в OnUpdate-Postfix того же кадра достаточно.
	private static readonly List<BuildingRefDto> _pendingRefs = new();
	private static int _pendingMode;

	private static void Postfix(Rail __instance, RailElectrificationMode value)
	{
		var net = ModEntry.Net;
		// TrackCapture.Current != null — стройка электрифицированных рельсов:
		// электрификация уедет в TrackBuildConfirmed по сегментам, отдельный интент
		// на каждый рельс клиенты молча отбрасывают по неизвестному ref (лишний трафик)
		if (net == null || !net.IsActive || !net.IsHost || Applying || TrackCapture.Current != null)
		{
			return;
		}
		try
		{
			Pend(BuildCapture.RefOf(__instance), value);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Rail electrification capture failed: {ex.Message}");
		}
	}

	private static bool Prefix(Rail __instance, RailElectrificationMode value)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost || Applying || TrackCapture.Current != null)
		{
			return true;
		}
		try
		{
			if (SaveManager.LoadingMetadata != null)
			{
				return true;
			}
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (!Permissions.Check(Permissions.Electrification, "mp_act_electrify"))
			{
				return false;
			}
			Pend(BuildCapture.RefOf(__instance), value);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Rail electrification patch failed: {ex.Message}");
		}
		return false;
	}

	// Инструмент ставит всем рельсам выделения ОДИН режим; смена режима между
	// накоплениями через инструмент невозможна — страховочный досброс просто
	// не даёт смешать в одном пакете рельсы с разными режимами
	private static void Pend(BuildingRefDto railRef, RailElectrificationMode mode)
	{
		if (_pendingRefs.Count > 0 && (int)mode != _pendingMode)
		{
			FlushPending();
		}
		_pendingMode = (int)mode;
		_pendingRefs.Add(railRef);
	}

	// Один пакет на действие: хост — один бамп, одна запись журнала и одна рассылка
	// (по образцу Postfix FlipAll у конвейеров)
	internal static void FlushPending()
	{
		var refs = _pendingRefs.ToArray();
		_pendingRefs.Clear();
		var net = ModEntry.Net;
		if (refs.Length == 0 || net == null || !net.IsActive)
		{
			return;
		}
		try
		{
			if (net.IsHost)
			{
				// журнал — всегда на хосте; broadcast — с аудиторией
				var message = new NetMessage
				{
					Type = MsgType.RailElectrificationIntent,
					RailRefs = refs,
					ElectrificationMode = _pendingMode
				};
				// Хост-локальное переключение (мимо клиентского op-потока): журналируем,
				// как собственные постройки хоста — иначе краш-реплей/реконнект-реплей
				// терял электрификации, сделанные самим хостом (паттерн TrackBuildSync.Finish)
				bool hostLocal = MpOpContext.CurrentOpSeq == 0 && !ModEntry.ReplayingJournal;
				if (hostLocal)
				{
					OperationStreams.BumpWorldSeq();
					message.WorldSeq = OperationStreams.WorldSeq;
				}
				string json = MpJson.Serialize(message);
				if (hostLocal)
				{
					OpJournal.Append(OperationStreams.WorldSeq, json);
				}
				// летопись хост-локального переключения: applier (ApplyRailElectrification)
				// пишет ленту только на пути клиентской команды/реплея, а собственные
				// переключения хоста идут через этот Postfix — журнал и рассылка были,
				// а события «Electrified rail» в ленте не было. Событие пишем всегда
				// (полная летопись уходит джойну в SendChronicleSnapshot), рассылаем —
				// тем же гейтом аудитории, что и интент ниже (прецедент TNT_Explode_Patch)
				try
				{
					Chronicle.RecordHost(Chronicle.Verb.Electrified, "rail", refs.Length,
						refs[0]?.X ?? int.MinValue, refs[0]?.Z ?? int.MinValue, 0, partial: false);
					if (net.HasAudience())
					{
						ChronicleBroadcast();
					}
				}
				catch (Exception exChron)
				{
					MpLog.Dbg($"Rail electrification chronicle: {exChron.Message}");
				}
				// соло-хост (без клиентов): журнал всё равно пишем — краш-реплей
				// восстановит электрификацию; рассылка не нужна, слушателей нет
				if (net.HasAudience())
				{
					net.Broadcast(json);
				}
			}
			else
			{
				for (int offset = 0; offset < refs.Length; offset += CommandPayloadLimits.MaxRailRefsPerIntent)
				{
					int take = Math.Min(CommandPayloadLimits.MaxRailRefsPerIntent, refs.Length - offset);
					var chunk = new BuildingRefDto[take];
					Array.Copy(refs, offset, chunk, 0, take);
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.RailElectrificationIntent,
						RailRefs = chunk,
						ElectrificationMode = _pendingMode
					}));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Rail electrification broadcast failed: {ex.Message}");
		}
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
			MpLog.Dbg($"Rail_SetElectrificationMode_Patch.ChronicleBroadcast failed: {exChron.Message}");
		}
	}

	// Сброс буфера кадром инструмента: цикл сеттеров живёт внутри OnUpdate, postfix
	// выполняется сразу после него — пакет уходит одним сообщением на клик.
	// Каждый кадр без клика буфер пуст — ранний выход.
	[HarmonyPatch(typeof(RailElectrificationTool), "OnUpdate")]
	public static class RailElectrificationTool_OnUpdate_Patch
	{
		private static void Postfix()
		{
			if (_pendingRefs.Count > 0)
			{
				FlushPending();
			}
		}
	}
}

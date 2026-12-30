using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Клиентский оффер: HandleOffer (запрос передачи у хоста), HandleSaveMatched (вход без передачи).
public partial class SaveSync
{
	private static string CacheMetaPath => Path.Combine(SaveManager.SavesDirectory, "mp_cache_meta.json");

	/// <summary>Кэш-мета «мгновенного» реконнекта: без файла клиент с кэш-копией после
	/// рестарта игры получал бы полную передачу (слоты AppDomain умирают). Сейчас no-op:
	/// клиентский кэш отключён (MultiplayerState.ClientCacheEnabled = false) — файл
	/// никогда не пишется. Единственный вызов — CacheForInstantReconnect
	/// (SaveSync.Receive.cs), сам закрыт тем же флагом.</summary>
	private static void PersistCacheMetaToDisk()
	{
		if (!MultiplayerState.ClientCacheEnabled)
		{
			return;
		}
		try
		{
			if (string.IsNullOrEmpty(MultiplayerState.CachedSaveFilename) || MultiplayerState.CachedSaveWorldSeq <= 0)
			{
				return;
			}
			string json = JsonConvert.SerializeObject(new
			{
				filename = MultiplayerState.CachedSaveFilename,
				worldSeq = MultiplayerState.CachedSaveWorldSeq,
				hash = MultiplayerState.CachedSaveHash
			});
			File.WriteAllText(CacheMetaPath, json);
			MpLog.Dbg($"REJOIN-CACHE meta persisted: {MultiplayerState.CachedSaveFilename} seq={MultiplayerState.CachedSaveWorldSeq}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SaveSync.PersistCacheMetaToDisk failed: {ex.Message}");
		}
	}

	private void HandleOffer(NetMessage msg)
	{
		// моды: ДО скачивания мира сверяем манифест хоста с установленными — с чужим набором
		// мир всё равно разойдётся. Экспортная копия идёт уже вошедшему клиенту: его не касается
		bool isExportOffer = msg.SaveIsExport && msg.Type == MsgType.HostSaveFileOffer;
		if (!isExportOffer)
		{
			MultiplayerState.HostWorldCheck = msg.WorldCheck;
			NoteHostVersions(msg);
			var modReport = ModCompatibility.Check(msg.ModManifest);
			if (!modReport.Ok)
			{
				RejectJoinForMods(modReport);
				return;
			}
		}
		// bulk подключаем сразу с оффером: к моменту первых чанков он уже поднят,
		// и первая же передача идёт по выделенному каналу (TransferStart — запасной вызов, идемпотентный)
		SteamSnsTransport.ConnectBulk(_net);
		MultiplayerState.StatusText = MpStrings.Get("mp_ss_loading_named", msg.SaveDisplayName, FormatSize(msg.SaveSize));
		MultiplayerState.Progress = 0;
		StatusMessages.Enqueue(MpStrings.Get("mp_sm_sharing", msg.SaveDisplayName, FormatSize(msg.SaveSize)));
		ResetIncomingTransfer();
		_incoming = new MemoryStream();
		_expectedChunkIndex = 0;
		_incomingChunkCount = 0;
		_loggedDropCancelled = false;
		_loggedDropStale = false;
		_incomingAttemptId = MultiplayerState.JoinAttemptId;
		_incomingIsExport = isExportOffer;
		MultiplayerState.ProgressBytes = 0;
		MultiplayerState.TotalBytes = Math.Max(0, msg.CompressedSize > 0 ? msg.CompressedSize : msg.SaveSize);
		MultiplayerState.LastProgressAt = Time.realtimeSinceStartup;
		// состояние меняется ПОСЛЕ сброса Progress и LastProgressAt: за входом следит другой поток
		// (JoinWatch). Увидев «получаю мир» со старым Progress = -1, он считал передачу сорванной,
		// рвал живую связь, и хост отказывал запросу мира по новому соединению — ещё без Hello
		// экспортная копия приходит УЖЕ готовому клиенту (State=Ready): без условия
		// клиент демотился в ReceivingCheckpoint навсегда — pump переставал отдавать
		// Inbox главному потоку, и все игровые сообщения парковались насмерть
		if (!isExportOffer && SessionController.Role == SessionRole.Client)
		{
			SessionController.Transition(SessionRole.Client, SessionState.ReceivingCheckpoint, "offer");
		}
		_incomingFilename = msg.SaveFilename;
		_incomingHash = msg.SaveHash;
		_incomingCompressed = msg.SaveCompressed;
		_incomingWorldSeq = msg.WorldSeq;
		// Кэш клиента отключён (MultiplayerState.ClientCacheEnabled = false): мир всегда
		// передаётся (целиком или недостающими кусками) — SaveRequest БЕЗ WorldSeq (с WorldSeq при точном совпадении seq хост
		// ответил бы SaveMatched без передачи — см. SendFile)
		string heldBlocks = isExportOffer ? null : TakeHeldBlocks(msg);
		if (heldBlocks != null)
		{
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_resume", _pieces.HeldPercent));
		}
		_net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.SaveRequest,
			SaveFilename = msg.SaveFilename,
			HeldBlocks = heldBlocks
		}));
	}

	/// <summary>Вход отклонён из-за модов или файлов игры: список в окне, соединение закрывается.</summary>
	private void RejectJoinForMods(ModCompatibility.Report report)
	{
		MpLog.Error($"MODS: вход отклонён: не хватает [{string.Join(", ", report.Missing)}], версии отличаются "
			+ $"[{string.Join(", ", report.Different)}], файлы игры отличаются [{string.Join(", ", report.GameFiles)}], игра хоста {report.HostGame ?? "?"} / у вас {report.LocalGame ?? "?"}");
		MultiplayerState.StatusText = MpStrings.Get(report.OnlyGameFiles ? "mp_files_status" : "mp_mods_status");
		MultiplayerState.RunOnMainThread(() =>
		{
			ModCompatibility.ShowProblem(report);
			try
			{
				_net.Stop();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SaveSync.RejectJoinForMods", swallowed);
			}
		});
	}

	private void HandleSaveMatched(NetMessage msg)
	{
		try
		{
			string saveFilename = msg.SaveFilename;
			string savePath = Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(saveFilename));
			if (!File.Exists(savePath) && !string.IsNullOrEmpty(MultiplayerState.CachedSaveFilename))
			{
				// кэш мог остаться под сетевым именем — грузим его
				string cachedPath = Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(MultiplayerState.CachedSaveFilename));
				if (File.Exists(cachedPath))
				{
					savePath = cachedPath;
					MpLog.Info($"SaveMatched: using cache copy {MultiplayerState.CachedSaveFilename}");
				}
			}
			if (!File.Exists(savePath))
			{
				MpLog.Error($"SaveMatched: local file not found: {savePath}");
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_no_local_copy");
				MultiplayerState.Progress = -1;
				return;
			}
			MpLog.Info($"SaveMatched: INSTANT loading local copy: {saveFilename}");
			MultiplayerState.StatusText = MpStrings.Get("mp_ss_instant");
			MultiplayerState.Progress = 100;
			// Пара имя+хеш — про ОДИН файл: тот, что сейчас захешируем и грузим (savePath).
			// При фолбэке на кэш-копию имя слота хоста разводило её с хешем копии
			// на два разных файла (как в FinishIncoming: имя = локальный загружаемый файл)
			MultiplayerState.LastMpSaveFilename = Path.GetFileName(savePath);
			MultiplayerState.LastMpSaveHash = ComputeHash(File.ReadAllBytes(savePath));
			// Грузим файл, чьё существование проверили (savePath): QueueLoad читает метаданные
			// по имени в SavesDirectory, и имя хоста при фолбэке на кэш-копию давало
			// File.Exists=false → мгновенный вход молча не происходил
			QueueLoad(Path.GetFileName(savePath));
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleSaveMatched failed: {ex}");
		}
	}

	private long _lastOfferWorldSeq;
}

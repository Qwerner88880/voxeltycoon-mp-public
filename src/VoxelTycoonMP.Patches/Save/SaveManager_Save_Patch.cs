using System;
using System.IO;
using HarmonyLib;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Клиент не сохраняет мир локально (кроме разового сохранения в кэш для быстрого повторного входа).
[HarmonyPatch(typeof(SaveManager), "Save")]
public static class SaveManager_Save_Patch
{
	/// <summary>Разовый обход блокировки клиентских сейвов: сохранение сошедшегося
	/// мира в кэш-слот после реконнекта (каждый следующий заход — мгновенный).
	/// Сейчас мёртв: единственный писатель true — TryConvergedClientCacheSave
	/// (ModEntry.ClientSession.cs), сам закрыт тем же флагом
	/// MultiplayerState.ClientCacheEnabled = false, поэтому «!AllowClientCacheSave»
	/// в Prefix вечно истинно — клиентский сейв блокируется всегда. Поле, проверка и
	/// сброс не удаляются: на них ссылается выключенная ветка в ModEntry (должна
	/// компилироваться), а перевключение кэша одним const оживит обход без правок здесь.</summary>
	public static bool AllowClientCacheSave;

	private static bool Prefix(ref bool __state)
	{
		try
		{
			if (ModeMigration.RollbackPending)
			{
				// мир наполовину преобразован и ждёт перезагрузки из чекпоинта: ручное
				// сохранение записало бы его в любой слот и объявило бы «проверенным»
				MpLog.Error("SAVE-BLOCKED: a rolled back mode change is pending — the world is not saved");
				ModEntry.NotifyStatic(MpStrings.Get("mp_save_unavailable_rollback"));
				return false;
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost && !AllowClientCacheSave)
			{
				MpLog.Info("SAVE-BLOCKED: клиент не сохраняет локально (мир ведёт хост)");
				ModEntry.NotifyStatic(MpStrings.Get("mp_save_unavailable_client"));
				return false;
			}
			AllowClientCacheSave = false;
			__state = SaveFileGate.EnterSave();
		}
		catch (Exception ex)
		{
			// сбой проверки ≠ отмена ручного сейва соло/хоста — та же политика, что у
			// Autosave-префикса («сбой префикса ≠ отмена автосейва»); гасим только клиенту
			MpLog.Error($"PREFIX-FAIL Save: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
		return true;
	}

	// и после сбоя записи: иначе фоновые читатели файла ждали бы вечно
	private static void Finalizer(bool __state)
	{
		SaveFileGate.ExitSave(__state);
	}

	private static void Postfix(ExtendedSaveMetadata __result)
	{
		// Гостевой снимок для передачи пишется вторым синхронным SaveManager.Save
		// под TransferPrivacy.Active: это не проверенный сейв партии, не точка
		// журнала операций и не новая мета — только файл для отправки (VT205-01).
		if (TransferPrivacy.Active)
		{
			return;
		}
		// одноразовая урезанная копия для передачи: не «проверенный сейв», не в метаданные
		// партии и не точка усечения журнала; предсжатие нужно и ей
		if (TerrainTrim.Active)
		{
			PrecompressAfterHostSave(__result?.Filename);
			return;
		}
		RecordVerified(__result);
		// журнал принадлежит последнему сохранению мира (OnWorldSaved)
		OnWorldSaved(__result?.Filename);
		// Taint-гейт — симметрия с Autosave-постфиксом: сейв испорченного мира не точка
		// фиксации авторств (частичную мутацию не запекаем в мету)
		try
		{
			var net = ModEntry.Net;
			// фиксируем авторства в мете сейва и при ОБЫЧНОМ сейве хоста: раньше
			// MarkSaved вызывался только при передаче сейва клиенту — после
			// автосейва/выхода авторства последних построек терялись, и в
			// PersonalAuthorshipOnly они навсегда становились «чужими»
			if (net != null && net.IsActive && net.IsHost && __result != null && !MpTaint.Active && !string.IsNullOrEmpty(__result.Filename))
			{
				MpMeta.MarkSaved(__result.Filename);
			}
		}
		catch (Exception exTrunc)
		{
			MpLog.Dbg($"SaveManager_Save_Patch.Postfix failed: {exTrunc.Message}");
		}
		PrecompressAfterHostSave(__result?.Filename);
	}

	// После успешной записи мира (ручное сохранение, автосейв, сохранение партии) журнал
	// принадлежит этому сейву: операции после него пишутся уже в его журнал. Чекпоинт
	// смены режима — резервная копия, а не точка продолжения: во время миграции журнал
	// не трогается. Гость мир не сохраняет; испорченный мир — не точка продолжения
	internal static void OnWorldSaved(string filename)
	{
		if (string.IsNullOrEmpty(filename) || MpTaint.Active || ModeMigration.IsRunning)
		{
			return;
		}
		OpJournal.AfterSave(filename);
	}

	internal static void PrecompressAfterHostSave(string filename)
	{
		// сжатие держало чекпоинт открытым, он не удалялся и оставался в списке сохранений
		if (ModeMigration.IsCheckpoint(filename))
		{
			return;
		}
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost)
			{
				var hostSaveSync = ModEntry.HostSaveSync;
				if (hostSaveSync != null && !string.IsNullOrEmpty(filename))
				{
					hostSaveSync.PrecompressSaveAsync(Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(filename)));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SaveManager_Save_Patch.PrecompressAfterHostSave failed: {ex.Message}");
		}
	}

	private static void RecordVerified(ExtendedSaveMetadata meta)
	{
		if (meta != null && !MpTaint.Active && !string.IsNullOrEmpty(meta.Filename))
		{
			MultiplayerState.LastVerifiedSave = meta.Filename;
		}
	}
}

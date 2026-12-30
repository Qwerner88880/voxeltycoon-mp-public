using System;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Сохранение мира в слот, из которого он был загружен (или в новый слот партии).
public static class MpWorldSave
{
	private sealed class State
	{
		public string SlotFilename;

		public string SlotName;
	}

	private static readonly WorldData<State> World = new();

	public static string CurrentSlotFilename => World.Current.SlotFilename;

	private static bool IsMigrationCheckpointName(string name)
	{
		return !string.IsNullOrEmpty(name)
			&& name.StartsWith("vtmp-migration-checkpoint-", StringComparison.Ordinal);
	}

	public static void CaptureLoadOrigin()
	{
		try
		{
			var loadingMetadata = SaveManager.LoadingMetadata;
			if (loadingMetadata != null && !string.IsNullOrEmpty(loadingMetadata.Filename))
			{
				World.Current.SlotFilename = CanonicalizeSlotFilename(loadingMetadata.Filename);
				World.Current.SlotName = loadingMetadata.Name;
				if (IsMigrationCheckpointName(World.Current.SlotName))
				{
					// SaveCheckpoint сохранялся под именем файла, и это имя попадало в
					// CurrentSaveMetadata.Name. После миграции реальный слот получал
					// «имя» удалённого чекпоинта; вычищаем его при загрузке.
					World.Current.SlotName = "Multiplayer";
				}
				MpLog.Info($"WORLDSAVE slot from load origin: {World.Current.SlotFilename} '{World.Current.SlotName}'");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WORLDSAVE capture origin failed: {ex.Message}");
		}
	}

	public static void Reset()
	{
		World.Reset();
	}

	public static ExtendedSaveMetadata Save(string fallbackName)
	{
		// мир, оставшийся наполовину преобразованным после отката смены режима (из него
		// идёт или не состоялась перезагрузка из чекпоинта): запись закрыла бы в слот
		// партии домиграционный оригинал. Проверка стоит в единственном писателе слота:
		// её проходят и сохранение по запросу, и автосейв мода, и снимок при входе гостя.
		// Сбой — исключением: вызывающие и так считают его неудачной записью
		if (ModeMigration.RollbackPending)
		{
			throw new InvalidOperationException("world save refused: a rolled back mode change is pending");
		}
		if (string.IsNullOrEmpty(World.Current.SlotFilename))
		{
			string worldInstanceId = MultiplayerState.WorldInstanceId;
			string slotSuffix = string.IsNullOrEmpty(worldInstanceId)
				? Guid.NewGuid().ToString("N").Substring(0, 8)
				: (worldInstanceId.Length >= 8 ? worldInstanceId.Substring(0, 8) : worldInstanceId);
			World.Current.SlotFilename = CanonicalizeSlotFilename($"mp_{slotSuffix}");
			MpLog.Info($"WORLDSAVE minted new slot: {World.Current.SlotFilename} (new world)");
		}
		if (string.IsNullOrEmpty(World.Current.SlotName))
		{
			try
			{
				World.Current.SlotName = LazyManager<CurrentSaveMetadata>.Current.Name;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MpWorldSave.Save failed: {ex.Message}");
			}
			if (string.IsNullOrEmpty(World.Current.SlotName))
			{
				World.Current.SlotName = string.IsNullOrEmpty(fallbackName) ? "Multiplayer" : fallbackName;
			}
			else if (IsMigrationCheckpointName(World.Current.SlotName))
			{
				// После SaveCheckpoint CurrentSaveMetadata.Name = имя чекпоинта.
				// Не переносим его в только что созданный реальный слот.
				World.Current.SlotName = string.IsNullOrEmpty(fallbackName) ? "Multiplayer" : fallbackName;
			}
		}
		var metadata = SaveManager.Save(World.Current.SlotName, World.Current.SlotFilename);
		// Слот существует уже после первого успешного сохранения партии (в т.ч. снимка при
		// входе гостя). Пишем его в resume сразу, а не только при чистом выходе: иначе
		// падение/убийство процесса оставляло мир без кнопки «Вернуться в партию».
		if (metadata != null && SessionController.Role == SessionRole.Host)
		{
			ModEntry.PersistResumeSlot();
			BackUpParty(metadata.Filename);
		}
		return metadata;
	}

	private static void BackUpParty(string slotFilename)
	{
		if (!MpSettings.Data.PartyBackups || MpTaint.Active)
		{
			return;
		}
		try
		{
			PartyBackups.AfterPartySaved(slotFilename, SaveManager.SavesDirectory, BackupsDirectory);
		}
		catch (Exception ex)
		{
			// партия сохранена; запасная копия не должна превратить это в сбой сохранения
			MpLog.Error($"PARTY-BACKUP was not started: {ex.Message}");
		}
	}

	// прогон стенда не пишет в папку настоящих копий игрока
	public static string BackupsDirectory => $"{(LiveTest.Active ? LiveTest.RunDirectory : MpSettings.Directory)}/backups";

	// Единый формат имени слота — всегда с расширением «.sav»: так его отдаёт игра
	// (LoadingMetadata.Filename после Path.ChangeExtension, game_full SaveManager.cs:154)
	// и в этом же формате живут LastVerifiedSave и имена файлов в SaveSync. Без этого
	// свежесминуточный слот «mp_X» и захваченный при загрузке «mp_X.sav» порождали
	// разные ключи меты партии (<имя>.mpmeta.json) до и после перезагрузки мира.
	private static string CanonicalizeSlotFilename(string filename)
	{
		return string.IsNullOrEmpty(filename) || filename.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)
			? filename
			: $"{filename}.sav";
	}
}

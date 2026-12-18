using System;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Сохранение мира в слот, из которого он был загружен (или в новый слот партии).
public static class MpWorldSave
{
	private static string _slotFilename;

	private static string _slotName;

	public static string CurrentSlotFilename => _slotFilename;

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
				_slotFilename = CanonicalizeSlotFilename(loadingMetadata.Filename);
				_slotName = loadingMetadata.Name;
				if (IsMigrationCheckpointName(_slotName))
				{
					// SaveCheckpoint сохранялся под именем файла, и это имя попадало в
					// CurrentSaveMetadata.Name. После миграции реальный слот получал
					// «имя» удалённого чекпоинта; вычищаем его при загрузке.
					_slotName = "Multiplayer";
				}
				MpLog.Info($"WORLDSAVE slot from load origin: {_slotFilename} '{_slotName}'");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WORLDSAVE capture origin failed: {ex.Message}");
		}
	}

	public static void Reset()
	{
		_slotFilename = null;
		_slotName = null;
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
		if (string.IsNullOrEmpty(_slotFilename))
		{
			string worldInstanceId = MultiplayerState.WorldInstanceId;
			string slotSuffix = string.IsNullOrEmpty(worldInstanceId)
				? Guid.NewGuid().ToString("N").Substring(0, 8)
				: (worldInstanceId.Length >= 8 ? worldInstanceId.Substring(0, 8) : worldInstanceId);
			_slotFilename = CanonicalizeSlotFilename($"mp_{slotSuffix}");
			MpLog.Info($"WORLDSAVE minted new slot: {_slotFilename} (new world)");
		}
		if (string.IsNullOrEmpty(_slotName))
		{
			try
			{
				_slotName = LazyManager<CurrentSaveMetadata>.Current.Name;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MpWorldSave.Save failed: {ex.Message}");
			}
			if (string.IsNullOrEmpty(_slotName))
			{
				_slotName = string.IsNullOrEmpty(fallbackName) ? "Multiplayer" : fallbackName;
			}
			else if (IsMigrationCheckpointName(_slotName))
			{
				// После SaveCheckpoint CurrentSaveMetadata.Name = имя чекпоинта.
				// Не переносим его в только что созданный реальный слот.
				_slotName = string.IsNullOrEmpty(fallbackName) ? "Multiplayer" : fallbackName;
			}
		}
		var metadata = SaveManager.Save(_slotName, _slotFilename);
		// Слот существует уже после первого успешного сохранения партии (в т.ч. снимка при
		// входе гостя). Пишем его в resume сразу, а не только при чистом выходе: иначе
		// падение/убийство процесса оставляло мир без кнопки «Вернуться в партию».
		if (metadata != null && SessionController.Role == SessionRole.Host)
		{
			ModEntry.PersistResumeSlot();
		}
		return metadata;
	}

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

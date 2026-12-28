using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using VoxelTycoon;
using VoxelTycoon.Modding;
using VoxelTycoon.SceneControl;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Только MpLiveTest. Воспроизводит СОСТОЯНИЕ осиротевшего ModManager, а не причину его
// появления у игроков: во время выгрузки старого мира обращается к LazyManager<ModManager>.Current,
// затем явно оставляет менеджер живым в статике с мёртвым UpdateBehaviour (OnDestroyAction
// обнулён на время уничтожения GameObject, потом возвращается для последующего Revive).
internal static class OrphanManagerProbe
{
	private const int FramesToCheck = 5;

	internal static bool Arm(string autoSave)
	{
		try
		{
			var manager = LazyManager<ModManager>.Current;
			UpdateBehaviour behaviour = MoveToFreshBehaviour(manager);
			if (behaviour == null)
			{
				MpLog.Error("ORPHAN-MISSED: у текущего ModManager нет UpdateBehaviour");
				return false;
			}
			Action original = behaviour.OnDestroyAction;
			string auto = string.IsNullOrWhiteSpace(autoSave) ? null : autoSave;
			behaviour.OnDestroyAction = () => OnWorldManagerDestroyed(manager, original, auto);
			MpLog.Info($"ORPHAN-ARMED auto={(auto ?? "-")} frames={FramesToCheck}");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ORPHAN-MISSED: ловушка не установлена: {ex.Message}");
			return false;
		}
	}

	private static void OnWorldManagerDestroyed(ModManager oldManager, Action original, string auto)
	{
		try
		{
			try
			{
				original?.Invoke();
			}
			catch (Exception ex)
			{
				MpLog.Error($"ORPHAN: исходное действие выгрузки упало: {ex.Message}");
			}
			var manager = LazyManager<ModManager>.Current;
			if (ReferenceEquals(manager, oldManager))
			{
				MpLog.Error("ORPHAN-MISSED: после выгрузки LazyManager вернул прежний менеджер");
				return;
			}
			UpdateBehaviour behaviour = MoveToFreshBehaviour(manager);
			if (behaviour == null)
			{
				MpLog.Error("ORPHAN-MISSED: у нового менеджера нет UpdateBehaviour");
				return;
			}
			Action cleanup = behaviour.OnDestroyAction;
			behaviour.OnDestroyAction = null;
			UnityEngine.Object.Destroy(behaviour.gameObject);
			// сейчас уходит старая сцена: её сопрограмма умерла бы вместе с ней
			UnityAction<Scene, LoadSceneMode> onLoaded = null;
			onLoaded = (scene, mode) =>
			{
				SceneManager.sceneLoaded -= onLoaded;
				SceneController.Current.StartCoroutine(Watch(manager, behaviour, cleanup, auto));
			};
			SceneManager.sceneLoaded += onLoaded;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ORPHAN-MISSED: сирота не создана: {ex.Message}");
		}
	}

	private static IEnumerator Watch(ModManager manager, UpdateBehaviour behaviour, Action cleanup, string auto)
	{
		// Loaded игра ставит сразу после OnGameStarted модов: раньше мод нового мира ещё не
		// зарегистрирован, а 30 кадров до оживления отсчитываются от этого же места
		while (!SceneController.Current.Loaded)
		{
			yield return null;
		}
		// GameObject уже уничтожен; возвращаем действие на управляемом объекте, чтобы
		// последующий ModManagerGuard.Revive перенёс его на живой UpdateBehaviour.
		if (!ReferenceEquals(behaviour, null))
		{
			behaviour.OnDestroyAction = cleanup;
		}
		for (int frame = 1; frame < FramesToCheck; frame++)
		{
			yield return null;
		}
		var current = LazyManager<ModManager>.Current;
		bool same = ReferenceEquals(current, manager);
		bool dead = behaviour == null;
		if (!same || !dead)
		{
			MpLog.Error($"ORPHAN-MISSED: same={(same ? 1 : 0)} behaviourDead={(dead ? 1 : 0)}");
			yield break;
		}
		MpLog.Info($"ORPHAN-ACTIVE manager={manager.GetHashCode():x8} same=1 behaviour=destroyed");
		if (string.IsNullOrEmpty(auto))
		{
			yield break;
		}
		LiveTest.NoteWorldStart();
		MpLog.Info($"LIVETEST: world role={LiveTest.Role} — started (life {LiveTest.Life})");
		string error = LiveTest.LoadWorldByName(auto);
		if (error != null)
		{
			MpLog.Error($"ORPHAN-MISSED: мир C '{auto}' не загружен: {error}");
		}
	}

	// Повторно использует штатный Revive из ModManagerGuard (он уже умеет через своё поле
	// Behaviour снять действия со старого объекта и отдать их новому). Новый объект нам и
	// нужен: его OnDestroyAction оборачиваем/обнуляем, без собственного отражения.
	private static UpdateBehaviour MoveToFreshBehaviour(ModManager manager)
	{
		UpdateBehaviour fresh = null;
		if (!ModManagerGuard.Revive(manager, name => fresh = UpdateBehaviour.Create(name)))
		{
			return null;
		}
		return fresh;
	}
}

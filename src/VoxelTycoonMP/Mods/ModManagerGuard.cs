using System;
using System.Collections;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Modding;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Менеджер модов игры живёт в статике, а кадры и выгрузку получает от объекта сцены. Если к
// менеджеру обратились, пока старый мир выгружался, он пересоздаётся с объектом, который уходит
// вместе со старой сценой: следующий мир регистрирует моды и запускает их, но OnUpdate не приходит
// ни разу. Сеть при этом поднята, а сообщения никто не разбирает — хост через 30 с отключал гостя,
// гость оставался один в своей копии мира. В логах игроков за 26.12.2026 так молчала каждая
// повторная загрузка мира, пока стоял сторонний мод «ограничение роста города», и ни одна без него.
internal static class ModManagerGuard
{
	// мир столько кадров уже рисуется, а OnUpdate мода не пришёл ни разу
	internal const int FramesToWait = 30;

	private static readonly FieldInfo BehaviourField = typeof(LazyManager<ModManager>)
		.GetField("<Behaviour>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);

	internal static bool Bound => BehaviourField != null;

	/// <summary>Сопрограмма живой сцены: ждёт первый кадр мода, не дождалась — оживляет менеджер.</summary>
	internal static IEnumerator Watch(Func<bool> updatesSeen, Action revive)
	{
		for (int frame = 0; frame < FramesToWait; frame++)
		{
			yield return null;
			if (updatesSeen())
			{
				yield break;
			}
		}
		revive();
	}

	internal static void ReviveCurrent()
	{
		try
		{
			bool revived = Revive(LazyManager<ModManager>.Current, UpdateBehaviour.Create);
			MpLog.Info(revived
				? "MODMANAGER: игра не вызывала кадры модов после загрузки мира — менеджер модов оживлён"
				: "MODMANAGER: кадры модов не идут, оживить менеджер не удалось");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ModManagerGuard.ReviveCurrent failed: {ex.Message}");
		}
	}

	/// <summary>Переносит работу менеджера на новый объект текущей сцены. У прежнего действия снимаются:
	/// если он всё-таки жив, кадры не должны пойти дважды.</summary>
	internal static bool Revive(ModManager manager, Func<string, UpdateBehaviour> create)
	{
		if (BehaviourField?.GetValue(manager) is not UpdateBehaviour old)
		{
			return false;
		}
		var fresh = create(nameof(ModManager));
		fresh.OnUpdateAction = old.OnUpdateAction;
		fresh.OnLateUpdateAction = old.OnLateUpdateAction;
		fresh.OnDrawGizmosAction = old.OnDrawGizmosAction;
		fresh.OnApplicationFocusAction = old.OnApplicationFocusAction;
		fresh.OnDestroyAction = old.OnDestroyAction;
		old.OnUpdateAction = null;
		old.OnLateUpdateAction = null;
		old.OnDrawGizmosAction = null;
		old.OnApplicationFocusAction = null;
		old.OnDestroyAction = null;
		BehaviourField.SetValue(manager, fresh);
		return true;
	}
}

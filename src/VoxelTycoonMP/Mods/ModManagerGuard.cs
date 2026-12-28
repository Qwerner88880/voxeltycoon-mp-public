using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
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

	// В общем файле для двух версий игры в списках стоит не ModEntry, а оболочка загрузчика
	private const string ShellTypeName = "VoxelTycoonMP.Loader.VersionedModEntry";

	private static readonly FieldInfo BehaviourField = typeof(LazyManager<ModManager>)
		.GetField("<Behaviour>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo ModsField = ListField("_mods");

	private static readonly FieldInfo PackOfModField = ListField("_modToPackId");

	private static readonly FieldInfo ModsOfPackField = ListField("_packIdToMods");

	internal static bool Bound => BehaviourField != null && ModsField != null && PackOfModField != null && ModsOfPackField != null;

	private static FieldInfo ListField(string name)
	{
		return typeof(ModManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
	}

	/// <summary>Менеджер, осиротевший в прошлом мире, приходит в новый со старым экземпляром мода в
	/// списках: сейв читался дважды (второе чтение падало и стирало компании и номер мира), а запуск и
	/// кадры шли обоим. Игра вносит новый экземпляр после его Initialize, поэтому всё, что здесь
	/// найдено, — из прошлого мира. Deinitialize ему не звать: он остановил бы сеть текущего входа.</summary>
	internal static List<Mod> DropPreviousCopies(Mod current)
	{
		try
		{
			var dropped = DropPreviousCopies(LazyManager<ModManager>.Current, current);
			if (dropped.Count > 0)
			{
				MpLog.Info($"MODMANAGER: убран экземпляр мода из прошлого мира ({dropped.Count})");
			}
			return dropped;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ModManagerGuard.DropPreviousCopies failed: {ex.Message}");
			return new List<Mod>();
		}
	}

	internal static List<Mod> DropPreviousCopies(ModManager manager, Mod current)
	{
		var mods = (List<Mod>)ModsField.GetValue(manager);
		var packs = (Dictionary<Mod, PackId>)PackOfModField.GetValue(manager);
		var byPack = (LazyDictionary<PackId, List<Mod>>)ModsOfPackField.GetValue(manager);
		var previous = mods.FindAll(mod => mod != current
			&& (mod.GetType() == current.GetType() || mod.GetType().FullName == ShellTypeName));
		foreach (var mod in previous)
		{
			mods.Remove(mod);
			packs.Remove(mod);
			foreach (var list in byPack.Values)
			{
				list.Remove(mod);
			}
		}
		return previous;
	}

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

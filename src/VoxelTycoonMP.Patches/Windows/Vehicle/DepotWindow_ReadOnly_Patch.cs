using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Чужое депо нельзя переименовать.
// OnUpdate, а не Initialize/InitializeFrame: InitializeFrame бежит ДО Initialize(location) —
// Location в ней ещё null, и защита была мёртвым кодом (паттерн StationWindow_ReadOnly «Prepare»);
// Initialize звался бы лишь раз за сеанс — DepotWindow переиспользуется через FindWindow без
// повторного Initialize, и окно, открытое до миграции coop→separate, оставалось бы с живым
// rename-контролем ставшего чужим депо. Кадровая переоценка (OnUpdate тикает у видимого окна,
// UIManager.Update → Frame.UpdateInternal) закрывает и миграцию, и поздний привоз владения —
// тем же приёмом, каким Refresh бейджа обновляет владельца живого окна (DepotWindow_OwnerBadge_Patch).
// Первая проверка — на первом же тике после ShowFor (показ окна синхронен Initialize), так что
// ранняя защита не теряется. DisableRenameEditing сносит Button/ClickableDecorator/TooltipTarget
// безвозвратно: обратный поворот separate→coop оставит заголовок некликабельным — это лишь
// строже read-only, расхождения с хостом не создаёт.
[HarmonyPatch(typeof(DepotWindow), "OnUpdate")]
public static class DepotWindow_ReadOnly_Patch
{
	private static void Postfix(DepotWindow __instance)
	{
		try
		{
			// кадровый путь: без клиента в separate выходим до чтения Location
			if (!ForeignReadOnly.Active)
			{
				return;
			}
			var owner = __instance.Location?.Depot.OrNull()?.Company;
			if (ForeignReadOnly.IsForeign(owner))
			{
				ForeignReadOnly.DisableRenameEditing(__instance);
			}
		}
		catch (Exception ex)
		{
			// Postfix тикает каждый кадр открытого окна: повторные сбои глушатся Swallowed
			MpLog.Swallowed("DepotWindow_ReadOnly_Patch.Postfix", ex);
		}
	}
}

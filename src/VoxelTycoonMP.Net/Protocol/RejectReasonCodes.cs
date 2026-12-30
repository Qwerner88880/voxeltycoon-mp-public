using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Числовые коды причин отказа для передачи по сети и обратно в строковые id (по id берётся перевод).
public static class RejectReasonCodes
{
	// Terrain/Electrification — отдельные права, отдельные коды отказа (не переиспользуем
	// no_rights_buildings/no_rights_tracks, иначе клиент не отличит, какое именно право закрыто)

	private static readonly string[] _ids = new string[]
	{
		null, "not_enough_money", "tow_invalid", "tow_vehicle_not_found", "tow_depot_not_found", "loan_limit_reached", "no_rights",
		"no_rights_other_company", "no_company_assignment", "conveyor_flip_failed",
		"unknown_item", "build_affected_foreign_neighbor", "track_occupied", "owner_pending", "owner_damaged", "no_rights_tracks",
		"no_rights_demolish", "no_rights_vehicles", "no_rights_buildings", "no_lab",
		"no_region", "no_money_region", "no_money_terrain", "apply_error", "route_apply_error", "track_apply_error", "build_apply_failed",
		"client_apply_failed", "terrain_intent_empty", "terrain_price_invalid",
		"terrain_apply_error", "terrain_flatten_incomplete", "demolish_partial", "obstacles_incomplete", "prep_incomplete",
		"vehicle_enable_failed", "purchase_partial", "purchase_failed", "consist_edit_failed", "route_edit_failed",
		"lab_research_error", "region_unlock_error", "segment_remove_failed", "segment_build_failed", "connector_no_storage",
		"storage_item_unknown", "storage_item_not_available", "connector_register_failed", "connector_lost_binding",
		"bridge_foreign_support",
		"terrain_foreign_support", "region_no_license", "device_recipe_unknown", "device_recipe_mismatch", "device_recipe_locked",
		"device_not_found", "device_connection_not_found", "device_swap_mismatch", "station_size_out_of_range", "hq_upgrade_not_available",
		"defer_timeout", "no_rights_terrain", "no_rights_electrification", "already_licensed", "no_rights_research",
		"no_rights_region_license", "route_task_ownership_check_failed", "route_tasks_unresolved", "signal_not_allowed_here",
		"signal_ownership_check_failed",
		"wire_ownership_check_failed",
		// Новые id — только В КОНЕЦ и только реально используемые причины отказов из
		// MpOpContext.Reject/RejectApply/NotePartialApply — и литералами, и через переменные
		// (каждый обязан иметь ключ в MpStrings._reasonIdToKey с RU и EN вариантами):
		// индекс в массиве = числовой код причины на проводе (NetMessage.RejectReason в акке
		// OperationResult), вставка в середину меняет смысл уже назначенных кодов у собеседника
		// другой версии мода; id вне таблицы здесь превращается в код 0 — клиент теряет
		// конкретную причину за generic-текстом отказа; порядок/число элементов застолблены
		// эталоном в patchtest --protocol (ProtocolTests.CheckRejectReasonCodes)
		"build_obstacle_outside_footprint", "too_many_connector_conveyors", "track_rate_limited", "stacked_under_not_removed",
		"bridge_build_failed", "terrain_client_partial", "signal_connection_unresolved", "wire_poles_unresolved",
		"research_not_unlocked", "vehicle_not_found", "no_company_context", "route_rename_target_missing",
		"route_canonical_schedule_copy_failed", "route_schedule_unresolved_after_precheck", "route_apply_core_error",
		"route_rename_error", "route_edit_late_exception",
			// контракты, слоты месторождений, права и миграция режима: до Reject добираются
			// через переменные — ContractRegistry.Execute → ContractSync.ApplyIntent,
			// EconomyIntents.DepositSlot / DepositClaims.CheckBuilding / CheckTrackCells,
			// PermissionDeniedReasonOf → диспетчер; причины ModeMigration.Begin идут только
			// в уведомление UI хоста (wire-хендлер удалён, тип 89 — LegacyDead), id остаются
			// на месте — перестановка сдвинула бы коды на проводе
		"contract_not_found", "contract_not_party", "contract_exists", "contract_banned",
		"contract_not_deliverer", "contract_first_right", "contract_satisfaction_low",
		"deposit_gone", "deposit_slots_max", "no_money_deposit", "deposit_zone_forbidden", "deposit_slots_full",
		"no_rights_finance", "not_host", "clients_connected", "migration_already_running",
		"migration_rollback_pending", "already_in_mode", "client_connected_during_prep", "unresolved_owners",
		"build_flatten_outside_footprint",
		"terrain_height_out_of_range",
		// 077-F11: точные коды бизнес-отказов city fund / storage link — раньше apply_error,
		// клиент не отличал «нет такого города/узла» от сбоя применения
		"city_not_found", "city_demand_not_found", "city_funding_not_available", "storage_node_not_found",
		// 101-F1: квад рельефа с координатами вне конверта мира — раньше игра принимала
		// любой Xz и хост лениво материализовал чанки за пределами мира (сейв и рассылка)
		"terrain_coord_out_of_range",
		"invalid_electrification_mode",
		"region_locked",
		"removal_rate_limited",
		"rename_too_long",
		"reason_too_long",
		"not_your_build"
	};

	// статическая инициализация потокобезопасна по определению CLR — раньше
	// словарь строился лениво без лока из двух потоков сразу
	private static readonly Dictionary<string, int> _byId = BuildById();

	private static Dictionary<string, int> BuildById()
	{
		var byId = new Dictionary<string, int>(_ids.Length);
		for (int i = 1; i < _ids.Length; i++)
		{
			if (_ids[i] != null)
			{
				byId[_ids[i]] = i;
			}
		}
		return byId;
	}

	public static int CodeOf(string reason)
	{
		if (string.IsNullOrEmpty(reason))
		{
			return 0;
		}
		int colon = reason.IndexOf(':');
		string reasonId = colon >= 0 ? reason.Substring(0, colon).TrimEnd() : reason;
		if (!_byId.TryGetValue(reasonId, out var code))
		{
			return 0;
		}
		return code;
	}

	public static string IdOf(int code)
	{
		if (code <= 0 || code >= _ids.Length)
		{
			return null;
		}
		return _ids[code];
	}
}

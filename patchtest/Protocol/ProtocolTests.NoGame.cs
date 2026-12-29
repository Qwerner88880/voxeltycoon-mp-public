using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class ProtocolTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failures = 0;
        CheckRejectReasonCodes();
        return _failures;
    }

    private static int _failures;

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAIL: " + what);
        }
    }

    // 009-F4 (аудит 2026-10-23): числовой код причины отказа на проводе = индекс в _ids
    // (RejectReasonCodes.cs). Вставка id в середину молча подменяет смысл кодов у собеседника
    // с другой сборкой мода — комментарий над таблицей этого не останавливает, поэтому порядок
    // и число элементов застолблены эталоном. Легальное расширение ровно одно: новый id
    // В КОНЕЦ RejectReasonCodes._ids и той же строкой в конец этого эталона.
    private static readonly string[] _pinnedRejectIds = new string[]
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
        "build_obstacle_outside_footprint", "too_many_connector_conveyors", "track_rate_limited", "stacked_under_not_removed",
        "bridge_build_failed", "terrain_client_partial", "signal_connection_unresolved", "wire_poles_unresolved",
        "research_not_unlocked", "vehicle_not_found", "no_company_context", "route_rename_target_missing",
        "route_canonical_schedule_copy_failed", "route_schedule_unresolved_after_precheck", "route_apply_core_error",
        "route_rename_error", "route_edit_late_exception",
        "contract_not_found", "contract_not_party", "contract_exists", "contract_banned",
        "contract_not_deliverer", "contract_first_right", "contract_satisfaction_low",
        "deposit_gone", "deposit_slots_max", "no_money_deposit", "deposit_zone_forbidden", "deposit_slots_full",
        "no_rights_finance", "not_host", "clients_connected", "migration_already_running",
        "migration_rollback_pending", "already_in_mode", "client_connected_during_prep", "unresolved_owners",
        "build_flatten_outside_footprint",
        "terrain_height_out_of_range",
        "city_not_found", "city_demand_not_found", "city_funding_not_available", "storage_node_not_found",
        "terrain_coord_out_of_range",
        "invalid_electrification_mode",
        "region_locked",
        "removal_rate_limited",
        "rename_too_long",
        "reason_too_long",
        "not_your_build"
    };

    // Эталон сверяется через публичный кодек (IdOf/CodeOf), а не чтением исходника: застолблено
    // то, что реально уходит на провод в собранной сборке. Цикл до _pinnedRejectIds.Length
    // включительно ловит и «хвост» за эталоном (IdOf вне таблицы — null).
    private static void CheckRejectReasonCodes()
    {
        List<string> mismatches = new List<string>();
        for (int code = 0; code <= _pinnedRejectIds.Length; code++)
        {
            string expected = code < _pinnedRejectIds.Length ? _pinnedRejectIds[code] : null;
            string actual = RejectReasonCodes.IdOf(code);
            if (actual != expected)
            {
                mismatches.Add("IdOf(" + code + ")=" + (actual ?? "null") + " вместо " + (expected ?? "null"));
            }
        }
        for (int code = 1; code < _pinnedRejectIds.Length; code++)
        {
            if (RejectReasonCodes.CodeOf(_pinnedRejectIds[code]) != code)
            {
                mismatches.Add("CodeOf(" + _pinnedRejectIds[code] + ") != " + code);
            }
        }
        Check(mismatches.Count == 0, "RejectReasonCodes: коды причин на проводе разошлись с эталоном (новый id — только в конец _ids и той же строкой в конец эталона): " + string.Join("; ", mismatches.Take(5)));
    }
}

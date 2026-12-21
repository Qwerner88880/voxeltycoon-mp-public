using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Этап 3: протокол как проверяемый справочник.
//  1) Проверки по ИСХОДНИКАМ, которые рантайм-таблица сама не ловит: у каждого живого типа
//     есть запись в диспетчере; права и роль проверяются только в диспетчере.
//  2) PROTOCOL.md в корне репозитория — таблица всех сообщений (направление, полоса, флаги,
//     право, поля). Перегенерируется при каждом verify_all, поэтому не устаревает.
internal static class ProtocolTests
{
    private static int _failures;

    public static int Run()
    {
        string root = FindRepoRoot();
        if (root == null)
        {
            Console.WriteLine("PROTOCOL: FAIL — не найден корень репозитория (src/VoxelTycoonMP.csproj)");
            return 1;
        }
        // обработчики разнесены по ModEntry.Handlers.*.cs — читаем все части разом
        string handlers = string.Concat(Directory.GetFiles(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry"), "ModEntry.Handlers*.cs")
            .OrderBy(path => path, StringComparer.Ordinal).Select(File.ReadAllText));
        CheckDispatchCoverage(handlers);
        CheckRejectReasonCodes();
        CheckGatesStayCentral(handlers);
        CheckNoRawNetSerialize(root);
        CheckUnknownTargetBlocks(root);
        WriteDoc(root);
        Console.WriteLine(_failures == 0 ? "PROTOCOL: ALL OK" : ("PROTOCOL: FAILURES " + _failures));
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAIL: " + what);
        }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "VoxelTycoonMP.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    // Тип без записи в словаре диспетчера молча теряется вне входа в игру: pump-поток SaveSync
    // разбирает свои типы только пока идёт вход. Так терялись TransferStart/TransferAbort
    // (экспорт сейва готовому клиенту не завершался). Исключение — только LegacyDead.
    private static void CheckDispatchCoverage(string handlers)
    {
        HashSet<string> registered = new HashSet<string>(Regex.Matches(handlers, @"\[MsgType\.(\w+)\] = HandleCase_").Cast<Match>().Select(m => m.Groups[1].Value));
        List<string> lost = new List<string>();
        foreach (MsgType type in Enum.GetValues(typeof(MsgType)))
        {
            if (!registered.Contains(type.ToString()) && !MessageClassification.IsLegacy(type))
            {
                lost.Add(type.ToString());
            }
        }
        Check(lost.Count == 0, "диспетчер: нет обработчика у живых типов: " + string.Join(", ", lost));
        List<string> dead = registered.Where(name => Enum.TryParse(name, out MsgType t) && MessageClassification.IsLegacy(t)).ToList();
        Check(dead.Count == 0, "диспетчер: обработчик у типа с флагом LegacyDead (снять флаг или убрать запись): " + string.Join(", ", dead));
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
        "reason_too_long"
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

    // Права гостей и «не та сторона» проверяются один раз в ModEntry.Handle() по таблице.
    // Проверка прав в отдельном обработчике означает, что таблица и код снова разошлись.
    private static void CheckGatesStayCentral(string handlers)
    {
        List<string> permissionUses = Regex.Matches(handlers, @"Permissions\.(\w+)").Cast<Match>().Select(m => m.Groups[1].Value)
            .Where(name => name != "Apply" && name != "ResetDenialNotice").Distinct().ToList();
        Check(permissionUses.Count == 0, "ModEntry.Handlers.cs проверяет права сам (должна таблица MessageClassification): Permissions." + string.Join(", Permissions.", permissionUses));
        // обработчик типа ToClient не должен спрашивать роль: до него доходит только клиент
        // список типов над обработчиком может быть перенесён на несколько строк комментария
        MatchCollection described = Regex.Matches(handlers, @"// MsgType\.([\w /]+(?:\r?\n\t// [\w /]+)*)\r?\n\tprivate void (\w+)\(NetMessage msg, int senderPeerKey\)\r?\n\t\{(.*?)\r?\n\t\}\r?\n", RegexOptions.Singleline);
        int declared = Regex.Matches(handlers, @"\n\tprivate void HandleCase_\w+\(NetMessage msg, int senderPeerKey\)").Count;
        Check(described.Count == declared, "ModEntry.Handlers.cs: у " + (declared - described.Count) + " из " + declared + " обработчиков HandleCase_* нет комментария «// MsgType.…» прямо над объявлением — проверка роли их не видит");
        foreach (Match handler in described)
        {
            string[] types = Regex.Replace(handler.Groups[1].Value, @"\r?\n\t// ", " ").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            bool allToClient = types.All(name => Enum.TryParse(name.Trim(), out MsgType t) && MessageClassification.DirectionOf(t) == MsgDirection.ToClient);
            if (allToClient)
            {
                Check(!handler.Groups[3].Value.Contains("Net.IsHost"), handler.Groups[2].Value + ": тип ToClient, проверка Net.IsHost лишняя (роль проверяет диспетчер)");
            }
        }
    }

    // Все NetMessage на проводе идут только через MpJson.Serialize (компактный JSON без
    // полей, равных инициализаторам): прямой JsonConvert.SerializeObject писал все 200+
    // полей (~2 КБ вместо сотни байт на сообщение). Текстовая проверка: аргумент вызова —
    // не new NetMessage и не переменная, объявленная как NetMessage.
    private static void CheckNoRawNetSerialize(string root)
    {
        Regex call = new Regex(@"JsonConvert\.SerializeObject\(\s*(new\s+NetMessage\b|(?!new\b)\w+)");
        Regex decl = new Regex(@"\bNetMessage\s+(\w+)\s*[;=,)]");
        Regex varDecl = new Regex(@"\bvar\s+(\w+)\s*=\s*new\s+NetMessage\b");
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            {
                continue;
            }
            // сама реализация MpJson зовёт JsonConvert с готовыми настройками
            if (file.EndsWith("MpJson.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string text = File.ReadAllText(file);
            HashSet<string> netIdents = new HashSet<string>(decl.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value));
            foreach (Match v in varDecl.Matches(text))
            {
                netIdents.Add(v.Groups[1].Value);
            }
            foreach (Match m in call.Matches(text))
            {
                string arg = m.Groups[1].Value;
                if (arg.StartsWith("new", StringComparison.Ordinal) || netIdents.Contains(arg))
                {
                    int line = 1 + text.Substring(0, m.Index).Count(c => c == '\n');
                    Check(false, "голый JsonConvert.SerializeObject для NetMessage (надо MpJson.Serialize): "
                        + Path.GetFileName(file) + ":" + line);
                }
            }
        }
    }

    // У каждого патча-интента нераспознанная цель = блок с уведомлением, а НЕ выполнение
    // оригинала (B1): иначе активный клиент тихо менял мир мимо хоста (груз вагона
    // откатывался снимком, финансирование города проходило локально). Эвристика:
    // ветка «if (… == null …) { … return true; }» допустима, когда условие — про
    // сессию (net == null / !IsActive / IsHost: «нет сети или мы хост — оригинал»)
    // или идентификаторы ветки в белом списке (читаемые, не мутирующие пути).
    private static void CheckUnknownTargetBlocks(string root)
    {
        Regex guard = new Regex(@"if \(([^()]*== null[^()]*)\)\s*(?:\r?\n\s*)?\{([^{}]*)\}", RegexOptions.Singleline);
        // null-ветки, законно дающие оригинал: companyGuid — чей прогресс науки
        // спрашивается (чтение, не мутация); value/denyKey — снятие инструмента
        // в UIManager.SetTool (пустой инструмент — не «цель не распознана»)
        HashSet<string> allowedIdents = new HashSet<string> { "companyguid", "value", "denykey" };
        foreach (string file in Directory.GetFiles(Path.Combine(root, "src", "VoxelTycoonMP.Patches"), "*.cs"))
        {
            string text = File.ReadAllText(file);
            foreach (Match m in guard.Matches(text))
            {
                string expr = m.Groups[1].Value;
                if (!m.Groups[2].Value.Contains("return true"))
                {
                    continue;
                }
                List<string> idents = Regex.Matches(expr, @"[A-Za-z_]\w*").Cast<Match>()
                    .Select(x => x.Value).Where(w => w != "null").Select(w => w.ToLowerInvariant()).Distinct().ToList();
                if (idents.Contains("net") || idents.All(idents_ => allowedIdents.Contains(idents_)))
                {
                    continue;
                }
                int line = 1 + text.Substring(0, m.Index).Count(c => c == '\n');
                Check(false, "патч-интент: null-ветка выполняет оригинал (return true) вместо блока с уведомлением: "
                    + Path.GetFileName(file) + ":" + line + " [" + expr.Trim() + "]");
            }
        }
    }

    private static void WriteDoc(string root)
    {
        Dictionary<string, SortedSet<string>> fieldsByType = ScanInitializers(Path.Combine(root, "src"));
        StringBuilder doc = new StringBuilder();
        doc.Append("# Протокол VoxelTycoonMP\n\n");
        doc.Append("Сгенерировано `patchtest --protocol` (его запускает `tools/verify_all.cmd`) из таблицы\n");
        doc.Append("`MessageClassification` и инициализаторов `new NetMessage { … }` в `src/`. Руками не править.\n\n");
        doc.Append("- **Направление** — кто вправе прислать. Сообщение, пришедшее не той стороне, диспетчер отбрасывает до обработчика.\n");
        doc.Append("- **Полоса** — как хост доставляет клиенту: Control и World — приоритетная очередь (World — строго по порядку), Snapshot и Ephemeral — низкая.\n");
        doc.Append("- **Право** — право гостя, которое хост проверяет перед командой (в краш-реплее не проверяется).\n");
        doc.Append("- **Флаги**: `cmd` — команда (OpSeq, дедуп, журнал, ack); `bulk` — низкая очередь; `collapse` — в бэклоге входа остаётся последнее (`/actor` — на игрока); `bypass` — мимо парковки входа; `pump` — во время входа разбирает pump-поток SaveSync; `legacy` — обработчика нет.\n");
        doc.Append("- **Поля** — поля `NetMessage`, которые встречаются в инициализаторах этого типа (часть полей дозаполняется позже и сюда не попадает).\n");
        AppendSection(doc, "Клиент → хост", MsgDirection.ToHost, fieldsByType);
        AppendSection(doc, "Хост → клиент", MsgDirection.ToClient, fieldsByType);
        AppendSection(doc, "В обе стороны", MsgDirection.Both, fieldsByType);
        string path = Path.Combine(root, "PROTOCOL.md");
        string text = doc.ToString();
        // git с autocrlf отдаёт файл с CRLF — сравниваем без учёта перевода строк
        if (!File.Exists(path) || File.ReadAllText(path).Replace("\r\n", "\n") != text)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
            Console.WriteLine("PROTOCOL.md обновлён — закоммитить вместе с правкой таблицы");
        }
    }

    private static void AppendSection(StringBuilder doc, string title, MsgDirection direction, Dictionary<string, SortedSet<string>> fieldsByType)
    {
        List<KeyValuePair<MsgType, MsgClassEntry>> rows = MessageClassification.Entries.Where(pair => pair.Value.Direction == direction).OrderBy(pair => pair.Key.ToString(), StringComparer.Ordinal).ToList();
        doc.Append("\n## ").Append(title).Append(" (").Append(rows.Count).Append(")\n\n");
        doc.Append("| Тип | № | Полоса | Флаги | Право | Поля |\n|---|---|---|---|---|---|\n");
        foreach (KeyValuePair<MsgType, MsgClassEntry> row in rows)
        {
            fieldsByType.TryGetValue(row.Key.ToString(), out SortedSet<string> fields);
            doc.Append("| ").Append(row.Key).Append(" | ").Append((int)row.Key).Append(" | ");
            doc.Append(direction == MsgDirection.ToHost ? "—" : MessageClassification.LaneOf(row.Key).ToString()).Append(" | ");
            doc.Append(DescribeFlags(row.Value.Flags)).Append(" | ");
            doc.Append(row.Value.Permission == MsgRequiredPermission.None ? "" : row.Value.Permission.ToString()).Append(" | ");
            doc.Append(fields == null ? "" : string.Join(", ", fields)).Append(" |\n");
        }
    }

    private static string DescribeFlags(MsgClassFlags flags)
    {
        List<string> parts = new List<string>();
        if ((flags & MsgClassFlags.Command) != 0) parts.Add("cmd");
        if ((flags & MsgClassFlags.Bulk) != 0) parts.Add("bulk");
        if ((flags & MsgClassFlags.ReplayCollapsible) != 0) parts.Add((flags & MsgClassFlags.CollapsePerActor) != 0 ? "collapse/actor" : "collapse");
        if ((flags & MsgClassFlags.ReplayBypass) != 0) parts.Add("bypass");
        if ((flags & MsgClassFlags.PumpFlow) != 0) parts.Add("pump");
        if ((flags & MsgClassFlags.LegacyDead) != 0) parts.Add("legacy");
        return string.Join(" ", parts);
    }

    // Поля верхнего уровня из каждого инициализатора `new NetMessage { Type = MsgType.X, … }`.
    private static Dictionary<string, SortedSet<string>> ScanInitializers(string srcDir)
    {
        Dictionary<string, SortedSet<string>> result = new Dictionary<string, SortedSet<string>>();
        Regex open = new Regex(@"new NetMessage\s*\{");
        Regex typeOf = new Regex(@"\bType\s*=\s*MsgType\.(\w+)");
        Regex nested = new Regex(@"\{[^{}]*\}");
        Regex field = new Regex(@"(?:^|,)\s*(\w+)\s*=", RegexOptions.Multiline);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            {
                continue;
            }
            string text = File.ReadAllText(file);
            foreach (Match m in open.Matches(text))
            {
                int i = m.Index + m.Length;
                int depth = 1;
                while (i < text.Length && depth > 0)
                {
                    depth += text[i] == '{' ? 1 : (text[i] == '}' ? -1 : 0);
                    i++;
                }
                string body = text.Substring(m.Index + m.Length, i - 1 - (m.Index + m.Length));
                Match type = typeOf.Match(body);
                if (!type.Success)
                {
                    continue;
                }
                string top = body;
                while (nested.IsMatch(top))
                {
                    top = nested.Replace(top, "");
                }
                if (!result.TryGetValue(type.Groups[1].Value, out SortedSet<string> fields))
                {
                    fields = new SortedSet<string>(StringComparer.Ordinal);
                    result[type.Groups[1].Value] = fields;
                }
                foreach (Match f in field.Matches(top))
                {
                    if (f.Groups[1].Value != "Type" && typeof(NetMessage).GetField(f.Groups[1].Value) != null)
                    {
                        fields.Add(f.Groups[1].Value);
                    }
                }
            }
        }
        return result;
    }
}

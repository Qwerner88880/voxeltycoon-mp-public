#!/usr/bin/env python3
# Разовая миграция: русские строки-причины → ASCII-идентификаторы,
# русские названия действий → ключи mp_act_*. Заменяет ТОЛЬКО строковые
# литералы в кавычках, комментарии не трогает.
import sys
from pathlib import Path

# Корень выводим из расположения скрипта: проект переезжал между дисками, жёсткий
# путь E:\ молча обходил пустой каталог и рапортовал «total: 0» с кодом успеха.
SRC = Path(__file__).resolve().parents[1] / "src"

# Причины: литерал (без кавычек) → новый литерал. Порядок не важен: заменяем
# литерал целиком в кавычках, вложенных совпадений нет.
reasons = {
    "снос выполнен частично": "demolish_partial",
    "лаборатория не найдена": "no_lab",
    "lab research error: ": "lab_research_error: ",
    "регион не найден": "no_region",
    "недостаточно средств на регион": "no_money_region",
    "region unlock error: ": "region_unlock_error: ",
    "выравнивание рельефа не завершено": "terrain_flatten_incomplete",
    "track apply error: ": "track_apply_error: ",
    "segment remove failed: ": "segment_remove_failed: ",
    "segment build failed: ": "segment_build_failed: ",
    "terrain intent empty": "terrain_intent_empty",
    "terrain price invalid": "terrain_price_invalid",
    "недостаточно средств на рельеф": "no_money_terrain",
    "terrain apply error: ": "terrain_apply_error: ",
    "снос препятствий не завершён": "obstacles_incomplete",
    "нет прав на пути": "no_rights_tracks",
    "нет прав на снос": "no_rights_demolish",
    "нет прав на транспорт": "no_rights_vehicles",
    "нет прав на постройки": "no_rights_buildings",
    "нет прав": "no_rights",
    "включение транспорта не применено": "vehicle_enable_failed",
    "покупка частично выполнена и упала": "purchase_partial",
    "покупка не выполнена": "purchase_failed",
    "правка состава не выполнена": "consist_edit_failed",
    "правка маршрута не применена": "route_edit_failed",
    "build apply failed: asset ": "build_apply_failed: asset ",
    "клиент не смог применить постройку: asset ": "client_apply_failed: asset ",
    "подготовительные действия не завершены (снос/рельеф)": "prep_incomplete",
    "apply error: ": "apply_error: ",
    "route apply error: ": "route_apply_error: ",
}

actions = {
    "менять ландшафт": "mp_act_landscape",
    "менять транспорт": "mp_act_edit_vehicles",
    "копировать транспорт": "mp_act_copy_vehicles",
    "покупать транспорт": "mp_act_buy_vehicles",
    "включать/выпускать транспорт": "mp_act_toggle_vehicles",
    "снимать транспорт с маршрута": "mp_act_unassign_vehicle",
    "выбирать исследование": "mp_act_research",
    "разблокировать регион": "mp_act_unlock_region",
    "ставить сигналы": "mp_act_place_signals",
    "снимать сигналы": "mp_act_remove_signals",
    "прокладывать провода": "mp_act_wires",
    "менять маршруты": "mp_act_edit_routes",
    "менять электрификацию": "mp_act_electrify",
    "переворачивать конвейеры": "mp_act_flip_conveyors",
    "взрывать": "mp_act_explode",
    "строить здания": "mp_act_build_buildings",
    "сносить постройки": "mp_act_demolish",
    "строить пути": "mp_act_build_tracks",
}

total = 0
for f in SRC.rglob("*.cs"):
    if f.name in ("MpStrings.cs",):
        continue
    text = f.read_text(encoding="utf-8")
    orig = text
    n = 0
    for old, new in {**reasons, **actions}.items():
        needle = '"' + old + '"'
        if needle in text:
            n += text.count(needle)
            text = text.replace(needle, '"' + new + '"')
    if text != orig:
        f.write_text(text, encoding="utf-8")
        print(f"{f.relative_to(SRC)}: {n} literals")
        total += n
print("total:", total)

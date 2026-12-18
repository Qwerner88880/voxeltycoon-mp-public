# -*- coding: utf-8 -*-
"""Автоматическая инвентаризация входов мутации: вычет game_full минус патчи мода.

Принцип: «покрытие полное» = «мы вычли и проверили», а не «мы вспомнили всё».
  1. Собираем реальные Harmony-цели мода: [HarmonyPatch(typeof(T), "M")] из VoxelTycoonMP.Patches.
  2. Сканируем игровые namespace'ы и находим публичные методы, имена которых
     выглядят как мутации мира (словарь глаголов).
  3. Вычитаем покрытое; отсекаем шум (AssetSurrogate/AssetLoading/Serialization/
     Tutorials/UI-вьюхи/Editor).
Резолв типа получателя: namespace из пути файла + имя класса, в котором объявлен
метод (включая nested).

Выход: tools/input_inventory_report.md и код 1 при появлении входа вне whitelist
(tools/input_inventory_whitelist.txt) — неизвестный вход ломает прогон, пока не
будет покрыт патчем или осознанно внесён в whitelist с комментарием.
"""
import io
import os
import re
import sys

ROOT = os.path.normpath(os.path.join(os.path.dirname(__file__), ".."))
GAME = os.path.join(ROOT, "game_full")
SRC = os.path.join(ROOT, "src", "VoxelTycoonMP.Patches")
REPORT = os.path.join(ROOT, "tools", "input_inventory_report.md")
WHITELIST = os.path.join(ROOT, "tools", "input_inventory_whitelist.txt")

GAME_NS = (
    "VoxelTycoon.Tracks", "VoxelTycoon.Buildings", "VoxelTycoon.Researches",
    "VoxelTycoon.Cities", "VoxelTycoon.Deposits", "VoxelTycoon.Electricity",
    "VoxelTycoon.Trains",
)
TOP_GAME_FILES = (
    "VoxelTycoon/TNT.cs", "VoxelTycoon.Cities/City.cs", "VoxelTycoon/Company.cs",
)

MUTATION_VERBS = (
    "Remove", "Build", "Wreck", "Explode", "Complete", "Flip", "Buy", "Sell",
    "Toggle", "Enable", "Disable", "Release", "Grow", "Spawn", "Despawn",
    "Flatten", "Rename", "Attach", "Detach", "Capture", "Wreck",
)
MUTATION_PREFIXES = ("Set", "Add", "Apply", "Clear")

EXCLUDE_DIR = ("AssetLoading", "Surrogates", "AssetEditing", "Serialization",
               "Tutorials", "Diagnostics", "Analytics")
EXCLUDE_CLASS = ("Surrogate", "Handler", "Loader", "View", "Window", "Tab",
                 "Item", "Button", "Picker", "Tool", "Badge", "Indicator",
                 "Icon", "Gizmos", "Drawer")
EXCLUDE_METHOD = ("ToString", "GetHashCode", "Equals", "Initialize", "Invalidate",
                  "OnDestroy", "OnDispose", "DrawGizmos", "GetPrice", "GetRemovePrice")

PATCH_RE = re.compile(r'\[HarmonyPatch\(typeof\(([\w.]+)\),\s*"(\w+)"')
CLASS_RE = re.compile(r'^\s*(?:public|internal|protected)?[\w\s]*?(?:class|struct)\s+(\w+)')
METHOD_RE = re.compile(
    r'^\s*(?:public|protected internal|internal)\s+(?:static\s+|virtual\s+|override\s+|sealed\s+|async\s+)*'
    r'[\w<>,\[\]\.\s\?]+?\s+(\w+)\s*\(')


def collect_patches():
    covered = set()
    # рекурсивно: после Stage-1 cleanup в корне VoxelTycoonMP.Patches не осталось .cs —
    # старый os.listdir видел только корень и собирал 0 патчей (покрытие падало в ноль)
    for dirpath, _dirnames, filenames in os.walk(SRC):
        for name in filenames:
            if not name.endswith(".cs"):
                continue
            text = io.open(os.path.join(dirpath, name), encoding="utf-8", errors="replace").read()
            for m in PATCH_RE.finditer(text):
                covered.add((m.group(1).split(".")[-1], m.group(2)))
    return covered


def iter_game_files():
    for dirpath, dirnames, filenames in os.walk(GAME):
        rel = os.path.relpath(dirpath, GAME).replace("\\", "/")
        if rel == ".":
            for f in TOP_GAME_FILES:
                p = os.path.join(GAME, f)
                if os.path.exists(p):
                    yield f, p
            continue
        top = rel.split("/")[0]
        if top in EXCLUDE_DIR or not top.startswith("VoxelTycoon"):
            continue
        if not top.startswith(GAME_NS):
            continue
        for f in filenames:
            if f.endswith(".cs"):
                yield rel + "/" + f, os.path.join(dirpath, f)


def scan_file(rel, path):
    found = []
    # Стек [имя, глубина на момент объявления, тело открыто]. Раньше стек выталкивался
    # на ЛЮБОЙ строке с «}» — включая закрывающие скобки свойств и методов, — и к
    # большинству объявлений методов стек был уже пуст: инвентаризация молча
    # пропускала почти всё и выдавала ложно-нулевой «НЕ покрыто: 0». Класс учитывается
    # с момента, когда глубина скобок превысила уровень объявления (тело открылось),
    # и покидает стек, когда глубина вернулась к уровню объявления.
    class_stack = []
    depth = 0
    for line in io.open(path, encoding="utf-8", errors="replace"):
        cm = CLASS_RE.match(line)
        if cm:
            class_stack.append([cm.group(1), depth, False])
        mm = METHOD_RE.match(line)
        if mm and class_stack and class_stack[-1][2]:
            method = mm.group(1)
            if method not in EXCLUDE_METHOD:
                is_mutation = method in MUTATION_VERBS or any(method.startswith(p) for p in MUTATION_PREFIXES)
                if is_mutation:
                    cls = class_stack[-1][0]
                    if not any(x in cls for x in EXCLUDE_CLASS):
                        found.append((cls, method, rel))
        # подсчёт скобок без хвостовых «//»-комментариев; строковые литералы со
        # скобками редки и на трекинг ОБЛАСТИ класса заметно не влияют
        code = line.split("//", 1)[0]
        depth += code.count("{") - code.count("}")
        while class_stack:
            top = class_stack[-1]
            if not top[2] and depth > top[1]:
                top[2] = True
            elif top[2] and depth <= top[1]:
                class_stack.pop()
            else:
                break
    return found


def main():
    covered = collect_patches()
    entries = {}
    for rel, path in iter_game_files():
        for cls, method, file_rel in scan_file(rel, path):
            entries.setdefault((cls, method), file_rel)

    known = set()
    if os.path.exists(WHITELIST):
        for line in io.open(WHITELIST, encoding="utf-8"):
            line = line.split("#")[0].strip()
            if not line:
                continue
            cls_m, _, _ = line.partition(".")
            method = line[len(cls_m) + 1:]
            if method:
                known.add((cls_m, method))

    uncovered = []
    covered_list = []
    for (cls, method), rel in sorted(entries.items()):
        if (cls, method) in covered:
            covered_list.append((cls, method, rel))
        elif (cls, method) in known:
            covered_list.append((cls, method, rel + "  [whitelist]"))
        else:
            uncovered.append((cls, method, rel))

    with io.open(REPORT, "w", encoding="utf-8", newline="\n") as w:
        w.write("# Инвентаризация входов мутации (автоматический вычет)\n\n")
        w.write("Покрыто патчами/whitelist: %d; НЕ покрыто: %d\n\n" % (len(covered_list), len(uncovered)))
        w.write("## Покрыто\n\n")
        for cls, method, rel in covered_list:
            w.write("- `%s.%s` — %s\n" % (cls, method, rel))
        w.write("\n## НЕ покрыто (требует патча или записи в whitelist с обоснованием)\n\n")
        for cls, method, rel in uncovered:
            w.write("- `%s.%s` — %s\n" % (cls, method, rel))

    print("covered=%d uncovered=%d" % (len(covered_list), len(uncovered)))
    if uncovered:
        print("UNCOVERED INPUTS:")
        for cls, method, rel in uncovered:
            print("  %s.%s  (%s)" % (cls, method, rel))
        print("report: " + REPORT)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())

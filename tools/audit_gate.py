#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Гейт чисел modernize audit: долг из разделов отчёта может только уменьшаться.

baseline (tools/audit_baseline.txt, версионируется) хранит построчно заголовки
разделов отчёта вида «## <название> — <число>». Правила:
  — число раздела выросло -> FAIL: новый код добавляет долг той же категории;
  — раздел исчез из отчёта -> OK: категорию починили целиком;
  — появился раздел, которого нет в baseline -> FAIL: осознанно перегенерируй
    baseline (новая категория проверок должна попасть в него явным решением).
Сами проверки живут в tools/modernize; этот скрипт только сравнивает числа.
Выход: 0 — можно, 1 — есть рост/новые разделы, 2 — ошибка использования.
"""
import io
import re
import sys

SECTION = re.compile(r"^## (.+?) — (\d+)\s*$")

# нейтральные категории: не долг, расти МОЖЕТ (добавление обработки — это и есть
# лечение; аудит не оценивает качество обработки, только её наличие)
NEUTRAL = {"catch: с обработкой"}


def load(path):
    sections = {}
    with io.open(path, encoding="utf-8") as report:
        for line in report:
            match = SECTION.match(line)
            if match:
                sections[match.group(1)] = int(match.group(2))
    return sections


def main():
    # вывод перенаправлен в лог verify_all (UTF-8, как у dotnet): без этого Python пишет
    # кодировкой локали (cp1251) и кириллица в логе превращается в мусор
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if len(sys.argv) != 3:
        print("usage: audit_gate.py <baseline> <current-report>")
        return 2
    baseline = load(sys.argv[1])
    current = load(sys.argv[2])
    if not current:
        print("AUDIT GATE: FAIL — в отчёте нет разделов (сломался tools/modernize audit?)")
        return 1
    problems = []
    for name, count in sorted(current.items()):
        base = baseline.get(name)
        if base is None:
            problems.append("новый раздел «{}» ({}) — нет в baseline; перегенерируй baseline".format(name, count))
        elif count > base and name not in NEUTRAL:
            problems.append("«{}»: {} -> {} (+{})".format(name, base, count, count - base))
    for problem in problems:
        print("AUDIT GATE: " + problem)
    if problems:
        print("AUDIT GATE: FAIL — {} нарушений (числа могут только уменьшаться)".format(len(problems)))
        return 1
    print("AUDIT GATE: OK ({} разделов, роста нет)".format(len(current)))
    return 0


if __name__ == "__main__":
    sys.exit(main())

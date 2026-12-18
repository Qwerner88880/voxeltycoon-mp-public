#!/usr/bin/env python3
"""Сводка логов мультиплеера после плейтеста.

Использование:
    python tools/log_summary.py <файлы.log> [...] [-o отчёт.md]

Понимает оба формата мода:
  mp-*.log      — строки "HH:MM:SS.mmm  TEXT" (один процесс: хост или гость)
  shared-*.log  — строки "[host] HH:MM:SS.mmm  TEXT" / "[guest NAME (me)] ..." (обе стороны)
  Player.log    — "[VoxelTycoonMP] TEXT" и "[dd.mm.yyyy h:mm:ss] [Tag] TEXT" (логи игры)

Выводит markdown: по каждому файлу — как закончился, кластеры ошибок, ключевые метки,
последние строки перед концом; и общая таблица «кто что видел». Ничего не меняет.
"""
import argparse
import os
import re
import sys
from collections import Counter, defaultdict

LINE_RE = re.compile(
    r"^(?:\[(?P<src>host|guest[^\]]*)\]\s+)?"
    r"(?:\[VoxelTycoonMP\]\s+)?"
    r"(?:\[[^\]]+\]\s+)?"
    r"(?P<time>\d{1,2}:\d{2}:\d{2}(?:[.,]\d+)?)\s+"
    r"(?P<text>.*)$"
)
# Метки, которые важны при разборе плейтеста: (название, регулярка, что значит)
MARKERS = [
    ("вылет/заморозка кадра", r"FRAME FREEZE (\d+)ms", "кадр главного потока заблокирован"),
    ("ожидание без ответа", r"PENDING seq=\d+ \((\w+)\) -> UNKNOWN", "операция без подтверждения"),
    ("тишина собеседника", r"LIVENESS: .*silent", "связь с пиром потеряна"),
    ("рассинхрон состояния", r"STATE-CHECK mismatch", "состояние мода расходится с хостом"),
    ("лечение состояния", r"STATE-HEAL", "запрошена повторная передача данных"),
    ("отказ владельца", r"OWNERSHIP-DENIED", "действие отклонено правами владельца"),
    ("отказ входа", r"(WHITELIST-DENIED|JOIN-DENIED)", "вход отклонён хостом"),
    ("сейв не дошёл", r"no save timeout", "гость ждал сейв дольше 20 с"),
    ("снос отклонён", r"REMOVAL-ANALYSIS: .* reject", "хост отказал в большом сносе"),
    ("не удалось применить", r"(CLIENT BUILD FAILED|BUILD-DENIED|apply failed)", "постройка не применилась"),
    ("город не найден", r"(SetCityForSync failed|CITY-MAP: .* нет в этом мире|нет в этом мире)", "номер города без соответствия"),
    ("пути расходятся", r"TRACK-AUDIT.*freeEnds=[1-9]", "свободные концы путей"),
    ("медленный кадр карты", r"MAP SLOW tick", "тяжёлый тик миникарты"),
    ("переполнение очереди", r"OUTBOX slow", "сообщения долго ждут отправки"),
    ("дубли намерений", r"already exists at .*skipping", "повтор уже построенного объекта"),
]
ERROR_RE = re.compile(r"\b(ERROR|Exception|NullReference|Unhandled|FATAL)\b")
NORMALIZE_RE = re.compile(r"-?\d+(?:[.,]\d+)?")
SESSION_END_RE = re.compile(r"Session stopped|SESSION_TRANSITION .* -> Off")
# Player.log игры: "[дд.мм.гггг ч:мм:сс] [Тег] текст"
GAME_LINE_RE = re.compile(r"^\[\d{2}\.\d{2}\.\d{4} (?P<time>\d{1,2}:\d{2}:\d{2}(?:[.,]\d+)?)\]\s+(?:\[[^\]]+\]\s+)?(?P<text>.*)$")


def read_lines(path):
    with open(path, encoding="utf-8", errors="replace") as f:
        return [line.rstrip("\r\n") for line in f]


def role_of(path, src):
    base = os.path.basename(path).lower()
    if src:
        return src
    if base.startswith("shared"):
        return "shared"
    if base.startswith("player"):
        return "игра"
    return "хост" if "host" in base else "процесс"


def parse(path):
    rows = []
    for raw in read_lines(path):
        m = LINE_RE.match(raw) or GAME_LINE_RE.match(raw)
        if m:
            rows.append((m.groupdict().get("src") or "", m.group("time"), m.group("text")))
        elif raw.strip():
            rows.append(("", "", raw))
    return rows


def analyse(path):
    rows = parse(path)
    marker_counts = Counter()
    marker_first = {}
    freeze_max = 0
    errors = Counter()
    error_first = {}
    last_pos = None
    ended = False
    crash_at = None
    for idx, (src, time, text) in enumerate(rows):
        if SESSION_END_RE.search(text):
            ended = True
        if ERROR_RE.search(text):
            key = NORMALIZE_RE.sub("N", text)[:140]
            errors[key] += 1
            error_first.setdefault(key, (idx, time, text[:200]))
            if re.search(r"NullReference|Unhandled|FATAL|Exception", text):
                crash_at = idx
        for name, pattern, _ in MARKERS:
            m = re.search(pattern, text)
            if m:
                marker_counts[name] += 1
                marker_first.setdefault(name, (time, text[:200]))
                if name == "вылет/заморозка кадра":
                    freeze_max = max(freeze_max, int(m.group(1)))
        if "POS HEALTH(client)" in text or "POS HEALTH(host)" in text:
            last_pos = text[:300]
    return {
        "path": path,
        "role": role_of(path, rows[0][0] if rows else ""),
        "lines": len(rows),
        "first_time": next((t for _, t, _ in rows if t), "?"),
        "last_time": next((t for _, t, _ in reversed(rows) if t), "?"),
        "ended": ended,
        "crash_at": crash_at,
        "rows": rows,
        "marker_counts": marker_counts,
        "marker_first": marker_first,
        "freeze_max": freeze_max,
        "errors": errors,
        "error_first": error_first,
        "last_pos": last_pos,
    }


def section_file(a):
    out = [f"## {os.path.basename(a['path'])} — {a['role']}", ""]
    out.append(f"- строк: {a['lines']}, время {a['first_time']} … {a['last_time']}")
    if a["role"] == "игра":
        out.append("- завершение: лог игры, признак «Session stopped» к нему не относится")
    elif a["ended"]:
        out.append("- завершение: штатное (есть «Session stopped»)")
    else:
        out.append("- завершение: **нет штатного завершения** — возможен вылет или обрыв")
    if a["crash_at"] is not None:
        out.append(f"- последняя ошибка с исключением на строке {a['crash_at'] + 1}")
    out.append("")

    if a["marker_counts"]:
        out.append("| Метка | Кол-во | Первый раз | Что значит |")
        out.append("|---|---|---|---|")
        meaning = {name: text for name, _, text in MARKERS}
        for name, count in a["marker_counts"].most_common():
            first_time, first_text = a["marker_first"][name]
            extra = f" (макс. {a['freeze_max']} мс)" if name == "вылет/заморозка кадра" else ""
            out.append(f"| {name}{extra} | {count} | {first_time} | {meaning[name]} |")
        out.append("")
    else:
        out.append("Ключевых меток нет.")
        out.append("")

    if a["errors"]:
        out.append("### Ошибки (кластеры, числа заменены на N)")
        out.append("")
        for key, count in a["errors"].most_common(10):
            idx, time, text = a["error_first"][key]
            out.append(f"- **×{count}** {time} — `{text}`")
        out.append("")

    if a["last_pos"]:
        out.append("### Последний POS HEALTH")
        out.append("")
        out.append(f"`{a['last_pos']}`")
        out.append("")

    tail = [r for r in a["rows"] if r[2].strip()][-12:]
    if tail:
        out.append("### Последние строки")
        out.append("")
        out.append("```")
        for src, time, text in tail:
            prefix = f"[{src}] " if src else ""
            out.append(f"{time} {prefix}{text[:180]}")
        out.append("```")
        out.append("")
    return "\n".join(out)


def section_overview(results):
    out = ["## Сводка", ""]
    out.append("| Файл | Роль | Строк | Завершение | Ошибок | Заморозка макс. |")
    out.append("|---|---|---|---|---|---|")
    for a in results:
        ended = "—" if a["role"] == "игра" else ("штатное" if a["ended"] else "**нет**")
        errors = sum(a["errors"].values())
        out.append(
            f"| {os.path.basename(a['path'])} | {a['role']} | {a['lines']} | {ended} | {errors} | {a['freeze_max']} мс |"
        )
    out.append("")
    hints = []
    for a in results:
        if a["role"] != "игра" and not a["ended"] and a["lines"] > 0:
            hints.append(f"{os.path.basename(a['path'])}: обрыв без штатного завершения — смотреть последние строки")
        if a["freeze_max"] >= 1000:
            hints.append(f"{os.path.basename(a['path'])}: заморозка кадра {a['freeze_max']} мс")
        if a["marker_counts"].get("рассинхрон состояния", 0) > 0:
            hints.append(f"{os.path.basename(a['path'])}: рассинхрон состояния мода (STATE-CHECK) — см. README_DEV")
    if hints:
        out.append("### На что посмотреть первым")
        out.append("")
        out.extend(f"- {h}" for h in hints)
        out.append("")
    return "\n".join(out)


def main():
    # консоль Windows по умолчанию не UTF-8: русский текст иначе печатается кракозябрами
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="Сводка логов мультиплеера")
    parser.add_argument("files", nargs="+", help="лог-файлы")
    parser.add_argument("-o", "--out", help="записать markdown в файл (иначе в stdout)")
    args = parser.parse_args()

    results = []
    for path in args.files:
        if not os.path.isfile(path):
            print(f"не найден: {path}", file=sys.stderr)
            continue
        results.append(analyse(path))
    if not results:
        print("нечего разбирать", file=sys.stderr)
        return 1

    report = ["# Сводка логов", ""]
    report.append(section_overview(results))
    for a in results:
        report.append(section_file(a))
    text = "\n".join(report)

    if args.out:
        with open(args.out, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        print(f"записано: {args.out}")
    else:
        sys.stdout.write(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())

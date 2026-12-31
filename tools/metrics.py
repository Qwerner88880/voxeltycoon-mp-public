#!/usr/bin/env python3
# Разбор файлов показателей metrics-*.csv (docs/METRICS.md). Только стандартная библиотека.
#   python tools/metrics.py <файл или папка> ...        таблица по каждому файлу
#   python tools/metrics.py --compare <до> <после>      сравнение двух прогонов
#   python tools/metrics.py --self-test                 проверка самого скрипта без игры
import argparse
import csv
import io
import math
import sys
import tempfile
from pathlib import Path

# столбец, название, делитель, «больше — лучше», порог «внимание», порог «плохо».
# Пороги те же, что в src/VoxelTycoonMP/Core/Metrics/MetricsVerdict.cs.
INDICATORS = [
    ("agree_pct", "Согласие с хостом, %", 1, True, 99, 95),
    ("mismatch_now_s", "Расхождение длится, с", 1, False, 10, 60),
    ("veh_err_mean_m", "Ошибка транспорта, м", 1, False, 1, 3),
    ("veh_jumps", "Скачки машин за 10 с", 1, False, 1, 3),
    ("rtt_ms", "Пинг, мс", 1, False, 100, 200),
    ("rx_bps", "Приём, КБ/с", 1024, False, 150, 600),
    ("tx_bps", "Отправка, КБ/с", 1024, False, 150, 600),
    ("q_outbox_kb", "Очередь отправки, КБ", 1, False, 256, 2048),
    ("mono_used_mb", "Память Mono, МБ", 1, False, None, None),
    ("mem_growth_mb_min", "Рост памяти, МБ/мин", 1, False, 5, 20),
    ("mod_alloc_kb_s", "Выделяет мод, КБ/с", 1, False, None, None),
    ("fps", "Кадров в секунду", 1, True, None, None),
    ("frame_p95_ms", "Кадр игры p95, мс", 1, False, 25, 40),
    ("mod_avg_ms", "Мод на кадр, мс", 1, False, None, None),
    ("mod_p95_ms", "Мод на кадр p95, мс", 1, False, 2, 5),
    ("slow33_pct", "Кадров дольше 33 мс, %", 1, False, 1, 5),
]

# изменение меньше этой доли не считается ухудшением
WORSE_SHARE = 0.10


def load(path):
    """Комментарий первой строки и строки таблицы; обрезанная последняя строка отбрасывается."""
    text = Path(path).read_text(encoding="utf-8", errors="replace")
    lines = text.splitlines()
    comment = ""
    if lines and lines[0].startswith("#"):
        comment = lines.pop(0).lstrip("# ")
    rows = [r for r in csv.DictReader(io.StringIO("\n".join(lines))) if r.get("verdict") is not None]
    return comment, rows


def values(rows, column, scale):
    found = []
    for row in rows:
        try:
            number = float(row.get(column) or "")
        except ValueError:
            continue
        if math.isfinite(number):
            found.append(number / scale)
    return found


def percentile(sorted_values, share):
    return sorted_values[max(0, math.ceil(len(sorted_values) * share) - 1)]


def summarize(rows):
    result = {}
    for column, _, scale, higher, warn, bad in INDICATORS:
        found = sorted(values(rows, column, scale))
        if not found:
            continue
        # p95 берётся с плохой стороны: для «больше — лучше» это нижний хвост
        ordered = sorted(found, reverse=higher)
        p95 = percentile(ordered, 0.95)
        result[column] = {
            "avg": sum(found) / len(found),
            "p95": p95,
            "worst": ordered[-1],
            "verdict": verdict(p95, higher, warn, bad),
        }
    return result


def verdict(value, higher, warn, bad):
    if warn is None:
        return ""
    if higher:
        return "плохо" if value < bad else "внимание" if value < warn else "норма"
    return "плохо" if value >= bad else "внимание" if value >= warn else "норма"


def shown(value):
    return f"{value:.0f}" if abs(value) >= 100 else f"{value:.2f}"


def report(path):
    comment, rows = load(path)
    out = [f"{Path(path).name}: {comment}; окон по 10 с: {len(rows)}"]
    out.append(f"  {'показатель':<28}{'среднее':>10}{'p95':>10}{'худшее':>10}  оценка")
    summary = summarize(rows)
    for column, title, *_ in INDICATORS:
        if column in summary:
            item = summary[column]
            out.append(f"  {title:<28}{shown(item['avg']):>10}{shown(item['p95']):>10}{shown(item['worst']):>10}  {item['verdict']}")
    return "\n".join(out)


def files_of(target):
    path = Path(target)
    if path.is_dir():
        return sorted(path.glob("metrics-*.csv"))
    return [path]


def rows_of(target):
    rows = []
    for file in files_of(target):
        rows.extend(load(file)[1])
    return rows


def worse(before, after, higher):
    """Ухудшилось ли среднее больше чем на 10 %."""
    delta = before - after if higher else after - before
    if delta <= 1e-9:
        return False
    return before == 0 or delta / abs(before) > WORSE_SHARE


def compare(before, after):
    old, new = summarize(rows_of(before)), summarize(rows_of(after))
    out = [f"  {'показатель':<28}{'было':>10}{'стало':>10}{'изменение':>11}  (средние)"]
    bad = []
    for column, title, _, higher, *_ in INDICATORS:
        if column not in old or column not in new:
            continue
        a, b = old[column]["avg"], new[column]["avg"]
        change = f"{(b - a) / abs(a) * 100:+.0f} %" if a else "—"
        mark = ""
        if worse(a, b, higher):
            mark = "  ХУЖЕ"
            bad.append(title)
        out.append(f"  {title:<28}{shown(a):>10}{shown(b):>10}{change:>11}{mark}")
    out.append("Стало хуже: " + (", ".join(bad) if bad else "ничего"))
    return "\n".join(out)


def self_test():
    header = "t_s,fps,mod_p95_ms,rtt_ms,agree_pct,rx_bps,slow_section,verdict"
    before = ["10,60,1,50,100,10240,inbox,ok", "20,58,1.2,60,100,10240,inbox,ok", "30,59,,55,99.5,10240,ui,ok"]
    after = ["10,30,6,50,80,20480,inbox,bad", "20,30,6,60,82,20480,inbox,bad", "30,30,6,55,81,20480,ui,bad", "40,3"]
    failed = []

    def check(name, passed):
        print(("PASS " if passed else "FAIL ") + name)
        if not passed:
            failed.append(name)

    with tempfile.TemporaryDirectory() as folder:
        first, second = Path(folder, "before"), Path(folder, "after")
        for target, rows in ((first, before), (second, after)):
            target.mkdir()
            Path(target, "metrics-20000101-000000-000-guest.csv").write_text(
                "\n".join(["# test", header] + rows) + "\n", encoding="utf-8")
        summary = summarize(rows_of(first))
        check("среднее и пустые клетки", abs(summary["mod_p95_ms"]["avg"] - 1.1) < 1e-9)
        check("худшее для «больше — лучше» — наименьшее", summary["fps"]["worst"] == 58)
        check("перевод байт в КБ", summary["rx_bps"]["avg"] == 10)
        check("обрезанная строка отброшена", len(rows_of(second)) == 3)
        check("оценка «плохо»", summarize(rows_of(second))["mod_p95_ms"]["verdict"] == "плохо")
        text = compare(first, second)
        marked = [line for line in text.splitlines() if line.endswith("ХУЖЕ")]
        check("ухудшения отмечены", len(marked) == 4 and not any("Пинг" in line for line in marked))
        check("отчёт по файлу строится", "окон по 10 с: 3" in report(files_of(first)[0]))
        check("малое изменение не ухудшение", not worse(100, 109, False) and worse(100, 111, False) and worse(100, 89, True))
    return 1 if failed else 0


def main():
    parser = argparse.ArgumentParser(description="Разбор файлов показателей VoxelTycoonMP")
    parser.add_argument("paths", nargs="*", help="файлы metrics-*.csv или папки с ними")
    parser.add_argument("--compare", nargs=2, metavar=("ДО", "ПОСЛЕ"))
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="replace")
    if args.self_test:
        return self_test()
    if args.compare:
        print(compare(*args.compare))
        return 0
    found = [file for target in args.paths for file in files_of(target)]
    if not found:
        parser.print_help()
        return 2
    for file in found:
        print(report(file))
    return 0


if __name__ == "__main__":
    sys.exit(main())

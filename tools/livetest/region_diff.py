"""Сравнить регионы, появившиеся за прогон на карте, у хоста и гостя: высоты клеток и постройки городов.

Запуск: python tools/livetest/region_diff.py <папка прогона>
Город растёт и между замерами сторон, поэтому несколько лишних построек у одной из них — не ошибка.
"""
import glob
import os
import re
import sys


def read(folder):
    heights, pieces, plants = {}, set(), 0
    for path in glob.glob(os.path.join(folder, "mp-*.log")):
        with open(path, encoding="utf-8", errors="replace") as log:
            for line in log:
                if "LIVETEST-REGION " not in line:
                    continue
                match = re.search(r" id=(\d+) x=(-?\d+) heights=(\S*)", line)
                if match:
                    heights[int(match[1]), int(match[2])] = match[3]
                    continue
                match = re.search(r" piece=(\S+)", line)
                if match:
                    pieces.add(match[1])
                match = re.search(r" plants=(\d+)", line)
                if match:
                    plants += int(match[1])
    return heights, pieces, plants


def main():
    run = sys.argv[1]
    host, guest = read(os.path.join(run, "host")), read(os.path.join(run, "guest"))
    if not host[0] or not guest[0]:
        print("замера региона нет: хост {}, гость {}".format(len(host[0]), len(guest[0])))
        return 1
    cells = [(x, i, ord(a) - ord(b)) for x in host[0] for i, (a, b) in enumerate(zip(host[0][x], guest[0].get(x, "")))
             if a != b]
    print("регионов: хост {}, гость {}".format(*(len({r for r, _ in side[0]}) for side in (host, guest))))
    print("клеток {}, высота разная у {}: {}".format(sum(map(len, host[0].values())), len(cells), cells[:20]))
    print("построек: хост {}, гость {}; растений: хост {}, гость {}".format(
        len(host[1]), len(guest[1]), host[2], guest[2]))
    print("только у хоста:", sorted(host[1] - guest[1])[:20])
    print("только у гостя:", sorted(guest[1] - host[1])[:20])
    return 1 if cells else 0


if __name__ == "__main__":
    sys.exit(main())

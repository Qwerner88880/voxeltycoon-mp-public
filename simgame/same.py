#!/usr/bin/env python3
"""Сходится ли игра без движка с настоящей: два прогона одного сценария, стенда и симулятора.

  python simgame/same.py <папка прогона _livetest/…> <папка прогона _simgame/…>
Сверяются итог судьи, исход каждого шага у обеих сторон и состав мира после последнего шага.
Деньги и груз не сверяются: в игре они каждый раз свои. Код выхода 1 — исходы разошлись."""
import glob
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
JUDGE = os.path.join(os.path.dirname(HERE), "tools", "livetest", "verdict.py")
WORLD = ("trackedBuildings", "routes", "vehicles", "vehiclesWithRoute", "companies")


def read(run):
    # судит нынешний судья: прошлый приговор мог вынести старый
    said = subprocess.run([sys.executable, JUDGE, run], capture_output=True, text=True, encoding="utf-8", env=dict(os.environ, PYTHONUTF8="1")).stdout
    steps, world = {}, {}
    for role in ("host", "guest", "guest2"):
        for path in sorted(glob.glob(os.path.join(run, role, "mp-*.log"))):
            for line in open(path, encoding="utf-8", errors="replace"):
                if "LIVETEST-ACTION " in line:
                    f = dict(re.findall(r"(\w+)=(\S+)", line))
                    if f.get("role", "").startswith(role[:5]):
                        steps[role, int(f["id"]), f["kind"]] = "да" if f.get("ok") == "1" else f.get("reason")
                elif "LIVETEST-STATE " in line:
                    world[role] = {k: v for k, v in re.findall(r"(\w+)=(\S+)", line) if k in WORLD}
    return re.findall(r"ПРОВАЛ \((\w+)\)", "".join(l for l in said.splitlines(True) if l.startswith("ИТОГ"))), steps, world


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    real, ours = read(sys.argv[1]), read(sys.argv[2])
    apart = 0
    print("судья: игра — {}, симулятор — {}".format(*("без замечаний" if not r[0] else "провалы " + ", ".join(sorted(r[0])) for r in (real, ours))))
    for key in sorted(set(real[1]) | set(ours[1]), key=lambda k: (k[1], k[0])):
        here, there = real[1].get(key, "не было"), ours[1].get(key, "не было")
        if here != there:
            apart += 1
            print("  шаг {1} {2} ({0}): игра — {3}, симулятор — {4}".format(*key, here, there))
    for role in sorted(set(real[2]) & set(ours[2])):
        for field in WORLD:
            here, there = real[2][role].get(field), ours[2][role].get(field)
            if here != there:
                print("  мир {}, {}: игра {}, симулятор {}".format(role, field, here, there))
    print("шагов {}, исходы разошлись у {}".format(len(set(real[1]) | set(ours[1])), apart))
    return 1 if apart or bool(real[0]) != bool(ours[0]) else 0


if __name__ == "__main__":
    sys.exit(main())

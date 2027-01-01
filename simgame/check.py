#!/usr/bin/env python3
"""Проверка правки мода одной командой: собрать мод и проиграть в игре без окна то, чего правка касается.

  python simgame/check.py                  темы по изменённым файлам (против main)
  python simgame/check.py аварии склады    только названные темы
  python simgame/check.py --all            все сценарии
  python simgame/check.py --list           темы и их сценарии
Код выхода 0 — всё прошло."""
import argparse
import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)

# тема: (сценарии, куски путей, по которым она выбирается)
TOPICS = {
    "основа": (["basic"], []),
    "стройка": (["guestbuild2", "guestdemolish1", "rename1"], ["Build", "World/Track", "World/Building", "Operations"]),
    "снос и откат": (["rollback_cases", "guest_commands", "trioguest1"], ["Removal", "Demolish", "Rollback", "Mutation"]),
    "рельсы и сигналы": (["signals1", "wired_rail", "crossing_water"], ["Rail", "Signal", "Wire", "LinkCheck", "Crossing"]),
    "машины и маршруты": (["guest_route", "late14", "fault_vehicle_purchase", "guest_commands2"], ["Vehicle", "Route"]),
    "аварии": (["crash1", "crash2", "crash_water"], ["Vehicle", "Wreck", "TNT"]),
    "земля и взрывы": (["walk_tnt", "crossing_water"], ["Terrain", "TNT", "WorldZones"]),
    "производство и склады": (["production1", "storage1", "guest_commands", "guest_commands2"], ["Economy/Production", "Economy/Devices", "Economy/Mines", "Storage"]),
    "города и деньги": (["city1", "late12", "guest_commands2"], ["Cities", "Money", "Economy/Company", "Loan"]),
    "банкротство": (["bankruptcy", "bankruptcy_coop"], ["Debt", "Bankrupt"]),
    "раздельные компании": (["separate1", "separate_contracts", "separate_deposit", "separate_license", "separate_progress"],
                            ["Separate", "Compan", "Contract", "Deposit", "Ownership"]),
    "права": (["rights1"], ["Permission", "Rights"]),
    "вход и переподключение": (["rejoin1", "late15", "reenter3"], ["Join", "Session", "Save", "VoxelTycoonMP.Net", "ModEntry"]),
    "падение хоста": (["hostkill1", "hostkill_journal"], ["Journal", "Save", "Pipeline"]),
    "смена мира": (["hostswitch", "reloadworld", "pause_save", "backup"], ["Save", "ModEntry", "Mods"]),
    "трое игроков": (["trio1"], ["VoxelTycoonMP.Net", "Pipeline"]),
}


def changed():
    def lines(*command):
        done = subprocess.run(["git", "-C", REPO, *command], capture_output=True, text=True, encoding="utf-8")
        return done.stdout.splitlines() if done.returncode == 0 else []
    base = (lines("merge-base", "HEAD", "origin/main") or lines("merge-base", "HEAD", "main") or ["HEAD"])[0]
    return [p for p in lines("diff", "--name-only", base) + lines("ls-files", "--others", "--exclude-standard") if p.startswith("src/")]


def main():
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("topics", nargs="*", help="темы, можно началом слова")
    parser.add_argument("--all", action="store_true")
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--no-build", action="store_true", help="мод уже собран")
    parser.add_argument("--line", default="0.90", choices=["0.89", "0.90"])
    parser.add_argument("--jobs", type=int, default=0, help="сколько партий рядом; по умолчанию решает stand.py по памяти")
    parser.add_argument("--mode", default="full", choices=["fast", "full", "strict"], help="fast — для повседневных правок, full — перед слиянием")
    parser.add_argument("--dry", action="store_true", help="только показать, что будет проверено")
    parser.add_argument("--big", action="store_true", help="на больших сохранениях с полными ожиданиями, как на стенде: долго и много памяти")
    args = parser.parse_args()
    if args.list:
        for name, (scenarios, _) in TOPICS.items():
            print("%-24s %s" % (name, ", ".join(scenarios)))
        return 0
    if args.topics:
        chosen = [n for n in TOPICS if any(n.startswith(t.lower()) for t in args.topics)]
        unknown = [t for t in args.topics if not any(n.startswith(t.lower()) for n in TOPICS)]
        if unknown:
            raise SystemExit("нет такой темы: %s. Список: --list" % ", ".join(unknown))
    else:
        files = changed()
        chosen = ["основа"] + [n for n, (_, parts) in TOPICS.items() if any(p.lower() in f.lower() for p in parts for f in files)]
        print("изменено файлов мода: %d" % len(files))
    names = [] if args.all else list(dict.fromkeys(s for n in chosen for s in TOPICS[n][0]))
    print("темы: " + ("все" if args.all else ", ".join(chosen)))
    print("сценарии (%s): %s" % (len(names) or "все", ", ".join(names) or "—"))
    if args.dry:
        return 0
    if not args.no_build:
        bash = next((p for p in (r"C:\Program Files\Git\bin\bash.exe",) if os.path.exists(p)), shutil.which("bash"))
        built = subprocess.run([bash, "simgame/build.sh", args.line], cwd=REPO, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if built.returncode:
            print("мод не собрался:\n" + "\n".join((built.stdout + built.stderr).splitlines()[-15:]))
            return 1
    return subprocess.run([sys.executable, os.path.join(HERE, "stand.py"), *names, "--jobs", str(args.jobs), "--line", args.line,
                           *(["--world", "big", "--mode", "strict"] if args.big else ["--mode", args.mode])]).returncode


if __name__ == "__main__":
    sys.exit(main())

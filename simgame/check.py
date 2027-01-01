#!/usr/bin/env python3
"""Проверка правки мода одной командой: собрать мод и проиграть в игре без окна то, чего правка касается.

  python simgame/check.py                  темы по изменённым файлам; сценарий, который на этих же файлах уже прошёл, пропускается
  python simgame/check.py --again          то же, но пройденное переигрывается
  python simgame/check.py аварии склады    только названные темы
  python simgame/check.py --all            все сценарии
  python simgame/check.py --list           темы и их сценарии
Код выхода 0 — всё прошло."""
import argparse
import glob
import hashlib
import json
import os
import shutil
import subprocess
import sys

import stand

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)

# тема: (сценарии, куски путей, по которым она выбирается)
TOPICS = {
    "основа": (["basic"], []),
    "стройка": (["guestbuild2", "guestdemolish1", "rename1"], ["Build", "World/Track", "World/Building", "Operations"]),
    "снос и откат": (["rollback_cases", "guest_commands", "trioguest1"], ["Removal", "Demolish", "Rollback", "Mutation"]),
    "рельсы и сигналы": (["signals1", "wired_rail", "crossing_water"], ["Rail", "Signal", "Wire", "LinkCheck", "Crossing"]),
    "машины и маршруты": (["guest_route", "late14", "fault_vehicle_purchase", "guest_commands", "guest_commands2", "guest_unlink"], ["Vehicle", "Route"]),
    "аварии": (["crash1", "crash2", "crash_water"], ["Vehicle", "Wreck", "TNT"]),
    "земля и взрывы": (["walk_tnt", "crossing_water", "crash_water"], ["Terrain", "TNT", "WorldZones"]),
    "производство и склады": (["production1", "storage1", "guest_commands", "guest_commands2"], ["Economy/Production", "Economy/Devices", "Economy/Mines", "Storage", "Conveyor", "MiscIntents"]),
    "города и деньги": (["city1", "late12", "guest_commands2"], ["Cities", "Money", "Economy/Company", "Loan"]),
    "банкротство": (["bankruptcy", "bankruptcy_coop"], ["Debt", "Bankrupt"]),
    "раздельные компании": (["separate1", "separate_contracts", "separate_deposit", "separate_license", "separate_progress"],
                            ["Separate", "Compan", "Contract", "Deposit", "Ownership"]),
    "права": (["rights1"], ["Permission", "Rights"]),
    "вход и переподключение": (["rejoin1", "late15", "reenter3", "version_refused"], ["Join", "Session", "Save", "VoxelTycoonMP.Net", "ModEntry"]),
    "падение хоста": (["hostkill1", "hostkill_journal"], ["Journal", "Save", "Pipeline"]),
    "смена мира": (["hostswitch", "reloadworld", "pause_save", "backup"], ["Save", "ModEntry", "Mods"]),
    "метки и призраки": (["presence"], ["Presence", "Preview", "GhostRelay", "SocialRelay"]),
    "трое игроков": (["trio1"], ["VoxelTycoonMP.Net", "Pipeline"]),
}


MODES = ["fast", "full", "strict"]
PASSED = os.path.join(HERE, "bin", "passed.txt")


def prints(*patterns):
    """Отпечатки файлов: имя — содержимое."""
    files = [f for p in patterns for f in glob.glob(os.path.join(REPO, p), recursive=True) if os.path.isfile(f)]
    return {os.path.relpath(f, REPO).replace(os.sep, "/"): hashlib.sha1(open(f, "rb").read()).hexdigest()[:16]
            for f in files if not {"bin", "obj"} & set(os.path.relpath(f, REPO).split(os.sep))}


def now(line):
    """На чём проверяем: файлы мода и отдельно всё, чем проверяем."""
    tools = prints("simgame/**/*.cs", "simgame/*.py", "simgame/build.sh", "tools/livetest/*.py", "tools/livetest/LiveTest.ps1")
    game = os.path.join(os.path.dirname(REPO), "VoxelTycoon_Data", "Managed", "VoxelTycoon.dll")
    tools["game"] = os.path.getmtime(game) if os.path.exists(game) else 0
    return {"line": line, "tools": hashlib.sha1(json.dumps(tools, sort_keys=True).encode()).hexdigest()[:16],
            "mod": prints("src/**/*.cs", "src/*.csproj", "src/*.props", "src/*.json")}


def parts_of(name):
    """По каким кускам путей выбирается сценарий; None — по любому файлу мода."""
    found = [parts for scenarios, parts in TOPICS.values() if name in scenarios]
    return None if not found or [] in found else [p for parts in found for p in parts]


def proved(name, before, state, mode):
    """Сценарий уже прошёл, и с тех пор не менялось ничего, что его касается. Общий файл, которого нет ни в одной теме, касается всех."""
    last = before.get(state["line"] + " " + name)
    if not last or MODES.index(last["mode"]) < MODES.index(mode) or last["tools"] != state["tools"] or last["scenario"] != scenario_print(name):
        return False
    mine, known = parts_of(name), [p.lower() for _, parts in TOPICS.values() for p in parts]
    moved = [f.lower() for f in set(last["mod"]) | set(state["mod"]) if last["mod"].get(f) != state["mod"].get(f)]
    return not any(mine is None or any(p.lower() in f for p in mine) or not any(p in f for p in known) for f in moved)


def scenario_print(name):
    return "".join(prints("tools/livetest/scenarios/%s.txt" % name, "simgame/scenarios/%s.txt" % name).values())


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
    parser.add_argument("--mode", choices=MODES, help="сам выбирает fast, а с --all — full")
    parser.add_argument("--again", action="store_true", help="переиграть и то, что на этих же файлах уже прошло")
    parser.add_argument("--dry", action="store_true", help="только показать, что будет проверено")
    parser.add_argument("--big", action="store_true", help="на больших сохранениях с полными ожиданиями, как на стенде: долго и много памяти")
    args = parser.parse_args()
    args.mode = args.mode or ("full" if args.all else "fast")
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
    if args.line == "0.89" and names:
        missing = [n for n in names if n in stand.ONLY_090]
        names = [n for n in names if n not in missing]
        if missing:
            print("в игре 0.89 этого нет (%d): %s" % (len(missing), ", ".join(missing)))
        if not names:
            # пустой список stand.py понял бы как «все»
            print("проверять на 0.89 нечего, ничего не проверено")
            return 1
    state, before = now(args.line), stand.remembered()
    if names and not args.again and not args.big:
        done = [n for n in names if proved(n, before, state, args.mode)]
        names = [n for n in names if n not in done]
        if done:
            print("уже пройдены на этих файлах (%d): %s" % (len(done), ", ".join(done)))
        if not names:
            print("проверять нечего: всё, чего касается правка, уже пройдено. Переиграть: --again")
            return 0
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
    passed = PASSED
    if os.path.exists(passed):
        os.remove(passed)
    # до конца прогона прежний успех не в счёт: провал или обрыв не должны прятаться за ним
    stand.forget(args.line, names)
    code = subprocess.run([sys.executable, os.path.join(HERE, "stand.py"), *names, "--jobs", str(args.jobs), "--line", args.line, "--passed", passed,
                           *(["--world", "big", "--mode", "strict"] if args.big else ["--mode", args.mode])]).returncode
    # файлы могли измениться, пока шли партии, а с --no-build сборка может быть от других файлов: тогда записывать нечего
    if not args.no_build and os.path.exists(passed) and now(args.line) == state:
        before = stand.remembered()
        for name in open(passed, encoding="utf-8").read().split():
            before[args.line + " " + name] = {"mode": args.mode, "tools": state["tools"], "scenario": scenario_print(name), "mod": state["mod"]}
        json.dump(before, open(stand.GREEN, "w", encoding="utf-8"))
    return code


if __name__ == "__main__":
    sys.exit(main())

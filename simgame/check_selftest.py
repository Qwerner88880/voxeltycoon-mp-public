#!/usr/bin/env python3
"""Проверка самого check.py без игры: партии подменены, настоящие здесь выбор сценариев и память о прошедших."""
import contextlib
import io
import os
import shutil
import subprocess
import sys
import tempfile
import types

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check
import stand

failed = 0


def expect(name, good):
    global failed
    failed += not good
    print("%s %s" % ("OK    " if good else "ПРОВАЛ", name))


def run(*arguments, red=(), crash=False, during=None):
    """Запустить check.py с подменёнными партиями. Возвращает сыгранные сценарии (None — партий не было) и код выхода."""
    played = []

    def parties(command, **options):
        if command[0] == "git":
            return real(command, **options)
        if "--jobs" not in command:
            return types.SimpleNamespace(returncode=0)  # сборка мода
        names = command[2:command.index("--jobs")]
        played.append(names)
        if during:
            during()
        if not crash:
            open(command[command.index("--passed") + 1], "w", encoding="utf-8").write("\n".join(n for n in names if n not in red))
        return types.SimpleNamespace(returncode=int(crash or any(n in red for n in names)))

    real, argv, sys.argv = subprocess.run, sys.argv, ["check.py", *arguments]
    check.subprocess.run = parties
    try:
        with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO(), encoding="utf-8")):
            code = check.main()
    finally:
        check.subprocess.run, sys.argv = real, argv
    return (played[0] if played else None), code


def direct(*arguments, outcome=0):
    """Запустить stand.py с подменёнными партиями: outcome — чем кончается каждая, исключение — прогон прерван."""
    class Party:
        def __init__(self, scenario, args, again=False):
            self.name, self.scenario, self.again = os.path.splitext(os.path.basename(scenario))[0], scenario, again
            self.folder, self.options, self.cost = stand.REPO, {}, []

        def number_of(self, _):
            return 0

        def weight(self):
            return 1

        def saves(self):
            return set()

        def play(self):
            if isinstance(outcome, BaseException):
                raise outcome
            return self, outcome, 0, []

    real, argv, runs = stand.Run, sys.argv, stand.RUNS
    stand.Run, stand.RUNS, sys.argv = Party, os.path.join(os.path.dirname(stand.GREEN), "runs"), ["stand.py", *arguments]
    try:
        with contextlib.redirect_stdout(io.TextIOWrapper(io.BytesIO(), encoding="utf-8")):
            return stand.main()
    except (SystemExit, KeyboardInterrupt) as stop:
        return stop
    finally:
        stand.Run, stand.RUNS, sys.argv = real, runs, argv


def skipped(*arguments):
    return run(*arguments) == (None, 0)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    with tempfile.TemporaryDirectory() as folder:
        stand.GREEN = os.path.join(folder, "green.json")
        check.PASSED = os.path.join(folder, "passed.txt")
        played, _ = run("права")
        expect("первый раз сценарий играется", played == ["rights1"])
        expect("прошедший на тех же файлах пропускается", run("права") == (None, 0))
        _, code = run("права", "--again", red=["rights1"])
        expect("провал при повторе виден в коде выхода", code == 1)
        played, _ = run("права")
        expect("после провала сценарий играется снова", played == ["rights1"])
        run("права", "--again", crash=True)
        played, _ = run("права")
        expect("после оборванного прогона сценарий играется снова", played == ["rights1"])
        run("права", "--again", "--no-build")
        played, _ = run("права")
        expect("успех со старой сборкой не записывается", played == ["rights1"])
        stand.forget("0.90", ["rights1"])
        played, _ = run("права")
        expect("провал у stand.py отменяет прежний успех", played == ["rights1"])
        run("банкротство", "--line", "0.89")
        run("--all", crash=True)
        expect("оборванный --all забывает всё своей версии, чужую не трогает",
               run("права")[0] == ["rights1"] and run("банкротство", "--line", "0.89") == (None, 0))
        run("раздельные", red=["separate1"])
        played, _ = run("раздельные")
        expect("из темы переигрывается только упавший", played == ["separate1"])
        played, _ = run("аварии", "--line", "0.89")
        expect("на 0.89 нет сценариев версии 0.90", played == ["crash2"])
        played, code = run("земля", "--line", "0.89")
        expect("тема, которой на 0.89 нет, не превращается во «все сценарии» и не считается пройденной", played is None and code == 1)
        played, _ = run("аварии")
        expect("на 0.90 тема играется целиком", set(played) == set(check.TOPICS["аварии"][0]))
        run("права", "--again")
        direct("rights1")
        expect("успех у stand.py прежний успех не отменяет", skipped("права"))
        direct("rights1", outcome=1)
        expect("провал у stand.py отменяет", run("права")[0] == ["rights1"])
        direct("rights1", outcome=KeyboardInterrupt())
        expect("прерванный stand.py отменяет", run("права")[0] == ["rights1"])
        expect("stand.py не играет на 0.89 сценарий версии 0.90", isinstance(direct("crash1", "--line", "0.89"), SystemExit))

        # сценарии и игры — копии во временной папке: настоящие файлы не меняются
        stand.SCENARIOS = shutil.copytree(stand.SCENARIOS, os.path.join(folder, "scenarios"))
        text = os.path.join(stand.SCENARIOS, "rights1.txt")

        def edit():
            open(text, "a", encoding="utf-8").write("\n# правка\n")
        run("права", "--again", during=edit)
        expect("сценарий, изменённый во время прогона, играется снова", run("права")[0] == ["rights1"])
        expect("и запоминается, когда больше не меняется", skipped("права"))
        for line in ("0.89", "0.90"):
            game = os.path.join(folder, line)
            library = os.path.join(game, "VoxelTycoon_Data", "Managed", "VoxelTycoon.dll")
            os.makedirs(os.path.dirname(library))
            open(library, "w").write("1")
        stand.game_folder = lambda line: os.path.join(folder, line)
        run("права", "--line", "0.89")
        run("права")
        open(os.path.join(folder, "0.89", "VoxelTycoon_Data", "Managed", "VoxelTycoon.dll"), "w").write("12")
        expect("обновление игры 0.89 сбрасывает её память, а 0.90 не трогает", skipped("права") and run("права", "--line", "0.89")[0] == ["rights1"])
        stand.SAVES = os.path.join(folder, "saves")
        os.makedirs(stand.SAVES)
        save = os.path.join(stand.SAVES, stand.options_of(os.path.join(stand.SCENARIOS, "crash2.txt"))["Save"])
        open(save, "w").write("1")
        run("аварии")
        about = os.stat(save)
        open(save, "w").write("2")
        os.utime(save, ns=(about.st_atime_ns, about.st_mtime_ns))
        expect("другое сохранение — сценарий играется снова, даже если размер и время те же", "crash2" in (run("аварии")[0] or []))

        # лёгкие копии миров: вместо игры копию «делает» подмена
        stand.WORLDS = os.path.join(folder, "worlds")
        os.makedirs(stand.WORLDS)
        made = []

        def mint(name, *_):
            made.append(name)
            open(os.path.join(stand.WORLDS, name + ".sav"), "w").close()
        stand.mint = mint
        args = types.SimpleNamespace(line="0.90", game=os.path.join(folder, "0.90"))
        first = stand.small(os.path.basename(save), args)
        expect("готовая копия мира берётся второй раз", stand.small(os.path.basename(save), args) == first and len(made) == 1)
        about = os.stat(save)
        open(save, "w").write("3")
        os.utime(save, ns=(about.st_atime_ns, about.st_mtime_ns))
        stand.save_print.cache_clear()
        second = stand.small(os.path.basename(save), args)
        expect("другое сохранение с теми же размером и временем — новая копия, старая убрана", second != first and os.listdir(stand.WORLDS) == [os.path.basename(second)])
        open(os.path.join(args.game, "VoxelTycoon_Data", "Managed", "VoxelTycoon.dll"), "w").write("123")
        expect("игра обновилась — новая копия", stand.small(os.path.basename(save), args) != second)

        run("права")
        name = stand.options_of(os.path.join(stand.SCENARIOS, "rights1.txt"))["Save"]
        open(os.path.join(stand.SAVES, name), "w").write("другое")
        expect("сохранение, на котором сценарий не идёт, его не трогает", skipped("права"))
        run("права", "--again", red=["rights1"])
        run("права", "--big")
        expect("успех на большой карте не прячет провал на маленькой", run("права")[0] == ["rights1"])
        run("права", "--big")
        expect("и не отменяет успех на маленькой", skipped("права"))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

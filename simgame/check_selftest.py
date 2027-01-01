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


def direct(*arguments, outcome=0, first=None, crashed=False):
    """Запустить stand.py с подменёнными партиями: outcome — чем кончается каждая, исключение — прогон прерван; first — чем первая
    попытка, crashed — что она кончилась падением."""
    class Party:
        def __init__(self, scenario, args, again=False):
            self.name, self.scenario, self.again = os.path.splitext(os.path.basename(scenario))[0], scenario, again
            self.crashed = crashed and not again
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
            return self, outcome if first is None or self.again else first, 0, []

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
    os.makedirs(os.path.join(stand.HERE, "bin"), exist_ok=True)
    with tempfile.TemporaryDirectory(dir=os.path.join(stand.HERE, "bin")) as folder:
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
        real_mint, stand.mint = stand.mint, mint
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
        # обновление видит следующий запуск: за один прогон папку игры обходят один раз
        stand.game_print.cache_clear()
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
        # одно ядро с двумя потоками
        count, os.cpu_count = os.cpu_count, lambda: 2
        expect("не дождались в первый раз, но повтор прошёл — успех", direct("rights1", first=1) == 0)
        expect("падение в первый раз повтором не прощается", direct("rights1", first=1, crashed=True) == 1)
        expect("стенд запускается на двух логических процессорах", direct("rights1") == 0)
        os.cpu_count = count
        processes(folder, real_mint)
    return 1 if failed else 0


def processes(folder, mint):
    """Чем кончились процессы партии и генератора мира: вместо игры короткая программа с нужным кодом выхода."""
    fake = os.path.join(folder, "fake.py")
    open(fake, "w").write("""import glob, os, sys
home = sys.argv[sys.argv.index("--home") + 1]
open(os.path.join(home, "Saves", "made.sav"), "w").write("world")
if os.path.isdir(os.path.join(home, "host")):
    open(os.path.join(home, "host", "mp-1.log"), "w").write("LIVETEST-ACTION ok=1\\n")
role = next(a[5:] for a in sys.argv if a.startswith("role="))
print("last words of " + role)
sys.exit(int(os.environ.get("FAKE_" + role, "0")))
""")
    stand.programs = lambda args: [sys.executable, fake, "", "--mods", ""]
    stand.RUNS = os.path.join(folder, "played")
    world = os.path.join(folder, "world.sav")
    open(world, "w").close()
    stand.small = lambda *_: world
    args = types.SimpleNamespace(line="0.90", game=folder, world="small", mode="full", deadline=60, profile=False, costs=False, time=None)
    real = subprocess.run

    def judge(command, **options):
        return types.SimpleNamespace(returncode=0, stdout="", stderr="") if "verdict.py" in "".join(command) else real(command, **options)

    def party(**codes):
        os.environ.update({"FAKE_" + role: str(code) for role, code in codes.items()})
        stand.subprocess.run = judge
        try:
            run = stand.Run(os.path.join(stand.SCENARIOS, "rights1.txt"), args)
            run.folder += "-%d" % len(os.listdir(stand.RUNS)) if os.path.isdir(stand.RUNS) else ""
            run.clock, run.script = os.path.join(run.folder, "clock.bin"), os.path.join(run.folder, "scenario.txt")
            return run.play()[1::2]
        finally:
            stand.subprocess.run = real
            for role in codes:
                del os.environ["FAKE_" + role]
    expect("партия, где все закрылись сами, проходит", party() == (0, []))
    expect("ошибки в журнале игры разбирает судья, а не код выхода", party(guest=10) == (0, []))
    for role in ("host", "guest"):
        code, fails = party(**{role: 5})
        expect("упал %s — провал, даже если судья доволен" % role, code == 1 and role in fails[0] and "last words" in fails[0])
    expect("игра, которая не закрылась до конца срока, — провал", party(guest=11)[0] == 1)

    stand.WORLDS = os.path.join(folder, "minted")
    made = mint("good", args, [])
    expect("генератор закончил сам — мир готов", os.path.exists(made))
    os.environ["FAKE_host"] = "5"
    try:
        mint("bad", args, [])
        kept = True
    except SystemExit:
        kept = False
    del os.environ["FAKE_host"]
    expect("генератор упал после сохранения — мир в запас не попадает", not kept and os.listdir(stand.WORLDS) == ["good.sav"])


if __name__ == "__main__":
    sys.exit(main())

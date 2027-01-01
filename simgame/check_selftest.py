#!/usr/bin/env python3
"""Проверка самого check.py без игры: партии подменены, настоящие здесь выбор сценариев и память о прошедших."""
import contextlib
import io
import os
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


def run(*arguments, red=(), crash=False):
    """Запустить check.py с подменёнными партиями. Возвращает сыгранные сценарии (None — партий не было) и код выхода."""
    played = []

    def parties(command, **options):
        if command[0] == "git":
            return real(command, **options)
        if "--jobs" not in command:
            return types.SimpleNamespace(returncode=0)  # сборка мода
        names = command[2:command.index("--jobs")]
        played.append(names)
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
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

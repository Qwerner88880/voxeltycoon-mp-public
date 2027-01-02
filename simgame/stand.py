#!/usr/bin/env python3
"""Сценарии стенда в игре без движка: хост и гости — отдельные процессы SimGame, сеть настоящая,
судит тот же tools/livetest/verdict.py. Окон нет, папка игры только читается, сохранения берутся копией.

  python simgame/stand.py                       все сценарии
  python simgame/stand.py basic fleet           только названные
  python simgame/stand.py --jobs 3 --keep       сколько прогонов рядом; не убирать прошлые
Перед первым запуском и после правок мода: bash simgame/build.sh [0.89|0.90]
Код выхода 1 — есть проваленные сценарии."""
import argparse
import ctypes
import concurrent.futures
import functools
import glob
import hashlib
import inspect
import json
import mmap
import os
import re
import shutil
import socket
import struct
import subprocess
import sys
import threading
import time
import uuid

import manners
import packing
import together

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
RUNS = os.path.join(REPO, "_simgame")
SCENARIOS = os.path.join(REPO, "tools", "livetest", "scenarios")
OWN = os.path.join(HERE, "scenarios")
SAVES = os.path.join(os.path.expanduser("~"), "AppData", "LocalLow", "VoxelTycoon", "VoxelTycoon", "Saves")
TEST_SAVE = "vtmp-livetest.sav"
SLOTS = 8
TOGETHER = os.path.join(HERE, "bin", "together")
# Сценарии, которые сами строят всё, что проверяют: им хватает новой игры с одним регионом, это быстрее всего.
# Остальным нужны шахты, станции и едущие поезда, у них обрезанная копия сохранения
FRESH = {"basic", "bankruptcy", "bankruptcy_coop", "city1", "fault_vehicle_purchase", "game0901_separate", "guest_route", "guestbuild1", "guestbuild2",
         "guestdemolish1", "hostkill1", "hostkill_journal", "late5", "late8", "mods_window", "pause_save", "rename1",
         "rights1", "separate1", "separate_progress", "separate_trio", "signals1", "trioguest1", "ui_history_demo", "wired_rail"}
# Здесь важны доли секунды (шлагбаум перед поездом, машина на одной клетке дороги): кадры нужны те же, что на стенде
SMOOTH = {"crash1", "crash_water", "crossing_water", "game0901"}
# что стоит в новой игре к началу сценария: штаб, завод с исследованием, депо с грузовиком и поездом на маршрутах, рельсы
FRESH_STEPS = ["build_hq", "build_factory", "build_depot name=car", "buy_vehicle", "own_route", "build_rail", "build_depot", "buy_train", "assign_route",
               "build_wired_rail", "research_set"]
WORLDS = os.path.join(HERE, "bin", "worlds")
# Память: сколько гигабайт берёт одна сторона партии. Сколько можно занять всем вместе, решает manners.py
SIDE = {"fresh": 0.43, "small": 0.66, "big": 2.4}
CURVES = os.path.join(HERE, "bin", "curves2.json")
# чего нет в шапке сценария
EXTRA = {
    "separate_rejoin": {"KillHostAt": "285"},
    "ui_history_demo": {"HostOnly": "1"},
    # на скорости 8 завод наполняет опустошённый склад раньше, чем гость его увидит
    "storage1": {"Speed": "1"},
}
# пустой маршрут остаётся у хоста, как в обычной игре, а у гостей убирается: это одно расхождение ждём, других быть не должно
# гость приходит с другой сборкой мода: в партию он не попадёт, обе стороны уходят по часам хоста
STRANGERS = {"version_refused"}
EXPECTED = {"guest_unlink": ["--expect", "routes=1"]}
# переезды с шлагбаумом, вода и платный взрыв появились в 0.90
ONLY_090 = {"crash1", "crash_water", "crossing_water", "walk_tnt", "game0901", "game0901_separate"}
DEFAULTS = {"Save": "imkizygiv45.cloud.sav", "Speed": "8", "Duration": "240", "JoinDelay": "45", "StartDelay": "25",
            "Guests": "1", "GuestGap": "45", "KillGuestAt": "0", "RejoinDelay": "15", "KillHostAt": "0",
            "HostRelaunchDelay": "10", "SecondSave": "", "Lag": "40", "Jitter": "15"}


def game_folder(line):
    """Папка игры этой версии: та же, что у build.sh."""
    return os.path.dirname(REPO) if line == "0.90" else os.environ.get("VTMP_GAME_089") or os.path.join(os.path.dirname(REPO), "mp_poc_work", "_game089_full_20261226")


def scenarios():
    """Имя сценария — его файл."""
    return {os.path.splitext(os.path.basename(p))[0]: p for p in sorted(glob.glob(os.path.join(SCENARIOS, "*.txt")) + glob.glob(os.path.join(OWN, "*.txt")))}


def brief(content):
    return hashlib.sha1(content).hexdigest()[:16]


@functools.lru_cache(None)
def save_print(path):
    """Отпечаток содержимого: размер и время у другого сохранения могут совпасть. Весь прогон помнит первый ответ, новый — после cache_clear."""
    return brief(open(path, "rb").read())


@functools.lru_cache(None)
def game_print(game):
    """Отпечаток игры: имена, размеры и время её библиотек и содержимого. Весь прогон помнит первый ответ, как и save_print."""
    files = [os.path.join(folder, f) for part in ("VoxelTycoon_Data/Managed", "Content/base") for folder, _, names in os.walk(os.path.join(game, part)) for f in names]
    return brief(json.dumps([game] + sorted([f, os.path.getsize(f), os.path.getmtime(f)] for f in files)).encode())


def saves_of(name, options, text, world="small"):
    """Сохранения, на которых идёт сценарий: из параметров и шагов, а не из пояснений. Пустое имя — новая игра."""
    steps = "\n".join(line for line in text.splitlines() if not line.lstrip().startswith("#"))
    own = "" if world == "small" and name in FRESH else options["Save"]
    named = [own, options["SecondSave"], *re.findall(r"[\w-]+\.sav\b", steps)]
    return {n for n in named if n and os.path.exists(os.path.join(SAVES, n))} | ({""} if not own else set())


def options_of(path):
    """Параметры запуска написаны в шапке сценария строкой LiveTest.ps1 …"""
    text, name = open(path, encoding="utf-8-sig").read(), os.path.basename(path)
    options = dict(DEFAULTS)
    # мир сценария без -Save стенд берёт из своей карты
    mapped = re.search(r"'%s'\s*=\s*'([^']+)'" % re.escape(name), open(os.path.join(REPO, "tools", "livetest", "LiveTest.ps1"), encoding="utf-8-sig").read())
    if mapped:
        options["Save"] = mapped.group(1)
    options["Guests"] = str(max([1] + [int(n) for n in re.findall(r"(?m)^\s*t=.*role=guest(\d)", text)]))
    head = " ".join(line.lstrip("# ").rstrip(" ^\n") for line in text.splitlines() if line.startswith("#"))
    found = re.search(r"LiveTest\.ps1\s+(-.*)", head)
    for key, value in re.findall(r"-([A-Z]\w+)(?:\s+([^-\s]\S*))?", found.group(1) if found else head):
        if key == "HostOnly":
            options[key] = "1"
        elif key in DEFAULTS and value:
            options[key] = value.rstrip(":;,.)")
    # последний шаг сценария обязан успеть и отдать замеры
    steps = [float(t) for t in re.findall(r"(?m)^\s*t=([\d.]+)", text)]
    if "HostOnly" not in options and steps:
        options["Duration"] = str(int(max(float(options["Duration"]), max(steps) + 45)))
    options.update(EXTRA.get(os.path.splitext(name)[0], {}))
    return options


# сколько игра идёт после последнего шага: full — столько же, сколько положено на стенде, fast — на доставку и одну сверку
TAIL = {"full": 45, "fast": 25}
# когда по общим часам мир готов у хоста и у первого гостя
HOST_READY, GUEST_READY = 30, 76
# сколько после падения хоста гость ждёт его, переподключается и загружает мир (в шапке hostkill_guest: 75–96 секунд)
GUEST_RETURNS = 96


def entered(role, gap=45):
    """Когда сторона в мире по общим часам."""
    return HOST_READY if role == "host" else GUEST_READY + gap * (int(role[5:] or 1) - 1)


def combine(name, members, known):
    """Сложить сценарии группы в один файл. Группа новой игры тоже начинает с новой игры."""
    options = {s: options_of(known[s]) for s in members}
    fresh = {s in FRESH for s in members}
    if len(fresh) > 1:
        raise SystemExit("группа %s смешивает новую игру и сохранение" % name)
    if fresh == {True}:
        FRESH.add(name)
        for o in options.values():
            o["Save"] = ""
    gap = float(options[members[0]]["GuestGap"])
    return together.write(TOGETHER, name, together.join(members, options, {s: read(known[s]) for s in members}, lambda role: entered(role, gap)))


# сколько секунд fast оставляет между соседними шагами: на доставку, ответ и замер; по сценарию больше — в STEADY
PAUSE = 8
# Здесь прежние паузы: или проверяется то, что идёт само (срок контракта, работа шахты, шлагбаум), или следующий шаг
# отменяет предыдущий, и судье нужен мир между ними
STEADY = {"crossing_water", "guest_commands", "guest_route", "guestbuild2", "production1", "separate_contracts", "signals1", "wired_rail"}


def squeeze(text, options):
    """Убрать пустые паузы между шагами: порядок шагов всех сторон тот же, а лишнее ожидание после входа гостя вырезано."""
    ready = lambda role: HOST_READY if role == "host" else GUEST_READY + float(options["GuestGap"]) * (int(role[5:] or 1) - 1)
    step = re.compile(r"(?m)^(\s*t=)([\d.]+)(.*)$")
    role_of = lambda rest: (re.search(r"role=(\w+)", rest) or [None, "host"])[1]
    # до этого часа входят гости: там сроки прежние
    start = max([GUEST_READY] + [ready(role_of(m[3])) for m in step.finditer(text)])
    moved, last, now = {}, start, start
    for at in sorted({ready(role_of(m[3])) + float(m[2]) for m in step.finditer(text)}):
        if at > start:
            now += min(at - last, PAUSE)
            last = at
            moved[at] = now
    return step.sub(lambda m: "%s%g%s" % (m[1], moved.get(ready(role_of(m[3])) + float(m[2]), ready(role_of(m[3])) + float(m[2])) - ready(role_of(m[3])), m[3]), text)


def shorten(options, text, mode):
    """Не ждать впустую: каждая сторона уходит через TAIL после своего последнего шага, у каждого входа срок свой.
    Возвращает сроки: до каких пор хост остаётся один (host, host2), сколько длится второй вход гостя (guest2), когда
    гость уходит по общим часам (until). Выход в меню и загрузка другого мира у гостя живут по своим часам."""
    steps = re.findall(r"(?m)^\s*t=([\d.]+)(.*)", text)
    if mode == "strict" or "HostOnly" in options or not steps:
        # сценарий без шагов смотрит, как едут машины
        return {}
    last = {}
    for at, rest in steps:
        role, life = re.search(r"role=(\w+)", rest), re.search(r"life=(\d+)", rest)
        key = (role.group(1) if role else "host", int(life.group(1)) if life else 1)
        last[key] = max(last.get(key, 0.0), float(at))
    tail, when = TAIL[mode], lambda *key: last.get(key, 0.0)
    wanders = re.search(r"(?m)^\s*t=.*kind=(?:to_menu|load_save)\s.*role=guest", text)
    host_done = HOST_READY + when("host", 1)
    if options["KillHostAt"] != "0":
        killed = float(options["KillHostAt"])
        host2 = killed + float(options["HostRelaunchDelay"]) + HOST_READY + when("host", 2) + tail
        return {"host2": host2, "until": max(killed + GUEST_RETURNS + when("guest", 2) + tail, host2)}
    if options["KillGuestAt"] != "0":
        ready = float(options["KillGuestAt"]) + float(options["RejoinDelay"]) + GUEST_READY
        # и хозяйские шаги после возврата гость обязан успеть увидеть
        return {"host": max(host_done, ready) + tail, "guest2": int(max(when("guest", 2), host_done - ready) + tail)}
    gap = float(options["GuestGap"])
    ends = [host_done] + [GUEST_READY + gap * (int(role[5:] or 1) - 1) + at for (role, _), at in last.items() if role.startswith("guest")]
    if not wanders:
        options["Duration"] = str(int(max(20, min(float(options["Duration"]), max(ends) + tail - GUEST_READY))))
    return {"host": host_done + tail}


# что уже прошло и на каких файлах: пишет и читает check.py
GREEN = os.path.join(HERE, "bin", "green.json")


def remembered():
    return json.load(open(GREEN, encoding="utf-8")) if os.path.exists(GREEN) else {}


def remember(entries):
    """Дописать прошедшие. Файл подменяется целиком: прерванная запись его не испортит."""
    write({**remembered(), **entries})


def write(entries):
    with open(GREEN + ".new", "w", encoding="utf-8") as file:
        json.dump(entries, file)
    os.replace(GREEN + ".new", GREEN)


def forget(line, names=None):
    """Забыть, что сценарии проходили (без имён — все этой версии игры), и вернуть забытое: начатая проверка прежний успех отменяет."""
    before = remembered()
    gone = {key: value for key, value in before.items() if key.split(" ")[0] == line and (not names or key.split(" ")[1] in names)}
    if gone:
        write({key: value for key, value in before.items() if key not in gone})
    return gone


def full_speed():
    """Процессу без окна Windows даёт медленные ядра; здесь — отказ от этого для себя (подробнее в Runner)."""
    if os.name == "nt":
        kernel = ctypes.windll.kernel32
        kernel.SetProcessInformation(ctypes.c_void_p(-1), 4, (ctypes.c_uint32 * 3)(1, 1, 0), 12)


class Memory(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("load", ctypes.c_uint32)] + [(n, ctypes.c_uint64) for n in ("total", "free", "a", "b", "c", "d", "e")]


def free_memory():
    """Сколько гигабайт памяти компьютера сейчас свободно."""
    if os.name != "nt":
        return 24
    memory = Memory(size=ctypes.sizeof(Memory))
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory))
    return memory.free / 2 ** 30


def room(budget):
    """Сколько гигабайт можно занять партиями вместе с уже идущими: не больше заданного, и 8 свободных остаётся игроку."""
    return min(budget, free_memory() + gauge.now - 8)


_taken, _ports = set(), threading.Lock()


def ports():
    """Сдвиг портов партии: мод слушает 25566 и 25567. Выше 49152 порты раздаёт Windows, туда не заходим."""
    shift = 500 + os.getpid() % 200 * 100
    while True:
        shift = shift + 10 if shift < 23000 else 500
        # миры готовятся по нескольку сразу
        with _ports:
            if shift in _taken:
                continue
            _taken.add(shift)
        try:
            for kind in (socket.SOCK_STREAM, socket.SOCK_DGRAM):
                for port in (25566, 25567):
                    with socket.socket(socket.AF_INET, kind) as probe:
                        probe.bind(("0.0.0.0", port + shift))
        except OSError:
            continue
        return shift


def programs(args):
    sub = "0.89/" if args.line == "0.89" else ""
    return ["dotnet", os.path.join(HERE, "Runner/bin/Release/net8.0/SimRunner.dll"), os.path.join(HERE, "Host/bin/%sRelease/net48/SimGame.exe" % sub),
            "--game", args.game, "--engine", os.path.join(HERE, "bin", sub, "engine"), "--mods", os.path.join(HERE, "bin", sub, "mods")]


# партия закрылась сама; 10 — то же, но в журнале игры есть ошибки: их разбирает судья. Остальное — падение, зависание или вышедший срок
ENDED = {0, 10}


def crashed(code, out):
    """Чем плох конец процесса; пусто — закрылся сам."""
    if code in ENDED:
        return ""
    last = [line.strip() for line in open(out, encoding="utf-8", errors="replace").read().splitlines() if line.strip()] if os.path.exists(out) else []
    return "процесс кончился сам не свой, код %s: %s" % (code, last[-1][:160] if last else "ничего не написал")


def stranger(mods):
    """Копия мода с другим номером сборки: так выглядит гость, у которого стоит другая версия."""
    other = mods + "_other"
    shutil.rmtree(other, ignore_errors=True)
    shutil.copytree(mods, other)
    library = os.path.join(other, "multiplayer_poc", "VoxelTycoonMP.dll")
    data = bytearray(open(library, "rb").read())
    # номер сборки — первый GUID в метаданных: корень BSJB, за ним список потоков
    root = data.index(b"BSJB")
    at = root + 16 + struct.unpack_from("<I", data, root + 12)[0]
    count, at = struct.unpack_from("<H", data, at + 2)[0], at + 4
    for _ in range(count):
        offset, name = struct.unpack_from("<I", data, at)[0], bytes(data[at + 8:data.index(0, at + 8)])
        if name == b"#GUID":
            data[root + offset] ^= 0xFF
            open(library, "wb").write(data)
            return other
        at += 8 + (len(name) // 4 + 1) * 4
    raise SystemExit("в моде не нашёлся номер сборки")


def mint(name, args, steps, source=None):
    """Сыграть одного хоста и забрать его сохранение: им начинают сценарии. Лежит в bin/worlds, делается один раз."""
    home = os.path.join(RUNS, "worlds", name)
    for folder in ("Saves", "host"):
        os.makedirs(os.path.join(home, folder), exist_ok=True)
    script = os.path.join(home, "script.txt")
    steps = ["t=%d kind=%s role=host" % (4 + 3 * i, kind) for i, kind in enumerate(steps + ["host_save"])]
    open(script, "w").write("\n".join(steps) + "\n")
    duration = 4 + 3 * len(steps) + 5
    command = programs(args) + ["--home", home, "--ports", str(ports()), "--limit", str(duration + 60), "--deadline", "200"]
    if source:
        before = save_print(source)
        shutil.copy(source, os.path.join(home, "Saves", TEST_SAVE))
        if save_print(os.path.join(home, "Saves", TEST_SAVE)) != before:
            raise SystemExit("сохранение %s меняется прямо сейчас, запусти ещё раз" % os.path.basename(source))
        command += ["--crop", "4"]
    else:
        command += ["--around", "1"]
    command += ["--no-remote-mods", "--mp-livetest", "role=host", "run=" + home, "start=1", "duration=%d" % duration, "fps=30", "shot=0", "steam=0", "life=1",
                "save=" + TEST_SAVE if source else "newgame=1", "speed=%d" % (0 if source else 8), "name=LT-Host", "identity=" + "a" * 32, "script=" + script]
    with open(os.path.join(home, "out.txt"), "w", encoding="utf-8") as out:
        code = subprocess.run(command, cwd=args.game, stdout=out, stderr=subprocess.STDOUT, creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS if os.name == "nt" else 0).returncode
    text = open(os.path.join(home, "out.txt"), encoding="utf-8", errors="replace").read()
    logs = "".join(open(f, encoding="utf-8", errors="replace").read() for f in glob.glob(os.path.join(home, "host", "mp*.log")))
    cropped = re.search(r"cropped: .*", text)
    broken = crashed(code, os.path.join(home, "out.txt"))
    if broken or len(re.findall(r"LIVETEST-ACTION .*ok=1", logs)) != len(steps) or source and not cropped:
        raise SystemExit("мир %s не получился, смотри %s%s" % (name, os.path.relpath(home, REPO), ": " + broken if broken else ""))
    print("готов мир %s %s" % (name, cropped.group(0) if cropped else ""))
    os.makedirs(WORLDS, exist_ok=True)
    made = os.path.join(WORLDS, name + ".sav")
    # под своим именем копия появляется только целой
    shutil.move(max(glob.glob(os.path.join(home, "Saves", "*.sav")), key=os.path.getmtime), made + ".new")
    os.replace(made + ".new", made)
    return made


@functools.lru_cache(None)
def maker():
    """Чем делается лёгкая копия. Один ответ на весь прогон: правка посреди него не должна менять миры у ещё не начатых партий."""
    return inspect.getsource(mint) + repr(FRESH_STEPS) + read(os.path.join(HERE, "Host", "Smaller.cs"))


def small(save, args):
    """Лёгкая копия сохранения: регионы с постройками игроков, один соседний и часть поездов. Без имени — новая игра."""
    source = os.path.join(SAVES, save) if save else None
    kind = "%s-%s-" % (save[:-4] if save else "fresh", args.line)
    # копия годится, пока прежние само сохранение, игра и то, чем копию делают
    name = kind + brief((maker() + game_print(args.game) + (save_print(source) if save else "")).encode())
    made = os.path.join(WORLDS, name + ".sav")
    if not os.path.exists(made):
        mint(name, args, [] if save else FRESH_STEPS, source)
        for old in glob.glob(os.path.join(WORLDS, kind + "*.sav")):
            if old != made:
                os.remove(old)
    return made


def read(path):
    return open(path, encoding="utf-8-sig").read()


class Counters(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("faults", ctypes.c_uint32)] + [(n, ctypes.c_size_t) for n in ("peak", "now", "a", "b", "c", "d", "private", "most")]


def memory_of(process):
    """Своя память процесса, гигабайты: сейчас и наибольшая за его жизнь."""
    memory = Counters(size=ctypes.sizeof(Counters))
    ctypes.windll.psapi.GetProcessMemoryInfo(ctypes.c_void_p(int(process._handle)), ctypes.byref(memory), memory.size)
    return memory.private / 2 ** 30, memory.most / 2 ** 30


def spent(process):
    """Сколько секунд процессора и гигабайт своей памяти (пик) взял завершённый процесс."""
    if os.name != "nt":
        return 0.0, 0.0
    times = (ctypes.c_uint64 * 4)()
    ctypes.windll.kernel32.GetProcessTimes(ctypes.c_void_p(int(process._handle)), *[ctypes.byref(times, 8 * i) for i in range(4)])
    return (times[3] + times[2]) / 1e7, memory_of(process)[1]


def processor():
    """Сколько времени процессор компьютера работал и сколько всего прошло, в сумме по ядрам."""
    idle, kernel, user = ctypes.c_uint64(), ctypes.c_uint64(), ctypes.c_uint64()
    ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user))
    return kernel.value + user.value - idle.value, kernel.value + user.value


class Gauge(threading.Thread):
    """Сколько памяти партии занимают на самом деле все вместе: сумма пиков по одному этого не говорит."""

    def __init__(self):
        super().__init__(daemon=True)
        self.sides, self.now, self.most, self.least, self.done = [], 0.0, 0.0, float("inf"), threading.Event()
        # с --spent: как шёл прогон по четвертям секунды
        self.log = None

    def run(self):
        began, before = time.time(), processor()
        while os.name == "nt" and not self.done.wait(0.25):
            self.sides = [p for p in self.sides if p.poll() is None]
            self.now = now = sum(memory_of(p)[0] for p in self.sides)
            self.most = max(self.most, now)
            self.least = min(self.least, free_memory())
            if self.log:
                after = processor()
                busy = 100 * (after[0] - before[0]) / max(1, after[1] - before[1])
                before = after
                self.log.write("%.1f с: сторон %d, память %.2f ГБ, процессор %.0f%%\n" % (time.time() - began, len(self.sides), now, busy))


gauge = Gauge()


class Run:
    def __init__(self, scenario, args, again=False):
        # повтор после неудачи идёт с полными сроками стенда
        self.again = again
        if again:
            args = argparse.Namespace(**dict(vars(args), mode="strict"))
        self.scenario, self.args = scenario, args
        self.name = os.path.splitext(os.path.basename(scenario))[0]
        self.options = options_of(scenario)
        if args.lag:
            self.options.update(Lag=str(args.lag), Jitter=str(args.lag // 3))
        self.small = args.world == "small"
        if self.small and self.name in FRESH:
            self.options["Save"] = ""
        self.ports = ports()
        self.text = open(scenario, encoding="utf-8-sig").read()
        if args.mode == "fast" and self.name not in STEADY and self.options["KillHostAt"] == self.options["KillGuestAt"] == "0":
            self.text = squeeze(self.text, self.options)
        self.ends = shorten(self.options, self.text, "full" if self.name in STRANGERS else args.mode)
        if self.name in STRANGERS:
            self.ends["until"] = self.ends["host"]
        self.folder = os.path.join(RUNS, time.strftime("%Y%m%d-%H%M%S-") + self.name)
        self.clock = os.path.join(self.folder, "clock.bin")
        self.script = os.path.join(self.folder, "scenario.txt")
        self.identity = {}
        self.origin = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        self.processes = {}
        # что написал процесс и кого остановил сам стенд: у остановленного код выхода ничего не значит
        self.outs, self.stopped = {}, set()
        # игра упала: это не «не успели дождаться», повтором не проверяется
        self.crashed = False
        # сколько гигабайт партия занимала на каждой секунде и какой был час игры
        self.curve = []

    def weight(self):
        """Сколько гигабайт возьмёт партия."""
        sides = 1 if "HostOnly" in self.options else 1 + self.number_of("Guests")
        return sides * SIDE["big" if not self.small else "small" if any(self.saves()) else "fresh"]

    def number_of(self, key):
        return int(float(self.options[key]))

    def world(self, save):
        return small(save, self.args) if self.small else os.path.join(SAVES, save)

    def saves(self):
        return saves_of(self.name, self.options, self.text, self.args.world)

    def write_clock(self, slot, value):
        self.times[slot * 8:slot * 8 + 8] = struct.pack("<d", value)

    def read_clock(self, slot):
        return struct.unpack("<d", self.times[slot * 8:slot * 8 + 8])[0]

    def start(self, role, slot, offset, duration, life=1, save=TEST_SAVE):
        home = os.path.join(self.folder, "home-" + role)
        os.makedirs(os.path.join(home, "Saves"), exist_ok=True)
        os.makedirs(os.path.join(self.folder, role), exist_ok=True)
        if life == 1:
            # сохранения, к которым сценарий переходит сам: папка у всех сторон стенда одна
            for name in filter(None, self.saves()):
                shutil.copy(self.world(name), os.path.join(home, "Saves", name))
        if role == "host" and life == 1:
            shutil.copy(self.world(self.options["Save"]), os.path.join(home, "Saves", TEST_SAVE))
            if self.options["SecondSave"]:
                shutil.copy(self.world(self.options["SecondSave"]), os.path.join(home, "Saves", "vtmp-livetest-b.sav"))
        line = ["role=" + role, "run=" + self.folder, "start=" + self.options["StartDelay"], "duration=%d" % duration,
                "lag=" + self.options["Lag"], "jitter=" + self.options["Jitter"], "fps=30", "shot=0", "follow=moving", "steam=0",
                "script=" + self.script, "life=%d" % life]
        linger = []
        if role == "host" and self.ends.get("host" if life == 1 else "host2"):
            linger = ["--linger", str(self.ends["host" if life == 1 else "host2"])]
        elif role != "host" and "until" in self.ends:
            linger = ["--until", str(self.ends["until"])]
        elif role != "host" and self.number_of("KillHostAt"):
            # с полными сроками гость уходит вслед за вернувшимся хостом: в своём мире часы мода его не закроют
            linger = ["--linger", str(self.number_of("KillHostAt") + self.number_of("HostRelaunchDelay") + 30)]
        if self.small:
            linger += ["--around", "2"]
        identity = self.identity.setdefault(role, uuid.uuid4().hex)
        if role == "host":
            line += ["save=" + save, "speed=" + self.options["Speed"], "name=LT-Host", "identity=" + identity]
        else:
            line += ["join=127.0.0.1", "name=LT-Guest" + role[5:], "identity=" + identity]
        command = programs(self.args) + ["--home", home, "--ports", str(self.ports), "--clock", self.clock, "--slot", str(slot),
                   "--offset", str(offset), "--origin", self.origin, "--limit", str(duration + 400), "--stuck", "120",
                   "--deadline", str(self.args.deadline), *linger, "--no-remote-mods", "--mp-livetest"] + line
        if self.name in STRANGERS and role != "host":
            command[command.index("--mods") + 1] = stranger(command[command.index("--mods") + 1])
        if self.args.mode == "fast" and self.name not in SMOOTH:
            command[3:3] = ["--step", str(1 / 15)]
        if self.args.profile or self.args.garbage:
            command[3:3] = ["--profile", os.path.join(self.folder, role, "profile%d.txt" % life)]
        if self.args.garbage:
            command[3:3] = ["--garbage", "1"]
        if self.args.costs:
            command[3:3] = ["--costs", os.path.join(self.folder, role, "costs%d.txt" % life)]
            if self.args.time:
                command[3:3] = ["--time", self.args.time]
        self.write_clock(slot, offset)
        self.outs[slot] = os.path.join(self.folder, role, "out%d.txt" % life)
        out = open(self.outs[slot], "w", encoding="utf-8")
        flags = subprocess.BELOW_NORMAL_PRIORITY_CLASS if os.name == "nt" else 0
        # рабочая папка — сама игра: предметы мира она читает из Content/base
        self.processes[slot] = (role, subprocess.Popen(command, cwd=self.args.game, stdout=out, stderr=subprocess.STDOUT, creationflags=flags))
        gauge.sides = gauge.sides + [self.processes[slot][1]]

    def stop(self, slot):
        role, process = self.processes[slot]
        # упавший раньше, чем его остановили, остаётся упавшим
        if process.poll() is None:
            self.stopped.add(slot)
        process.kill()
        process.wait()
        self.write_clock(slot, float("inf"))

    def checkpoint(self):
        found = None
        for path in sorted(glob.glob(os.path.join(self.folder, "host", "mp-*.log"))):
            for hit in re.finditer(r"WORLDSAVE (?:minted new slot:|slot from load origin:) ((?:mp_\w+|vtmp-livetest)\.sav)", open(path, encoding="utf-8", errors="replace").read()):
                found = hit.group(1)
        return found

    def play(self):
        began = time.time()
        o = self.options
        os.makedirs(os.path.join(self.folder, "shots"), exist_ok=True)
        open(self.script, "w", encoding="utf-8").write(self.text)
        with open(self.clock, "wb") as handle:
            # время каждой стороны и следом — до какого часа она ждёт остальных (Meeting.cs)
            handle.write(struct.pack("<%dd" % (SLOTS * 2), *[float("inf")] * SLOTS * 2))
        # часы открыты всю партию: спрашиваем их десятки раз в секунду, а каждое открытие файла проверяет антивирус
        with open(self.clock, "r+b") as handle:
            self.times = mmap.mmap(handle.fileno(), 0)
        try:
            return self.party(began, o)
        finally:
            self.times.close()

    def party(self, began, o):
        duration, guests, join = self.number_of("Duration"), self.number_of("Guests"), self.number_of("JoinDelay")
        only = "HostOnly" in o
        mode = "hostonly" if only else "refused" if self.name in STRANGERS else "party%d" % guests if guests > 1 else "pair"
        open(os.path.join(self.folder, "mode.txt"), "w").write(mode)
        kill_guest, kill_host = self.number_of("KillGuestAt"), self.number_of("KillHostAt")
        switches = len(re.findall(r"(?m)^\s*t=.*kind=(?:to_menu|load_save)\s.*role=guest", self.text))
        host_time = duration if only else duration + join + 90 + 60 * switches
        if kill_guest:
            host_time = duration + join + kill_guest + self.number_of("RejoinDelay") + 140
        self.start("host", 0, 0, host_time)
        if not only:
            for i in range(guests):
                self.start("guest" if i == 0 else "guest%d" % (i + 1), i + 1, join + i * self.number_of("GuestGap"), duration)
        guest_back = host_back = None
        # какой час партии наступил на какой секунде: видно, где она стоит
        pace = open(os.path.join(self.folder, "pace.txt"), "w") if self.args.spent else None
        while any(p.poll() is None for _, p in self.processes.values()) or guest_back or host_back:
            for slot, (_, process) in self.processes.items():
                if process.poll() is not None:
                    self.write_clock(slot, float("inf"))
            alive = [self.read_clock(s) for s, (_, p) in self.processes.items() if p.poll() is None]
            now = min(alive) if alive else 1e9
            size = sum(memory_of(p)[0] for _, p in self.processes.values() if p.poll() is None)
            while len(self.curve) <= time.time() - began:
                self.curve.append(self.curve[-1] if self.curve else [0.0, 0.0])
            most, hour = self.curve[-1]
            self.curve[-1] = [round(max(most, size), 3), round(max(hour, now if now < 1e9 else 0.0), 2)]
            if pace:
                pace.write("%.1f %s\n" % (time.time() - began, " ".join("%d:%.1f:%.2f" % (s, self.read_clock(s), memory_of(p)[0] if p.poll() is None else 0)
                                                                     for s, (_, p) in self.processes.items())))
            if kill_guest and now >= join + kill_guest:
                self.stop(1)
                open(os.path.join(self.folder, "rejoin.txt"), "w").write("kill guest at %d" % now)
                guest_back, kill_guest = now + self.number_of("RejoinDelay"), 0
                self.start("guest", 3, guest_back, self.ends.get("guest2", duration), 2)
                guest_back = None
            if kill_host and now >= kill_host:
                saved = self.checkpoint()
                if saved:
                    self.stop(0)
                    open(os.path.join(self.folder, "hostkill.txt"), "w").write("kill host at %d; checkpoint %s" % (now, saved))
                    self.start("host", 4, now + self.number_of("HostRelaunchDelay"), duration + 90, 2, saved)
                else:
                    open(os.path.join(self.folder, "hostkill.txt"), "w").write("host not killed: no checkpoint")
                kill_host = 0
            time.sleep(0.1)
        if pace:
            pace.close()
        self.cost = [(role, *spent(p)) for role, p in self.processes.values()]
        for role in {r for r, _ in self.processes.values()}:
            log = os.path.join(self.folder, "home-" + role, "Player.log")
            if os.path.exists(log):
                shutil.copy(log, os.path.join(self.folder, role, "Player.log"))
        judge = subprocess.run([sys.executable, os.path.join(REPO, "tools/livetest/verdict.py"), self.folder, *EXPECTED.get(self.name, [])], capture_output=True, text=True,
                               encoding="utf-8", env=dict(os.environ, PYTHONUTF8="1"))
        for role in {r for r, _ in self.processes.values()}:
            shutil.rmtree(os.path.join(self.folder, "home-" + role), ignore_errors=True)
        fails = [l.strip() for l in judge.stdout.splitlines() if "ПРОВАЛ" in l and "не ПРОВАЛ" not in l and "ВЕРДИКТ" not in l]
        if judge.returncode not in (0, 1):
            fails.append("судья упал: " + judge.stderr.strip()[-300:])
        code = judge.returncode
        for slot, (role, process) in sorted(self.processes.items()):
            broken = "" if slot in self.stopped else crashed(process.returncode, self.outs[slot])
            if broken:
                fails.insert(0, "%s: %s" % (role, broken))
                code = code or 1
                self.crashed = True
        self.crashed = self.crashed or judge.returncode not in (0, 1) or any("ПРОВАЛ (в)" in line for line in fails)
        return self, code, time.time() - began, list(dict.fromkeys(fails))


def main():
    global gauge
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("names", nargs="*")
    parser.add_argument("--jobs", type=int, default=0, help="сколько партий рядом, не больше; предел памяти (--memory) действует и с ним")
    parser.add_argument("--mode", default="full", choices=["fast", "full", "strict"],
                        help="full — уходить после последнего шага и сверки; fast — ещё короче и 15 кадров в секунде игры вместо 30; strict — как настоящий стенд, с полными ожиданиями")
    parser.add_argument("--together", action="store_true",
                        help="общие партии: сценарии, которым не нужен свой мир, идут подряд в одном (together.py); красную группу переиграть по одному")
    parser.add_argument("--line", default="0.90", choices=["0.89", "0.90"])
    parser.add_argument("--game", help="папка игры; по умолчанию та же, что у build.sh")
    parser.add_argument("--deadline", type=int, default=900, help="сколько секунд живёт один процесс, не больше")
    parser.add_argument("--passed", help="файл, куда записать имена прошедших сценариев")
    parser.add_argument("--memory", type=float, help="сколько гигабайт памяти можно занять всеми партиями вместе; по умолчанию решает --load")
    parser.add_argument("--lag", type=int, help="плохая связь: задержка сети в миллисекундах игры вместо сорока из сценария, дрожание — треть от неё")
    parser.add_argument("--load", default="auto", choices=["auto", "quiet", "full"],
                        help="auto — тихо, пока за компьютером кто-то есть (малые ядра, 5 ГБ), и на полную, когда никого (10 ГБ); quiet и full — всегда так")
    parser.add_argument("--keep", action="store_true")
    parser.add_argument("--world", default="small", choices=["small", "big"], help="small — лёгкие копии сохранений: только регионы с постройками игроков; big — сохранения целиком")
    parser.add_argument("--profile", action="store_true", help="то же по методам, снимками стека; игра под ним может упасть")
    parser.add_argument("--garbage", action="store_true", help="--profile не по времени, а по созданным объектам: строка стека на каждые 64 КБ")
    parser.add_argument("--time", help="вместе с --costs: какие методы замерить отдельно, Тип.Метод через запятую")
    parser.add_argument("--spent", action="store_true", help="показать процессорное время и память каждой стороны")
    parser.add_argument("--costs", action="store_true", help="записать, на что ушло время: costs1.txt у каждой стороны")
    args = parser.parse_args()
    args.game = args.game or game_folder(args.line)
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    full_speed()
    load = manners.Manners(args.load, args.memory, args.jobs)
    budget, _ = load.settle()
    # fixture_mint не проверяет, а готовит сохранение
    known = scenarios()
    wrong = [n for n in args.names if n not in known]
    if wrong:
        raise SystemExit("нет такого сценария: " + ", ".join(wrong))
    wrong = [n for n in args.names if args.line == "0.89" and n in ONLY_090]
    if wrong:
        raise SystemExit("в игре 0.89 этого нет: " + ", ".join(wrong))
    if args.together and (args.mode != "full" or args.world != "small"):
        raise SystemExit("--together только с --mode full и --world small: в сжатых сроках соседи по партии мешают друг другу")
    if not args.keep and os.path.isdir(RUNS):
        shutil.rmtree(RUNS, ignore_errors=True)
    os.makedirs(RUNS, exist_ok=True)
    # поиск Windows читает каждый новый файл прогона и занимает этим половину ядра: просим его эту папку пропускать
    ctypes.windll.kernel32.SetFileAttributesW(RUNS, 0x2010)
    began, bad = time.time(), 0
    names = args.names or [n for n in known if n != "fixture_mint" and not (args.line == "0.89" and n in ONLY_090)]
    groups = together.groups(names) if args.together else {}
    shared = {s for members in groups.values() for s in members}
    runs = [Run(combine(name, members, known), args) for name, members in groups.items()] + [Run(known[name], args) for name in names if name not in shared]
    curves = packing.Curves(CURVES)

    def known_as(run):
        return " ".join((args.line, "strict" if run.again else args.mode, args.world, run.name))

    def plan(run):
        run.ahead = packing.Ahead(curves.get(known_as(run)), run.weight())
        return run

    def seconds(run):
        """Сколько партия продлится: как в прошлый раз, у незнакомой — по часам сценария, они идут раз в десять быстрее."""
        return run.ahead.took or ((run.number_of("KillHostAt") + run.number_of("KillGuestAt")) * 2
                                  + (0 if "HostOnly" in run.options else run.number_of("Duration") + 100 * run.number_of("Guests"))) / 10
    # длинные вперёд: иначе в конце все ждут одну
    runs = sorted(map(plan, runs), key=seconds, reverse=True)
    if args.world == "small":
        # обрезка держит в памяти большой мир целиком: рядом столько, сколько помещается
        with concurrent.futures.ThreadPoolExecutor(max(1, int(room(budget) / SIDE["big"]))) as pool:
            list(pool.map(lambda save: small(save, args), sorted(set().union(*(r.saves() for r in runs)))))
    place = packing.Room(0)
    flaky, passed, queue, jobs, held, before = {}, [], runs[:], {}, {}, time.time()
    gauge = Gauge()
    gauge.log = open(os.path.join(RUNS, "gauge.txt"), "w", encoding="utf-8") if args.spent else None
    gauge.start()
    with concurrent.futures.ThreadPoolExecutor(args.jobs or manners.FULL[1]) as pool:
        while queue or jobs:
            budget, most = load.settle(gauge.sides)
            now, place.limit = time.time(), room(budget)
            for run in jobs.values():
                size, hour = run.curve[-1] if run.curve else (0.0, 0.0)
                place.seen(run, now - before, hour, size)
            before, taken = now, place.load(300)
            # первая по списку, которой хватает места до самого её конца
            for run in queue[:]:
                if len(jobs) < most and place.fits(run.ahead, taken):
                    queue.remove(run)
                    # пока партия не пройдена, прежний успех не в счёт: прогон могут прервать
                    held.update(forget(args.line, groups.get(run.name, [run.name])))
                    jobs[pool.submit(run.play)] = run
                    place.enter(run, run.ahead)
                    taken = place.load(300)
            if not jobs:
                raise SystemExit("не хватает памяти: партии %s нужно %.1f ГБ, можно занять %.1f (предел %.1f, свободно %.1f, из них 8 остаются игроку)"
                                 % (queue[0].name, queue[0].ahead.peak, place.limit, budget, free_memory()))
            # место освобождается и без конца партий: спрашиваем дважды в секунду
            done, _ = concurrent.futures.wait(jobs, timeout=0.5, return_when=concurrent.futures.FIRST_COMPLETED)
            if not done:
                continue
            job = done.pop()
            place.leave(jobs.pop(job))
            run, code, took, fails = job.result()
            # короткая партия может кончиться, пока изменение ещё в пути: решает такая же, но с полными сроками
            replay = code != 0 and args.mode != "strict" and not run.again and not run.crashed and run.name not in groups
            bad += code != 0 and not replay
            if code == 0:
                if run.name not in groups:
                    passed.append(run.name)
                # в одиночку партия идёт быстрее, чем в полном наборе: такую кривую берём, только пока другой нет
                # в тихом режиме партия идёт дольше обычного: такая кривая тоже годится только для незнакомой
                if run.curve and (len(runs) >= 20 and not load.quiet or not run.ahead.took):
                    curves.put({known_as(run): run.curve})
                for key in [args.line + " " + name for name in groups.get(run.name, [run.name])]:
                    if key in held:
                        remember({key: held[key]})
            word = "ЕЩЁ РАЗ" if replay else "ПРОВАЛ " if code else "ОК     "
            print("%s %-22s %4.0f с  %s%s" % (word, run.name, took, "(с полными сроками) " if run.again else "", os.path.relpath(run.folder, REPO) if code else ""))
            if replay:
                flaky[run.name] = (fails or ["причина не названа"])[0]
                queue.insert(0, plan(Run(run.scenario, args, again=True)))
            if run.name in groups:
                print("         вместе: " + ", ".join(groups[run.name]))
                if code:
                    # виноват один из них или их соседство: покажут отдельные партии, а эта остаётся красной
                    alone = [plan(Run(known[name], args)) for name in groups[run.name]]
                    queue[:0], runs[len(runs):] = alone, alone
            if args.costs or args.profile or args.spent:
                print("         " + ", ".join("%s: процессор %.0f с, память %.2f ГБ" % c for c in run.cost))
            for line in fails[:6]:
                print("         " + line[:260])
    if args.passed:
        open(args.passed, "w", encoding="utf-8").write("\n".join(passed))
    for name, why in flaky.items():
        print("не с первого раза: %s — %s" % (name, why[:220]))
    gauge.done.set()
    print(("партий" if groups else "сценариев") + " %d, провалов %d, %.0f с; память всех партий сразу — до %.1f ГБ, свободной оставалось от %.0f ГБ"
          % (len(runs), bad, time.time() - began, gauge.most, min(gauge.least, free_memory())))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())

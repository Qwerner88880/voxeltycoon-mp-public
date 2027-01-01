#!/usr/bin/env python3
"""Сценарии стенда в игре без движка: хост и гости — отдельные процессы SimGame, сеть настоящая,
судит тот же tools/livetest/verdict.py. Окон нет, папка игры только читается, сохранения берутся копией.

  python simgame/stand.py                       все сценарии
  python simgame/stand.py basic fleet           только названные
  python simgame/stand.py --jobs 3 --keep       сколько прогонов рядом; не убирать прошлые
Перед первым запуском и после правок мода: bash simgame/build.sh [0.89|0.90]
Код выхода 1 — есть проваленные сценарии."""
import argparse
import concurrent.futures
import glob
import os
import re
import shutil
import struct
import subprocess
import sys
import threading
import time
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
RUNS = os.path.join(REPO, "_simgame")
SCENARIOS = os.path.join(REPO, "tools", "livetest", "scenarios")
OWN = os.path.join(HERE, "scenarios")
SAVES = os.path.join(os.path.expanduser("~"), "AppData", "LocalLow", "VoxelTycoon", "VoxelTycoon", "Saves")
TEST_SAVE = "vtmp-livetest.sav"
SLOTS = 8
# чего нет в шапке сценария
EXTRA = {
    "separate_rejoin": {"KillHostAt": "285"},
    "ui_history_demo": {"HostOnly": "1"},
}
# переезды с шлагбаумом, вода и платный взрыв появились в 0.90
ONLY_090 = {"crash1", "crossing_water", "walk_tnt", "game0901", "game0901_separate"}
DEFAULTS = {"Save": "imkizygiv45.cloud.sav", "Speed": "8", "Duration": "240", "JoinDelay": "45", "StartDelay": "25",
            "Guests": "1", "GuestGap": "45", "KillGuestAt": "0", "RejoinDelay": "15", "KillHostAt": "0",
            "HostRelaunchDelay": "10", "SecondSave": "", "Lag": "40", "Jitter": "15"}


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


class Run:
    def __init__(self, scenario, number, args):
        self.scenario, self.number, self.args = scenario, number, args
        self.name = os.path.splitext(os.path.basename(scenario))[0]
        self.options = options_of(scenario)
        self.folder = os.path.join(RUNS, time.strftime("%Y%m%d-%H%M%S-") + self.name)
        self.clock = os.path.join(self.folder, "clock.bin")
        self.identity = {}
        self.origin = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        self.processes = {}

    def number_of(self, key):
        return int(float(self.options[key]))

    def write_clock(self, slot, value):
        with open(self.clock, "r+b", buffering=0) as handle:
            handle.seek(slot * 8)
            handle.write(struct.pack("<d", value))

    def read_clock(self, slot):
        with open(self.clock, "rb", buffering=0) as handle:
            return struct.unpack("<%dd" % SLOTS, handle.read(SLOTS * 8))[slot]

    def start(self, role, slot, offset, duration, life=1, save=TEST_SAVE):
        home = os.path.join(self.folder, "home-" + role)
        os.makedirs(os.path.join(home, "Saves"), exist_ok=True)
        os.makedirs(os.path.join(self.folder, role), exist_ok=True)
        if life == 1:
            # сохранения, к которым сценарий переходит сам: папка у всех сторон стенда одна
            for name in set(re.findall(r"[\w-]+\.sav\b", open(self.scenario, encoding="utf-8-sig").read())):
                if os.path.exists(os.path.join(SAVES, name)):
                    shutil.copy(os.path.join(SAVES, name), os.path.join(home, "Saves", name))
        if role == "host" and life == 1:
            shutil.copy(os.path.join(SAVES, self.options["Save"]), os.path.join(home, "Saves", TEST_SAVE))
            if self.options["SecondSave"]:
                shutil.copy(os.path.join(SAVES, self.options["SecondSave"]), os.path.join(home, "Saves", "vtmp-livetest-b.sav"))
        line = ["role=" + role, "run=" + self.folder, "start=" + self.options["StartDelay"], "duration=%d" % duration,
                "lag=" + self.options["Lag"], "jitter=" + self.options["Jitter"], "fps=30", "shot=0", "follow=moving", "steam=0",
                "script=" + self.scenario, "life=%d" % life]
        identity = self.identity.setdefault(role, uuid.uuid4().hex)
        if role == "host":
            line += ["save=" + save, "speed=" + self.options["Speed"], "name=LT-Host", "identity=" + identity]
        else:
            line += ["join=127.0.0.1", "name=LT-Guest" + role[5:], "identity=" + identity]
        sub = "0.89/" if self.args.line == "0.89" else ""
        command = ["dotnet", os.path.join(HERE, "Runner/bin/Release/net8.0/SimRunner.dll"),
                   os.path.join(HERE, "Host/bin/%sRelease/net48/SimGame.exe" % sub),
                   "--game", self.args.game, "--engine", os.path.join(HERE, "bin", sub, "engine"), "--home", home,
                   "--mods", os.path.join(HERE, "bin", sub, "mods"), "--ports", str(1000 + os.getpid() % 40 * 1000 + self.number * 10),
                   "--clock", self.clock, "--slot", str(slot), "--offset", str(offset), "--origin", self.origin,
                   "--limit", str(duration + 400), "--stuck", "120", "--deadline", str(self.args.deadline),
                   "--no-remote-mods", "--mp-livetest"] + line
        self.write_clock(slot, offset)
        out = open(os.path.join(self.folder, role, "out%d.txt" % life), "w", encoding="utf-8")
        flags = subprocess.BELOW_NORMAL_PRIORITY_CLASS if os.name == "nt" else 0
        # рабочая папка — сама игра: предметы мира она читает из Content/base
        self.processes[slot] = (role, subprocess.Popen(command, cwd=self.args.game, stdout=out, stderr=subprocess.STDOUT, creationflags=flags))

    def stop(self, slot):
        role, process = self.processes[slot]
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
        shutil.copy(self.scenario, os.path.join(self.folder, "scenario.txt"))
        with open(self.clock, "wb") as handle:
            handle.write(struct.pack("<%dd" % SLOTS, *[float("inf")] * SLOTS))
        duration, guests, join = self.number_of("Duration"), self.number_of("Guests"), self.number_of("JoinDelay")
        only = "HostOnly" in o
        mode = "hostonly" if only else "party%d" % guests if guests > 1 else "pair"
        open(os.path.join(self.folder, "mode.txt"), "w").write(mode)
        kill_guest, kill_host = self.number_of("KillGuestAt"), self.number_of("KillHostAt")
        switches = len(re.findall(r"(?m)^\s*t=.*kind=(?:to_menu|load_save)\s.*role=guest", open(self.scenario, encoding="utf-8-sig").read()))
        host_time = duration if only else duration + join + 90 + 60 * switches
        if kill_guest:
            host_time = duration + join + kill_guest + self.number_of("RejoinDelay") + 140
        self.start("host", 0, 0, host_time)
        if not only:
            for i in range(guests):
                self.start("guest" if i == 0 else "guest%d" % (i + 1), i + 1, join + i * self.number_of("GuestGap"), duration)
        guest_back = host_back = None
        while any(p.poll() is None for _, p in self.processes.values()) or guest_back or host_back:
            for slot, (_, process) in self.processes.items():
                if process.poll() is not None:
                    self.write_clock(slot, float("inf"))
            alive = [self.read_clock(s) for s, (_, p) in self.processes.items() if p.poll() is None]
            now = min(alive) if alive else 1e9
            if kill_guest and now >= join + kill_guest:
                self.stop(1)
                open(os.path.join(self.folder, "rejoin.txt"), "w").write("kill guest at %d" % now)
                guest_back, kill_guest = now + self.number_of("RejoinDelay"), 0
                self.start("guest", 3, guest_back, duration, 2)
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
        for role in {r for r, _ in self.processes.values()}:
            log = os.path.join(self.folder, "home-" + role, "Player.log")
            if os.path.exists(log):
                shutil.copy(log, os.path.join(self.folder, role, "Player.log"))
        judge = subprocess.run([sys.executable, os.path.join(REPO, "tools/livetest/verdict.py"), self.folder], capture_output=True, text=True,
                               encoding="utf-8", env=dict(os.environ, PYTHONUTF8="1"))
        for role in {r for r, _ in self.processes.values()}:
            shutil.rmtree(os.path.join(self.folder, "home-" + role), ignore_errors=True)
        fails = [l.strip() for l in judge.stdout.splitlines() if "ПРОВАЛ" in l and "не ПРОВАЛ" not in l and "ВЕРДИКТ" not in l]
        if judge.returncode not in (0, 1):
            fails.append("судья упал: " + judge.stderr.strip()[-300:])
        return self, judge.returncode, time.time() - began, list(dict.fromkeys(fails))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("names", nargs="*")
    parser.add_argument("--jobs", type=int, default=3)
    parser.add_argument("--line", default="0.90", choices=["0.89", "0.90"])
    parser.add_argument("--game", help="папка игры; по умолчанию та же, что у build.sh")
    parser.add_argument("--deadline", type=int, default=400, help="сколько секунд живёт один процесс, не больше")
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    args.game = args.game or (os.path.dirname(REPO) if args.line == "0.90" else os.environ.get("VTMP_GAME_089")
                              or os.path.join(os.path.dirname(REPO), "mp_poc_work", "_game089_full_20261226"))
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    # fixture_mint не проверяет, а готовит сохранение; guest_unlink судят по строке шага, о чём сказано в его шапке
    known = {os.path.splitext(os.path.basename(p))[0]: p for p in sorted(glob.glob(os.path.join(SCENARIOS, "*.txt")) + glob.glob(os.path.join(OWN, "*.txt")))}
    wrong = [n for n in args.names if n not in known]
    if wrong:
        raise SystemExit("нет такого сценария: " + ", ".join(wrong))
    if not args.keep and os.path.isdir(RUNS):
        shutil.rmtree(RUNS, ignore_errors=True)
    os.makedirs(RUNS, exist_ok=True)
    began, bad = time.time(), 0
    with concurrent.futures.ThreadPoolExecutor(args.jobs) as pool:
        jobs = [pool.submit(Run(known[name], i, args).play) for i, name in enumerate(args.names or [n for n in known if n not in ("fixture_mint", "guest_unlink") and not (args.line == "0.89" and n in ONLY_090)])]
        for job in concurrent.futures.as_completed(jobs):
            run, code, took, fails = job.result()
            bad += code != 0
            print("%s %-22s %4.0f с  %s" % ("ОК    " if code == 0 else "ПРОВАЛ", run.name, took, "" if code == 0 else os.path.relpath(run.folder, REPO)))
            for line in fails[:6]:
                print("         " + line[:260])
    print("сценариев %d, провалов %d, %.0f с" % (len(jobs), bad, time.time() - began))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())

"""Общие партии: шаги нескольких сценариев подряд в одном мире (stand.py --together).

Мир загружается и гость входит один раз на группу. Шаги, паузы между ними и хвост после каждого сценария прежние. Первый идёт
ровно по своим часам, у остальных вырезано ожидание перед первым шагом. Полный набор это не заменяет: в общей партии сценарий идёт в мире, где уже поиграли другие."""
import os
import re

# Порядок важен: следующий сценарий начинает с того, что оставил прошлый. Первым стоит тот, кто делает шаги до входа гостя (что увидит
# опоздавший) или кому нужен свежий мир: в city1 через несколько минут цены сами сходятся, и потерянная статистика уже не видна. Группы новой игры короткие — дольше не хватает денег.
# Сюда нельзя то, что роняет или закрывает сторону, меняет мир, режим или скорость, и то, где судья ждёт особого итога.
GROUPS = {
    "together_build": ["rename1", "late5", "guestbuild1"],
    "together_lines": ["guestdemolish1", "guestbuild2"],
    "together_rights": ["city1", "rights1", "pause_save"],
    "together_route": ["late8", "guest_route"],
    "together_rails": ["signals1", "wired_rail", "fault_vehicle_purchase"],
    "together_commands": ["guest_commands", "guest_commands2", "late9", "late12", "late13", "late15"],
    "together_work": ["late10", "late11", "production1", "late14"],
    "together_fleet": ["rollback_cases", "fleet"],
    "together_trio": ["trio1", "trio_load"],
    "together_crash": ["game0901", "crash1"],
    "together_wrecks": ["crash2", "crash_water"],
}
# сколько игры остаётся после последнего шага каждого сценария: как у отдельной партии в режиме full
TAIL = 45


def groups(known, only=None):
    """Группы из сценариев, которые есть в этой версии игры. Оставшийся в одиночестве играется сам по себе."""
    found = {name: [s for s in members if s in known and (not only or s in only)] for name, members in GROUPS.items()}
    return {name: members for name, members in found.items() if len(members) > 1}


def steps_of(text, entered):
    """Шаги сценария: час по общим часам, роль и остаток строки."""
    for line in text.splitlines():
        found = re.match(r"\s*t=([\d.]+)(\s.*)", line)
        if found:
            role = (re.search(r"role=(\w+)", found[2]) or [None, "host"])[1]
            yield entered(role) + float(found[1]), role, found[2]


def join(members, options, texts, entered):
    """Один сценарий из нескольких. entered(роль) — когда эта сторона в мире по общим часам."""
    first = options[members[0]]
    for name in members[1:]:
        for key in ("Save", "Speed", "Lag", "Jitter", "GuestGap", "KillHostAt", "KillGuestAt", "SecondSave"):
            if options[name][key] != first[key]:
                raise SystemExit("%s и %s нельзя играть вместе: разное %s" % (members[0], name, key))
    steps = {name: list(steps_of(texts[name], entered)) for name in members}
    # гость есть и там, где все шаги хозяйские
    everyone = max([entered("guest")] + [entered(role) for found in steps.values() for _, role, _ in found])
    now = min(s[0] for s in steps[members[0]])
    for name in members[1:]:
        early = [s for s in steps[name] if s[0] < everyone and s not in steps[members[0]]]
        if early:
            raise SystemExit("%s делает шаг до входа гостя: в группе ему место первым" % name)
    lines = []
    for name in members:
        begin, end = min(s[0] for s in steps[name]), max(s[0] for s in steps[name])
        lines.append("# %s: с %d по %d секунду" % (name, now, now + end - begin))
        lines += ["t=%g%s" % (now + at - begin - entered(role), rest) for at, role, rest in steps[name]]
        now += end - begin + TAIL
    saved = " -Save " + first["Save"] if first["Save"] else ""
    return "# Общая партия (together.py): %s\n# LiveTest.ps1%s -Speed %s -Duration %d\n%s\n" % (", ".join(members), saved, first["Speed"], now, "\n".join(lines))


def write(folder, name, text):
    os.makedirs(folder, exist_ok=True)
    path = os.path.join(folder, name + ".txt")
    with open(path, "w", encoding="utf-8", newline="\n") as file:
        file.write(text)
    return path

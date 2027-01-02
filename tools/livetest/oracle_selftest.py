"""Самопроверка оракула: он обязан падать на намеренно сломанных логах.

Генерирует синтетическую пару логов (хост/гость) по контракту драйвера сценария и прогоняет
verdict по сериям мутаций: базовая пара должна дать ПРОЙДЕН, каждая поломка — ПРОВАЛ с номером
утверждения. Это проверка самого оракула, а не мода: без неё зелёный вердикт ничего не значит.

Запуск: python tools/livetest/oracle_selftest.py
"""
import os
import re
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
VERDICT = os.path.join(HERE, "verdict.py")

HOST_ACTIONS = [
    (40, 1, "build_factory", "building:12@12,8"),
    (55, 2, "buy_vehicle", "vehicle:41"),
    (85, 3, "assign_route", "route:7"),
    (100, 4, "demolish", "building:11@12,8"),
]

# Состояние до сценария и после каждого действия: счётчики хоста согласованы с ожиданиями
HOST_STATE = [
    (30, "beat", {"buildings": 24, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 150000.0, "warehouseItems": 310}),
    (40, "1", {"buildings": 25, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
               "companies": 2, "loans": 0, "moneyTotal": 149000.0, "warehouseItems": 310}),
    (50, "beat", {"buildings": 25, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 148990.0, "warehouseItems": 311}),
    (55, "2", {"buildings": 25, "routes": 14, "vehicles": 17, "vehiclesWithRoute": 12,
               "companies": 2, "loans": 0, "moneyTotal": 147500.0, "warehouseItems": 311}),
    (65, "beat", {"buildings": 25, "routes": 14, "vehicles": 17, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 147490.0, "warehouseItems": 312}),
    (85, "3", {"buildings": 25, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
               "companies": 2, "loans": 0, "moneyTotal": 147480.0, "warehouseItems": 312}),
    (95, "beat", {"buildings": 25, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                  "companies": 2, "loans": 0, "moneyTotal": 147470.0, "warehouseItems": 313}),
    (100, "4", {"buildings": 24, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                "companies": 2, "loans": 0, "moneyTotal": 147470.0, "warehouseItems": 313}),
    (110, "beat", {"buildings": 24, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                   "companies": 2, "loans": 0, "moneyTotal": 147460.0, "warehouseItems": 314}),
]

# Гость получает те же состояния с лагом; деньги и склады живут своей экономикой (в пределах допуска)
GUEST_STATE = [
    (31, "beat", {"buildings": 24, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 150000.0, "warehouseItems": 310}),
    (42, "1", {"buildings": 25, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
               "companies": 2, "loans": 0, "moneyTotal": 149000.5, "warehouseItems": 310}),
    (51, "beat", {"buildings": 25, "routes": 14, "vehicles": 16, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 148991.0, "warehouseItems": 311}),
    (57, "2", {"buildings": 25, "routes": 14, "vehicles": 17, "vehiclesWithRoute": 12,
               "companies": 2, "loans": 0, "moneyTotal": 147501.0, "warehouseItems": 311}),
    (66, "beat", {"buildings": 25, "routes": 14, "vehicles": 17, "vehiclesWithRoute": 12,
                  "companies": 2, "loans": 0, "moneyTotal": 147491.0, "warehouseItems": 312}),
    (87, "3", {"buildings": 25, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
               "companies": 2, "loans": 0, "moneyTotal": 147481.0, "warehouseItems": 312}),
    (96, "beat", {"buildings": 25, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                  "companies": 2, "loans": 0, "moneyTotal": 147471.0, "warehouseItems": 313}),
    (102, "4", {"buildings": 24, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                "companies": 2, "loans": 0, "moneyTotal": 147471.0, "warehouseItems": 313}),
    (112, "beat", {"buildings": 24, "routes": 15, "vehicles": 17, "vehiclesWithRoute": 13,
                   "companies": 2, "loans": 0, "moneyTotal": 147461.0, "warehouseItems": 314}),
]


def state_line(t, trigger, counters):
    money = counters["moneyTotal"]
    money_field = "INF" if money == float("inf") else "{:.1f}".format(money)
    line = ("LIVETEST-STATE t={} trigger={} buildings={} routes={} vehicles={} "
            "vehiclesWithRoute={} companies={} moneyTotal={} warehouseItems={} loans={}").format(
        t, trigger, counters["buildings"], counters["routes"], counters["vehicles"],
        counters["vehiclesWithRoute"], counters["companies"], money_field, counters["warehouseItems"],
        counters.get("loans", 0))
    if "trackedBuildings" in counters:
        line += " trackedBuildings={}".format(counters["trackedBuildings"])
    return line


def build_run(directory, host_states, guest_states, host_ok=True, script=True, guest_player_log=True,
              guest_crash=False):
    os.makedirs(os.path.join(directory, "host"), exist_ok=True)
    os.makedirs(os.path.join(directory, "guest"), exist_ok=True)
    host_lines = ["LIVETEST: menu role=host — hosting 'vtmp-livetest.sav'",
                  "LIVETEST: world role=host",
                  "LIVETEST: world speed x8",
                  "LIVETEST: role=host fps=30 vehicles=16 moving=10 inDepot=4"]
    if script:
        host_lines.append("LIVETEST-SCRIPT: file=scenario.txt actions={} role=host".format(len(HOST_ACTIONS)))
    for t, trigger, counters in host_states:
        host_lines.append(state_line(t, trigger, counters))
        if trigger.isdigit():
            index = int(trigger)
            action_t, action_id, kind, target = HOST_ACTIONS[index - 1]
            host_lines.insert(len(host_lines) - 1, "LIVETEST-ACTION t={} id={} kind={} role=host target={} ok={} reason={}".format(
                action_t, action_id, kind, target, 1 if host_ok else 0, "ok" if host_ok else "not_enough_money"))
    guest_lines = ["LIVETEST: menu role=guest — joining 127.0.0.1",
                   "LIVETEST: world role=guest",
                   "LIVETEST: guest ready",
                   "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
                   "LIVETEST-SCRIPT: file=scenario.txt actions={} role=guest".format(len(HOST_ACTIONS))]
    guest_lines += [state_line(t, trigger, counters) for t, trigger, counters in guest_states]
    write(os.path.join(directory, "host", "mp-20261201-010000-1.log"), host_lines)
    write(os.path.join(directory, "guest", "mp-20261201-010000-2.log"), guest_lines)
    write(os.path.join(directory, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS])
    write(os.path.join(directory, "mode.txt"), ["pair"])
    write(os.path.join(directory, "host", "Player.log"), ["15:00:00.000  Initialization complete"])
    if guest_player_log:
        write(os.path.join(directory, "guest", "Player.log"),
              ["15:00:00.000  Initialization complete"] +
              (["15:00:05.000 ERROR UnityException: synthetic break", "   at Synthetic.Call()"] if guest_crash else []))


def write(path, lines):
    with open(path, "w", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")


def clone(source, target):
    shutil.copytree(source, target)
    return target


def run_verdict(directory, extra=()):
    result = subprocess.run([sys.executable, VERDICT, directory] + list(extra),
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    return result.returncode, result.stdout.decode("utf-8", "replace")


def copy_of(states):
    return [(t, trigger, dict(counters)) for t, trigger, counters in states]


def replace_in(path, old, new):
    with open(path, encoding="utf-8") as handle:
        text = handle.read()
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(text.replace(old, new))


def append_to(path, lines):
    with open(path, "a", encoding="utf-8") as handle:
        handle.write("\n".join(lines) + "\n")


def stop_case(root, name, guest_tasks):
    """Базовая пара + пятое действие add_train_stops (остановки в расписании поезда).

    Суд — только длина расписания цели: проба машины с tasks=. guest_tasks=None — гость
    пробы расписания не пишет вовсе (оракул обязан сказать, что судить нечем).
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=add_train_stops"])
    append_to(host_log, [
        "LIVETEST-ACTION t=115 id=5 kind=add_train_stops role=host target=vehicle:41 ok=1 reason=ok",
        state_line(115, "5", HOST_STATE[-1][2]) + " probe=vehicle:41 found=1 units=1 tasks=7"])
    guest_state = state_line(117, "5", GUEST_STATE[-1][2])
    if guest_tasks is not None:
        guest_state += " probe=vehicle:41 found=1 units=1 tasks={}".format(guest_tasks)
    append_to(guest_log, [guest_state])
    return case


def train_case(root, name, host_kind="buy_train", guest_delta=True):
    """Базовая пара + пятое действие покупки поезда (buy_train, машина vehicle:42).

    host_kind=buy_vehicle — страж сверки вида: сценарий записан как buy_train, хост выполнил
    buy_vehicle — утверждение «сценарий ждёт вид» обязано это поймать (со сценариями вида
    «kind=…» оно раньше молчало, потому что парсер вида в файле не читал).
    guest_delta=False — купленной машины у гостя нет: проба цели found=0 и счётчик не сдвинулся
    (первичный суд (а) — проба, поэтому без found=0 поломка видна только в (б)).
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=buy_train"])
    host_counters = dict(HOST_STATE[-1][2])
    host_counters["vehicles"] += 1
    append_to(host_log, [
        "LIVETEST-ACTION t=115 id=5 kind={} role=host target=vehicle:42 ok=1 reason=ok".format(host_kind),
        state_line(115, "5", host_counters) + " probe=vehicle:42 found=1 units=1 tasks=0"])
    guest_counters = dict(GUEST_STATE[-1][2])
    if guest_delta:
        guest_counters["vehicles"] += 1
    append_to(guest_log, [state_line(117, "5", guest_counters) + " probe=vehicle:42 found={} units=1 tasks=0".format(
        1 if guest_delta else 0)])
    return case


def tail_probes(tails, host=False):
    """Пробы второго и третьего куска линии (probe2=, probe3=); пусто — хвоста нет."""
    if tails is None:
        return ""
    found = (1, 1) if host else tails
    return " probe2=building:31@41,9,55 found={} probe3=building:31@42,9,55 found={}".format(*found)


def road_case(root, name, host_kind="build_road", guest="delivered", tails=None):
    """Базовая пара + пятое действие постройки пути (build_road/build_rail: линия из 3 кусков).

    Цель действия — первый кусок линии (здание в координатах). tails=None — хвоста нет, суд по
    первому куску (старые журналы); tails=(found2, found3) — хост видит второй и третий кусок
    (probe2=, probe3=), у гостя судятся все три: один найденный кусок батч не доказывает.
    guest:
    delivered — счётчик зданий +3 и проба found=1;
    found0 — счётчик у гостя тоже сдвинулся на +3 (город построил своё), но проба found=0:
      первичный суд — проба, совпадение счётчиков не должно закрыть недоставленный батч;
    silent — пробы нет и счётчик не двигался: суд уходит на запасный путь (счётчиками) и падает
      на ожидаемой дельте +3.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind={}".format(host_kind)])
    target = "building:31@40,9,55"
    host_counters = dict(HOST_STATE[-1][2])
    host_counters["buildings"] += 3
    host_counters["moneyTotal"] -= 24.0
    append_to(host_log, [
        "LIVETEST-ACTION t=115 id=5 kind={} role=host target={} ok=1 reason=ok".format(host_kind, target),
        state_line(115, "5", host_counters) + " probe={} found=1 company=1".format(target)
        + tail_probes(tails, host=True)])
    guest_counters = dict(GUEST_STATE[-1][2])
    guest_state = state_line(117, "5", guest_counters)
    if guest == "delivered":
        guest_counters["buildings"] += 3
        guest_state = state_line(117, "5", guest_counters) + " probe={} found=1 company=1".format(target)
        guest_state += tail_probes(tails)
    elif guest == "found0":
        guest_counters["buildings"] += 3
        guest_state = state_line(117, "5", guest_counters) + " probe={} found=0".format(target)
    append_to(guest_log, [guest_state])
    return case


def sell_case(root, name, role="host", guest="delivered"):
    """Базовая пара + пятое действие: продажа машины (sell_vehicle).

    role=host — хост продаёт путём депо (depot.SellVehicle: RemoveVehicle + AddMoney +
    vehicle.Remove), счётчик машин уходит на -1 у обеих сторон; суд доставки — проба цели:
    машина обязана исчезнуть у гостя (found=0). guest:
      delivered — машина -1 и проба found=0;
      alive     — машина у гостя жива (found=1, счётчик не двигался): продажа не доставлена.
    role=guest — продажа судится как проверка запрета на клиенте (sell-интента в протоколе
    нет, путь игры обязан блокировать патч). Ожидание: видимый отказ (ok=0,
    reason=blocked_host_only) и живая цель в пробе (found=1). guest:
      refused      — как требует запрет (оракул проходает);
      sold         — гость реально продал (ok=1, found=0): запрет сломан;
      wrong_reason — отказ с другой причиной (гость не нашёл цель — миры не совпадают);
      gone         — отказ объявлен, но цель у гостя исчезла (found=0).
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=sell_vehicle role={}".format(role)])
    target = "vehicle:41"  # машина покупки хоста id=2: она есть у обеих сторон
    if role == "host":
        host_counters = dict(HOST_STATE[-1][2])
        host_counters["vehicles"] -= 1
        host_counters["moneyTotal"] += 1200.0
        append_to(host_log, [
            "LIVETEST-ACTION t=115 id=5 kind=sell_vehicle role=host target={} ok=1 reason=ok".format(target),
            state_line(115, "5", host_counters) + " probe={} found=0".format(target)])
        guest_counters = dict(GUEST_STATE[-1][2])
        if guest == "delivered":
            guest_counters["vehicles"] -= 1
            guest_counters["moneyTotal"] += 1200.0
            guest_state = state_line(117, "5", guest_counters) + " probe={} found=0".format(target)
        else:
            guest_state = state_line(117, "5", guest_counters) + " probe={} found=1 units=1".format(target)
        append_to(guest_log, [guest_state])
        return case
    if guest == "sold":
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=sell_vehicle role=guest target={} ok=1 reason=ok".format(target)
        guest_counters = dict(GUEST_STATE[-1][2])
        guest_counters["vehicles"] -= 1
        guest_state = state_line(117, "5", guest_counters) + " probe={} found=0".format(target)
    elif guest == "wrong_reason":
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=sell_vehicle role=guest target={} ok=0 reason=sell_vehicle_not_found".format(target)
        guest_state = state_line(117, "5", dict(GUEST_STATE[-1][2])) + " probe={} found=1 units=1".format(target)
    elif guest == "gone":
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=sell_vehicle role=guest target={} ok=0 reason=blocked_host_only".format(target)
        guest_state = state_line(117, "5", dict(GUEST_STATE[-1][2])) + " probe={} found=0".format(target)
    else:  # refused
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=sell_vehicle role=guest target={} ok=0 reason=blocked_host_only".format(target)
        guest_state = state_line(117, "5", dict(GUEST_STATE[-1][2])) + " probe={} found=1 units=1".format(target)
    append_to(guest_log, [guest_action, guest_state])
    return case


def rename_case(root, name, scenario_name="LivetestRename1", guest_ok=True,
                delivered_name="LivetestRename1", with_probe=True, stuck=False):
    """Базовая пара + пятое действие: переименование гостем (rename role=guest).

    Гость отправляет намерение хосту (RenameSync.SendIntent) и сам имя не присваивает:
    единственный суд — имя, ВЕРНУВШЕЕСЯ подтверждением хоста в пробе цели у гостя.
    guest_ok=False — гость намерение не отправил (оракул обязан сказать «гость не дал ok=1»).
    delivered_name другое — хост не применил намерение или подтверждение не дошло.
    with_probe=False — гость не пишет пробу цели: судить возврат имени нечем.
    scenario_name=None — в строке сценария нет name=: ожидание для суждения не задано.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=rename role=guest" + ("" if scenario_name is None else " name=" + scenario_name)])
    if guest_ok:
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=rename role=guest target=building:12@12,8 ok=1 reason=intent_sent"
    else:
        guest_action = "LIVETEST-ACTION t=115 id=5 kind=rename role=guest target=building:12@12,8 ok=0 reason=guest_permission_off"
    # переименование мировой счётчик зданий не двигает: состояние гостя = последнее базовое
    guest_state = state_line(117, "5", GUEST_STATE[-1][2])
    if with_probe:
        guest_state += " probe=building:12@12,8 found=1 name=" + delivered_name
    append_to(guest_log, [guest_action, guest_state]
              + (["PENDING seq=17 (RenameIntent) -> UNKNOWN (timeout 5,0s)"] if stuck else []))
    return case


def loan_case(root, name, role="guest", kind="loan", guest_ok=True, delivered=True,
              with_trigger_state=True):
    """Базовая пара + пятое действие: заём или погашение кнопками окна бюджета (loan/repay).

    Роль решает путь: role=host — хост кликает свою Borrow/RepayButton, применяет локально,
    и доставка судится по снимкам гостя (заём зеркалится MoneySync); role=guest — гость кликает
    свою кнопку, сам чисел не меняет (патч Company_Borrow/Company_Repay превращает нажатие в
    намерение хосту), и суд — сдвиг loans в снимках доставки у самого гостя: без подтверждения
    хоста число у гостя не двигается. Хост после чужого намерения тоже получает зеркало,
    поэтому финальный beat хоста всегда двигается — иначе (б) ругалась бы не там.
    delivered=False — сдвига у гостя нет (хост не применил или зеркало не дошло).
    guest_ok=False — гость нажатие не подтвердил (ok=0).
    with_trigger_state=False — снимка с trigger=5 нет вовсе: сдвиг сверить нечем.
    Перед погашением loans=3 у обеих сторон: погашение уменьшает уже имеющийся долг.
    """
    delta = 1 if kind == "loan" else -1
    base_loans = 3 if kind == "repay" else 0
    after = base_loans + delta
    host_states = copy_of(HOST_STATE)
    guest_states = copy_of(GUEST_STATE)
    for row in host_states + guest_states:
        row[2]["loans"] = base_loans
    case = os.path.join(root, name)
    build_run(case, host_states, guest_states)
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind={} role={}".format(kind, role)])
    if role == "host":
        host_last = dict(host_states[-1][2])
        host_last["loans"] = after
        append_to(host_log, [
            "LIVETEST-ACTION t=115 id=5 kind={} role=host target=? ok=1 reason=clicked".format(kind),
            state_line(115, "5", host_last)])
        guest_last = dict(guest_states[-1][2])
        guest_last["loans"] = after if delivered else base_loans
        append_to(guest_log, [state_line(117, "5", guest_last)])
        return case
    if guest_ok:
        guest_action = "LIVETEST-ACTION t=115 id=5 kind={} role=guest target=? ok=1 reason=clicked".format(kind)
    else:
        reason = "borrow_no_capacity" if kind == "loan" else "repay_no_loan"
        guest_action = "LIVETEST-ACTION t=115 id=5 kind={} role=guest target=? ok=0 reason={}".format(kind, reason)
    guest_lines = [guest_action]
    if with_trigger_state:
        guest_after = dict(guest_states[-1][2])
        guest_after["loans"] = after if delivered else base_loans
        guest_lines.append(state_line(117, "5", guest_after))
    append_to(guest_log, guest_lines)
    if guest_ok:
        # намерение дошло до хоста: тот применяет у себя и зеркалит обратно — beat хоста с новым loans
        host_beat = dict(host_states[-1][2])
        host_beat["loans"] = after
        append_to(host_log, [state_line(114, "beat", host_beat)])
    return case


def guest_purchase_case(root, name, answer="OP op=5 VehiclePurchaseIntent APPLIED", bought=1):
    """Базовая пара + покупка машины гостем: answer — что записал хост, bought — на сколько машин у гостя стало больше."""
    host_states, guest_states = copy_of(HOST_STATE), copy_of(GUEST_STATE)
    case = os.path.join(root, name)
    build_run(case, host_states, guest_states)
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] + ["t=115 kind=buy_vehicle role=guest"])
    before = dict(guest_states[-1][2])
    after = dict(before, vehicles=before["vehicles"] + bought)
    last = dict(host_states[-1][2])
    last["vehicles"] += bought
    append_to(host_log, ([answer] if answer else []) + [state_line(130, "beat", last)])
    append_to(guest_log, ["LIVETEST-ACTION t=115 id=5 kind=buy_vehicle role=guest target=vehicle:intent ok=1 reason=ok",
                          state_line(115, "5", before), state_line(117, "5", after), state_line(130, "beat", after)])
    return case


def guest_build_case(root, name, guest_ok=True, applied="after", last_found=1, with_probe=True):
    """Базовая пара + пятое действие: постройка завода гостем (build_factory role=guest).

    Гость подаёт призрак в настоящий BuilderTool.BuildGhost, у клиента патч мода собирает
    BuildIntent. Судят два свидетеля из разных журналов: строка хоста «OP op=N BuildIntent APPLIED»
    после действия гостя и ПОСЛЕДНИЙ снимок доставки гостя с целью (found=1).
    guest_ok=False — гость намерение не отправил (ok=0). applied="after" — хост применил;
    "before" — строка применения есть, но раньше действия гостя (чужое применение); None — её нет.
    last_found=0 — цель была в раннем снимке и пропала: последний снимок её не подтверждает.
    with_probe=False — снимков с пробой цели нет вовсе.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=build_factory role=guest"])
    target = "building:12@20,8"
    if guest_ok:
        guest_action = ("15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=build_factory role=guest target="
                        + target + " ok=1 reason=ok")
    else:
        guest_action = ("15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=build_factory role=guest target=? "
                        "ok=0 reason=guest_intent_path_not_implemented")
    guest_lines = [guest_action]
    if with_probe:
        last = GUEST_STATE[-1][2]
        guest_lines.append("15:01:30.100 " + state_line(115, "5", last) + " probe=" + target + " found=0")
        guest_lines.append("15:01:31.100 " + state_line(116, "5", last) + " probe=" + target + " found=1")
        guest_lines.append("15:01:33.100 " + state_line(118, "5", last) + " probe=" + target
                           + " found=" + str(last_found))
        guest_lines.append("15:01:38.100 " + state_line(123, "5", last) + " probe=" + target
                           + " found=" + str(last_found))
    append_to(guest_log, guest_lines)
    if applied == "after":
        append_to(host_log, ["15:01:30.400 OP op=17 BuildIntent APPLIED"])
    elif applied == "before":
        append_to(host_log, ["15:01:00.400 OP op=17 BuildIntent APPLIED"])
    return case


def guest_demolish_case(root, name, guest_ok=True, applied="after", last_found=0, with_probe=True, denied=False, host_own=False):
    """Базовая пара + пятое действие: снос здания гостем (demolish role=guest).

    Гость вызывает Building.Remove; в coop клиент сносит оптимистично и шлёт хосту DemolishConfirmed.
    Судят два свидетеля из разных журналов: строка хоста «OP op=N DemolishConfirmed APPLIED» после
    действия гостя и ПОСЛЕДНИЙ снимок доставки гостя без цели (found=0).
    guest_ok=False — гость не подал запрос (ok=0). applied="after" — хост применил; "before" — строка
    применения есть, но раньше действия гостя (чужая); None — её нет. last_found=1 — цель у гостя
    осталась (снос не подтверждён или отменён). denied=True — хост написал отказ после действия.
    host_own=True — в журнале хоста есть его успешный снос той же цели раньше последнего снимка.
    with_probe=False — снимков с пробой цели нет вовсе.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    # строка скрипта хоста считает и гостевой шаг: в сценарии пять действий
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=demolish role=guest"])
    target = "building:12@20,8"
    if guest_ok:
        guest_action = ("15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=demolish role=guest target="
                        + target + " ok=1 reason=sent")
    else:
        guest_action = ("15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=demolish role=guest target=? "
                        "ok=0 reason=target_not_found")
    guest_lines = [guest_action]
    if with_probe:
        last = GUEST_STATE[-1][2]
        guest_lines.append("15:01:30.100 " + state_line(115, "5", last) + " probe=" + target + " found=0")
        guest_lines.append("15:01:31.100 " + state_line(116, "5", last) + " probe=" + target + " found=0")
        guest_lines.append("15:01:33.100 " + state_line(118, "5", last) + " probe=" + target
                           + " found=" + str(last_found))
        guest_lines.append("15:01:38.100 " + state_line(123, "5", last) + " probe=" + target
                           + " found=" + str(last_found))
    append_to(guest_log, guest_lines)
    # строки хоста — по времени, как в живом журнале: настенные метки вердикт разворачивает
    # через полночь по первому шагу назад, более ранняя строка после поздней стала бы «завтрашней»
    host_lines = []
    if host_own:
        host_lines.append("15:01:20.000 LIVETEST-ACTION t=110 id=5 kind=demolish role=host target="
                          + target + " ok=1 reason=ok")
    if applied == "before":
        host_lines.append("15:01:00.400 OP op=17 DemolishConfirmed APPLIED")
    if applied == "after":
        host_lines.append("15:01:30.400 OP op=17 DemolishConfirmed APPLIED")
    if denied:
        host_lines.append("15:01:30.500 DEMOLISH-DENIED: track occupied by vehicle")
    if host_lines:
        append_to(host_log, host_lines)
    return case


def signal_case(root, name, role="guest", kind="build_signal", applied=True, last_found=1, with_probe=True, stuck=False):
    """Базовая пара + пятое действие с сигналом. Гостевое судится строкой хоста «SignalSyncMsg
    APPLIED» и последним снимком гостя, хостовое — пробой соединения у гостя (счётчики сигнал не
    двигает: без пробы обязан быть ПРОВАЛ)."""
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind={} role={}".format(kind, role)])
    target = "signal:31@40,9,55#0"
    action = "15:01:30.000 LIVETEST-ACTION t=115 id=5 kind={} role={} target={} ok=1 reason=ok".format(kind, role, target)
    guest_lines = [action] if role == "guest" else []
    if with_probe:
        found = 1 if kind == "build_signal" else 0
        guest_lines.append("15:01:31.100 " + state_line(116, "5", GUEST_STATE[-1][2])
                           + " probe={} found={}".format(target, found))
        guest_lines.append("15:01:38.100 " + state_line(123, "5", GUEST_STATE[-1][2])
                           + " probe={} found={}".format(target, last_found))
    else:
        guest_lines.append("15:01:31.100 " + state_line(116, "5", GUEST_STATE[-1][2]))
    if stuck:
        guest_lines.append("15:01:39.000 PENDING seq=17 (SignalSyncMsg) -> UNKNOWN (timeout 5,0s)")
    append_to(guest_log, guest_lines)
    host_lines = []
    if role == "host":
        host_lines = [action, "15:01:30.100 " + state_line(115, "5", HOST_STATE[-1][2])
                      + " probe={} found={}".format(target, 1 if kind == "build_signal" else 0)]
    elif applied:
        host_lines = ["15:01:30.400 OP op=17 SignalSyncMsg APPLIED"]
    if host_lines:
        append_to(host_log, host_lines)
    return case


def storage_case(root, name, found=1, last_found=1, guest_item=-211991194, guest_count=3,
                 host_probe=None, with_probe=True, with_tokens=True, want_count=3):
    """Базовая пара + пятое действие: хост меняет содержимое склада здания (storage_set
    role=host). Мировые счётчики действие не двигает — суд только пробой гостя: предмет и
    количество равны зашитым в цель. Цель «storage:31@40,9,55/-211991194/3» = предмет -211991194 (отрицательный AssetId — реальное значение из живого прогона), количество 3.
    found/last_found — ответ пробы в первом/последнем снимке доставки гостя."""
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=storage_set role=host"])
    if host_probe is None:
        host_probe = (-211991194, want_count)
    target = "storage:31@40,9,55/-211991194/{}".format(want_count)
    action = "15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=storage_set role=host target={} ok=1 reason=ok".format(target)
    numbers = " item={} count={}".format(guest_item, guest_count) if with_tokens else ""
    guest_lines = []
    if with_probe:
        guest_lines.append("15:01:31.100 " + state_line(116, "5", GUEST_STATE[-1][2])
                           + " probe={} found={}{}".format(target, found, numbers))
        guest_lines.append("15:01:38.100 " + state_line(123, "5", GUEST_STATE[-1][2])
                           + " probe={} found={}{}".format(target, last_found, numbers))
    else:
        guest_lines.append("15:01:31.100 " + state_line(116, "5", GUEST_STATE[-1][2]))
    append_to(guest_log, guest_lines)
    host_lines = [action, "15:01:30.100 " + state_line(115, "5", HOST_STATE[-1][2])
                  + " probe={} found=1 item={} count={}".format(target, host_probe[0], host_probe[1])]
    append_to(host_log, host_lines)
    return case


def host_local_case(root, name, done=True, heard=(0.1, 0)):
    """Базовая пара + пятое действие — пауза хоста; heard — что гость записал о времени и через сколько секунд."""
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(os.path.join(case, "guest", "mp-20261201-010000-2.log"), "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind=host_pause role=host name=on"])
    append_to(host_log, ["15:01:30.000 LIVETEST-ACTION t=115 id=5 kind=host_pause role=host target=on ok={} reason={}"
                         .format(1 if done else 0, "ok" if done else "no_session")])
    if heard:
        append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
                  ["15:01:{:06.3f} VERBOSE Client applying TimeSync: TimeScale={}, ForcedPause=False".format(30 + heard[0], heard[1])])
    return case


def guest_line_case(root, name, kind="build_road", applied="after", tails=(1, 1), applied_as=None):
    """Базовая пара + пятое действие: линия пути, построенная гостем (build_road / build_rail role=guest).

    Гость собирает куски тем же путём, что хост, отчёт мода ReportPlayerBuild шлёт хосту
    TrackBuildConfirmed. Судят строку хоста «OP op=N TrackBuildConfirmed APPLIED» после действия
    гостя и ПОСЛЕДНИЙ снимок доставки гостя со всеми тремя кусками (probe, probe2, probe3).
    applied="after" — хост применил; "before" — строка применения есть, но раньше действия гостя;
    None — её нет. tails — найдены ли второй и третий кусок в последнем снимке. applied_as —
    строка применения другого типа (чужая операция не считается).
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
    replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=115 kind={} role=guest".format(kind)])
    target = "building:77@20,8"
    guest_lines = ["15:01:30.000 LIVETEST-ACTION t=115 id=5 kind={} role=guest target={} ok=1 reason=ok".format(kind, target)]
    last = GUEST_STATE[-1][2]

    def line(t, trigger, first, second, third):
        return "{} {} probe={} found={} probe2=building:77@21,8 found={} probe3=building:77@22,8 found={}".format(
            t, state_line(trigger, "5", last), target, first, second, third)

    guest_lines.append(line("15:01:30.100", 115, 0, 0, 0))
    guest_lines.append(line("15:01:31.100", 116, 1, 1, 1))
    guest_lines.append(line("15:01:33.100", 118, 1, tails[0], tails[1]))
    guest_lines.append(line("15:01:38.100", 123, 1, tails[0], tails[1]))
    append_to(guest_log, guest_lines)
    host_lines = []
    stamp = "15:01:00.400" if applied == "before" else "15:01:30.400"
    if applied_as:
        host_lines.append("{} OP op=17 {} APPLIED".format(stamp, applied_as))
    elif applied:
        host_lines.append("{} OP op=17 TrackBuildConfirmed APPLIED".format(stamp))
    if host_lines:
        append_to(host_log, host_lines)
    return case


def rights_case(root, name, guest_ok=False, host_applied=False, denied=True, note="Хост_запретил_вам:_строить_здания",
                with_note=True, toggle_value="0", toggle_clicked="1", found=0):
    """Базовая пара + права: хост отбирает право зданий тумблером, гость пытается построить завод
    (ожидаем отказ intent_not_created), хост возвращает право, гость строит.

    guest_ok=True — гость построил без права (ok=1, у хоста применено). host_applied=True — гость
    записал отказ, а хост применил операцию у действия. denied=False — строки PERM-DENIED у гостя
    нет. with_note=False — показанный текст отказа не записан. toggle_value — значение права после
    первого нажатия хоста (0 — выключено, как заказано). toggle_clicked — нажал ли драйвер тумблер.
    found — есть ли цель отказа в последнем снимке гостя. Строка применения ПОСЛЕДНЕЙ постройки
    гостя (15:02:30.400) — за границей окна отказа: она не должна считаться применением без права.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=8 role=host name=LT-Host")
    replace_in(guest_log, "actions=4 role=guest", "actions=8 role=guest name=LT-Guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=95 kind=rights role=host buildings=off",
           "t=110 kind=build_factory role=guest expect_refusal=intent_not_created",
           "t=190 kind=rights role=host buildings=on",
           "t=170 kind=build_factory role=guest"])
    last = GUEST_STATE[-1][2]
    host_lines = [
        "LIVETEST-CENSUS: headquarters=1 depots=3 regions=4 regionsUnlocked=2 infiniteMoney=0 cursorNames=1",
        "CURSOR: remote cursor active for 'LT-Guest',"
        "15:01:30.000 LIVETEST-ACTION t=95 id=5 kind=rights role=host target=? ok=1 reason=opened",
        "15:01:31.500 LIVETEST-UI t=96 trigger=5 window=PlayersWindow rights=buildings value={} want=0 clicked={}".format(
            toggle_value, toggle_clicked),
        "15:01:40.000 LIVETEST-ACTION t=190 id=7 kind=rights role=host target=? ok=1 reason=opened",
        "15:01:41.500 LIVETEST-UI t=191 trigger=7 window=PlayersWindow rights=buildings value=1 want=1 clicked=1",
        "15:02:30.400 OP op=17 BuildIntent APPLIED"]
    if guest_ok or host_applied:
        host_lines.append("15:01:35.400 OP op=16 BuildIntent APPLIED")
    append_to(host_log, host_lines)
    refused, built = "building:12@20,8", "building:13@21,8"
    guest_lines = [
        "LIVETEST-CENSUS: headquarters=1 depots=3 regions=4 regionsUnlocked=2 infiniteMoney=0 cursorNames=1",
        "CURSOR: remote cursor active for 'LT-Host'"]
    if denied:
        guest_lines.append("15:01:34.900 PERM-DENIED: mp_act_build_buildings")
    if guest_ok:
        guest_lines.append("15:01:35.000 LIVETEST-ACTION t=110 id=6 kind=build_factory role=guest target="
                           + refused + " ok=1 reason=ok")
    else:
        guest_lines.append("15:01:35.000 LIVETEST-ACTION t=110 id=6 kind=build_factory role=guest target="
                           + refused + " ok=0 reason=intent_not_created")
        if with_note:
            guest_lines.append("15:01:35.000 LIVETEST-UI t=110 trigger=6 window=Notification note=" + note
                               + " title=Сеть")
    guest_lines.append("15:01:35.100 " + state_line(110, "6", last) + " probe=" + refused + " found=0")
    guest_lines.append("15:01:36.100 " + state_line(111, "6", last) + " probe=" + refused + " found=0")
    guest_lines.append("15:01:38.100 " + state_line(113, "6", last) + " probe=" + refused + " found=" + str(found))
    guest_lines.append("15:01:43.100 " + state_line(118, "6", last) + " probe=" + refused + " found=" + str(found))
    guest_lines.append("15:02:30.000 LIVETEST-ACTION t=170 id=8 kind=build_factory role=guest target="
                       + built + " ok=1 reason=ok")
    guest_lines.append("15:02:30.100 " + state_line(170, "8", last) + " probe=" + built + " found=0")
    guest_lines.append("15:02:31.100 " + state_line(171, "8", last) + " probe=" + built + " found=1")
    guest_lines.append("15:02:33.100 " + state_line(173, "8", last) + " probe=" + built + " found=1")
    guest_lines.append("15:02:38.100 " + state_line(178, "8", last) + " probe=" + built + " found=1")
    append_to(guest_log, guest_lines)
    return case


CITY_CENSUS = "LIVETEST-CENSUS: headquarters=1 depots=3 regions=4 regionsUnlocked=2 infiniteMoney=0 cursorNames=1"
CITY_FIRST = ("name=Springfield pop=НАСЕЛЕНИЕ:420 popModel=420 "
              "demands=12:3:45.5:10:12:40:ПИЛОМАТЕРИАЛЫ:$45:3:10/12:40/60|14:1:80:0:5:0:ДОСКА:$80:1:0/5:0/20")
CITY_LAST = ("name=Springfield pop=НАСЕЛЕНИЕ:435 popModel=435 "
             "demands=12:3:47:11:12:44:ПИЛОМАТЕРИАЛЫ:$47:3:11/12:44/60|14:2:82:1:5:2:ДОСКА:$82:2:1/5:2/20")


def city_case(root, name, guest_pop=420, pop_text=None, guest_price=46.0, guest_level=1, unread=False,
              no_after=False, city_name="Springfield", guest_read_count=None, no_cap=False,
              late_cap_count=None):
    """Базовая пара + окно города: хост читает окно дважды (население 420 → 435, цена товара 12
    45.5 → 47, уровень товара 14 1 → 2), гость читает между чтениями хоста. Число (count) судится
    не вилкой: хост слал гостю снимок STATS-CITY-CAP (40 и 1), гость прочитал STATS-CITY-READ —
    они обязаны совпадать точно.

    guest_pop — население у гостя (420 и 435 проходят, 440 — провал). pop_text — текст населения у
    гостя (иной при равном числе — провал). guest_price — цена товара 12 у гостя (внутри 45.5…47
    проходит). guest_level — уровень товара 14 у гостя (1 и 2 проходят, 3 — провал). unread=True —
    у гостя в карточке не прочитан текст. no_after=True — у хоста нет второго чтения. city_name —
    название города в строке гостя (иное — стороны открыли разные города). guest_read_count — число
    товара 12 в STATS-CITY-READ гостя (иное, чем в последнем снимке хоста, — провал). no_cap=True —
    у хоста нет ни одного снимка STATS-CITY-CAP (провал). late_cap_count — после адресного снимка
    хост шлёт более поздний периодический с другим числом товара 12, и гость его применил (карточка
    и STATS-CITY-READ несут его): вердикт обязан взять ПОСЛЕДНИЙ снимок до чтения и пройти.
    """
    case = os.path.join(root, name)
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(host_log, "actions=4 role=host", "actions=7 role=host name=LT-Host")
    replace_in(guest_log, "actions=4 role=guest", "actions=7 role=guest name=LT-Guest")
    write(os.path.join(case, "scenario.txt"),
          ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
          ["t=150 kind=city_window role=host",
           "t=125 kind=city_window role=guest from=city_window",
           "t=200 kind=city_window role=host"])
    host_lines = [
        CITY_CENSUS, "CURSOR: remote cursor active for 'LT-Guest'",
        "15:01:40.000 LIVETEST-ACTION t=150 id=5 kind=city_window role=host target=city:3 ok=1 reason=opened",
        "15:01:41.500 LIVETEST-UI t=151 trigger=5 window=CityWindow target=city:3 " + CITY_FIRST]
    if not no_after:
        host_lines += [
            "15:01:42.000 LIVETEST-ACTION t=200 id=7 kind=city_window role=host target=city:3 ok=1 reason=opened",
            "15:01:43.500 LIVETEST-UI t=201 trigger=7 window=CityWindow target=city:3 " + CITY_LAST]
    append_to(host_log, host_lines)
    card12_count = late_cap_count if late_cap_count is not None else 40
    item12 = "12:3:{}:10:12:{}:{}:$45:3:10/12:40/60".format(
        guest_price, card12_count, "-" if unread else "ПИЛОМАТЕРИАЛЫ")
    item14 = "14:{}:81:1:5:1:ДОСКА:{}:{}:1/5:1/20".format(
        guest_level, "$80" if guest_level == 1 else "$82", 1 if guest_level == 1 else 2)
    guest_read = ("name=" + city_name + " pop=" + (pop_text or "НАСЕЛЕНИЕ:{}".format(guest_pop))
                  + " popModel={} demands=".format(guest_pop) + item12 + "|" + item14)
    append_to(guest_log, [
        CITY_CENSUS, "CURSOR: remote cursor active for 'LT-Host'",
        "15:01:42.000 LIVETEST-ACTION t=125 id=6 kind=city_window role=guest target=city:3 ok=1 reason=opened",
        "15:01:42.500 LIVETEST-UI t=126 trigger=6 window=CityWindow target=city:3 " + guest_read,
        "15:01:42.500 STATS-CITY-READ: city=3 item=12 Count={} Supply=10 utc=15:01:42.500".format(
            guest_read_count if guest_read_count is not None else card12_count),
        "15:01:42.500 STATS-CITY-READ: city=3 item=14 Count=1 Supply=1 utc=15:01:42.500"])
    if not no_cap:
        append_to(host_log, [
            "15:01:42.200 STATS-CITY-CAP: city=3 item=12 Count=40 Supply=10 utc=15:01:42.200",
            "15:01:42.200 STATS-CITY-CAP: city=3 item=14 Count=1 Supply=1 utc=15:01:42.200"])
        if late_cap_count is not None:
            append_to(host_log, [
                "15:01:42.350 STATS-CITY-CAP: city=3 item=12 Count={} Supply=10 utc=15:01:42.350".format(late_cap_count),
                "15:01:42.350 STATS-CITY-CAP: city=3 item=14 Count=1 Supply=1 utc=15:01:42.350"])
    return case


def world_cycle_failures(second_life=()):
    """Гость входит, выходит в меню и входит снова; second_life — лишние строки второй жизни."""
    sys.path.insert(0, HERE)
    import verdict
    life = ["ModEntry initialized: local:multiplayer_poc", "COMPANY registry loaded: 2 company(ies), 1 binding(s)",
            "WORLD-CHECK: мир как у хоста; земля: отличаются 0 из 441 точек (биом 0); построек 7, у хоста 7"]
    lines = life + ["LIVETEST: world role=guest — started (life 1)"] + life + list(second_life) \
        + ["LIVETEST: world role=guest — started (life 2)"]
    failures = []
    verdict.judge_world_cycles("guest", lines, [{"kind": "to_menu", "role": "guest", "life": 1}], "coop",
                               lambda text: None, failures.append)
    return failures


def host_switch_failures(second_file="mp_bbbbbbbb.sav", company=True):
    """Хост: партия A -> сейв без данных мода B; second_file — куда записался B."""
    sys.path.insert(0, HERE)
    import verdict
    lines = ["ModEntry initialized: local:multiplayer_poc", "EXT read: schema=6 world=aaaaaaaa checkpoint=1",
             "COMPANY registry loaded: 1 company(ies), 1 binding(s)", "LIVETEST: world role=host — started (life 1)",
             "HostSave: world saved on client request: a.sav", "ModEntry initialized: local:multiplayer_poc",
             "EXT apply: no extension data (legacy world) — fresh WorldId kept: bbbbbbbb"] \
        + (["COMPANY main registered: id=1 'B' 11111111"] if company else []) \
        + ["LIVETEST: world role=host — started (life 2)", "HostSave: world saved on client request: " + second_file]
    failures = []
    verdict.judge_world_cycles("host", lines, [{"kind": "to_menu", "role": "host", "life": 1}], "hostonly",
                               lambda text: None, failures.append)
    return failures


def backup_failures(after=558, restored=True):
    """Хост: копия, фабрика после неё, возврат к копии; after — построек в мире после возврата."""
    sys.path.insert(0, HERE)
    import verdict
    lines = ["PARTY-BACKUP: a.sav -> 20260101-120000.sav",
             "LIVETEST-ACTION t=16 id=2 kind=build_factory role=host target=building:1@1,1,1 ok=1 reason=ok",
             "LIVETEST-STATE t=20 trigger=beat trackedBuildings=559"] \
        + (["PARTY-BACKUP: restored a.sav of 2026-01-01 12:00:00Z as a_back20260101-120000.sav"] if restored else []) \
        + ["LIVETEST-STATE t=10 trigger=beat trackedBuildings={}".format(after)]
    failures = []
    verdict.judge_backup_restore(lines, lambda text: None, failures.append)
    return failures


def orphan_cycle_failures(auto=False, missed=False, double=False, revived=True):
    """Хост: A -> сирота -> B (-> C). auto — вариант Б с автозагрузкой C; double — лишний
    ModEntry initialized в C; missed — проверка сироты не прошла."""
    sys.path.insert(0, HERE)
    import verdict
    common = ["ModEntry initialized: local:multiplayer_poc",
              "COMPANY registry loaded: 2 company(ies), 1 binding(s)"]
    mark = lambda life: "LIVETEST: world role=host — started (life {})".format(life)
    if auto:
        steps = [{"kind": "orphan_manager", "role": "host", "life": 1, "auto": "fixture-livetest.sav"},
                 {"kind": "load_save", "role": "host", "life": 1}]
    else:
        steps = [{"kind": "orphan_manager", "role": "host", "life": 1},
                 {"kind": "load_save", "role": "host", "life": 1},
                 {"kind": "load_save", "role": "host", "life": 2}]
    life1 = common + ["ORPHAN-ARMED auto=fixture-livetest.sav" if auto else "ORPHAN-ARMED"] + [mark(1)]
    life2 = (["ORPHAN-MISSED"] if missed else ["ORPHAN-ACTIVE"]) + common \
        + (["MODMANAGER: менеджер модов оживлён"] if revived and not auto else []) + [mark(2)]
    life3 = common + (["ModEntry initialized: extra"] if double else []) + [mark(3)]
    if auto and not missed:
        life3 = ["MODMANAGER: убран экземпляр мода из прошлого мира (1)"] + life3
    failures = []
    verdict.judge_world_cycles("host", life1 + life2 + life3, steps, "hostonly",
                               lambda text: None, failures.append)
    return failures


def main():
    root = tempfile.mkdtemp(prefix="oracle-selftest-")
    cases = []

    base = os.path.join(root, "baseline")
    build_run(base, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    cases.append(("базовая пара (всё честно)", base, (), 0, "ИТОГ: ПРОЙДЕН"))

    # (а) доставка: у гостя пропало состояние с триггером действия 2
    case = clone(base, os.path.join(root, "a-missing-trigger"))
    guest = [row for row in copy_of(GUEST_STATE) if row[1] != "2"]
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] +
          [state_line(*row) for row in guest])
    cases.append(("(а) у гостя нет состояния с триггером действия 2", case, (), 1, "ПРОВАЛ (а)"))
    for label, kwargs, code, needle in (
            ("гость поставил, хост применил", {}, 0, "ok id=5 build_signal"),
            ("гость снёс, хост применил", {"kind": "remove_signal", "last_found": 0}, 0, "ok id=5 remove_signal"),
            ("хост поставил, у гостя есть", {"role": "host"}, 0, "ok id=5 build_signal"),
            ("команда гостя не закрылась эхом", {"stuck": True}, 1, "не закрылась эхом"),
            ("гость поставил, хост не применил", {"applied": False}, 1, "не записал OP"),
            ("гость поставил, сигнал не вернулся", {"last_found": 0}, 1, "found=0, ожидалось 1"),
            ("гость снёс, сигнал остался", {"kind": "remove_signal", "last_found": 1}, 1, "found=1, ожидалось 0"),
            ("хост поставил, у гостя нет", {"role": "host", "last_found": 0}, 1, "ПРОВАЛ (а)"),
            ("хост поставил, пробы у гостя нет", {"role": "host", "with_probe": False}, 1, "с пробой значения")):
        case = signal_case(root, "a-signal-{}".format(len(cases)), **kwargs)
        cases.append(("(а) сигнал: " + label, case, (), code, needle))
    for kind, command, want in (("mine_off", "MineEnabledIntent", 0), ("device_on", "DeviceEnabledIntent", 1),
                                ("recipe_set", "DeviceRecipeIntent", 1),
                                ("research_set", "LabResearchIntent", 1),
                                ("warehouse_item", "StorageItemIntent", 1), ("contract_sign", "ContractIntent", 1),
                                ("contract_end", "ContractIntent", 0), ("region_license", "RegionUnlockIntent", 1),
                                ("own_route", "RouteEditIntent", 1)):
        for label, found, code, needle in (("значение дошло", want, 0, "ok id=5 " + kind),
                                           ("значение не дошло", 1 - want, 1, "ожидалось {}".format(want))):
            case = signal_case(root, "a-state-{}".format(len(cases)), kind=kind, last_found=found)
            replace_in(os.path.join(case, "host", "mp-20261201-010000-1.log"), "SignalSyncMsg", command)
            replace_in(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
                       "found={}\n15:01:38".format(0), "found={}\n15:01:38".format(want))
            cases.append(("(а) {}: {}".format(kind, label), case, (), code, needle))
    for kind, command, closes, code, needle in (
            ("region_license", "RegionUnlockIntent", True, 0, "через 25 с"),
            ("region_license", "RegionUnlockIntent", False, 1, "не закрылась эхом"),
            ("own_route", "RouteEditIntent", True, 1, "не закрылась эхом")):
        case = signal_case(root, "a-slow-{}".format(len(cases)), kind=kind, last_found=1, stuck=True)
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(os.path.join(case, "host", "mp-20261201-010000-1.log"), "SignalSyncMsg", command)
        replace_in(guest_log, "SignalSyncMsg", command)
        if closes:
            append_to(guest_log, ["15:01:55.000 PENDING seq=17 ({}) -> Applied".format(command)])
        cases.append(("(а) {}: поздний ответ {}".format(kind, "пришёл" if closes else "не пришёл"), case, (), code, needle))
    for kind, denied, kept in (("foreign_demolish", "REMOVAL-DENIED: foreign_building", 1),
                               ("foreign_research", "OWNERSHIP-DENIED lab research: 'A' lab, actor 'B'", 0),
                               ("contract_lapsed", "CONTRACT 2 ended (unsatisfied): penalty 500000 a -> b", 0),
                               ("contract_banned", "OPSTREAM op seq=9 (ContractIntent) REJECTED by handler: contract_banned", 0)):
        for label, line, found, code, needle in (
                ("хост отказал", denied, kept, 0, "ok id=5 " + kind),
                ("отказа нет", "OP op=17 SomeIntent APPLIED", kept, 1, "не записал отказа"),
                ("отказ есть, а чужое изменилось", denied, 1 - kept, 1, "чужое изменилось")):
            case = signal_case(root, "a-foreign-{}".format(len(cases)), kind=kind, last_found=found)
            replace_in(os.path.join(case, "host", "mp-20261201-010000-1.log"), "OP op=17 SignalSyncMsg APPLIED", line)
            cases.append(("(а) {}: {}".format(kind, label), case, (), code, needle))

    cases.append(("(а) пауза хоста дошла до гостя",
                  host_local_case(root, "a-host-local"), (), 0, "гость встал на паузу через 0.1 с"))
    for label, heard in (("не дошла", None), ("опоздала", (9, 0)), ("дошла снятой", (0.1, 8))):
        cases.append(("(а) пауза хоста {}".format(label), host_local_case(root, "a-host-pause-%d" % len(cases), heard=heard),
                      (), 1, "гость не встал на паузу"))
    cases.append(("(а) пауза хоста не сработала",
                  host_local_case(root, "a-host-local-fail", done=False), (), 1, "хост дал ok=0"))
    for label, kwargs, code, needle in (
            ("хост изменил содержимое, гость читает то же", {}, 0, "ok id=5 storage_set"),
            ("у гостя другое количество", {"found": 0, "last_found": 0, "guest_count": 5}, 1,
             "содержимое склада не совпало"),
            ("значение не удержалось: последний снимок иной — ◐ (не провал)", {"found": 1, "last_found": 0}, 0,
             "доставка доказана дельтой"),
            ("пробы у гостя нет", {"with_probe": False}, 1, "с пробой значения"),
            ("хост сам не видит своего значения", {"host_probe": (9, 3)}, 1, "его собственная проба"),
            ("проба без токенов item/count", {"with_tokens": False}, 1, "содержимое склада не совпало"),
            ("у гостя другой отрицательный предмет", {"found": 0, "last_found": 0, "guest_item": -111}, 1,
             "содержимое склада не совпало")):
        case = storage_case(root, "a-storage-{}".format(len(cases)), **kwargs)
        cases.append(("(а) склад: " + label, case, (), code, needle))

    # (а) склад: точного снимка с целевым count нет, но траектория гостя растёт
    # от цели (установка применилась, ноль пропущен каденицей) — ◐ проходит
    case = storage_case(root, "a-storage-extrapolated", found=0, last_found=0, guest_count=4)
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"), [
        "15:01:33.100 " + state_line(118, "5", GUEST_STATE[-1][2])
        + " probe=storage:31@40,9,55/-211991194/3 found=0 item=-211991194 count=5",
        "15:01:35.100 " + state_line(120, "5", GUEST_STATE[-1][2])
        + " probe=storage:31@40,9,55/-211991194/3 found=0 item=-211991194 count=6"])
    cases.append(("(а) склад: экстраполяция к цели без точного снимка — ◐ (не провал)", case, (), 0,
                  "доставка доказана дельтой"))

    # (а) склад: цель 0, но нулевой count пролетел между снимками (2,4,4,19 в прогоне
    # storage1 20261215). Первая пара точек ещё сходится к нулю — доставка доказана ◐;
    # ровный count без роста по-прежнему не считается доставкой.
    case = storage_case(root, "a-storage-trajectory", found=0, last_found=0, guest_count=2,
                        want_count=0)
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"), [
        "15:01:33.100 " + state_line(118, "5", GUEST_STATE[-1][2])
        + " probe=storage:31@40,9,55/-211991194/0 found=0 item=-211991194 count=4",
        "15:01:35.100 " + state_line(120, "5", GUEST_STATE[-1][2])
        + " probe=storage:31@40,9,55/-211991194/0 found=0 item=-211991194 count=4",
        "15:01:36.100 " + state_line(121, "5", GUEST_STATE[-1][2])
        + " probe=storage:31@40,9,55/-211991194/0 found=0 item=-211991194 count=19"])
    cases.append(("(а) склад: нулевая цель пропущена каденицей, траектория растёт — ◐ (не провал)",
                  case, (), 0, "доставка доказана дельтой"))
    case = storage_case(root, "a-storage-flat", found=0, last_found=0, guest_count=5,
                        want_count=0)
    cases.append(("(а) склад: count не растёт от цели — не доставка", case, (), 1,
                  "содержимое склада не совпало"))

    # (а) дельта счётчика не та: машина у гостя не появилась
    case = clone(base, os.path.join(root, "a-wrong-delta"))
    rows = copy_of(GUEST_STATE)
    for row in rows:
        if row[1] == "2":
            row[2]["vehicles"] = 16
        elif row[1] == "beat" and row[0] > 55:
            row[2]["vehicles"] = 16
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] + [state_line(*row) for row in rows])
    cases.append(("(а) машины с хоста у гостя не появились", case, (), 1, "ПРОВАЛ (а)"))

    # (а) хост сам отказал в действии
    case = clone(base, os.path.join(root, "a-host-refused"))
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE), host_ok=False)
    cases.append(("(а) хост дал ok=0", case, (), 1, "хост дал ok=0"))

    # (б) расхождение сторон сверх допуска: здания разное
    case = clone(base, os.path.join(root, "b-buildings"))
    rows = copy_of(GUEST_STATE)
    rows[-1][2]["buildings"] = 20
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] + [state_line(*row) for row in rows])
    cases.append(("(б) счётчик зданий у сторон разный", case, (), 1, "ПРОВАЛ (б)"))

    # (б) trackedBuildings: строго судится трекаемое множество; расхождение
    # только тотала (город/природа) — ЗАМЕТКА, как деньги (прогон hostkill
    # 20261211: тотал +8 у гостя при сошедшихся зонах)
    def with_tracked(rows, last_buildings_delta=0, last_tracked_delta=0):
        out = copy_of(rows)
        for row in out:
            row[2]["trackedBuildings"] = 18
        out[-1][2]["buildings"] += last_buildings_delta
        out[-1][2]["trackedBuildings"] += last_tracked_delta
        return out

    case = os.path.join(root, "b-tracked-total-only")
    build_run(case, with_tracked(HOST_STATE), with_tracked(GUEST_STATE, last_buildings_delta=8))
    cases.append(("(б) тотал зданий разошёлся, trackedBuildings сошлись — ЗАМЕТКА (не ПРОВАЛ)", case, (), 0,
                  "нетрекаемой части"))

    case = os.path.join(root, "b-tracked-diverged")
    build_run(case, with_tracked(HOST_STATE), with_tracked(GUEST_STATE, last_tracked_delta=3))
    cases.append(("(б) trackedBuildings разошлись — ПРОВАЛ (б)", case, (), 1, "ПРОВАЛ (б)"))

    # (д2) waiting-for-route: гонка полос taskstate/маршрут разрешилась приходом
    # RouteSync после ожидания — не провал; без маршрута — провал расписания
    case = clone(base, os.path.join(root, "schedule-wait-resolved"))
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"), [
        "15:02:00.000  VERBOSE TaskStateSync.ApplyOne: vehicle 34 task index 0 outside local schedule (0 tasks), waiting for route sync",
        "15:02:01.000  RX RouteSync id=0 tasks=4 vehicles=[34] (client)"])
    cases.append(("(д2) waiting разрешился маршрутом — не провал", case, (), 0, "ИТОГ: ПРОЙДЕН"))

    case = clone(base, os.path.join(root, "schedule-wait-unresolved"))
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"), [
        "15:02:00.000  VERBOSE TaskStateSync.ApplyOne: vehicle 34 task index 0 outside local schedule (0 tasks), waiting for route sync"])
    cases.append(("(д2) waiting без маршрута — провал расписания", case, (), 1, "пустым расписанием"))

    # (г) пустой сценарий с директивой actions=none: отсутствие LIVETEST-ACTION
    # намеренно (транспортное наблюдение), не молчание; без директивы — провал (г);
    # директива в сценарии С действиями от доставки (а) не освобождает
    def strip_host_actions(case_dir):
        p = os.path.join(case_dir, "host", "mp-20261201-010000-1.log")
        kept = [l for l in open(p, encoding="utf-8").read().splitlines() if "LIVETEST-ACTION" not in l]
        write(p, kept)
        replace_in(p, "actions=4 role=host", "actions=0 role=host")
        replace_in(os.path.join(case_dir, "guest", "mp-20261201-010000-2.log"),
                   "actions=4 role=guest", "actions=0 role=guest")

    case = clone(base, os.path.join(root, "g-no-actions-directive"))
    strip_host_actions(case)
    write(os.path.join(case, "scenario.txt"), ["# livetest: actions=none — наблюдение без действий"])
    cases.append(("(г) actions=none с директивой и пустым сценарием — не молчание", case, (), 0, "ИТОГ: ПРОЙДЕН"))

    case = clone(base, os.path.join(root, "g-no-actions-plain"))
    strip_host_actions(case)
    write(os.path.join(case, "scenario.txt"), ["# пустой сценарий без директивы"])
    cases.append(("(г) пустой сценарий без директивы — молчание", case, (), 1, "нет ни одной LIVETEST-ACTION"))

    case = clone(base, os.path.join(root, "g-directive-with-steps"))
    strip_host_actions(case)
    sc = open(os.path.join(case, "scenario.txt"), encoding="utf-8").read().splitlines()
    write(os.path.join(case, "scenario.txt"), sc + ["# livetest: actions=none"])
    cases.append(("(а) директива при непустом сценарии не освобождает от доставки", case, (), 1, "ПРОВАЛ (а)"))

    # (б) деньги разошлись больше допуска: по семантике NOTE_FIELDS это ЗАМЕТКА, не ПРОВАЛ —
    # каждая половина считает свою экономику; строгость полю возвращает подмена --expect
    case = clone(base, os.path.join(root, "b-money"))
    rows = copy_of(GUEST_STATE)
    rows[-1][2]["moneyTotal"] = 99999.0
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] + [state_line(*row) for row in rows])
    cases.append(("(б) деньги разошлись сверх допуска — ЗАМЕТКА (не ПРОВАЛ)", case, (), 0, "ЗАМЕТКА (б)"))
    cases.append(("--expect moneyTotal=0 на разошедшихся деньгах — строгое ПРОВАЛ", case,
                  ("--expect", "moneyTotal=0"), 1, "ПРОВАЛ (б)"))

    # (б) деньги: бесконечный баланс с обеих сторон — сверка по совпадению, но с явной пометкой
    case = os.path.join(root, "b-money-inf")
    inf_host = copy_of(HOST_STATE)
    inf_guest = copy_of(GUEST_STATE)
    for row in inf_host + inf_guest:
        row[2]["moneyTotal"] = float("inf")
    build_run(case, inf_host, inf_guest)
    cases.append(("(б) INF у обеих сторон: проход, но списание объявлено непроверенным", case, (), 0,
                  "бесконечный баланс компании"))

    # (б) INF у хоста против числа у гостя — это расхождение
    case = os.path.join(root, "b-money-inf-vs-number")
    inf_host = copy_of(HOST_STATE)
    for row in inf_host:
        row[2]["moneyTotal"] = float("inf")
    build_run(case, inf_host, copy_of(GUEST_STATE))
    cases.append(("(б) INF у хоста против числа у гостя", case, (), 1, "ПРОВАЛ (б)"))

    # (в) исключение Unity в Player.log гостя
    case = os.path.join(root, "c-crash")
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE), guest_crash=True)
    cases.append(("(в) Unity-исключение в Player.log гостя", case, (), 1, "ПРОВАЛ (в)"))

    # (в) у гостя нет Player.log
    case = os.path.join(root, "c-no-player-log")
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE), guest_player_log=False)
    cases.append(("(в) Player.log гостя отсутствует", case, (), 1, "Player.log отсутствует"))

    # (в) дамп чужого процесса в общей папке CrashDumps не наш краш (GTA/RAGE MP
    # рядом с прогоном); дамп VoxelTycoon — краш и ПРОВАЛ
    case = os.path.join(root, "c-foreign-dump")
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    os.makedirs(os.path.join(case, "dumps"), exist_ok=True)
    write(os.path.join(case, "dumps", "ragemp_v.exe.23080.dmp"), ["x"])
    cases.append(("(в) чужой .dmp не считается крашем", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = os.path.join(root, "c-voxel-dump")
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE))
    os.makedirs(os.path.join(case, "dumps"), exist_ok=True)
    write(os.path.join(case, "dumps", "VoxelTycoon.exe.1234.dmp"), ["x"])
    cases.append(("(в) .dmp VoxelTycoon — краш", case, (), 1, "ПРОВАЛ (в)"))

    # (г) тишина: нет строки LIVETEST-SCRIPT
    case = os.path.join(root, "d-no-script")
    build_run(case, copy_of(HOST_STATE), copy_of(GUEST_STATE), script=False)
    cases.append(("(г) нет строки LIVETEST-SCRIPT", case, (), 1, "ПРОВАЛ (г)"))

    # (г) тишина: гость не пишет периодические состояния
    case = clone(base, os.path.join(root, "d-no-beats"))
    rows = [row for row in copy_of(GUEST_STATE) if row[1] != "beat"]
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] + [state_line(*row) for row in rows])
    cases.append(("(г) у гостя нет heartbeat-состояний", case, (), 1, "ПРОВАЛ (г)"))

    # (а) расписание поезда: add_train_stops судится ТОЛЬКО длиной расписания цели (tasks=),
    # открытый баг «расписание поезда на госте заканчивается пустым» обязан быть виден числом
    case = stop_case(root, "a-stop-match", 7)
    cases.append(("(а) add_train_stops: расписание гостя совпало с хостовым", case, (), 0, "расписание совпало"))
    case = stop_case(root, "a-stop-empty", 0)
    cases.append(("(а) add_train_stops: расписание гостя пустое (задачи не применились)", case, (), 1, "ПРОВАЛ (а)"))
    case = stop_case(root, "a-stop-partial", 5)
    cases.append(("(а) add_train_stops: расписание гостя короче хостового", case, (), 1, "ПРОВАЛ (а)"))
    case = stop_case(root, "a-stop-noprope", None)
    cases.append(("(а) add_train_stops: гость не пишет пробу расписания", case, (), 1, "нет пробы расписания"))

    # (а) покупка поезда: вид buy_train судится как покупка машины (vehicles+1, проба found=1),
    # и вид из файла сценария обязан сверяться с тем, что записал хост
    case = train_case(root, "a-buy-train")
    cases.append(("(а) buy_train: купленный поезд доставлен гостю", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = train_case(root, "a-buy-train-missing", guest_delta=False)
    cases.append(("(а) buy_train: поезда с хоста у гостя нет", case, (), 1, "ПРОВАЛ (а)"))
    case = train_case(root, "a-kind-mismatch", host_kind="buy_vehicle")
    cases.append(("(а) сценарий ждёт buy_train, хост записал buy_vehicle", case, (), 1, "ждёт buy_train"))

    # (а) переименование гостем: полный оборот «намерение → хост применил → подтверждение»
    # судится единственным свидетелем — именем, вернувшимся хостом в пробе цели у гостя
    case = rename_case(root, "a-rename-stuck", stuck=True)
    cases.append(("(а) переименование: команда гостя не закрылась эхом", case, (), 1, "не закрылась эхом"))
    case = rename_case(root, "a-rename-roundtrip")
    cases.append(("(а) rename: гость переименовал постройку через хоста, имя вернулось", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = rename_case(root, "a-rename-not-applied", delivered_name="OldName")
    cases.append(("(а) rename: хост не применил намерение (имя не изменилось)", case, (), 1, "не вернулось"))
    case = rename_case(root, "a-rename-guest-refused", guest_ok=False)
    cases.append(("(а) rename: гость не отправил намерение (ok=0)", case, (), 1, "гость не дал ok=1"))
    case = rename_case(root, "a-rename-noprope", with_probe=False)
    cases.append(("(а) rename: гость не пишет пробу цели — судить возврат имени нечем", case, (), 1, "нет снимков доставки"))
    case = rename_case(root, "a-rename-scenario-name-missing", scenario_name=None)
    cases.append(("(а) rename: в сценарии нет name= — ожидание для суждения не задано", case, (), 1, "нет name="))

    # (а) постройка гостем: гость подаёт призрак в настоящий BuilderTool.BuildGhost; судят
    # применение у хоста (OP op=N BuildIntent APPLIED после действия гостя) и последний
    # снимок доставки гостя с целью
    case = guest_build_case(root, "a-guestbuild-roundtrip")
    cases.append(("(а) build: гость построил через хоста, хост применил, цель у гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = guest_build_case(root, "a-guestbuild-not-applied", applied=None)
    cases.append(("(а) build: хост не записал применение намерения гостя", case, (), 1, "хост не записал применение"))
    case = guest_build_case(root, "a-guestbuild-applied-before", applied="before")
    cases.append(("(а) build: строка применения у хоста раньше действия гостя — чужая не считается",
                  case, (), 1, "хост не записал применение"))
    case = guest_build_case(root, "a-guestbuild-vanished", last_found=0)
    cases.append(("(а) build: цель была в раннем снимке и пропала — последний снимок её не подтверждает",
                  case, (), 1, "в последнем снимке доставки цели нет"))
    case = guest_build_case(root, "a-guestbuild-refused", guest_ok=False)
    cases.append(("(а) build: гость не отправил намерение (ok=0)", case, (), 1, "гость не дал ok=1"))
    case = guest_build_case(root, "a-guestbuild-noprobe", with_probe=False)
    cases.append(("(а) build: у гостя нет снимков доставки с пробой цели", case, (), 1, "нет снимков доставки"))

    # (а) снос гостем: гость вызывает Building.Remove, в coop мод сносит оптимистично и шлёт
    # хосту DemolishConfirmed; судят применение у хоста после действия гостя и ПОСЛЕДНИЙ снимок
    # доставки гостя без цели
    case = guest_demolish_case(root, "a-guestdemolish-roundtrip")
    cases.append(("(а) demolish: гость снёс, хост применил, у гостя цели нет", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = guest_demolish_case(root, "a-guestdemolish-not-applied", applied=None)
    cases.append(("(а) demolish: хост не записал применение сноса гостя", case, (), 1, "хост не записал применение сноса"))
    case = guest_demolish_case(root, "a-guestdemolish-applied-before", applied="before")
    cases.append(("(а) demolish: строка применения у хоста раньше действия гостя — чужая не считается",
                  case, (), 1, "хост не записал применение сноса"))
    case = guest_demolish_case(root, "a-guestdemolish-still-there", last_found=1)
    cases.append(("(а) demolish: в последнем снимке цель всё ещё у гостя", case, (), 1, "в последнем снимке доставки цель всё ещё у гостя"))
    case = guest_demolish_case(root, "a-guestdemolish-denied", last_found=1, denied=True)
    cases.append(("(а) demolish: хост отказал, здание вернулось к гостю", case, (), 1, "хост отказал снос"))
    case = guest_demolish_case(root, "a-guestdemolish-refused", guest_ok=False)
    cases.append(("(а) demolish: гость не подал запрос на снос (ok=0)", case, (), 1, "гость не дал ok=1"))
    case = guest_demolish_case(root, "a-guestdemolish-host-own", host_own=True)
    cases.append(("(а) demolish: цель снёс сам хост — снос гостя не доказан", case, (), 1, "снёс сам хост"))
    case = guest_demolish_case(root, "a-guestdemolish-noprobe", with_probe=False)
    cases.append(("(а) demolish: у гостя нет снимков доставки с пробой цели", case, (), 1, "нет снимков доставки"))

    # (а) линия, построенная гостем: хост применяет TrackBuildConfirmed, у гостя в последнем
    # снимке все три куска
    case = guest_line_case(root, "a-guestline-road-roundtrip")
    cases.append(("(а) build_road (гостем): линия доставлена, три куска у гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = guest_line_case(root, "a-guestline-rail-roundtrip", kind="build_rail")
    cases.append(("(а) build_rail (гостем): линия доставлена, три куска у гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = guest_line_case(root, "a-guestline-road-tail-missing", tails=(1, 0))
    cases.append(("(а) build_road (гостем): третий кусок в последнем снимке не найден", case, (), 1, "линия у гостя не целиком"))
    case = guest_line_case(root, "a-guestline-road-not-applied", applied=None)
    cases.append(("(а) build_road (гостем): хост не записал применение", case, (), 1, "хост не записал применение намерения"))
    case = guest_line_case(root, "a-guestline-road-wrong-type", applied_as="BuildIntent")
    cases.append(("(а) build_road (гостем): строка применения другого типа не считается", case, (), 1, "хост не записал применение намерения"))

    case = loan_case(root, "a-loan-host-roundtrip", role="host", kind="loan")
    cases.append(("(а) loan: хост занял кнопкой бюджета, MoneySync вернул loans гостю", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = loan_case(root, "a-loan-guest-roundtrip", role="guest", kind="loan")
    cases.append(("(а) loan: гость занял через хоста, loans сдвинулись в его снимках доставки", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = loan_case(root, "a-repay-guest-roundtrip", role="guest", kind="repay")
    cases.append(("(а) repay: гость погасил через хоста, loans уменьшились", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = loan_case(root, "a-loan-guest-not-applied", role="guest", kind="loan", delivered=False)
    cases.append(("(а) loan: хост не применил намерение (loans у гостя не сдвинулись)", case, (), 1, "заём не доставлен"))
    case = loan_case(root, "a-loan-guest-refused", role="guest", kind="loan", guest_ok=False)
    cases.append(("(а) loan: гость не подтвердил нажатие (ok=0)", case, (), 1, "гость не дал ok=1"))
    case = loan_case(root, "a-loan-nosnapshot", role="guest", kind="loan", with_trigger_state=False)
    cases.append(("(а) loan: нет снимка доставки — сдвиг loans сверить нечем", case, (), 1, "нет LIVETEST-STATE"))
    case = loan_case(root, "a-loan-host-mirror-missing", role="host", kind="loan", delivered=False)
    cases.append(("(а) loan: хост занял, но гостю loans не вернулись", case, (), 1, "ПРОВАЛ (а)"))

    # (а) постройка пути: цель — первый кусок линии; первичный суд — проба куска,
    # и она обязана остаться первичной даже при совпавших счётчиках
    case = road_case(root, "a-road-delivered")
    cases.append(("(а) build_road: линия из трёх кусков доставлена гостю", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = road_case(root, "a-rail-delivered", host_kind="build_rail")
    cases.append(("(а) build_rail: рельсовая линия доставлена (тот же суд, дельта +3)", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = road_case(root, "a-road-found0-counters-match", guest="found0")
    cases.append(("(а) build_road: счётчики гостя совпали (+3), но проба found=0 — суд по пробе", case, (), 1, "ПРОВАЛ (а)"))
    case = road_case(root, "a-road-silent", guest="silent")
    case = road_case(root, "a-road-all-pieces", tails=(1, 1))
    cases.append(("(а) build_road: все три куска линии найдены у гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = road_case(root, "a-road-tail-missing", tails=(1, 0))
    cases.append(("(а) build_road: первый кусок найден, третий нет — батч дошёл не целиком", case, (), 1, "ПРОВАЛ (а)"))
    cases.append(("(а) build_road: ни пробы, ни сдвига счётчиков — запасный суд падает на дельте", case, (), 1, "ПРОВАЛ (а)"))

    # (а) продажа машины: доставка — исчезновение цели у гостя (found=0, vehicles -1);
    # продажа гостем судится как проверка запрета: отказ blocked_host_only + живая цель
    case = sell_case(root, "a-sell-host-delivered")
    cases.append(("(а) sell_vehicle: хост продал машину путём депо, она исчезла у гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = sell_case(root, "a-sell-host-not-delivered", guest="alive")
    cases.append(("(а) sell_vehicle: хост продал, но машина у гостя жива (не доставлено)", case, (), 1, "ПРОВАЛ (а)"))
    case = sell_case(root, "a-sell-guest-refused", role="guest")
    cases.append(("(а) sell_vehicle: гость попытался продать, игра заблокировала путь (машина цела)", case, (), 0, "запрет работает"))
    case = sell_case(root, "a-sell-guest-sold", role="guest", guest="sold")
    cases.append(("(а) sell_vehicle: гость продал локально — клиентский запрет сломан", case, (), 1, "продал машину локально"))
    case = sell_case(root, "a-sell-guest-wrong-reason", role="guest", guest="wrong_reason")
    cases.append(("(а) sell_vehicle: отказ с другой причиной — миры не совпадают", case, (), 1, "отказа blocked_host_only нет"))
    case = sell_case(root, "a-sell-guest-gone", role="guest", guest="gone")
    cases.append(("(а) sell_vehicle: отказ объявлен, но машина у гостя исчезла", case, (), 1, "исчезла"))

    # (б) слепое окно пары снимков: города растут только на хосте, гость получает их
    # постройки с доставкой. Настенные метки часов (как в живых журналах) позволяют
    # оракулу судить эту половину вердикта на реальной паре: допуск = максимум
    # соседних сдвигов buildings ХОСТА в окне перед парой; шаги гостя — та же стройка,
    # пришедшая пачкой, — в допуск не входят; vehicles остаются строгими
    def stamp_states_with_wall(path, extra_states):
        with open(path, encoding="utf-8") as handle:
            lines = handle.read().splitlines()
        lines += [state_line(t, "beat", counters) for t, counters in extra_states]
        out = []
        for line in lines:
            mark = re.match(r"LIVETEST-STATE t=(\d+)", line)
            if mark:
                t = int(mark.group(1))
                out.append("10:{:02d}:{:02d}.000  ".format(t // 60, t % 60) + line)
            else:
                out.append(line)
        write(path, out)

    def noise_case(name, host_tail, guest_tail):
        case = clone(base, os.path.join(root, name))
        def tail_states(base_states, values):
            rows = []
            for t, overrides in values:
                counters = dict(base_states[-1][2])
                counters.update(overrides)
                rows.append((t, counters))
            return rows
        stamp_states_with_wall(os.path.join(case, "host", "mp-20261201-010000-1.log"),
                               tail_states(HOST_STATE, host_tail))
        stamp_states_with_wall(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
                               tail_states(GUEST_STATE, guest_tail))
        return case

    case = noise_case("b-city-noise", [(120, {"buildings": 29}), (130, {"buildings": 28})],
                      [(122, {"buildings": 27}), (132, {"buildings": 24})])
    cases.append(("(б) хост строит в слепом окне пары снимков — допуск (шаг хоста 5), не ПРОВАЛ",
                  case, (), 0, "допуск = шаг застройки хоста 5"))
    # хост ушёл вперёд: его снимок через 9 с после гостя уже другой, а за 3 с до гостя мир был тот же
    case = noise_case("b-nearest-moment", [(119, {"buildings": 28}), (129, {"buildings": 28}), (141, {"buildings": 17})],
                      [(132, {"buildings": 27})])
    cases.append(("(б) гость сверяется с ближайшим по времени снимком хоста, а не с более поздним", case, (), 0, "Δ3 с"))
    # на соседнем снимке построек поровну, но машины у гостя так и нет: расхождение обязано остаться видимым
    case = noise_case("b-neighbour-hides-vehicle",
                      [(124, {"trackedBuildings": 11, "vehicles": 17, "vehiclesWithRoute": 16}),
                       (133, {"trackedBuildings": 12, "vehicles": 18, "vehiclesWithRoute": 17})],
                      [(132, {"trackedBuildings": 11, "vehicles": 17, "vehiclesWithRoute": 16})])
    cases.append(("(б) соседний снимок хоста не прячет машину, которой нет у гостя",
                  case, (), 1, "vehicles: хост 18 против гостя 17"))
    case = noise_case("b-built-between-snapshots", [(124, {"trackedBuildings": 11}), (133, {"trackedBuildings": 12})],
                      [(132, {"trackedBuildings": 11})])
    cases.append(("(б) хост построил между своими снимками, гость ещё не увидел — допуск в один шаг", case, (), 0, "допуск = шаг застройки хоста 1"))
    case = noise_case("b-noise-desync", [(120, {"buildings": 29}), (130, {"buildings": 28})],
                      [(122, {"buildings": 22}), (132, {"buildings": 20})])
    cases.append(("(б) расхождение зданий больше шага застройки хоста — ПРОВАЛ",
                  case, (), 1, "расхождение 8 при допуске 5"))

    # шаг гостя не раздувает допуск: у гостя рывок +3 и затем −5, у хоста шаг 5,
    # расхождение 6 — сумма шагов обеих сторон (10) пропустила бы его
    case = noise_case("b-guest-step-not-counted", [(120, {"buildings": 29}), (130, {"buildings": 28})],
                      [(122, {"buildings": 27}), (132, {"buildings": 22})])
    cases.append(("(б) шаг гостя не входит в допуск — расхождение 6 при шаге хоста 5, ПРОВАЛ",
                  case, (), 1, "расхождение 6 при допуске 5"))
    case = noise_case("b-noise-vehicles", [(120, {"buildings": 29}), (130, {"buildings": 28})],
                      [(122, {"buildings": 27, "vehicles": 16}), (132, {"buildings": 24, "vehicles": 16})])
    cases.append(("(б) городской допуск не распространяется на машины — vehicles строги",
                  case, (), 1, "vehicles: хост 17 против гостя 16"))

    # (д) мир гостя не сошёлся: строка WORLD-SYNC STUCK в журнале гостя — ПРОВАЛ, каким бы
    # чистым ни был суд доставки (прогоны late13/late14 02.12 держали её в каждом прогоне)
    case = clone(base, os.path.join(root, "d-world-stuck"))
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
              ["15:00:05.000  ERROR WORLD-SYNC STUCK: zones [(96,128)] differ after 3 reconcile rounds (retry every 10s)"])
    cases.append(("(д) мир гостя не сошёлся с хостом (WORLD-SYNC STUCK)", case, (), 1, "ПРОВАЛ (д)"))
    # (д) эхо загрузки: гость при входе шлёт хосту расписания, которых не правил (прогон 20261223-203418)
    for label, at, code, needle in (("сразу после входа", "15:00:06.000", 1, "расписания, которых не правил: 1"),
                                    ("позже, правкой игрока", "15:00:30.000", 0, "ложных правок расписаний при входе гостя нет")):
        case = clone(base, os.path.join(root, "d-join-echo-{}".format(len(cases))))
        append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
                  ["15:00:05.000  LIVETEST: guest ready — the measured part of the run starts",
                   at + "  Route edit: sending schedule snapshot of vehicle 1 (route=1, tasks=2) to host"])
        cases.append(("(д) расписание от гостя " + label, case, (), code, needle))

    # (а) найдено и не удержалось: первый снимок доставки читает found=1, поздние — found=0
    case = road_case(root, "a-road-found-then-gone")
    gone = dict(GUEST_STATE[-1][2])
    gone["buildings"] += 3
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
              [state_line(119, "5", gone) + " probe=building:31@40,9,55 found=0",
               state_line(124, "5", gone) + " probe=building:31@40,9,55 found=0"])
    cases.append(("(а) цель нашлась у гостя, но поздние снимки её опровергают", case, (), 1, "не удержался"))

    # (а) покупка судится пробой, поздняя продажа той же машины читает found=0 в своих снимках —
    # снимки другого действия не опровергают покупку
    case = sell_case(root, "a-same-target-later-step", "host", "delivered")
    guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    replace_in(guest_log, state_line(57, "2", GUEST_STATE[3][2]),
               state_line(57, "2", GUEST_STATE[3][2]) + " probe=vehicle:41 found=1 units=1")
    cases.append(("(а) поздний шаг с той же целью не опровергает ранний (продажа после покупки)",
                  case, (), 0, "ИТОГ: ПРОЙДЕН"))

    # --expect: подмена ожидания обязана дать ПРОВАЛ на честной паре
    cases.append(("--expect 2.vehicles=5 на честной паре", base, ("--expect", "2.vehicles=5"), 1, "ПРОВАЛ (а)"))
    cases.append(("--expect buildings=0 на честной паре", base, ("--expect", "buildings=0"), 1, "ПРОВАЛ"))

    # (е) шаги интерфейса: chat хоста → read_chat гостя; open_window обеих сторон на здании,
    # построенном хостом (from=build_factory, шаг id=1). Суд — показанное на своей стороне:
    # бейдж автора виден и называет строителя, строка чата у читающего та же, что у отправителя
    UI_HOST_LINES = [
        "LIVETEST-ACTION t=170 id=5 kind=chat role=host target=? ok=1 reason=opened",
        "LIVETEST-UI t=172 trigger=5 window=ChatWindow lines=2 chat=sys:LT-Guest_вошёл|LT-Host:hello",
        "LIVETEST-ACTION t=190 id=7 kind=open_window role=host target=building:12@12,8 ok=1 reason=opened",
        "LIVETEST-UI t=191 trigger=7 window=DeviceWindow target=building:12@12,8 "
        "author=ПОСТРОИЛ_LT-HOST authorVisible=1 owner=- ownerVisible=0 title=Лесопилка",
        "LIVETEST-CENSUS: headquarters=1 depots=3 regions=4 regionsUnlocked=2 infiniteMoney=0 cursorNames=1",
        "CURSOR: remote cursor active for 'LT-Guest'",
        "LIVETEST-ACTION t=210 id=9 kind=players_window role=host target=? ok=1 reason=opened",
        "LIVETEST-UI t=211 trigger=9 window=PlayersWindow players=LT-Host|LT-Guest",
    ]
    UI_GUEST_LINES = [
        "LIVETEST-ACTION t=135 id=6 kind=read_chat role=guest target=? ok=1 reason=opened",
        "LIVETEST-UI t=136 trigger=6 window=ChatWindow lines=3 "
        "chat=sys:LT-Guest_вошёл|sys:Хост_в_мире|LT-Host:hello",
        "LIVETEST-ACTION t=165 id=8 kind=open_window role=guest target=building:12@12,8 ok=1 reason=opened",
        "LIVETEST-UI t=166 trigger=8 window=DeviceWindow target=building:12@12,8 "
        "author=ПОСТРОИЛ_LT-HOST authorVisible=1 owner=- ownerVisible=0 title=Лесопилка",
        "LIVETEST-CENSUS: headquarters=1 depots=3 regions=4 regionsUnlocked=2 infiniteMoney=0 cursorNames=1",
        "CURSOR: remote cursor active for 'LT-Host'",
        "LIVETEST-ACTION t=175 id=10 kind=players_window role=guest target=? ok=1 reason=opened",
        "LIVETEST-UI t=176 trigger=10 window=PlayersWindow players=LT-Host|LT-Guest",
    ]

    def ui_case(name, host_lines=None, guest_lines=None):
        """Базовая пара + четыре шага интерфейса (id 5-8). host_lines/guest_lines — чем заменить
        строки соответствующей стороны целиком (None — честные)."""
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=10 role=host name=LT-Host")
        replace_in(guest_log, "actions=4 role=guest", "actions=10 role=guest name=LT-Guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=170 kind=chat role=host name=hello",
               "t=135 kind=read_chat role=guest from=chat",
               "t=190 kind=open_window role=host from=build_factory",
               "t=165 kind=open_window role=guest from=build_factory",
               "t=210 kind=players_window role=host",
               "t=175 kind=players_window role=guest"])
        append_to(host_log, UI_HOST_LINES if host_lines is None else host_lines)
        append_to(guest_log, UI_GUEST_LINES if guest_lines is None else guest_lines)
        return case

    def ui_lines(base_lines, old, new):
        return [line.replace(old, new) if old in line else line for line in base_lines]

    case = ui_case("e-ui-pass")
    cases.append(("(е) чат доставлен, окна обеих сторон несут строителя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = ui_case("e-author-guest-missing",
                   guest_lines=[line for line in UI_GUEST_LINES if "trigger=8" not in line])
    cases.append(("(е) гость открыл окно, но чтения интерфейса не записал", case, (), 1, "LIVETEST-UI с trigger=8 не записал"))
    case = ui_case("e-author-guest-hidden", guest_lines=ui_lines(UI_GUEST_LINES, "authorVisible=1", "authorVisible=0"))
    cases.append(("(е) бейдж автора у гостя скрыт (бейдж есть, имени не видно)", case, (), 1, "но он скрыт"))
    case = ui_case("e-author-guest-unknown",
                   guest_lines=ui_lines(UI_GUEST_LINES, "author=ПОСТРОИЛ_LT-HOST", "author=ПОСТРОИЛ_—_НЕ_ЗАПИСАНО"))
    cases.append(("(е) у гостя в окне «автор не записан» — копия авторства не доставлена", case, (), 1, "а здание построил LT-Host"))
    case = ui_case("e-author-host-unknown",
                   host_lines=ui_lines(UI_HOST_LINES, "author=ПОСТРОИЛ_LT-HOST", "author=—_НЕ_ЗАПИСАНО"))
    cases.append(("(е) у хоста в окне собственного здания автор не записан", case, (), 1, "а здание построил LT-Host"))
    case = ui_case("e-author-badge-none",
                   host_lines=ui_lines(UI_HOST_LINES, "author=ПОСТРОИЛ_LT-HOST authorVisible=1", "author=none authorVisible=0"))
    cases.append(("(е) бейджа в окне нет вовсе (сеть была неактивна при создании окна)", case, (), 1, "но он скрыт"))
    case = ui_case("e-open-guest-failed",
                   guest_lines=ui_lines(UI_GUEST_LINES,
                                        "id=8 kind=open_window role=guest target=building:12@12,8 ok=1 reason=opened",
                                        "id=8 kind=open_window role=guest target=? ok=0 reason=window_target_not_found"))
    cases.append(("(е) гость не открыл окно (цели в его мире нет) — видимый отказ", case, (), 1, "гость не дал ok=1"))
    case = ui_case("e-chat-not-delivered",
                   guest_lines=ui_lines(UI_GUEST_LINES, "|LT-Host:hello", "|sys:что-то_ещё"))
    cases.append(("(е) строка чата хоста до гостя не дошла", case, (), 1, "не видит строку «LT-Host:hello»"))
    case = ui_case("e-chat-wrong-author",
                   guest_lines=ui_lines(UI_GUEST_LINES, "|LT-Host:hello", "|LT-Guest:hello"))
    cases.append(("(е) строка чата у гостя под чужим автором", case, (), 1, "не видит строку «LT-Host:hello»"))
    case = ui_case("e-chat-sender-not-rendered",
                   host_lines=ui_lines(UI_HOST_LINES, "|LT-Host:hello", ""))
    cases.append(("(е) отправитель не видит своей строки (сообщение не принято)", case, (), 1, "в его окне чата строки нет"))
    case = ui_case("e-chat-read-missing",
                   guest_lines=[line for line in UI_GUEST_LINES if "trigger=6" not in line])
    cases.append(("(е) read_chat дал ok=1, но ленту не прочитал", case, (), 1, "LIVETEST-UI с trigger=6 не записал"))
    case = ui_case("e-chat-reader-failed",
                   guest_lines=ui_lines(UI_GUEST_LINES,
                                        "id=6 kind=read_chat role=guest target=? ok=1 reason=opened",
                                        "id=6 kind=read_chat role=guest target=? ok=0 reason=chat_window_missing"))
    cases.append(("(е) окно чата у гостя не открылось", case, (), 1, "гость не дал ok=1"))

    def ui_extra(name, old, new, host_side=True, drop=None):
        """Честная пара UI с заменой old→new в строках одной стороны (или удалением строки drop)."""
        lines = UI_HOST_LINES if host_side else UI_GUEST_LINES
        if drop is not None:
            lines = [line for line in lines if drop not in line]
        else:
            lines = ui_lines(lines, old, new)
        return ui_case(name, host_lines=lines if host_side else None,
                       guest_lines=None if host_side else lines)

    case = ui_extra("e-players-host-missing-guest", "players=LT-Host|LT-Guest", "players=LT-Host")
    cases.append(("(е) хост в окне игроков не видит гостя", case, (), 1, "нет LT-Guest"))
    case = ui_extra("e-players-guest-empty", "players=LT-Host|LT-Guest", "players=-", host_side=False)
    cases.append(("(е) у гостя список участников пуст", case, (), 1, "нет LT-Host, LT-Guest"))
    case = ui_extra("e-players-guest-window-failed",
                    "id=10 kind=players_window role=guest target=? ok=1 reason=opened",
                    "id=10 kind=players_window role=guest target=? ok=0 reason=players_window_missing",
                    host_side=False)
    cases.append(("(е) окно игроков у гостя не открылось", case, (), 1, "гость не дал ok=1"))
    case = ui_extra("e-cursor-host-line-missing", "", "", drop="CURSOR: remote cursor active")
    cases.append(("(е) хост ни разу не получил курсор гостя", case, (), 1, "хост ни разу не получил позицию курсора игрока LT-Guest"))
    case = ui_extra("e-cursor-guest-line-missing", "", "", host_side=False, drop="CURSOR: remote cursor active")
    cases.append(("(е) гость ни разу не получил курсор хоста", case, (), 1, "гость ни разу не получил позицию курсора игрока LT-Host"))
    case = ui_extra("e-cursor-names-off", "cursorNames=1", "cursorNames=0", host_side=False)
    cases.append(("(е) показ имён курсоров у гостя выключен", case, (), 1, "у курсоров выключен на стороне гостя"))
    case = ui_extra("e-cursor-wrong-name", "CURSOR: remote cursor active for 'LT-Guest'",
                    "CURSOR: remote cursor active for 'Somebody'")
    cases.append(("(е) у хоста ожил курсор чужого имени, а не гостя", case, (), 1,
                  "хост ни разу не получил позицию курсора игрока LT-Guest"))

    # open_window с name=: заголовок окна равен имени, данному зданию другим игроком
    def title_case(name, want):
        case = ui_case(name)
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=170 kind=chat role=host name=hello",
               "t=135 kind=read_chat role=guest from=chat",
               "t=190 kind=open_window role=host from=build_factory name=" + want,
               "t=165 kind=open_window role=guest from=build_factory",
               "t=210 kind=players_window role=host",
               "t=175 kind=players_window role=guest"])
        return case

    case = title_case("e-title-ok", "Лесопилка")
    cases.append(("(е) заголовок окна равен ожидаемому имени", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = title_case("e-title-stale", "Depot_G2")
    cases.append(("(е) переименование до окна не дошло: заголовок прежний", case, (), 1, "а ожидался «Depot_G2»"))

    # несколько гостей: шаг role=guest2 судится только по журналу guest2; хостовые шаги — у каждого
    # гостя; гость без папки в прогоне — ПРОВАЛ (иначе шаг такого гостя не судил бы никто)
    def trio_case(name, guest2_drop=None, guest2_extra=(), with_folder=True, scenario_extra=True,
                  steps_extra=(), host_extra=(), guest_extra=(), guest2_own=()):
        """Хост, первый гость и второй (guest2): журнал второго — копия журнала первого без строк
        его собственных шагов (role=guest) плюс свои строки. steps_extra / host_extra / guest_extra /
        guest2_own — добавка сценария и строк сторон."""
        case = ui_case(name)
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        count = 12 + len(steps_extra)
        replace_in(host_log, "actions=10 role=host name=LT-Host", "actions={} role=host name=LT-Host".format(count))
        replace_in(host_log, "players=LT-Host|LT-Guest", "players=LT-Host|LT-Guest|LT-Guest2")
        append_to(host_log, ["CURSOR: remote cursor active for 'LT-Guest2'"] + list(host_extra))
        replace_in(guest_log, "actions=10 role=guest name=LT-Guest", "actions={} role=guest name=LT-Guest".format(count))
        replace_in(guest_log, "players=LT-Host|LT-Guest", "players=LT-Host|LT-Guest|LT-Guest2")
        append_to(guest_log, ["CURSOR: remote cursor active for 'LT-Guest2'"] + list(guest_extra))
        extra_steps = ["t=140 kind=read_chat role=guest2 from=chat",
                       "t=180 kind=players_window role=guest2"] if scenario_extra else []
        scenario = (["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
                    ["t=170 kind=chat role=host name=hello",
                     "t=135 kind=read_chat role=guest from=chat",
                     "t=190 kind=open_window role=host from=build_factory",
                     "t=165 kind=open_window role=guest from=build_factory",
                     "t=210 kind=players_window role=host",
                     "t=175 kind=players_window role=guest"] + extra_steps + list(steps_extra))
        write(os.path.join(case, "scenario.txt"), scenario)
        with open(guest_log, encoding="utf-8") as handle:
            lines = [line.replace("actions={} role=guest name=LT-Guest".format(count),
                                  "actions={} role=guest2 name=LT-Guest2".format(count))
                     .replace("menu role=guest ", "menu role=guest2 ") for line in handle.read().splitlines()]
        own_ids = [str(index) for index, line in enumerate(scenario, start=1) if line.endswith(" role=guest")]
        own = tuple("id={} kind=".format(step_id) for step_id in own_ids) + \
            tuple("trigger={} ".format(step_id) for step_id in own_ids)
        lines = [line for line in lines if not any(mark in line for mark in own)]
        lines = [line for line in lines if guest2_drop is None or guest2_drop not in line]
        lines += [
            "LIVETEST-ACTION t=140 id=11 kind=read_chat role=guest2 target=? ok=1 reason=opened",
            "LIVETEST-UI t=141 trigger=11 window=ChatWindow lines=2 chat=LT-Host:hello|LT-Guest:hello_from_guest",
            "LIVETEST-ACTION t=180 id=12 kind=players_window role=guest2 target=? ok=1 reason=opened",
            "LIVETEST-UI t=181 trigger=12 window=PlayersWindow players=LT-Host|LT-Guest|LT-Guest2",
            "CURSOR: remote cursor active for 'LT-Guest'",
        ] + list(guest2_own) + list(guest2_extra)
        write(os.path.join(case, "mode.txt"), ["party2"])
        if with_folder:
            os.makedirs(os.path.join(case, "guest2"), exist_ok=True)
            write(os.path.join(case, "guest2", "mp-20261201-010000-3.log"), lines)
            write(os.path.join(case, "guest2", "Player.log"), ["15:00:00.000  Initialization complete"])
        return case

    def stamp_late(case):
        """Хост и второй гость — с настенными метками: все строки второго гостя на 9 минут позже
        строк хоста — он вошёл в мир, когда действия хоста были уже сделаны (досылка истории)."""
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest2_log = os.path.join(case, "guest2", "mp-20261201-010000-3.log")
        for path, shift in ((host_log, 0), (guest2_log, 9 * 60)):
            with open(path, encoding="utf-8") as handle:
                lines = handle.read().splitlines()
            write(path, ["{:02d}:{:02d}:{:02d}.000  {}".format(10 + (shift + i) // 3600, (shift + i) // 60 % 60,
                                                               (shift + i) % 60, line) for i, line in enumerate(lines)])

    case = trio_case("e-trio-pass")
    cases.append(("(е) трое: хост и два гостя, шаг guest2 судится по его журналу", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = trio_case("e-guest2-no-probe", guest2_drop="trigger=1 ")
    cases.append(("(е) постройка хоста у второго гостя не подтверждена", case, (), 1, "[guest2] ПРОВАЛ (а)"))
    case = trio_case("e-guest2-stuck", guest2_extra=[
        "15:00:05.000  ERROR WORLD-SYNC STUCK: zones [(96,128)] differ after 3 reconcile rounds (retry every 10s)"])
    cases.append(("(е) мир второго гостя не сошёлся", case, (), 1, "[guest2] ПРОВАЛ (д)"))
    case = trio_case("e-guest2-step-failed")
    replace_in(os.path.join(case, "guest2", "mp-20261201-010000-3.log"),
               "id=12 kind=players_window role=guest2 target=? ok=1 reason=opened",
               "id=12 kind=players_window role=guest2 target=? ok=0 reason=players_window_missing")
    cases.append(("(е) шаг второго гостя не исполнен — отказ виден", case, (), 1, "[guest2] ПРОВАЛ (е): шаг id=12"))
    case = trio_case("e-guest2-missing-folder", with_folder=False)
    cases.append(("(е) в сценарии шаг guest2, а такого гостя в прогоне нет", case, (), 1, "а в прогоне такого гостя нет"))
    case = trio_case("e-guest2-chat-not-delivered")
    replace_in(os.path.join(case, "guest2", "mp-20261201-010000-3.log"), "chat=LT-Host:hello|LT-Guest:hello_from_guest", "chat=sys:пусто")
    cases.append(("(е) строка чата хоста до второго гостя не дошла", case, (), 1, "[guest2] ПРОВАЛ (е): шаг id=11 read_chat"))

    # трое, второй круг (прогон 20261202-235338: шесть провалов — дефекты стенда, не мода):
    # лента отправителя чата ищется в журнале того гостя, что отправил; шаг guest2 без пробы
    # судится как гостевой; поздно вошедший гость получает историю действий хоста
    cross_steps = ["t=160 kind=chat role=guest2 name=hello_from_guest2",
                   "t=300 kind=read_chat role=host from=chat",
                   "t=152 kind=read_chat role=guest from=chat"]
    cross_host = ["LIVETEST-ACTION t=300 id=14 kind=read_chat role=host target=? ok=1 reason=opened",
                  "LIVETEST-UI t=301 trigger=14 window=ChatWindow lines=3 chat=LT-Host:hello|LT-Guest:hello_from_guest|LT-Guest2:hello_from_guest2"]
    cross_guest = ["LIVETEST-ACTION t=152 id=15 kind=read_chat role=guest target=? ok=1 reason=opened",
                   "LIVETEST-UI t=153 trigger=15 window=ChatWindow lines=3 chat=LT-Host:hello|LT-Guest:hello_from_guest|LT-Guest2:hello_from_guest2"]
    cross_guest2 = ["LIVETEST-ACTION t=160 id=13 kind=chat role=guest2 target=? ok=1 reason=sent",
                    "LIVETEST-UI t=161 trigger=13 window=ChatWindow lines=1 chat=LT-Guest2:hello_from_guest2"]
    case = trio_case("e-trio-cross-chat-pass", steps_extra=cross_steps, host_extra=cross_host,
                     guest_extra=cross_guest, guest2_own=cross_guest2)
    cases.append(("(е) трое: чат второго гостя видят и хост, и первый гость", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = trio_case("e-trio-cross-chat-sender-blind", steps_extra=cross_steps, host_extra=cross_host,
                     guest_extra=cross_guest, guest2_own=[line for line in cross_guest2 if "LIVETEST-UI" not in line])
    cases.append(("(е) второй гость отправил чат, а своей строки в ленте не видит", case, (), 1,
                  "шаг id=13 chat: отправитель дал ok=1, но своего LIVETEST-UI не записал"))
    case = trio_case("e-trio-cross-chat-sender-line-lost", steps_extra=cross_steps, host_extra=cross_host,
                     guest_extra=cross_guest, guest2_own=[cross_guest2[0], cross_guest2[1].replace("chat=LT-Guest2:hello_from_guest2", "chat=sys:пусто")])
    cases.append(("(е) второй гость отправил чат, но своей строки в ленте не видит", case, (), 1,
                  "шаг id=13 chat: отправил «hello_from_guest2», но в его окне чата строки нет"))
    case = trio_case("e-trio-cross-chat-lost-at-host", steps_extra=cross_steps,
                     host_extra=cross_host[:1] + [cross_host[1].replace("|LT-Guest2:hello_from_guest2", "")],
                     guest_extra=cross_guest, guest2_own=cross_guest2)
    cases.append(("(е) чат второго гостя до хоста не дошёл", case, (), 1, "не видит строку «LT-Guest2:hello_from_guest2»"))
    case = trio_case("e-trio-cross-chat-lost-at-guest", steps_extra=cross_steps, host_extra=cross_host,
                     guest_extra=cross_guest[:1] + [cross_guest[1].replace("|LT-Guest2:hello_from_guest2", "")],
                     guest2_own=cross_guest2)
    cases.append(("(е) чат второго гостя до первого гостя не дошёл", case, (), 1, "не видит строку «LT-Guest2:hello_from_guest2»"))

    # суд второго гостя читает ленту в журнале ПЕРВОГО гостя (в прогоне 235338 падало на этом)
    mutual_steps = ["t=150 kind=chat role=guest name=from_guest_one",
                    "t=140 kind=read_chat role=guest2 from=chat"]
    mutual_guest = ["LIVETEST-ACTION t=150 id=13 kind=chat role=guest target=? ok=1 reason=sent",
                    "LIVETEST-UI t=151 trigger=13 window=ChatWindow lines=2 chat=LT-Host:hello|LT-Guest:from_guest_one"]
    mutual_guest2 = ["LIVETEST-ACTION t=140 id=14 kind=read_chat role=guest2 target=? ok=1 reason=opened",
                     "LIVETEST-UI t=141 trigger=14 window=ChatWindow lines=2 chat=LT-Host:hello|LT-Guest:from_guest_one"]
    case = trio_case("e-trio-guest2-reads-guest", steps_extra=mutual_steps, guest_extra=mutual_guest,
                     guest2_own=mutual_guest2)
    cases.append(("(е) трое: второй гость видит чат первого гостя", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = trio_case("e-trio-guest2-miss-guest-chat", steps_extra=mutual_steps, guest_extra=mutual_guest,
                     guest2_own=[mutual_guest2[0], mutual_guest2[1].replace("|LT-Guest:from_guest_one", "")])
    cases.append(("(е) чат первого гостя до второго гостя не дошёл", case, (), 1,
                  "[guest2] ПРОВАЛ (е): шаг id=14 read_chat"))

    rename_step = ["t=110 kind=rename role=guest2 name=Depot_G2 from=build_depot"]
    rename_action = "LIVETEST-ACTION t=110 id=13 kind=rename role=guest2 target=building:12@12,8 ok=1 reason=intent_sent"
    case = trio_case("e-trio-guest2-rename", steps_extra=rename_step,
                     guest2_own=[rename_action, state_line(112, "13", GUEST_STATE[-1][2]) + " probe=building:12@12,8 found=1 name=Depot_G2"])
    cases.append(("(е) трое: переименование второго гостя судится по его журналу и вернулось именем", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = trio_case("e-trio-guest2-rename-stale", steps_extra=rename_step,
                     guest2_own=[rename_action, state_line(112, "13", GUEST_STATE[-1][2]) + " probe=building:12@12,8 found=1 name=Laboratory_1"])
    cases.append(("(е) переименование второго гостя хост не применил — имя прежнее", case, (), 1,
                  "[guest2] ПРОВАЛ (а): действие id=13 rename"))

    # снимки второго госта по действиям хоста — с пробами целей: у позднего гостя нет состояния
    # «до действия», суд идёт по пробе (как в живом журнале)
    late_probes = [state_line(60 + action[0], str(action[1]), GUEST_STATE[-1][2])
                   + " probe={} found={}".format(action[3], 0 if action[2] == "demolish" else 1)
                   for action in HOST_ACTIONS]
    case = trio_case("zh-late-pass", guest2_own=late_probes)
    stamp_late(case)
    cases.append(("(а) поздно вошедший второй гость: действия хоста приехали с миром — суд по снимкам после входа",
                  case, (), 0, "с миром при входе"))
    loan_state = dict(GUEST_STATE[0][2], loans=1)
    case = trio_case("zh-late-no-probe-kind", steps_extra=["t=45 kind=loan role=host"],
                     host_extra=["LIVETEST-ACTION t=45 id=13 kind=loan role=host target=? ok=1 reason=ok",
                                 state_line(45, "13", dict(HOST_STATE[0][2], loans=1)),
                                 state_line(50, "beat", HOST_STATE[-1][2])],
                     guest_extra=[state_line(47, "13", loan_state)], guest2_own=late_probes)
    stamp_late(case)
    cases.append(("(а) шаг хоста без пробы цели (заём) сделан до входа второго гостя — судить нечем",
                  case, (), 1, "[guest2] ПРОВАЛ (а): действие id=13 loan сделано хостом до входа гостя"))

    # цель, проданная хостом ДО входа позднего гостя: у гостя её нет — и не должно быть;
    # цель, которую никто не убирал, у позднего гостя обязана найтись
    sale_steps = ["t=120 kind=sell_vehicle role=host from=buy_vehicle"]
    sale_host = ["LIVETEST-ACTION t=120 id=13 kind=sell_vehicle role=host target=vehicle:41 ok=1 reason=ok",
                 state_line(120, "13", dict(HOST_STATE[-1][2], vehicles=16)) + " probe=vehicle:41 found=0",
                 state_line(130, "beat", dict(HOST_STATE[-1][2], vehicles=16))]
    sale_guest = [state_line(122, "13", dict(GUEST_STATE[-1][2], vehicles=16)) + " probe=vehicle:41 found=0",
                  state_line(132, "beat", dict(GUEST_STATE[-1][2], vehicles=16))]
    sold_probes = [line.replace("probe=vehicle:41 found=1", "probe=vehicle:41 found=0") for line in late_probes]
    case = trio_case("zh-late-after-sale", steps_extra=sale_steps, host_extra=sale_host, guest_extra=sale_guest,
                     guest2_own=sold_probes + [state_line(62, "13", dict(GUEST_STATE[-1][2], vehicles=16))
                                               + " probe=vehicle:41 found=0"])
    stamp_late(case)
    cases.append(("(а) поздний гость не видит машину, проданную хостом до его входа — не провал",
                  case, (), 0, "хост убрал её раньше снимка (шаг id=13)"))
    case = trio_case("zh-late-target-missing",
                     guest2_own=[line.replace("probe=building:12@12,8 found=1", "probe=building:12@12,8 found=0")
                                 for line in late_probes])
    stamp_late(case)
    cases.append(("(а) постройка хоста в мире позднего гостя отсутствует, а никто её не сносил", case, (), 1,
                  "[guest2] ПРОВАЛ (а): действие id=1 build_factory: цель building:12@12,8"))

    case = trio_case("e-trio-players-guest-blind")
    replace_in(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
               "players=LT-Host|LT-Guest|LT-Guest2", "players=LT-Host|LT-Guest")
    cases.append(("(е) первый гость не видит второго в окне игроков", case, (), 1,
                  "гость видит в окне игроков не всех — нет LT-Guest2"))
    case = trio_case("e-trio-cursor-between-guests-lost")
    replace_in(os.path.join(case, "guest2", "mp-20261201-010000-3.log"),
               "CURSOR: remote cursor active for 'LT-Guest'\n", "")
    cases.append(("(е) второй гость ни разу не получил курсор первого гостя", case, (), 1,
                  "guest2 ни разу не получил позицию курсора игрока LT-Guest"))

    # (ж) возврат гостя после убитого процесса (rejoin.txt в папке прогона) и probe цели
    HOST_BEAT = "LIVETEST: role=host t={0}s state=Hosting fps=30 vehicles=16 moving=10 inDepot=4 paused={1}"
    HOST_MARKS = [
        (5, HOST_BEAT.format(10, 0)), (20, "Client ready: sending full state resync"), (35, HOST_BEAT.format(40, 0)),
        (60, "LIVENESS: peer 1 silent for 20s — disconnecting"),
        (60, "DISCONNECT-EPISODE: waiting up to 120s for LT-Guest"),
        (65, HOST_BEAT.format(70, 1)), (75, HOST_BEAT.format(80, 1)),
        (100, "Client ready: sending full state resync"), (105, HOST_BEAT.format(110, 0)),
    ]
    GUEST_MARKS = [
        (10, "LIVETEST: world role=guest — started"), (12, "LIVETEST: guest ready — the measured part of the run starts"),
        (55, "LIVETEST: world role=guest — started"), (98, "LIVETEST: guest ready — the measured part of the run starts"),
        (110, "STATE-CHECK ok: licenses/deposit slots/contracts/authorship/joints match the host"),
    ]

    def stamped(second, text):
        return "10:{:02d}:{:02d}.000  {}".format(second // 60, second % 60, text)

    def rejoin_case(name, host_marks=None, guest_marks=None):
        """Базовая пара + rejoin.txt + настенные метки: у гостя две жизни, у хоста пауза между пропажей и возвратом."""
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(guest_log, "LIVETEST: guest ready\n", "")
        write(os.path.join(case, "rejoin.txt"), ["kill guest pid 1 at 10:01:00"])
        append_to(host_log, [stamped(second, text) for second, text in (HOST_MARKS if host_marks is None else host_marks)])
        append_to(guest_log, [stamped(second, text) for second, text in (GUEST_MARKS if guest_marks is None else guest_marks)])
        return case

    case = rejoin_case("zh-rejoin-pass")
    cases.append(("(ж) гость убит и вернулся: пауза ожидания, пауза снята, STATE-CHECK ok", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = rejoin_case("zh-no-episode", host_marks=[mark for mark in HOST_MARKS if "DISCONNECT-EPISODE" not in mark[1]])
    cases.append(("(ж) хост не заметил пропажу гостя", case, (), 1, "не заметил пропажу гостя"))
    case = rejoin_case("zh-no-pause", host_marks=[(s, t.replace("paused=1", "paused=0")) for s, t in HOST_MARKS])
    cases.append(("(ж) мир хоста не встал на паузу, пока гость был мёртв", case, (), 1, "не встал на паузу"))
    case = rejoin_case("zh-pause-kept", host_marks=[(s, t.replace("paused=0", "paused=1") if "t=110s" in t else t) for s, t in HOST_MARKS])
    cases.append(("(ж) после возврата гостя пауза хоста не снята", case, (), 1, "пауза хоста не снята"))
    case = rejoin_case("zh-one-life", guest_marks=[mark for mark in GUEST_MARKS if mark[0] < 55])
    cases.append(("(ж) у гостя одна жизнь — процесс не убит и не поднят", case, (), 1, "процесс не был убит и поднят заново"))
    case = rejoin_case("zh-no-statecheck", guest_marks=[mark for mark in GUEST_MARKS if "STATE-CHECK ok" not in mark[1]])
    cases.append(("(ж) после возврата мир гостя не подтвердил сходимость", case, (), 1, "не подтвердил сходимость"))

    def probe_case(name, guest_found="1", tails=("1", "1")):
        """Линия дороги (road_case, id 5) + probe хоста (id 6) и гостя (id 7) на её первом куске."""
        case = road_case(root, name, tails=(1, 1))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=5 role=host", "actions=7 role=host")
        replace_in(guest_log, "actions=5 role=guest", "actions=7 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=115 kind=build_road", "t=300 kind=probe role=host from=build_road", "t=290 kind=probe role=guest from=build_road"])
        target = "building:31@40,9,55"
        append_to(host_log, ["LIVETEST-ACTION t=300 id=6 kind=probe role=host target={} ok=1 reason=ok".format(target),
                             state_line(300, "6", HOST_STATE[-1][2]) + " probe={} found=1".format(target) + tail_probes((1, 1), host=True)])
        # поздний t: состояние пробы стоит в конце файла и не попадает в базу чужих действий
        append_to(guest_log, ["LIVETEST-ACTION t=290 id=7 kind=probe role=guest target={} ok=1 reason=ok".format(target),
                              state_line(291, "7", GUEST_STATE[-1][2]) + " probe={} found={}".format(target, guest_found) + tail_probes(tails)])
        return case

    case = probe_case("zh-probe-ok")
    cases.append(("(ж) вернувшийся гость видит линию целиком", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = probe_case("zh-probe-missing", guest_found="0")
    cases.append(("(ж) линии пути в мире вернувшегося гостя нет", case, (), 1, "читает цель building:31@40,9,55 как 0"))
    case = probe_case("zh-probe-tail-missing", tails=("0", "1"))
    cases.append(("(ж) у вернувшегося гостя линии не хватает куска", case, (), 1, "как 1/0/1"))

    # вторая жизнь гостя: досланная хостом история ставит снимки целей «при входе» — они же
    # последние снимки доставки; цель, проданная хостом до возврата, в них отсутствует правомерно,
    # а неуспешная продажа такого права не даёт
    ROAD_TARGET = "building:31@40,9,55"

    def reentry_case(name, road=True, tail2=1, sold_ok=1):
        case = road_case(root, name, tails=(1, 1)) if road else sell_case(root, name, role="host")
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        if not road:
            replace_in(host_log, "id=5 kind=sell_vehicle role=host target=vehicle:41 ok=1 reason=ok",
                       "id=5 kind=sell_vehicle role=host target=vehicle:41 ok={} reason={}".format(
                           sold_ok, "ok" if sold_ok else "sell_vehicle_not_found"))
        # метки — по игровому t строки (у строк без t — первые секунды по порядку), гость на секунду позже:
        # так у гостя есть состояние «до действия», как в живом журнале
        for path, shift in ((host_log, 0), (guest_log, 1)):
            with open(path, encoding="utf-8") as handle:
                lines = handle.read().splitlines()
            plain = 0
            stamped_lines = []
            for line in lines:
                if line.endswith("LIVETEST: world role=guest"):
                    line += " — started"  # как в живом журнале: по этой строке суд считает жизни гостя
                found = re.search(r"\bt=(\d+)", line)
                if found:
                    second = int(found.group(1))
                else:
                    second = plain
                    plain += 1
                stamped_lines.append("10:{:02d}:{:02d}.000  {}".format((second + shift) // 60, (second + shift) % 60, line))
            write(path, stamped_lines)
        if not road:
            # у покупки id=2 в базовой паре пробы нет — живая машина у гостя нужна с пробой
            with open(guest_log, encoding="utf-8") as handle:
                lines = [line + " probe=vehicle:41 found=1" if "t=57 trigger=2 " in line else line
                         for line in handle.read().splitlines()]
            write(guest_log, lines)
        append_to(host_log, [stamped(240, "DISCONNECT-EPISODE: waiting up to 120s for LT-Guest"),
                             stamped(250, HOST_BEAT.format(250, 1)), stamped(260, HOST_BEAT.format(260, 1)),
                             stamped(305, "Client ready: sending full state resync"),
                             stamped(310, HOST_BEAT.format(310, 0))])
        if road:
            counters = dict(GUEST_STATE[-1][2], buildings=GUEST_STATE[-1][2]["buildings"] + 3)
            entry = state_line(60, "5", counters) + " probe={} found=1 company=1".format(ROAD_TARGET) \
                + " probe2=building:31@41,9,55 found={} probe3=building:31@42,9,55 found=1".format(tail2)
        else:
            sold = dict(GUEST_STATE[-1][2], vehicles=GUEST_STATE[-1][2]["vehicles"] - 1)
            entry = [state_line(60, "2", GUEST_STATE[-1][2]) + " probe=vehicle:41 found=0",
                     state_line(60, "5", sold) + " probe=vehicle:41 found=0"]
        append_to(guest_log, [stamped(300, "LIVETEST: world role=guest — started"),
                              stamped(302, "LIVETEST: guest ready"),
                              stamped(303, "STATE-CHECK ok: licenses/deposit slots/contracts/authorship/joints match the host")]
                  + [stamped(310, line) for line in (entry if isinstance(entry, list) else [entry])])
        write(os.path.join(case, "rejoin.txt"), ["kill guest pid 1 at 10:04:00"])
        return case

    case = reentry_case("zh-reentry-road-pass")
    cases.append(("(ж) вернувшийся гость получил линию дороги целиком (снимки при входе)", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = reentry_case("zh-reentry-road-tail-lost", tail2=0)
    cases.append(("(ж) в мире вернувшегося гостя у линии не хватает куска", case, (), 1, "последний снимок доставки её опровергает"))
    case = reentry_case("zh-reentry-sold-pass", road=False)
    cases.append(("(ж) машина, проданная хостом до возврата гостя, у гостя отсутствует правомерно", case, (), 0,
                  "хост убрал её раньше снимка (шаг id=5)"))
    case = reentry_case("zh-reentry-sold-fake", road=False, sold_ok=0)
    cases.append(("(ж) машины у вернувшегося гостя нет, а продажа хоста не удалась", case, (), 1,
                  "последний снимок доставки её опровергает"))


    rolled = "OPSTREAM op seq=1 rolled back — honest failure, nothing published"
    for title, options, code, text in (
            ("хост принял, машина у гостя", {}, 0, "хост принял покупку гостя"),
            ("хост записал APPLIED, а машины нет", {"bought": 0}, 1, "хост принял покупку, а машин у гостя было"),
            ("хост откатил, машин столько же", {"answer": rolled, "bought": 0}, 0, "хост откатил покупку гостя"),
            ("хост откатил, а машина у гостя осталась", {"answer": rolled}, 1, "хост откатил покупку, а машин у гостя было"),
            ("хост не ответил", {"answer": None, "bought": 0}, 1, "не принял и не откатил")):
        cases.append(("(а) покупка гостя: " + title, guest_purchase_case(root, "gp-%d" % len(cases), **options), (), code, text))

    # прогон через полночь: часы журнала — время без даты; строки после полуночи обязаны быть
    # ПОЗЖЕ строк до неё, иначе снимки конца прогона попадают в базу «до действия». Метки — по
    # игровому t строки, отсчитанному от 23:58:10: последние снимки пары уходят за полночь.
    # Без разворота суток обе базы становились финальными снимками, дельты — нулями у обеих сторон,
    # и вердикт молча проходил «равенством сторон» даже там, где машина до гостя не доехала
    def stamp_midnight(case):
        for role in ("host", "guest"):
            log_path = os.path.join(case, role, "mp-20261201-010000-{}.log".format(1 if role == "host" else 2))
            with open(log_path, encoding="utf-8") as handle:
                lines = handle.read().splitlines()
            plain = 0
            stamped_lines = []
            for line in lines:
                found = re.search(r"\bt=(\d+)", line)
                second = 86290 + (int(found.group(1)) if found else plain)
                plain += 1
                stamped_lines.append("{:02d}:{:02d}:{:02d}.000  {}".format(second // 3600 % 24, second // 60 % 60, second % 60, line))
            write(log_path, stamped_lines)

    case = clone(base, os.path.join(root, "zh-midnight"))
    stamp_midnight(case)
    cases.append(("(а) прогон пересёк полночь: честная пара проходит", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    # сторона, запущенная заново уже после полуночи: её журнал начинается с 00:00, но началом прогона он не становится
    case = clone(base, os.path.join(root, "zh-midnight-second-log"))
    stamp_midnight(case)
    first_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
    with open(first_log, encoding="utf-8") as handle:
        whole = handle.read().splitlines()
    write(first_log, [line for line in whole if line.startswith("23:")])
    write(os.path.join(case, "guest", "mp-20261202-000000-3.log"), [line for line in whole if line.startswith("00:")])
    cases.append(("(а) второй журнал гостя начат после полуночи: честная пара проходит", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = clone(base, os.path.join(root, "zh-midnight-undelivered"))
    rows = copy_of(GUEST_STATE)
    for row in rows:
        if row[1] == "2":
            row[2]["vehicles"] = 16
        elif row[1] == "beat" and row[0] > 55:
            row[2]["vehicles"] = 16
    write(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
          ["LIVETEST: menu role=guest — joining 127.0.0.1", "LIVETEST: world role=guest",
           "LIVETEST: guest ready", "LIVETEST: role=guest fps=30 vehicles=16 moving=9 inDepot=4",
           "LIVETEST-SCRIPT: file=scenario.txt actions=4 role=guest"] + [state_line(*row) for row in rows])
    stamp_midnight(case)
    cases.append(("(а) прогон пересёк полночь, машина до гостя не доехала — не спрятать за «равенством»",
                  case, (), 1, "ПРОВАЛ (а): действие id=2 buy_vehicle"))

    # (з) возврат хоста после убитого процесса (hostkill.txt в папке прогона): вторая жизнь хоста —
    # отдельный журнал, начинается меню и загрузкой контрольного сейва задолго до строки старта мира;
    # она повторяет журнал, живой гость переподключается сам; пробы второй жизни читают мир после
    # повтора (step=N — цель по номеру действия, expect=0 — цели больше нет, name= — имя пережило падение)
    def hostkill_case(name, drop=(), slot2="mp_7537477d.sav", host2_found="1", host2_name="Reborn",
                      guest2_found="0", late_save=False, deadline=False):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        for path, shift in ((host_log, 0), (guest_log, 1)):
            with open(path, encoding="utf-8") as handle:
                lines = handle.read().splitlines()
            plain = 0
            stamped_lines = []
            for line in lines:
                if line.endswith("LIVETEST: world role=guest"):
                    line += " — started"
                found = re.search(r"\bt=(\d+)", line)
                if found:
                    second = int(found.group(1))
                else:
                    second = plain
                    plain += 1
                stamped_lines.append("10:{:02d}:{:02d}.000  {}".format((second + shift) // 60, (second + shift) % 60, line))
            write(path, stamped_lines)
        replace_in(host_log, "10:00:00.000  LIVETEST: menu role=host",
                   "=== VoxelTycoonMP session 2026-12-01T01:00:00.0000000Z mod=v196 proto=36 build=test ===\n10:00:00.000  LIVETEST: menu role=host")
        replace_in(host_log, "LIVETEST: world role=host\n", "LIVETEST: world role=host — started (life 1)\n")
        replace_in(host_log, "actions=4 role=host", "actions=10 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=10 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=50 kind=probe role=host life=2 step=1",
               "t=52 kind=probe role=host life=2 from=demolish expect=0",
               "t=54 kind=probe role=host life=2 step=1 name=Reborn",
               "t=60 kind=probe role=guest life=2 step=1",
               "t=62 kind=probe role=guest life=2 from=demolish expect=0",
               "t=64 kind=probe role=guest life=2 step=1 name=Reborn"])
        write(os.path.join(case, "hostkill.txt"), ["kill host pid 1 at 10:03:55; checkpoint mp_7537477d.sav (utc 23:03:55)"])
        factory, ruined = "building:12@12,8", "building:11@12,8"
        life1 = [stamped(20, "WORLDSAVE minted new slot: mp_7537477d.sav (new world)"),
                 stamped(20, "OPJOURNAL: журнал перевязан на сейв 'mp_7537477d.sav' — последнее сохранение мира"),
                 stamped(20, "EXT write: schema=6 world=7537477d checkpoint=1 baseWorldSeq=23 payload=427B")]
        if late_save:
            life1.append(stamped(150, "EXT write: schema=6 world=7537477d checkpoint=9 baseWorldSeq=60 payload=500B"))
        life1.append(stamped(235, HOST_BEAT.format(230, 0)))
        life2 = [stamped(250, "LIVETEST: menu role=host — hosting 'mp_7537477d.sav'"),
                 stamped(251, "WORLDSAVE slot from load origin: {} 'Trains'".format(slot2)),
                 stamped(251, "OPJOURNAL: started for '{}.opsjournal'".format(slot2[:-4])),
                 stamped(251, "OPJOURNAL REPLAY: 37 записей после seq 23 — применяю (краш-восстановление)"),
                 stamped(251, "OPJOURNAL REPLAY: ok (37 применено)"),
                 stamped(252, "LIVETEST: world role=host — started (life 2)"),
                 stamped(252, "LIVETEST-SCRIPT: file=scenario.txt actions=10 role=host life=2"),
                 stamped(280, "Client ready: sending full state resync"),
                 stamped(300, "LIVETEST-ACTION t=50 id=5 kind=probe role=host target={} expect=1 ok=1 reason=ok".format(factory)),
                 stamped(300, state_line(50, "5", HOST_STATE[-1][2]) + " probe={} found={} company=1".format(factory, host2_found)),
                 stamped(302, "LIVETEST-ACTION t=52 id=6 kind=probe role=host target={} expect=0 ok=1 reason=ok".format(ruined)),
                 stamped(302, state_line(52, "6", HOST_STATE[-1][2]) + " probe={} found=0".format(ruined)),
                 stamped(304, "LIVETEST-ACTION t=54 id=7 kind=probe role=host target={} expect=1 ok=1 reason=ok".format(factory)),
                 stamped(304, state_line(54, "7", HOST_STATE[-1][2]) + " probe={} found=1 company=1 name={}".format(factory, host2_name))]
        guest2 = [stamped(236, "RECONNECT: window opened (120s)"),
                  stamped(255, "RECONNECT: transport up (attempt 3) — rejoin handshake"),
                  stamped(258, "LIVETEST: world role=guest — started"),
                  stamped(278, "LIVETEST: guest ready — the measured part of the run starts"),
                  stamped(279, "STATE-CHECK ok: licenses/deposit slots/contracts/authorship/joints match the host"),
                  stamped(279, "LIVETEST-SCRIPT: file=scenario.txt actions=10 role=guest life=2"),
                  stamped(279, "LIVETEST-SCRIPT: history from host at t=0: lines=4 new watches=12"),
                  stamped(310, state_line(60, "1", GUEST_STATE[-1][2]) + " probe={} found=1 company=1".format(factory)),
                  stamped(310, state_line(60, "3", GUEST_STATE[-1][2]) + " probe=route:7 found=1"),
                  stamped(311, state_line(60, "4", GUEST_STATE[-1][2]) + " probe={} found=0".format(ruined)),
                  stamped(320, "LIVETEST-ACTION t=60 id=8 kind=probe role=guest target={} expect=1 ok=1 reason=ok".format(factory)),
                  stamped(320, state_line(60, "8", GUEST_STATE[-1][2]) + " probe={} found=1 company=1".format(factory)),
                  stamped(322, "LIVETEST-ACTION t=62 id=9 kind=probe role=guest target={} expect=0 ok=1 reason=ok".format(ruined)),
                  stamped(322, state_line(62, "9", GUEST_STATE[-1][2]) + " probe={} found={}".format(ruined, guest2_found)),
                  stamped(324, "LIVETEST-ACTION t=64 id=10 kind=probe role=guest target={} expect=1 ok=1 reason=ok".format(factory)),
                  stamped(324, state_line(64, "10", GUEST_STATE[-1][2]) + " probe={} found=1 company=1 name={}".format(factory, host2_name))]
        if deadline:
            guest2.append(stamped(356, "RECONNECT: 120с дедлайн — авто-попытки остановлены, закрываем сессию и выходим в меню"))

        def kept(lines):
            return [line for line in lines if not any(piece in line for piece in drop)]

        append_to(host_log, kept(life1))
        # вторая жизнь хоста — свой файл журнала: начинается шапкой сессии, как всякий новый процесс
        write(os.path.join(case, "host", "mp-20261201-020000-1.log"),
              ["=== VoxelTycoonMP session 2026-12-01T02:00:00.0000000Z mod=v196 proto=36 build=test ==="] + kept(life2))
        append_to(guest_log, kept(guest2))
        return case

    case = hostkill_case("z-hostkill-pass")
    cases.append(("(з) хост убит и поднят на контрольном сейве: журнал повторен, гость вернулся сам", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = hostkill_case("z-no-replay", drop=("OPJOURNAL REPLAY",))
    cases.append(("(з) вторая жизнь хоста не повторила журнал", case, (), 1, "не повторила журнал"))
    case = clone(os.path.join(root, "z-hostkill-pass"), os.path.join(root, "z-replay-lost"))
    append_to(os.path.join(case, "host", "mp-20261201-020000-1.log"),
              [stamped(252, "OPJOURNAL REPLAY: мир восстановлен С ПОТЕРЯМИ — из 37 записей не применились=2")])
    cases.append(("(з) повтор журнала закончился с потерями", case, (), 1, "повтор журнала с потерями"))
    case = hostkill_case("z-no-ok", drop=("REPLAY: ok",))
    cases.append(("(з) повтор журнала не закончился строкой ok", case, (), 1, "не закончился строкой «ok"))
    case = hostkill_case("z-wrong-save", slot2="mp_deadbeef.sav")
    cases.append(("(з) вторая жизнь хоста загрузила не контрольный сейв", case, (), 1, "загрузила сейв mp_deadbeef.sav"))
    case = hostkill_case("z-vacuous", late_save=True)
    cases.append(("(з) последний сейв новее действий — повтор журнала ничего не доказывает", case, (), 1, "раньше последнего сейва"))
    case = hostkill_case("z-guest-deadline", deadline=True)
    cases.append(("(з) гость дождался дедлайна окна переподключения", case, (), 1, "дождался дедлайна"))
    case = hostkill_case("z-guest-one-ready", drop=("LIVETEST: guest ready",))
    cases.append(("(з) гость не дошёл до второй готовности", case, (), 1, "не дошёл до готовности"))
    case = hostkill_case("z-no-transport", drop=("RECONNECT: transport up",))
    cases.append(("(з) гость ни разу не поднял транспорт к вернувшемуся хосту", case, (), 1, "ни разу не поднял транспорт"))
    case = hostkill_case("z-no-statecheck", drop=("STATE-CHECK ok",))
    cases.append(("(з) после возвращения хоста мир гостя не сошёлся", case, (), 1, "не подтвердил сходимость"))
    case = hostkill_case("z-host-one-life", drop=("started (life 2)",))
    cases.append(("(з) у хоста одна жизнь — процесс не был убит и поднят", case, (), 1, "процесс не был убит и поднят заново"))
    case = hostkill_case("z-no-window", drop=("RECONNECT: window opened",))
    cases.append(("(з) гость не открыл окно переподключения", case, (), 1, "не открыл окно переподключения"))
    case = hostkill_case("z-no-client-ready", drop=("Client ready",))
    cases.append(("(з) хост второй жизни не довёл гостя до готовности", case, (), 1, "не довёл гостя до готовности"))
    case = hostkill_case("z-guest-sees-ruined", guest2_found="1")
    cases.append(("(з) снесённое до падения здание есть в мире переподключившегося гостя", case, (), 1, "должен быть убран (expect=0)"))
    case = hostkill_case("z-replay-lost-factory", host2_found="0")
    cases.append(("(з) построенное до падения здание в мире хоста второй жизни отсутствует", case, (), 1, "объекта в его мире нет"))
    case = hostkill_case("z-name-lost", host2_name="Old_Name")
    cases.append(("(з) имя, данное зданию до падения хоста, не пережило повтор журнала", case, (), 1, "а ожидалось «Reborn»"))
    case = hostkill_case("z-guest-window-early", drop=())
    with open(os.path.join(case, "guest", "mp-20261201-010000-2.log"), "a", encoding="utf-8") as handle:
        handle.write(stamped(120, "RECONNECT: window opened (120s)") + "\n")
    cases.append(("(з) гость терял хоста и до его гибели — окно переподключения в первой жизни", case, (), 1, "раньше гибели хоста"))
    case = hostkill_case("z-step-of-life2", drop=())
    append_to(os.path.join(case, "host", "mp-20261201-020000-1.log"),
              [stamped(305, "LIVETEST-ACTION t=90 id=11 kind=build_factory role=host target=building:77@5,5,5 ok=1 reason=ok"),
               stamped(305, state_line(90, "11", HOST_STATE[-1][2]))])
    replace_in(os.path.join(case, "scenario.txt"), "t=54 kind=probe role=host life=2 step=1 name=Reborn",
               "t=54 kind=probe role=host life=2 step=11 name=Reborn")
    cases.append(("(з) проба второй жизни ссылается на действие самой второй жизни — повтор не доказан",
                  case, (), 1, "(шаг id=11)"))

    # (з) проба второй жизни по шагу ГОСТЯ: до гибели хоста гость построил депо, после возврата
    # читает его по номеру своего шага. Действие гостя помнит сам гость (файл роли), хост его
    # целей не знает — суд берёт происхождение из журнала гостя
    def insert_stamped(path, new_lines):
        """Вставить строки с метками в журнал по времени, а не в конец: метка раньше последней
        строки, дописанная в конец, у вердикта стала бы «завтрашней»."""
        with open(path, encoding="utf-8") as handle:
            lines = handle.read().splitlines()
        for new_line in new_lines:
            stamp = new_line[:12]
            at = len(lines)
            for index, line in enumerate(lines):
                if len(line) > 12 and line[2] == ":" and line[5] == ":" and line[12:14] == "  " and line[:12] > stamp:
                    at = index
                    break
            lines.insert(at, new_line)
        write(path, lines)

    def hostkill_guest_case(name, found="1", action_second=160, with_action=True, late_save=False):
        case = hostkill_case(name, late_save=late_save)
        host_log = os.path.join(case, "host", "mp-20261201-020000-1.log")
        host_log1 = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        target = "building:95@20,8"
        # сценарий: 4 действия хоста, 6 проб, шаг гостя (id 11) и проба по нему (id 12)
        replace_in(host_log1, "actions=10 role=host", "actions=12 role=host")
        replace_in(guest_log, "actions=10 role=guest", "actions=12 role=guest")
        replace_in(host_log, "actions=10 role=host life=2", "actions=12 role=host life=2")
        replace_in(guest_log, "actions=10 role=guest life=2", "actions=12 role=guest life=2")
        with open(os.path.join(case, "scenario.txt"), "a", encoding="utf-8") as handle:
            handle.write("t=100 kind=build_depot role=guest\nt=66 kind=probe role=guest life=2 step=11\n")
        if with_action:
            counters = GUEST_STATE[-1][2]
            insert_stamped(guest_log, [
                stamped(action_second, "LIVETEST-ACTION t=100 id=11 kind=build_depot role=guest target=" + target + " ok=1 reason=ok"),
                stamped(action_second + 1, state_line(101, "11", counters) + " probe=" + target + " found=1"),
                stamped(action_second + 3, state_line(103, "11", counters) + " probe=" + target + " found=1"),
                stamped(action_second + 8, state_line(108, "11", counters) + " probe=" + target + " found=1")])
            insert_stamped(host_log1, [stamped(action_second + 1, "OP op=17 BuildIntent APPLIED")])
        append_to(guest_log, [
            stamped(326, "LIVETEST-ACTION t=66 id=12 kind=probe role=guest target=" + target + " expect=1 ok=1 reason=ok"),
            stamped(326, state_line(66, "12", GUEST_STATE[-1][2]) + " probe=" + target + " found=" + found)])
        # вердикт читает журналы роли по времени файла: журнал первой жизни переписан позже второй —
        # вернуть ему более старое время, иначе вторая жизнь читается как первая
        os.utime(host_log1, (os.path.getmtime(host_log) - 1.0, os.path.getmtime(host_log) - 1.0))
        return case

    case = hostkill_guest_case("z-guest-step-roundtrip")
    cases.append(("(з) проба второй жизни по шагу гостя: построенное гостем до гибели пережило повтор", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = hostkill_guest_case("z-guest-step-lost", found="0")
    cases.append(("(з) построенное гостем до гибели хоста в мире вернувшегося гостя нет", case, (), 1, "объекта в его мире нет"))
    case = hostkill_guest_case("z-guest-step-before-save", action_second=140, late_save=True)
    cases.append(("(з) шаг гостя записан раньше последнего сейва — проба по нему ничего не доказывает",
                  case, (), 1, "последнее действие гостя с ней"))
    case = hostkill_guest_case("z-guest-step-no-action", with_action=False)
    cases.append(("(з) проба второй жизни ссылается на шаг гостя, которого гость не делал", case, (), 1, "ни одна сторона"))

    # права: хост отбирает право зданий тумблером окна «Игроки», гость получает видимый отказ,
    # после возврата права то же действие проходит; строка применения второй постройки гостя
    # лежит после окна отказа и провалом не считается
    case = rights_case(root, "a-rights-roundtrip")
    cases.append(("(е) права: отобрано — гость получил отказ с уведомлением, возвращено — построил", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = rights_case(root, "a-rights-guest-built", guest_ok=True)
    cases.append(("(е) права: гость построил без права — отказ не сработал", case, (), 1, "отказ не сработал"))
    case = rights_case(root, "a-rights-host-applied", host_applied=True)
    cases.append(("(е) права: гость записал отказ, а хост применил операцию у действия", case, (), 1, "отказ был только на клиенте"))
    case = rights_case(root, "a-rights-unsupported-kind")
    replace_in(os.path.join(case, "scenario.txt"), "kind=build_factory role=guest expect_refusal",
               "kind=rename role=guest expect_refusal")
    replace_in(os.path.join(case, "guest", "mp-20261201-010000-2.log"), "id=6 kind=build_factory role=guest",
               "id=6 kind=rename role=guest")
    cases.append(("(е) права: expect_refusal на виде без строки применения — не судится молча", case, (), 1,
                  "не поддерживается"))

    # окно города: хост читает окно до и после чтения гостя; население гостя равно строго одному из
    # чтений хоста, цена/поставка/спрос — внутри вилки чтений, число — точно снимку STATS-CITY-CAP
    # хоста, ушедшему гостю до его чтения, тексты карточек записаны у обоих
    case = city_case(root, "e-city-roundtrip")
    cases.append(("(е) окно города: население гостя равно раннему чтению хоста, спрос в вилке", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = city_case(root, "e-city-pop-later", guest_pop=435)
    cases.append(("(е) окно города: население гостя равно позднему чтению хоста", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = city_case(root, "e-city-pop-drift", guest_pop=440)
    cases.append(("(е) окно города: население гостя не равно ни одному чтению хоста", case, (), 1, "население у гостя"))
    case = city_case(root, "e-city-pop-text", pop_text="НАСЕЛЕНИЕ:999")
    cases.append(("(е) окно города: текст населения в окне гостя иной при равном числе", case, (), 1, "текст населения"))
    case = city_case(root, "e-city-pop-status", pop_text="STATUS:CITY")
    cases.append(("(е) окно города: в pop подпись статуса вместо числа населения", case, (), 1, "текст населения"))
    case = city_case(root, "e-city-price-outside", guest_price=50.0)
    cases.append(("(е) окно города: цена спроса гостя вне вилки чтений хоста", case, (), 1, "вне вилки"))
    case = city_case(root, "e-city-level", guest_level=3)
    cases.append(("(е) окно города: уровень спроса гостя не равен ни одному чтению хоста", case, (), 1, "уровень спроса"))
    case = city_case(root, "e-city-unread", unread=True)
    cases.append(("(е) окно города: в карточке спроса гостя не прочитан текст", case, (), 1, "не прочитаны тексты"))
    case = city_case(root, "e-city-no-after", no_after=True)
    cases.append(("(е) окно города: у хоста нет чтения окна после чтения гостя", case, (), 1, "нет чтения окна"))
    case = city_case(root, "e-city-other-city", city_name="Shelbyville")
    cases.append(("(е) окно города: стороны открыли разные города", case, (), 1, "разные города"))
    case = city_case(root, "e-city-read-mismatch", guest_read_count=41)
    cases.append(("(е) окно города: число в STATS-CITY-READ гостя не равно снимку STATS-CITY-CAP хоста",
                  case, (), 1, "STATS-CITY-READ"))
    case = city_case(root, "e-city-no-cap", no_cap=True)
    cases.append(("(е) окно города: хост не слал гостю до чтения снимка STATS-CITY-CAP", case, (), 1, "STATS-CITY-CAP"))
    case = city_case(root, "e-city-late-cap", late_cap_count=41)
    cases.append(("(е) окно города: после адресного снимка пришёл более поздний периодический, чтение гостя равно позднему",
                  case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = rights_case(root, "a-rights-no-denied", denied=False)
    cases.append(("(е) права: отказа PERM-DENIED в журнале гостя нет", case, (), 1, "нет отказа права"))
    case = rights_case(root, "a-rights-note-brace", note="Хост_запретил_вам:_{0}")
    cases.append(("(е) права: в показанном тексте отказа остался буквальный {0}", case, (), 1, "буквальный {0}"))
    case = rights_case(root, "a-rights-note-missing", with_note=False)
    cases.append(("(е) права: показанный текст отказа не записан", case, (), 1, "не записал показанный текст отказа"))
    case = rights_case(root, "a-rights-toggle-stuck", toggle_value="1")
    cases.append(("(е) права: тумблер нажат, право не изменилось", case, (), 1, "право осталось"))
    case = rights_case(root, "a-rights-toggle-not-found", toggle_clicked="0", toggle_value="1")
    cases.append(("(е) права: тумблер права в окне не найден", case, (), 1, "не нашёл тумблер"))
    case = rights_case(root, "a-rights-target-appeared", found=1)
    cases.append(("(е) права: цель появилась у гостя без права", case, (), 1, "появилась у гостя без права"))

    # POS HEALTH(client) пишет float в локали машины: maxJump=53,7m, clockOffset=-44988,07ms,
    # renderDelay=175,4306ms — запятая здесь десятичный разделитель. Оракул обязан прочитать 53.7,
    # а не отрезать дробную часть до 53: на разборе только с точкой отчёт сказал бы «53.0 м».
    # Строка содержит и другие локальные float — если разбор на них падает, кейс тоже красный.
    case = clone(base, os.path.join(root, "pos-maxjump-comma"))
    append_to(os.path.join(case, "guest", "mp-20261201-010000-2.log"),
              ["POS HEALTH(client): rx=309 empty=0 staleDiscarded=0 foreignWorld=0 interpolated=13326 "
               "extrapolated=609 chainFallbacks=33 forkStops=2 hardCorrections=80 reversalHolds=268 "
               "jumps=29 maxJump=53,7m renderDelay=175,4306ms clockOffset=-44988,07ms arrivalMedian=100ms "
               "lastProc=0,0ms inboxPending=0"])
    cases.append(("POS HEALTH: maxJump с десятичной запятой прочитан как 53.7, а не срезан до 53", case, (), 0,
                  "наибольший 53.7 м"))

    # walk_tnt: ключевой суд — хэши рельефа парных замеров, а не только факт замера; списание
    # за копание должно быть ровно одним. База — зелёная; любой расхождение/лишнее списание — красные.
    def terrain_case(name, guest_hashes=("aaaa1111", "aaaa2222", "aaaa3333"),
                     host_hashes=("aaaa1111", "aaaa2222", "aaaa3333"), charges=1):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=6 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=6 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=150 kind=terraform role=guest", "t=160 kind=terrain_probe role=guest"])
        append_to(guest_log, [
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind=terraform role=guest target=terrain:10,10 ok=1 reason=sent"),
            stamped(200, "LIVETEST-TERRAFORM t=150 role=guest x=10 z=10 from=1 target=0 after=1 price=280,00 applied=0 paid=0 moneyBefore=1000,00 moneyAfter=1000,00"),
            stamped(210, "LIVETEST-TERRAIN t=160 role=guest x=10 z=10 ground=0 surface=0 groundHash={} surfaceHash={} colorHash={} money=1000,00".format(*guest_hashes)),
            stamped(210, "LIVETEST-ACTION t=160 id=6 kind=terrain_probe role=guest target=terrain:10,10 ok=1 reason=ok"),
        ])
        host_extra = [
            stamped(201, "TERRAIN-BEGIN ops=1 client_price=0 host_price=280 balance_before=1000"),
            stamped(210, "LIVETEST-TERRAIN t=100 role=host x=10 z=10 ground=0 surface=0 groundHash={} surfaceHash={} colorHash={} money=1000,00".format(*host_hashes)),
        ]
        for index in range(charges):
            host_extra.append(stamped(201 + index,
                                      "LIVETEST-TERRAIN-CHARGE host_price=280,00 balance_after=440,00"))
        append_to(host_log, host_extra)
        return case

    case = terrain_case("a-terrain-probe-pass")
    cases.append(("(а) walk_tnt: парные хэши рельефа совпали, списание одно", case, (), 0, "ИТОГ: ПРОЙДЕН"))
    case = terrain_case("a-terrain-probe-ground-hash", guest_hashes=("bbbb1111", "aaaa2222", "aaaa3333"))
    cases.append(("(а) walk_tnt: groundHash гостя разошёлся с хостом", case, (), 1, "groundHash"))
    case = terrain_case("a-terrain-probe-surface-hash", guest_hashes=("aaaa1111", "bbbb2222", "aaaa3333"))
    cases.append(("(а) walk_tnt: surfaceHash гостя разошёлся с хостом", case, (), 1, "surfaceHash"))
    case = terrain_case("a-terrain-probe-color-hash", guest_hashes=("aaaa1111", "aaaa2222", "bbbb3333"))
    cases.append(("(а) walk_tnt: colorHash гостя разошёлся с хостом", case, (), 1, "colorHash"))
    case = terrain_case("a-terrain-probe-two-charges", charges=2)
    cases.append(("(а) walk_tnt: списание за копание не одно (2)", case, (), 1, "списание за копание должно быть ровно одно, найдено 2"))
    case = terrain_case("a-terrain-probe-no-charge", charges=0)
    cases.append(("(а) walk_tnt: списания за копание нет", case, (), 1, "списание за копание должно быть ровно одно, найдено 0"))

    # переезды 0.90: деньги гостя с надбавкой, переезд у обеих сторон, шлагбаум закрыт заранее
    def crossing_case(name, charge="26880.00", refund="8064.00", guest_keeps=False, guest_lead="4.10", guest_closed="1.00", passes=True):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=6 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=6 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=150 kind=build_crossing role=guest", "t=240 kind=demolish_crossing role=guest"])
        def crossings(role, second, at):
            return stamped(second, "LIVETEST-CROSSINGS t=1 role={} count={} at={}".format(role, 0 if at == "-" else 1, at))
        def passing(role, lead, closed="1.00"):
            return stamped(230, "LIVETEST-CROSSING-PASS t=1 role={} at=5,1,7 lead={} closed={} vehicle=9 speed=14.00".format(role, lead, closed))
        append_to(guest_log, [
            crossings("guest", 195, "-"),
            stamped(200, "LIVETEST-CROSSING-BUILD t=150 role=guest at=5,1,7 pieces=4 price=8960.00 surcharge=17920.00 expected=26880.00 run=40"),
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind=build_crossing role=guest target=building:3@4,1,7 ok=1 reason=sent"),
            crossings("guest", 200, "5,1,7")] + ([passing("guest", guest_lead, guest_closed)] if passes else []) + [
            stamped(290, "LIVETEST-CROSSING-REMOVE t=240 role=guest at=5,1,7 pieces=4 refund=2688.00 surcharge=5376.00 expected=8064.00"),
            stamped(290, "LIVETEST-ACTION t=240 id=6 kind=demolish_crossing role=guest target=building:3@4,1,7 ok=1 reason=sent"),
            crossings("guest", 291, "5,1,7" if guest_keeps else "-")])
        append_to(host_log, [
            crossings("host", 195, "-"),
            stamped(201, "LIVETEST-TRACK-CHARGE host_price={} balance_after=1000.00".format(charge)),
            crossings("host", 201, "5,1,7")] + ([passing("host", "4.20")] if passes else []) + [
            stamped(291, "LIVETEST-REFUND host_refund={} balance_after=1000.00".format(refund)),
            crossings("host", 291, "-")])
        return case

    cases.append(("(а) переезд гостя: деньги, обе стороны и шлагбаум верны", crossing_case("a-crossing-pass"), (), 0, "ИТОГ: ПРОЙДЕН"))
    cases.append(("(а) переезд гостя: хост не взял надбавку", crossing_case("a-crossing-free", charge="8960.00"), (), 1, "хост списал 8960"))
    cases.append(("(а) переезд гостя: хост не вернул надбавку", crossing_case("a-crossing-no-refund", refund="2688.00"), (), 1, "хост вернул 2688"))
    cases.append(("(а) переезд гостя: после сноса остался у гостя", crossing_case("a-crossing-stays", guest_keeps=True), (), 1, "у гостя переезд 5,1,7 остался"))
    cases.append(("(а) шлагбаум у гостя закрылся вместе с поездом", crossing_case("a-crossing-late", guest_lead="0.00"), (), 1, "у гостя поздно закрылся 1 раз из 1"))
    cases.append(("(а) шлагбаум у гостя предупреждён, но не опустился", crossing_case("a-crossing-half", guest_closed="0.53"), (), 1, "опущен на 0.53"))
    cases.append(("(а) шлагбаум: поезд за прогон не прошёл", crossing_case("a-crossing-no-train", passes=False), (), 1, "ни один поезд не прошёл"))

    # рельсы сразу с электрификацией: доплата и её возврат, замена соседа перестройщиком
    def wired_case(name, due="150.00", refund="45.00", replacement="45.00", charge="1425.00", guest_hash="bbbb1111"):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=6 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=6 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] +
              ["t=150 kind=build_wired_rail role=guest", "t=240 kind=cut_wired_rail role=guest"])
        def wired(role, second, count, digest):
            return stamped(second, "LIVETEST-WIRED t=1 role={} count={} hash={}".format(role, count, digest))
        def wires(second, what, amount):
            return stamped(second, "LIVETEST-WIRES {}={} at=5,1,7 mode=1".format(what, amount))
        append_to(guest_log, [
            wired("guest", 195, 0, "aaaa1111"),
            stamped(200, "LIVETEST-WIRED-BUILD t=150 role=guest at=5,1,7 pieces=3 rails=975.00 wires=450.00 expected=1425.00"),
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind=build_wired_rail role=guest target=building:3@5,1,7 ok=1 reason=sent"),
            wired("guest", 205, 3, guest_hash),
            stamped(290, "LIVETEST-WIRED-REMOVE t=240 role=guest at=5,1,7 pieces=1 rails=97.50 wires=45.00 expected=142.50"),
            stamped(290, "LIVETEST-ACTION t=240 id=6 kind=cut_wired_rail role=guest target=building:3@5,1,7 ok=1 reason=sent"),
            wired("guest", 295, 2, "cccc1111")])
        append_to(host_log, [
            wired("host", 195, 0, "aaaa1111")] + [wires(201, "due", due)] * 3 + [
            stamped(201, "LIVETEST-TRACK-CHARGE host_price={} balance_after=1000.00".format(charge)),
            wired("host", 206, 3, "bbbb1111"),
            wires(291, "refund", refund), stamped(291, "LIVETEST-REFUND host_refund=142.50 balance_after=1000.00"),
            wires(291, "refund", refund), stamped(291, "LIVETEST-REFUND host_refund=142.50 balance_after=1000.00"),
            wires(291, "replacement", replacement),
            stamped(291, "LIVETEST-TRACK-CHARGE host_price=370.00 balance_after=1000.00"),
            wired("host", 296, 2, "cccc1111")])
        return case

    cases.append(("(а) рельсы гостя с электрификацией: деньги как у игры", wired_case("a-wired-pass"), (), 0, "ИТОГ: ПРОЙДЕН"))
    cases.append(("(а) рельсы гостя: лишнее за замену соседа печатается", wired_case("a-wired-note"), (), 0, "хост взял за неё 227.5"))
    cases.append(("(а) рельсы гостя: электрификация бесплатно", wired_case("a-wired-free", due="0.00", charge="975.00"), (), 1, "за электрификацию хост списал 0"))
    cases.append(("(а) рельсы гостя: доплата посчитана, но не списана", wired_case("a-wired-unpaid", charge="975.00"), (), 1, "всего хост списал 975"))
    cases.append(("(а) рельсы гостя: электрификация не возвращена", wired_case("a-wired-no-refund", refund="0.00", replacement="0.00"), (), 1, "за электрификацию хост списал 0"))
    cases.append(("(а) рельсы гостя: замена соседа взята за новую", wired_case("a-wired-replaced", replacement="150.00"), (), 1, "за электрификацию хост списал 60"))
    cases.append(("(а) рельсы гостя: у сторон разные", wired_case("a-wired-differs", guest_hash="dddd1111"), (), 1, "рельсы с электрификацией разные"))

    # авария: машина разбита у обеих сторон и лежит в одном месте; обломки убираются у обеих
    def wreck_case(name, kind="crash name=car", guest_at="7@100,1,200", host_after="7@100,1,200"):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] + ["t=150 kind={} role=host".format(kind)])
        append_to(host_log, [
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind={} role=host target=vehicle:7 ok=1 reason=ok".format(kind.split()[0])),
            stamped(201, "LIVETEST-WRECKS t=151 role=host count=1 at=" + host_after)])
        append_to(guest_log, [stamped(202, "LIVETEST-WRECKS t=152 role=guest count=1 at=" + guest_at)])
        return case

    cases.append(("(а) авария видна обеим сторонам", wreck_case("a-wreck-pass"), (), 0, "разбита у обеих сторон"))
    cases.append(("(а) авария: обломки у гостя в другом месте", wreck_case("a-wreck-apart", guest_at="7@100,1,223"), (), 1, "лежит у хоста"))
    cases.append(("(а) авария: гость о ней не узнал", wreck_case("a-wreck-lost", guest_at="-"), (), 1, "у гостя машина 7 не разбита"))
    cases.append(("(а) обломки убраны у обеих сторон", wreck_case("a-wreck-removed", "remove_wreck", "-", "-"), (), 0, "нет у обеих сторон"))
    cases.append(("(а) обломки у гостя остались", wreck_case("a-wreck-stays", "remove_wreck", host_after="-"), (), 1, "у гостя машина 7 не убрана"))

    # платный взрыв гостя: цена списана и хост его применил; земля после него одна
    def tool_case(name, charged="900.00", applied="TNTIntent APPLIED", ground="aaaa1111", mode="5"):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=7 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=7 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS]
              + ["t=150 kind=tnt_tool name={} role=guest".format(mode), "t=160 kind=tool_state role=guest", "t=210 kind=tool_state role=host"])
        def shot(role, number, digest):
            return stamped(210, "LIVETEST-TOOLSTATE id={} role={} center=1,1 ground={} color=1 roads=1 others=1 crossings=0".format(number, role, digest))
        append_to(guest_log, [
            stamped(200, "LIVETEST-TNTTOOL t=150 role=guest at=1,1,1 asked=5 radius=5 price=100.00 extraRoads=0 allowed=True why=- paid=True "
                         "before=1000.00 charged={} after=1000.00 ground=1".format(charged)),
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind=tnt_tool role=guest target=5 ok=1 reason=ok"),
            shot("guest", 6, "aaaa1111"), stamped(210, "LIVETEST-ACTION t=160 id=6 kind=tool_state role=guest target=? ok=1 reason=ok")])
        append_to(host_log, [
            stamped(201, "OP op=1 " + applied),
            shot("host", 7, ground), stamped(210, "LIVETEST-ACTION t=210 id=7 kind=tool_state role=host target=? ok=1 reason=ok")])
        return case

    cases.append(("(а) платный взрыв гостя", tool_case("a-tool-pass"), (), 0, "списано 100"))
    cases.append(("(а) платный взрыв: списано не то", tool_case("a-tool-price", charged="950.00"), (), 1, "цена 100, было 1000, стало 950"))
    cases.append(("(а) платный взрыв: хост его не применил", tool_case("a-tool-lost", applied="TNTIntent REJECTED"), (), 1, "у хоста нет «TNTIntent APPLIED»"))
    cases.append(("(а) платный взрыв с чужой ценой не отклонён", tool_case("a-tool-refuse", mode="refuse"), (), 1, "у хоста нет «TNT-DENIED»"))
    cases.append(("(а) после взрыва земля разная", tool_case("a-tool-ground", ground="bbbb1111"), (), 1, "у сторон разное — ground"))

    # вода 0.90: копание у берега обязано затопить клетку у обеих сторон одинаково
    def water_case(name, guest_wet=81, guest_hash="cccc1111"):
        case = clone(base, os.path.join(root, name))
        host_log = os.path.join(case, "host", "mp-20261201-010000-1.log")
        guest_log = os.path.join(case, "guest", "mp-20261201-010000-2.log")
        replace_in(host_log, "actions=4 role=host", "actions=5 role=host")
        replace_in(guest_log, "actions=4 role=guest", "actions=5 role=guest")
        write(os.path.join(case, "scenario.txt"),
              ["t={} kind={}".format(action[0], action[2]) for action in HOST_ACTIONS] + ["t=150 kind=water_dig role=guest"])
        def shore(role, second, wet, digest):
            return stamped(second, "LIVETEST-WATER t=1 role={} x=5 z=7 wet={} wetHash={} groundHash=1 surfaceHash=2 colorHash=3".format(
                role, wet, digest))
        append_to(guest_log, [
            shore("guest", 195, 80, "aaaa1111"),
            stamped(200, "LIVETEST-ACTION t=150 id=5 kind=water_dig role=guest target=water:5,8 ok=1 reason=sent"),
            shore("guest", 215, guest_wet, guest_hash)])
        append_to(host_log, [shore("host", 196, 80, "aaaa1111"), shore("host", 216, 81, "cccc1111")])
        return case

    cases.append(("(а) вода затекла в яму гостя у обеих сторон", water_case("a-water-pass"), (), 0, "ИТОГ: ПРОЙДЕН"))
    cases.append(("(а) вода у гостя не затекла", water_case("a-water-dry", guest_wet=80), (), 1, "у гостя вода не затекла"))
    cases.append(("(а) вода у гостя затекла не туда", water_case("a-water-other", guest_hash="dddd1111"), (), 1, "wetHash: хост"))

    broken = 0
    cycles = [("(е2) повторный вход без ошибок", (), ""),
              ("(е2) мод запущен дважды за одну загрузку", ("ModEntry initialized: x",), "ModEntry initialized 2"),
              ("(е2) данные мода из сейва не прочитаны", ("EXT read failed: x",), "EXT read failed")]
    for title, extra_lines, needle in cycles:
        failures = world_cycle_failures(extra_lines)
        ok = len(failures) == 1 and needle in failures[0] if needle else not failures
        broken += 0 if ok else 1
        print("{}  {}".format("OK " if ok else "СЛОМ", title))
    for title, switch, needle in (
            ("(е4) второй мир записан в свой файл", {}, ""),
            ("(е4) второй мир записан в файл первого — провал", {"second_file": "a.sav"}, "разные миры"),
            ("(е4) в сейве без данных мода компания не заведена — провал", {"company": False}, "COMPANY registry loaded")):
        failures = host_switch_failures(**switch)
        ok = len(failures) == 1 and needle in failures[0] if needle else not failures
        broken += 0 if ok else 1
        print("{}  {}".format("OK " if ok else "СЛОМ", title))
    for title, backup, needle in (
            ("(е5) возврат к копии: построенного после неё нет", {}, None),
            ("(е5) вернулся нынешний мир, а не копия — провал", {"after": 559}, "не мир из копии"),
            ("(е5) копия не возвращена — провал", {"restored": False}, "не возвращена")):
        failures = backup_failures(**backup)
        ok = len(failures) == 1 and needle in failures[0] if needle else not failures
        broken += 0 if ok else 1
        print("{}  {}".format("OK " if ok else "СЛОМ", title))
    orphan_cases = [
        ("(е3) сирота: A с оживлением, C без убранной копии", False, False, False, ""),
        ("(е3) сирота: B, мир C до оживления убирает копию", True, False, False, ""),
        ("(е3) сирота: ORPHAN-MISSED — провал", False, True, False, "ORPHAN-MISSED"),
        ("(е3) сирота: двойной ModEntry initialized — провал", True, False, True, "ModEntry initialized 2"),
    ]
    not_revived = orphan_cycle_failures(revived=False)
    ok = len(not_revived) == 1 and "оживлении" in not_revived[0]
    broken += 0 if ok else 1
    print("{}  (е3) сирота: менеджер не ожил — провал".format("OK " if ok else "СЛОМ"))
    for title, auto, missed, double, needle in orphan_cases:
        failures = orphan_cycle_failures(auto, missed, double)
        ok = (any(needle in failure for failure in failures) if needle else not failures)
        broken += 0 if ok else 1
        print("{}  {}".format("OK " if ok else "СЛОМ", title))
    for title, directory, extra, want_code, needle in cases:
        code, text = run_verdict(directory, extra)
        ok = code == want_code and needle in text
        if not ok:
            broken += 1
        print("{}  {}".format("OK " if ok else "СЛОМ", title))
        if not ok:
            print("    ждали exit={} и «{}», получили exit={}".format(want_code, needle, code))
            tail = [line for line in text.splitlines() if "ПРОВАЛ" in line or "ИТОГ" in line]
            for line in tail[:4]:
                print("    " + line.strip()[:200])
    shutil.rmtree(root, ignore_errors=True)
    print()
    print("Проверок оракула: {}, провалено: {}".format(len(cases) + len(cycles) + len(orphan_cases) + 4, broken))
    return 1 if broken else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.exit(main())

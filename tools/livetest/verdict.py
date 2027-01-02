"""Вердикт живого прогона: читает логи мода в папке прогона (host/, guest/), печатает сводку
и пишет её же в verdict.txt. Запуск: python verdict.py <папка прогона> | --last
Поздно вошедший гость (готов позже действия хоста): хост досылает ему историю своих
действий, снимки доставки ставятся уже после входа; суд (а) пишет «с миром при входе».
Вид без пробы цели так не судится — ПРОВАЛ (шаг сценария с таким видом ставится после входа всех гостей).
Чат: лента отправителя читается в журнале того гостя, что отправил. Курсоры: каждая пара
игроков прогона, в обе стороны.
Убийство и перезапуск процесса (rejoin.txt): суд (ж) — пауза ожидания хоста, её снятие после
возврата, вторая жизнь гостя, STATE-CHECK ok; цели действий хоста у вернувшегося гостя судятся
снимками «при входе» (проданное или снесённое хостом до возврата отсутствует правомерно).
kind probe судит наличие цели в мире стороны.
Несколько гостей (папки guest, guest2, ...): первый судится полностью и пишется в базу метрик,
остальные — теми же утверждениями по своим журналам, провалы помечены именем гостя.

Поверх сводки работает блок утверждений оракула (см. plans/02_active/AUTONOMY_PLAN.md, фаза 1):
он судит по контракту строк LIVETEST-SCRIPT / LIVETEST-ACTION / LIVETEST-STATE и умеет падать:
доставка действий хоста у гостя, равенство состояний сторон, краши, отсутствие строк.
Самопроверка: --expect <поле>=<значение> подменяет ожидаемое значение утверждения (буквально
или префиксом «not:») и обязана дать ПРОВАЛ с числами; --scenario <файл> задаёт файл
сценария вместо scenario.txt в папке прогона.

Код выхода: 1 — есть ПРОВАЛ (утверждения, краш, молчание) или РЕГРЕССИЯ скачков; 0 —
утверждения чисты (сами скачки — измеряемая метрика, не провал, пока в базе прошлых
сопоставимых прогонов). Каждый настоящий прогон дописывает строку замеров в
_livetest\\metrics.csv; регрессия судится медианой тех же сценария, режима камеры и режима
прогона. Синтетические пары самопроверки оракула живут в temp и базу не касаются.
"""
import math
import os
import re
import statistics
import sys

LIVETEST_ROOT = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))), "_livetest")
# Пары «имя=число» с ТОЧКОЙ как десятичным разделителем. Так читаются строки, где запятая не
# десятичная: сердцебиение LIVETEST: role= несёт координаты camera=vehicle:27@122,136 target=123,136
# (запятая разделяет элементы списка — x и z), а LIVETEST-STATE moneyTotal пишется инвариантной
# культурой. Здесь запятую в число не берём, иначе target=123,136 слился бы в одно число.
NUMBER = re.compile(r"([A-Za-z]+)=(-?\d+(?:\.\d+)?|INF|NaN)")
# Те же пары, но дробная часть может быть записана с ЗАПЯТОЙ: POS HEALTH(client) пишет float в локали
# машины (maxJump=53,7m, clockOffset=-44988,07ms, renderDelay=175,4306ms, lastProc=0,0ms). В этой
# строке запятая всегда десятичный разделитель — счётчики целые, разделителей разрядов и списков нет.
NUMBER_LOCALE = re.compile(r"([A-Za-z]+)=(-?\d+(?:[.,]\d+)?|INF|NaN)")

# ── контракт строк драйвера сценария (см. plans/02_active/AUTONOMY_PLAN.md, фаза 1) ──────────
# LIVETEST-SCRIPT: file=<имя> actions=<n> role=host|guest
# LIVETEST-ACTION t=<игровые секунды> id=<номер> kind=build_factory|build_road|build_rail|
#                 buy_vehicle|buy_train|assign_route|add_train_stops|demolish|loan|repay|sell_vehicle role=host|guest target=<id или x,y> ok=1|0 reason=<ключ>
# sell_vehicle role=guest — отдельная проверка запрета: гость зовёт продажу игры, патч блокирует
# (ok=0 reason=blocked_host_only), машина у гостя обязана остаться живой (probe found=1)
# LIVETEST-STATE t=<игровые секунды> trigger=<id действия либо beat> buildings=<n> routes=<n>
#                  vehicles=<n> vehiclesWithRoute=<n> companies=<n> moneyTotal=<число|INF> warehouseItems=<n>
#                  loans=<n>   (сумма LoanCount всех компаний: заём — единственное, что двигает это
#                  число, и он зеркалится MoneySync обеих сторон, поэтому поле сверяется строго)
#                  [probe=<цель действия> found=0|1 <детали>]   (проба машины несёт ещё tasks=<n> — длина
#                  расписания; проба переименовываемого здания несёт name=<имя> с подчёркиваниями вместо пробелов)
# LIVETEST-UI t=<игровые секунды> trigger=<id шага> window=<окно> <поля чтения> — шаги интерфейса
#                 (open_window: target= author=<бейдж «кто построил»> authorVisible=0|1 owner=
#                 ownerVisible=0|1 title=; chat/read_chat: lines=<число строк> chat=<«автор:текст|…»>).
#                 players_window: players=<имена участников через |>; показ имён курсоров —
#                 поле cursorNames=0|1 строки LIVETEST-CENSUS стороны
#                 Пишет та сторона, которой шаг назначен (role=); каждое значение — один токен
# Постройка гостем (BuilderTool.BuildGhost под патчем мода → BuildIntent): судится применением у
# хоста и последним снимком доставки гостя (judge_guest_build)
GUEST_BUILD_KINDS = ("build_factory", "build_depot", "build_road", "build_rail", "build_warehouse")
# какой операцией хост применяет постройку гостя: здание — намерение инструмента стройки,
# линия пути — подтверждение сборки кусков
GUEST_BUILD_APPLIED = {"build_factory": "BuildIntent", "build_depot": "BuildIntent", "build_warehouse": "BuildIntent",
                       "build_road": "TrackBuildConfirmed", "build_rail": "TrackBuildConfirmed"}
# после входа гостя столько секунд сценарий его расписаний не трогает: отправленное — эхо загрузки
JOIN_QUIET_SECONDS = 5.0
# строка применения у хоста не может быть раньше действия гостя; запас — на задержку записи журнала
APPLIED_GRACE = 2.0
# ниже таких кадров/с у стороны — машина была занята другим (03.12: другое шло на 7–17): только заметка,
# вердикт метрик не меняет — убирать ли такой прогон из базы, решает владелец
BUSY_FPS = 20
# Снос гостем: применённая хостом операция сноса — coop (оптимистичный DemolishConfirmed) или
# раздельный режим (запрос анализа, подтверждение плана); отказ хоста по любой из веток
GUEST_REMOVAL_APPLIED = re.compile(r"OP op=\d+ (DemolishConfirmed|RemovalAnalysisRequest|RemovalConfirm) APPLIED")
GUEST_REMOVAL_DENIED = re.compile(r"(DEMOLISH-DENIED|OWNERSHIP-DENIED demolish|PERM-DENIED DemolishConfirmed|REMOVAL-DENIED)")
# действия-состояния (сигнал, вкл/выкл, рецепт): мировых счётчиков не двигают, судятся пробой
# значения; мир гостя меняет только ответ хоста. Значение — тип команды гостя
STATE_KINDS = {"build_signal": "SignalSyncMsg", "remove_signal": "SignalSyncMsg",
               "mine_off": "MineEnabledIntent", "mine_on": "MineEnabledIntent",
               "device_off": "DeviceEnabledIntent", "device_on": "DeviceEnabledIntent",
               "recipe_clear": "DeviceRecipeIntent", "recipe_set": "DeviceRecipeIntent",
               "research_set": "LabResearchIntent", "warehouse_item": "StorageItemIntent",
               "contract_sign": "ContractIntent", "contract_end": "ContractIntent",
               "region_license": "RegionUnlockIntent", "own_route": "RouteEditIntent",
               "guest_refit": "VehicleUnitStorageIntent", "guest_replace": "ReplacementSettingsIntent",
               "guest_swap": "DeviceSwapIntent", "guest_unlink": "RouteUnlinkIntent",
               "guest_tow": "VehicleTowIntent", "guest_edit": "VehicleEditIntent", "guest_flip": "ConveyorFlipIntent", "guest_deposit": "DepositSlotIntent",
               "guest_electrify": "RailElectrificationIntent", "guest_filter": "FilterIntent",
               "guest_stop": "VehicleSetEnabledIntent", "guest_start": "VehicleSetEnabledIntent",
               "guest_link_off": "StorageLinkIntent", "guest_link_on": "StorageLinkIntent",
               "guest_fund": "CityFundIntent", "guest_hq": "HqUpgradeIntent",
               "guest_removal_ask": "RemovalAnalysisRequest", "guest_removal_cancel": "RemovalCancel",
               "guest_removal_confirm": "RemovalConfirm", "guest_removal_status": "RemovalStatusRequest"}
# Гость трогает чужое в раздельном режиме: хост обязан отказать. Значение — строка отказа хоста и
# found последнего снимка гостя (чужое здание стоит, чужая лаборатория не исследует выбранное)
FOREIGN_KINDS = {"foreign_demolish": (re.compile(r"REMOVAL-DENIED|OWNERSHIP-DENIED demolish"), 1),
                 "foreign_research": (re.compile(r"OWNERSHIP-DENIED lab research"), 0),
                 # сорванный контракт: хост закончил его раньше шага, новый под запретом
                 "contract_lapsed": (re.compile(r"CONTRACT \d+ ended \(unsatisfied\)"), 0),
                 "contract_banned": (re.compile(r"\(ContractIntent\) REJECTED by handler: contract_banned"), 0)}
# Виды, которые не двигают мировых счётчиков и судятся только пробой значения: хост меняет
# содержимое склада сам (команды гостя на содержимое склада нет), гость читает пробой.
# Без пробы судить доставку нечем — вердикт обязан на это падать
PROBE_ONLY_KINDS = {"storage_set", "contract_seed", "research_finish"}
# Хост отвечает на них после потока нового города: срок ожидания команды истекает раньше ответа.
# Ответ всё равно обязателен, а задержка печатается заметкой
SLOW_REPLY_KINDS = {"region_license"}
RENAME_UNKNOWN = re.compile(r"PENDING seq=\d+ \(RenameIntent\) -> UNKNOWN")
ACTION_KINDS = ("build_factory", "build_hq", "build_depot", "build_road", "build_rail", "buy_vehicle", "buy_train",
                "assign_route", "add_train_stops", "demolish", "build_signal", "remove_signal", "mine_off", "mine_on", "device_off", "device_on", "recipe_clear", "recipe_set", "storage_set", "switch_mode", "research_set", "foreign_demolish", "foreign_research", "rename", "loan", "repay", "sell_vehicle", "open_window", "chat", "read_chat",
                "build_crossing", "demolish_crossing", "stale_flip", "water_dig", "crash", "remove_wreck",
                "build_wired_rail", "cut_wired_rail", "demolish_wired_rail")
# Шаги переключения мира: не доставка действия хоста, а выход в меню / загрузка другого сейва.
WORLD_CONTROL_KINDS = {"to_menu", "load_save"}
# за сколько секунд пауза хоста обязана дойти до гостя: сообщение уходит сразу и повторяется раз в 3 секунды
PAUSE_WINDOW = 7.0
GUEST_TIME_RE = re.compile(r"Client applying TimeSync: TimeScale=([\d.,]+), ForcedPause=(True|False)")
# действия, которые есть только у хоста: у гостя им ответить нечем, доказательство — ok=1 хоста
HOST_LOCAL_KINDS = {"host_pause", "host_save", "grant", "report", "mods_window"}
# Тестовый взвод осиротевшего ModManager; с auto=... после сироты сопрограмма загружает ещё один мир.
ORPHAN_KINDS = {"orphan_manager"}
WORLD_CHECK_OK_RE = re.compile(
    r"WORLD-CHECK: мир как у хоста; земля: отличаются (\d+) из 441 точек.*?"
    r"построек (\d+), у хоста (\d+)")
COMPANY_LOADED_RE = re.compile(r"COMPANY registry loaded: (\d+) company\(ies\)")
STATE_FIELDS = ("buildings", "routes", "vehicles", "vehiclesWithRoute", "companies", "moneyTotal", "warehouseItems",
                "loans")
# Допуски равенства состояний сторон: счётчики мира — строго равны; деньги и склады живут своей
# экономикой на каждой стороне, поэтому их расхождение допустимо в пределах допуска.
# buildings: базовый допуск 0; фактически он поднимается до шага застройки хоста
# (адаптивно, см. tail_delta_buildings): города растут только на хосте, снимки идут
# раз в ~10 с, и постройка, поставленная хостом в слепом окне пары снимков, гостю ещё
# не доставлена. Допуск = самый большой шаг счётчика хоста между соседними снимками
# за BUILDINGS_NOISE_LOOKBACK секунд до пары. Здания действий сценария проверяются
# отдельно probes'ами в (а); допуск — слепое окно снимков, а не рассинхрон.
# Если в снимках есть trackedBuildings (синхронизируемое множество WorldZones),
# строго судится ОНО (с тем же адаптивным допуском по своему шагу хоста), а
# тотал buildings — только ЗАМЕТКА: город/природа растут асимметрично (после
# возврата убитого хоста гость держался выше хоста, цензус 20261203-021508;
# прогон hostkill 20261211: тотал +8 при сошедшихся зонах).
STATE_TOLERANCE = {"buildings": 0, "routes": 0, "vehicles": 0, "vehiclesWithRoute": 0,
                   "companies": 0, "moneyTotal": 1.0, "warehouseItems": 2, "loans": 0}
# Деньги и содержимое складов — не инвариант сторон: каждая половина сама считает свою экономику,
# а склады зависят от грузов в пути и от момента снимка. Их расхождение сверх допуска — ЗАМЕТКА,
# а не ПРОВАЛ (подменённое --expect поле снова становится строгим).
NOTE_FIELDS = {"moneyTotal", "warehouseItems"}
# Окно шага застройки хоста для допуска (б): соседние сдвиги счётчика зданий хоста
# считаются только в этом окне перед парой снимков — постройки старше уже в обоих снимках
BUILDINGS_NOISE_LOOKBACK_SECONDS = 60.0
# Окно доставки: действие хоста обязано отразиться у гостя не позже чем через столько секунд
# НАСТЕННОГО ВРЕМЕНИ (метка времени в обеих половинках журнала — часы процессов одной машины).
# Часы t в строках STATE/ACTION для этого не годятся: t отсчитывается от старта мира каждой
# стороны, а гость входит в мир на полминуты позже хоста.
DELIVERY_WINDOW = 30.0
# Архив отчёта собирается в фоне, а часы simgame бегут быстрее настоящих
REPORT_WINDOW = 120.0
# Настенная метка строки журнала Unity: «19:10:23.257 …» — секунды суток с миллисекундами
WALL = re.compile(r"^(\d{2}):(\d{2}):(\d{2})\.(\d{3})")


# Время суток первой строки самого раннего журнала прогона (set_day_epoch). Самый ранний — по дате в имени файла:
# сторона, запущенная заново после полуночи, пишет журнал с 00:03, и наименьшее время суток отправило бы
# весь вечер до полуночи в завтра. Часы журнала —
# время без даты: прогон через полночь начинал бы счёт заново, и строки после неё выглядели бы
# раньше всех (прогон 20261203-005001 пересёк полночь UTC: снимки конца второй жизни гостя
# попали в базу «до действия»). Метка меньше эпохи — уже следующие сутки.
_DAY_EPOCH = None


def wall_seconds(line):
    match = WALL.match(line.strip())
    if not match:
        return None
    hours, minutes, seconds, milliseconds = (int(part) for part in match.groups())
    value = hours * 3600 + minutes * 60 + seconds + milliseconds / 1000.0
    if _DAY_EPOCH is not None and value < _DAY_EPOCH:
        value += 86400
    return value


def set_day_epoch(run):
    """Эпоха суток прогона: время суток первой строки с меткой в самом раннем журнале всех ролей."""
    global _DAY_EPOCH
    earliest = None
    for role in ["host"] + guest_roles_of(run):
        for path in role_logs(os.path.join(run, role)):
            with open(path, encoding="utf-8", errors="replace") as handle:
                for line in handle:
                    match = WALL.match(line.strip())
                    if match:
                        hours, minutes, seconds, milliseconds = (int(part) for part in match.groups())
                        value = hours * 3600 + minutes * 60 + seconds + milliseconds / 1000.0
                        named = re.match(r"mp-(\d{8}-\d{6})", os.path.basename(path))
                        found = (named.group(1) if named else "", value)
                        earliest = found if earliest is None else min(earliest, found)
                        break
    _DAY_EPOCH = earliest[1] if earliest else None




def read_log(path):
    if not path:
        return []
    if not os.path.exists(path):
        # Прогон без лога — это находка вердикта, а не ошибка разбора: отсутствие строк
        # обнаруживают утверждения (б) и (г), здесь молчание тоже должно быть видно
        return []
    with open(path, encoding="utf-8", errors="replace") as handle:
        return handle.read().splitlines()


def find(lines, needle):
    return [line for line in lines if needle in line]


def counter_value(token):
    """Значение счётчика: число или договорённый символ (INF — бесконечный баланс компании в сейве).
    Дробная часть может быть записана с запятой — машина пишет float в своей локали (maxJump=53,7m);
    здесь запятая десятичный разделитель, поэтому меняем её на точку перед разбором."""
    if token == "INF":
        return float("inf")
    if token == "NaN":
        return float("nan")
    return float(token.replace(",", "."))


def same_counter(a, b):
    """Сверка двух значений счётчика, включая символы: INF равняется INF, NaN не равен ничему."""
    if a != a or b != b:
        return a != a and b != b
    if a == float("inf") or b == float("inf") or a == float("-inf") or b == float("-inf"):
        return a == b
    return abs(a - b) <= 1e-9


def last_counters(lines, marker):
    for line in reversed(lines):
        if marker in line:
            # POS HEALTH — единственный источник дробных счётчиков в локали машины, поэтому здесь
            # NUMBER_LOCALE (запятая — десятичный разделитель), а не NUMBER
            return {key: counter_value(value) for key, value in NUMBER_LOCALE.findall(line.split(marker, 1)[1])}
    return {}


def role_report(run, role):
    # журналы роли по времени: перезапущенный процесс пишет новый файл, жизни читаются вместе
    logs = role_logs(os.path.join(run, role))
    report = {"role": role, "log": logs[-1] if logs else None, "logs": logs}
    if not report["log"]:
        return report
    lines = []
    for path in logs:
        lines += read_log(path)
    report["lines"] = lines
    report["menu"] = find(lines, "LIVETEST: menu")[:1]
    report["world"] = bool(find(lines, "LIVETEST: world role"))
    report["speed"] = find(lines, "LIVETEST: world speed")[:1]
    report["ready"] = find(lines, "LIVETEST: guest ready")[:1]
    report["quit"] = bool(find(lines, "time is up"))
    fps = [int(match.group(1)) for beat in find(lines, "LIVETEST: role=") for match in [re.search(r"fps=(\d+)", beat)] if match]
    report["fps_min"] = min(fps) if fps else None
    report["fps_last"] = fps[-1] if fps else None
    report["joined"] = len(find(lines, "Client joining"))
    report["denied"] = sum(len(find(lines, marker)) for marker in ("JOIN-DENIED", "WHITELIST-DENIED", "STEAM-AUTH-DENIED"))
    report["errors"] = [line for line in lines if re.match(r"^\d\d:\d\d:\d\d\.\d+\s+ERROR", line)]
    report["pos"] = last_counters(lines, "POS HEALTH(client):")
    report["jumps"] = find(lines, "POS JUMP")
    # парк мира и камера из последнего сердцебиения: без них «пройденный» прогон неотличим
    # от мира без машин и от машины, которая весь прогон была вне кадра гостя
    beats = find(lines, "LIVETEST: role=")
    report["park"] = {}
    for beat in reversed(beats):
        park = {key: float(value) for key, value in NUMBER.findall(beat.split("LIVETEST: role=", 1)[1])}
        if "vehicles" in park:
            report["park"] = park
            break
    report["camera"] = bool(find(lines, "camera follows"))
    # пересоздания машин после входа и машины, потерявшие маршрут: пересоздание стирает у гостя
    # маршрут и состояния задач, поэтому это числа регресса, а не справка
    ready_at = next((i for i, line in enumerate(lines) if "guest ready" in line), 0)
    after_ready = lines[ready_at:] if ready_at else []
    report["respawns"] = sum(1 for line in after_ready if "VEHTRACE spawned id=" in line)
    report["routeLost"] = sum(1 for line in after_ready if "(tombstone)" in line)
    # «waiting for route sync» — штатное событие гонки полос (taskstate идёт
    # low-очередью, маршрут — приоритетной): кадр сохранён в _latest у гостя и
    # переприменяется по приходу расписания (ReapplyAfterScheduleChange).
    # Провалом считаем только НЕРАЗРЕШЁННЫЕ ожидания: после waiting для той же
    # машины не было ни RouteSync с ней в vehicles=[...], ни TASKTRACE apply.
    waiting = []
    for idx, line in enumerate(after_ready):
        m = re.search(r"vehicle (\d+) task index .*waiting for route sync", line)
        if m:
            waiting.append((idx, int(m.group(1))))
    unresolved = 0
    for idx, vid in waiting:
        resolved = False
        for line in after_ready[idx + 1:]:
            if "TASKTRACE apply v%d " % vid in line:
                resolved = True
                break
            m = re.search(r"RX RouteSync id=\S+ tasks=\d+ vehicles=\[([^\]]*)\]", line)
            if m and str(vid) in [v.strip() for v in m.group(1).split(",") if v.strip()]:
                resolved = True
                break
        if not resolved:
            unresolved += 1
    report["noRoute"] = unresolved
    report["noRouteWaiting"] = len(waiting)
    return report


def after_marker(line):
    return line.split("LIVETEST: ", 1)[1] if "LIVETEST: " in line else line


# ── разбор контракта драйвера сценария ───────────────────────────────────────────────────────

def parse_action(line):
    """LIVETEST-ACTION t=.. id=.. kind=.. role=.. target=.. ok=.. reason=.. → dict или None."""
    match = re.search(r"LIVETEST-ACTION\b(.*)$", line)
    if not match:
        return None
    fields = dict(re.findall(r"(\w+)=([^\s]+)", match.group(1)))
    if "id" not in fields or "kind" not in fields:
        return None
    action = {"id": int(fields["id"]), "kind": fields["kind"], "role": fields.get("role", ""),
              "target": fields.get("target", ""), "ok": fields.get("ok", ""),
              "reason": fields.get("reason", ""), "t": None, "wall": wall_seconds(line)}
    try:
        action["t"] = float(fields.get("t", ""))
    except ValueError:
        pass
    return action


def parse_state(line):
    """LIVETEST-STATE t=.. trigger=.. <счётчики> [probe=<цель> found=0|1 ..] → dict или None."""
    match = re.search(r"LIVETEST-STATE\b(.*)$", line)
    if not match:
        return None
    tail = match.group(1)
    # probe — текст пробы цели, не счётчик: counters сканируются по его голове, иначе
    # «vehicles=» из пробы маршрута перезалил бы мировой счётчик машин
    head_part, probe_sep, probe_part = tail.partition(" probe=")
    head = dict(re.findall(r"(\w+)=([^\s]+)", head_part))
    state = {"t": None, "trigger": head.get("trigger", ""), "counters": {}, "wall": wall_seconds(line), "probe": None}
    try:
        state["t"] = float(head.get("t", ""))
    except ValueError:
        pass
    for key, value in NUMBER.findall(head_part):
        if key not in ("t", "trigger"):
            state["counters"][key] = float(value)
    if probe_sep:
        probe_match = re.search(r"(\S+) found=([01])", probe_part)
        if probe_match:
            state["probe"] = {"target": probe_match.group(1), "found": int(probe_match.group(2))}
            # хвост линии пути — второй и третий кусок (probe2=, probe3=), та же форма;
            # пишут обе стороны, судится только когда хост видит хвост в своём снимке
            for extra in ("probe2", "probe3"):
                tail_match = re.search(r"\b{}=(\S+) found=([01])".format(extra), probe_part)
                if tail_match:
                    state[extra] = {"target": tail_match.group(1), "found": int(tail_match.group(2))}
            tasks_match = re.search(r"tasks=(\d+)", probe_part)
            if tasks_match:
                state["probe"]["tasks"] = int(tasks_match.group(1))
            # содержимое склада (storage_set): проба всегда пишет item= и count=; вердикт
            # сверяет числа независимо от found — found=1 без совпадения чисел не принимается
            item_match = re.search(r"\bitem=(-?\d+)", probe_part)
            if item_match:
                state["probe"]["item"] = int(item_match.group(1))
            count_match = re.search(r"\bcount=(\d+)", probe_part)
            if count_match:
                state["probe"]["count"] = int(count_match.group(1))
            name_match = re.search(r"name=(\S+)", probe_part)
            if name_match:
                # имя цели в пробе (переименовываемые здания): пробелы драйвер заменяет подчёркиванием
                state["probe"]["name"] = name_match.group(1)
    return state


TERRAIN_DIGEST_FIELDS = ("groundHash", "surfaceHash", "colorHash")
TERRAIN_PAIR_WALL_SECONDS = 15.0


def parse_terrain(line):
    """LIVETEST-TERRAIN t=.. role=.. x=.. z=.. groundHash=.. surfaceHash=.. colorHash=.. → dict."""
    match = re.search(r"LIVETEST-TERRAIN\b(.*)$", line)
    if not match:
        return None
    fields = dict(re.findall(r"(\w+)=([^\s]+)", match.group(1)))
    if not all(fields.get(key) for key in TERRAIN_DIGEST_FIELDS):
        return None
    terrain = {"role": fields.get("role", ""), "wall": wall_seconds(line)}
    try:
        terrain["t"] = float(fields.get("t", "0"))
    except ValueError:
        terrain["t"] = None
    for key in TERRAIN_DIGEST_FIELDS:
        terrain[key] = fields[key]
    return terrain


def nearest_terrain(lines, wall, tolerance):
    """Ближайший к wall замер рельефа среди строк стороны; None — вне допуска."""
    candidates = []
    for line in lines or []:
        terrain = parse_terrain(line)
        if terrain is not None and terrain.get("wall") is not None and wall is not None:
            distance = abs(terrain["wall"] - wall)
            if distance <= tolerance:
                candidates.append((distance, terrain))
    return min(candidates, key=lambda item: item[0])[1] if candidates else None


def parse_script_line(line):
    """LIVETEST-SCRIPT: file=.. actions=.. role=.. → dict или None."""
    match = re.search(r"LIVETEST-SCRIPT:\s*(.*)$", line)
    if not match:
        return None
    fields = dict(re.findall(r"(\w+)=([^\s]+)", match.group(1)))
    actions = None
    try:
        actions = int(fields.get("actions", ""))
    except ValueError:
        pass
    return {"file": fields.get("file", ""), "actions": actions, "role": fields.get("role", ""),
            "name": fields.get("name", "")}


# Строки диагностики снимков спроса города: хост пишет STATS-CITY-CAP при отправке снимка стороне,
# сторона — STATS-CITY-READ при чтении окна города (LiveTest.Active; вне живого теста строк нет)
CITY_STATS_LINE = re.compile(
    r"STATS-CITY-(?:CAP|READ): city=(\d+) item=(-?\d+) Count=(-?\d+(?:\.\d+)?) "
    r"Supply=(-?\d+(?:\.\d+)?) utc=")


def parse_city_stat(line):
    """Строка STATS-CITY-CAP/READ → dict {city, item, count, supply, wall} или None."""
    match = CITY_STATS_LINE.search(line)
    if not match:
        return None
    return {"city": match.group(1), "item": int(match.group(2)), "count": float(match.group(3)),
            "supply": float(match.group(4)), "wall": wall_seconds(line)}


def last_city_stat(stats, city_id, item, before):
    """Последняя строка STATS-CITY-CAP/READ города и товара с временем <= before; None — нет такой.
    Берётся строка, реально ушедшая стороне до её чтения, а не любая, совпавшая по значению."""
    found = None
    for entry in stats:
        if entry["city"] != city_id or entry["item"] != item or entry["wall"] is None or entry["wall"] > before:
            continue
        if found is None or entry["wall"] > found["wall"]:
            found = entry
    return found


def read_contract(lines):
    """Собирает из лога одной стороны: строки скрипта, действия (по id), состояния (по trigger)."""
    script = None
    actions = {}
    states = []
    reads = []
    city_caps = []
    city_reads = []
    for line in lines:
        if "LIVETEST-SCRIPT:" in line:
            parsed = parse_script_line(line)
            if parsed and script is None:
                script = parsed
        elif "LIVETEST-ACTION" in line:
            action = parse_action(line)
            if action:
                actions.setdefault(action["id"], []).append(action)
        elif "LIVETEST-STATE" in line:
            state = parse_state(line)
            if state:
                states.append(state)
        elif "LIVETEST-UI" in line:
            read = parse_ui(line)
            if read:
                reads.append(read)
        elif "STATS-CITY-CAP:" in line:
            stat = parse_city_stat(line)
            if stat:
                city_caps.append(stat)
        elif "STATS-CITY-READ:" in line:
            stat = parse_city_stat(line)
            if stat:
                city_reads.append(stat)
    by_trigger = {}
    for state in states:
        by_trigger.setdefault(state["trigger"], []).append(state)
    ui_by_trigger = {}
    for read in reads:
        ui_by_trigger.setdefault(read["trigger"], []).append(read)
    return {"script": script, "actions": actions, "states": states, "by_trigger": by_trigger,
            "ui": reads, "ui_by_trigger": ui_by_trigger, "city_caps": city_caps, "city_reads": city_reads}


def parse_scenario(path):
    """Файл сценария: строки «t=<сек> <kind> [target]», # — комментарий. Ожидания доставки."""
    steps = []
    with open(path, encoding="utf-8-sig", errors="replace") as handle:
        for raw in handle.read().splitlines():
            line = raw.split("#", 1)[0].strip()
            if not line:
                continue
            parts = line.split()
            head = dict(re.findall(r"(\w+)=([^\s]+)", line))
            right = next((key for key in head if key in RIGHT_KEYS), "")
            t = None
            try:
                t = float(head.get("t", ""))
            except ValueError:
                pass
            # Вид действия в файле сценария пишется как «kind=<вид>» (тот же формат, что читает
            # драйвер мода), но исторически допускалась и голая строка «t=<сек> <kind>»
            kind = head.get("kind") or next((p for p in parts if p in ACTION_KINDS), "")
            target = head.get("target") or head.get("x") or ""
            # role=guest: шаг исполняет гость намерением хосту; name= — ожидаемое имя для суждения
            # о переименовании (сценарные имена пишутся без пробелов: проба несёт их одним токеном)
            steps.append({"t": t, "kind": kind, "target": target,
                          "role": head.get("role", "host"), "name": head.get("name", ""),
                          "from": head.get("from", ""), "id": len(steps) + 1,
                          "life": int(head.get("life", "1") or 1),
                          "auto": head.get("auto", ""),
                          # expect= у пробы: 1 — цель в мире стороны есть, 0 — её там быть не должно;
                          # step= — номер действия хоста, чью цель читает проба (0 — цель по виду, from=)
                          "expect": int(head.get("expect", "1") or 1),
                          "step": int(head.get("step", "0") or 0),
                          # права: expect_refusal=<причина> — шаг гостя обязан окончиться этим
                          # отказом; <право>=on|off — тумблер хоста (вид rights)
                          "expect_refusal": head.get("expect_refusal", ""),
                          "right": right, "right_on": head.get(right, "") == "on" if right else None})
    return steps


def scenario_declares_no_actions(path):
    """Директива «livetest: actions=none» в комментарии сценария: действий нет
    намеренно (транспортное наблюдение). Признаётся вердиктом только вместе с
    пустым списком шагов — в сценарии с действиями директива инертна."""
    try:
        with open(path, encoding="utf-8-sig", errors="replace") as handle:
            return re.search(r"livetest:\s*actions=none", handle.read()) is not None
    except OSError:
        return False


def parse_storage_expectation(target):
    """Цель storage_set «storage:<ключ>/<itemId>/<count>» → (itemId, count) или None,
    если цель не несёт ожидаемые числа (драйвер сломан — сверять не с чем)."""
    if not target or not target.startswith("storage:"):
        return None
    parts = target.split("/")
    if len(parts) != 3:
        return None
    try:
        return int(parts[1]), int(parts[2])
    except ValueError:
        return None


def num(value):
    value = float(value)
    if value == float("inf") or value == float("-inf") or value != value:
        return "INF" if value == float("inf") else ("-INF" if value == float("-inf") else "NaN")
    text = "{:.4f}".format(value).rstrip("0").rstrip(".")
    return text if text else "0"


def signed(value):
    """Число со знаком: «+1», «-2», «0» — для строк ожиданий в отчёте."""
    value = float(value)
    return ("+" if value > 0 else "") + num(value)


# ── блок утверждений оракула ──────────────────────────────────────────────────────────────────

def judge_guest_ledger_action(step_id, step, guest, say, fail):
    """Гостевой заём или погашение: гость кликает кнопку окна бюджета в своём мире, сам чисел
    не меняет (патч Company_Borrow/Company_Repay превращает нажатие в намерение хосту). Хост
    проверяет лимиты, применяет их своей компании и LoanCount возвращается MoneySync'ом.
    Суд — сдвиг loans в снимках доставки у самого гостя: без подтверждения хоста число не
    сдвигается, поэтому совпавший сдвиг = полный оборот (намерение → применение → зеркало)."""
    kind = step["kind"]
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    if ok["kind"] != step["kind"]:
        fail("ПРОВАЛ (а): действие id={} — сценарий ждёт {}, гость записал {}".format(step_id, step["kind"], ok["kind"]))
        return
    want = EXPECTED_DELTA.get(kind, {}).get("loans")
    if want is None:
        fail("ПРОВАЛ (а): действие id={} {}: в EXPECTED_DELTA нет ожидаемого сдвига loans для {} — "
             "суждение доставки не определено".format(step_id, kind, kind))
        return
    states = [s for s in guest["by_trigger"].get(str(step_id), []) if s["counters"]]
    by_wall = ok.get("wall") is not None and any(s.get("wall") is not None for s in states)
    action_time = ok.get("wall") if by_wall else ok.get("t")
    base = latest_state_before(guest["states"], action_time, by_wall, exclude_trigger=str(step_id))
    if base.get("loans") is None:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет LIVETEST-STATE раньше момента действия с полем "
             "loans — изменение не с чем сверить (база отсутствует)".format(step_id, kind))
        return
    if not states:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет LIVETEST-STATE с trigger={} — возврат "
             "LoanCount после намерения сверить нечем".format(step_id, kind, step_id))
        return
    candidates = sorted((s for s in states if state_time(s, by_wall) is not None), key=lambda s: state_time(s, by_wall))
    in_window = [s for s in candidates if action_time is None or state_time(s, by_wall) <= action_time + DELIVERY_WINDOW]

    def loans_shift(state):
        value = state["counters"].get("loans")
        return None if value is None else value - base["loans"]

    passing = next((s for s in in_window if loans_shift(s) is not None and abs(loans_shift(s) - want) < 1e-9), None)
    if passing is None:
        votes = []
        for vote in (in_window or states)[:4]:
            shift = loans_shift(vote)
            value = vote["counters"].get("loans")
            vote_time = state_time(vote, by_wall)
            via = "через {:.1f} с".format(vote_time - action_time) if action_time is not None and vote_time is not None else "без времени"
            votes.append("loans {} (сдвиг {}, {})".format(
                num(value) if value is not None else "поля нет", signed(shift) if shift is not None else "-", via))
        fail("ПРОВАЛ (а): действие id={} {}: заём не доставлен гостю (ожидался сдвиг loans {}) — "
             "хост не применил намерение или MoneySync не вернул число; снимки гостя: {}".format(
                 step_id, kind, signed(want), "; ".join(votes)))
        return
    arrive_time = state_time(passing, by_wall)
    delay = "{:.1f} с".format(arrive_time - action_time) if action_time is not None and arrive_time is not None else "нет времени"
    say("  ok id={} {}: гость нажал {} (t={}), loans {}→{} через {} — хост применил намерение, "
        "MoneySync вернул число гостю".format(
            step_id, kind, "BorrowButton" if kind == "loan" else "RepayButton",
            num(ok.get("t") or 0), num(base["loans"]), num(passing["counters"]["loans"]), delay))


def judge_guest_refusal(step_id, step, guest, say, fail):
    """Продача машины гостем судится как проверка запрета, а не доставки: sell-интента в протоколе
    нет, и патч VehicleDepot_SellVehicle_Patch обязан блокировать путь игры на клиенте (иначе
    продажа убрала бы машину только из мира гостя). Ожидание: гость записал видимый отказ
    (ok=0, reason=blocked_host_only) и цель осталась живой в его пробе (found=1)."""
    kind = step["kind"]
    actions = guest["actions"].get(step_id, [])
    if not actions:
        fail("ПРОВАЛ (а): действие id={} {}: гость не записал ни одной LIVETEST-ACTION — "
             "ожидался видимый отказ blocked_host_only, а в логе молчание".format(step_id, kind))
        return
    sold = next((a for a in actions if a.get("ok") == "1"), None)
    if sold is not None:
        fail("ПРОВАЛ (а): действие id={} {}: гость продал машину локально (ok=1) — блокировка "
             "клиентской продажи не сработала, машина исчезла в мире гостя при живом хосте".format(
                 step_id, kind))
        return
    refused = next((a for a in actions if a.get("reason") == "blocked_host_only"), None)
    if refused is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: отказа blocked_host_only нет — причины: {} "
             "(гость не нашёл машину или депо: его мир не совпадает с хостовым, либо сам путь "
             "продажи не доходит до патча-запрета)".format(step_id, kind, reasons))
        return
    target = (refused.get("target") or "").strip()
    states = guest["by_trigger"].get(str(step_id), [])
    votes = [s for s in states if s.get("probe") and s["probe"]["target"] == target]
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимка с пробой цели {} — что машина "
             "осталась живой, судить нечем".format(step_id, kind, target or "?"))
        return
    alive = next((s for s in votes if s["probe"]["found"] == 1), None)
    if alive is None:
        fail("ПРОВАЛ (а): действие id={} {}: гость объявил отказ, но цель {} в его мире исчезла "
             "(found=0) — машина удалена без хоста".format(step_id, kind, target))
        return
    say("  ok id={} {}: гость попытался продать (t={}), игра на клиенте заблокировала путь "
        "(blocked_host_only — sell-интента в протоколе нет), цель {} у гостя цела (found=1) — "
        "запрет работает, мир гостя не изменён".format(
            step_id, kind, num(refused.get("t") or 0), target))


def judge_guest_build(step_id, step, guest, host_lines, say, fail):
    """Постройка гостем: гость ведёт настоящий инструмент стройки, мод у клиента превращает
    BuildGhost в намерение хосту (BuilderTool_BuildGhost_Patch), локально гость не строит.
    Суд — два свидетеля из разных журналов: хост записал применение чужой постройки
    (OP op=N BuildIntent APPLIED не раньше строки действия гостя) и в ПОСЛЕДНЕМ снимке
    доставки гостя цель есть (found=1) — без подтверждения хоста гость её у себя не получит."""
    kind = step["kind"]
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    if ok["kind"] != step["kind"]:
        fail("ПРОВАЛ (а): действие id={} — сценарий ждёт {}, гость записал {}".format(step_id, step["kind"], ok["kind"]))
        return
    target = (ok.get("target") or "").strip()
    if not target or target == "?":
        fail("ПРОВАЛ (а): действие id={} {}: гость не назвал цель постройки (target={}) — доставку судить нечем".format(
            step_id, kind, target or "?"))
        return
    applied = [line for line in (host_lines or [])
                if re.search(r"OP op=\d+ {} APPLIED".format(GUEST_BUILD_APPLIED.get(kind, "BuildIntent")), line)]
    action_wall = ok.get("wall")
    if action_wall is not None:
        applied = [line for line in applied if (wall_seconds(line) or 0.0) >= action_wall - APPLIED_GRACE]
    if not applied:
        fail("ПРОВАЛ (а): действие id={} {}: хост не записал применение намерения — нет строки "
             "OP op=N {} APPLIED после действия гостя: намерение не дошло или отклонено".format(
                 step_id, kind, GUEST_BUILD_APPLIED.get(kind, "BuildIntent")))
        return
    states = guest["by_trigger"].get(str(step_id), [])
    votes = [s for s in states if s.get("probe") and s["probe"]["target"] == target]
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимков доставки с пробой цели {} — появление "
             "цели в мире гостя судить нечем".format(step_id, kind, target))
        return
    if votes[-1]["probe"]["found"] != 1:
        shown = ["found={} (t={})".format(vote["probe"]["found"], num(vote.get("t") or 0)) for vote in votes[:4]]
        fail("ПРОВАЛ (а): действие id={} {}: в последнем снимке доставки цели нет у гостя — подтверждение "
             "хоста не дошло или постройка в мире гостя не удержалась; цель {}; пробы: {}".format(
                 step_id, kind, target, "; ".join(shown)))
        return
    # линия пути — батч: второй и третий кусок обязаны быть в том же последнем снимке
    if kind in TRACK_LINE_KINDS:
        tails = [votes[-1].get(extra, {}).get("found") for extra in ("probe2", "probe3")]
        if tails != [1, 1]:
            fail("ПРОВАЛ (а): действие id={} {}: линия у гостя не целиком — в последнем снимке доставки "
                 "probe2={}, probe3={} (первый кусок найден); батч дошёл не весь либо кусок не удержался".format(
                 step_id, kind, tails[0], tails[1]))
            return
    if kind in TRACK_LINE_KINDS:
        # куски пути у клиента встают оптимистично, сразу — «через 0,0 с» не говорит о доставке;
        # доставку линии доказывают строка применения у хоста и три куска в последнем снимке
        say("  ok id={} {}: гость построил линию {} (t={}), хост применил {}, все три куска на месте в последнем снимке гостя".format(
            step_id, kind, target, num(ok.get("t") or 0), GUEST_BUILD_APPLIED.get(kind, "BuildIntent")))
        return
    first = next((s for s in votes if s["probe"]["found"] == 1), votes[-1])
    if first.get("t") is not None and ok.get("t") is not None:
        delay = "{:.1f} с".format(first["t"] - ok["t"])
    else:
        delay = "нет времени"
    say("  ok id={} {}: гость построил {} (t={}), хост применил {}, цель появилась у гостя через {}".format(
        step_id, kind, target, num(ok.get("t") or 0),
        GUEST_BUILD_APPLIED.get(kind, "BuildIntent"), delay))


def judge_guest_demolish(step_id, step, guest, host_lines, host, say, fail):
    """Снос гостем: гость вызывает Building.Remove, дальше ведёт мод — в coop клиент сносит
    оптимистично и шлёт хосту DemolishConfirmed, в раздельном режиме локальный снос заблокирован
    и сносит сам хост (запрос анализа или подтверждение плана). Судят два свидетеля из разных
    журналов: хост записал применённую операцию сноса (OP op=N … APPLIED) не раньше действия
    гостя, и в ПОСЛЕДНЕМ снимке доставки гостя цели нет (found=0) — при отказе хоста здание
    возвращается гостю ресинком. Цель, снесённая самим хостом (его шаг по той же цели),
    не считается."""
    kind = step["kind"]
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    if ok["kind"] != step["kind"]:
        fail("ПРОВАЛ (а): действие id={} — сценарий ждёт {}, гость записал {}".format(step_id, step["kind"], ok["kind"]))
        return
    target = (ok.get("target") or "").strip()
    if not target or target == "?":
        fail("ПРОВАЛ (а): действие id={} {}: гость не назвал цель сноса (target={}) — доставку судить нечем".format(
            step_id, kind, target or "?"))
        return
    lines = host_lines or []
    action_wall = ok.get("wall")

    def after_action(line):
        at = wall_seconds(line)
        return at is not None and (action_wall is None or at >= action_wall - APPLIED_GRACE)

    applied = [line for line in lines if GUEST_REMOVAL_APPLIED.search(line) and after_action(line)]
    denied = [line for line in lines if GUEST_REMOVAL_DENIED.search(line) and after_action(line)]
    if not applied:
        fail("ПРОВАЛ (а): действие id={} {}: хост не записал применение сноса — нет строки OP op=N DemolishConfirmed "
             "APPLIED после действия гостя: запрос не дошёл или отклонён{}".format(
                 step_id, kind, ("; отказ хоста: " + denied[0].strip()[:160]) if denied else ""))
        return
    states = guest["by_trigger"].get(str(step_id), [])
    votes = [s for s in states if s.get("probe") and s["probe"]["target"] == target]
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимков доставки с пробой цели {} — исчезновение "
             "цели в мире гостя судить нечем".format(step_id, kind, target))
        return
    if votes[-1]["probe"]["found"] != 0:
        shown = ["found={} (t={})".format(vote["probe"]["found"], num(vote.get("t") or 0)) for vote in votes[:4]]
        if denied:
            fail("ПРОВАЛ (а): действие id={} {}: хост отказал снос ({}), здание вернулось к гостю — цель {}; "
                 "пробы: {}".format(step_id, kind, denied[0].strip()[:160], target, "; ".join(shown)))
            return
        fail("ПРОВАЛ (а): действие id={} {}: в последнем снимке доставки цель всё ещё у гостя — подтверждение "
             "хоста не дошло или снос отменён; цель {}; пробы: {}".format(step_id, kind, target, "; ".join(shown)))
        return
    last_wall = votes[-1].get("wall")
    own = removed_by(host, target, last_wall, last_wall is not None) if host else None
    if own is not None:
        fail("ПРОВАЛ (а): действие id={} {}: цель {} снёс сам хост (шаг id={}) — снос гостя не доказан".format(
            step_id, kind, target, own))
        return
    applied_wall = wall_seconds(applied[0])
    if applied_wall is not None and action_wall is not None:
        delay = "{:.1f} с".format(applied_wall - action_wall)
    else:
        delay = "нет времени"
    say("  ok id={} {}: гость снёс {} (t={}), хост применил снос через {} после действия гостя, "
        "в последнем снимке доставки цели у гостя нет".format(
            step_id, kind, target, num(ok.get("t") or 0), delay))


def judge_guest_right_refusal(step_id, step, guest, host_lines, guest_lines, others, say, fail):
    """Шаг гостя с expect_refusal=<причина>: право отобрано хостом, действие обязано окончиться
    видимым отказом. Свидетели: гость записал ok=0 ровно с этой причиной; у хоста нет применённой
    операции этого действия — строка применения ищется от действия гостя до ближайшего следующего
    действия любого гостя (строки применения не несут номера шага: позже гость строит снова);
    в журнале гостя в том же окне есть отказ права (PERM-DENIED); показанный игроку текст
    уведомления записан (LIVETEST-UI window=Notification) и в нём нет буквального {0}; в последнем
    снимке доставки гостя цели нет. Вид без известной строки применения не судится — провал."""
    kind = step["kind"]
    want = step["expect_refusal"]
    actions = guest["actions"].get(step_id, [])
    done = next((a for a in actions if a.get("ok") == "1"), None)
    if done is not None:
        fail("ПРОВАЛ (а): действие id={} {}: гость выполнил действие без права (ok=1, reason={}) — "
             "отказ не сработал".format(step_id, kind, done.get("reason")))
        return
    refused = next((a for a in actions if a.get("reason") == want), None)
    if refused is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ожидаемого отказа «{}» — причины: {}".format(
            step_id, kind, want, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    applied_type = GUEST_BUILD_APPLIED.get(kind)
    if kind != "demolish" and not applied_type:
        fail("ПРОВАЛ (а): действие id={} {}: expect_refusal для вида {} не поддерживается — нет строки "
             "применения, по которой судится «хост ничего не применял»".format(step_id, kind, kind))
        return
    action_wall = refused.get("wall")
    if action_wall is None:
        fail("ПРОВАЛ (а): действие id={} {}: у строки действия гостя нет времени — окно отказа не "
             "построить".format(step_id, kind))
        return

    # окно отказа: от действия гостя до ближайшего следующего действия любого гостя
    ends = []
    for lines in [guest_lines or []] + list(others or []):
        later = [at for at in (wall_seconds(line) for line in lines if "LIVETEST-ACTION" in line)
                 if at is not None and at > action_wall]
        if later:
            ends.append(min(later))
    window_end = min(ends) if ends else None

    def in_window(line):
        at = wall_seconds(line)
        return at is not None and at >= action_wall - APPLIED_GRACE and (window_end is None or at < window_end)

    pattern = GUEST_REMOVAL_APPLIED if kind == "demolish" else re.compile(r"OP op=\d+ {} APPLIED".format(applied_type))
    applied = [line for line in (host_lines or []) if pattern.search(line) and in_window(line)]
    if applied:
        fail("ПРОВАЛ (а): действие id={} {}: хост применил операцию гостя без права — отказ был только "
             "на клиенте: {}".format(step_id, kind, applied[0].strip()[:160]))
        return
    denied = [line for line in (guest_lines or []) if "PERM-DENIED" in line and in_window(line)]
    if not denied:
        fail("ПРОВАЛ (а): действие id={} {}: в журнале гостя нет отказа права (PERM-DENIED) у действия — "
             "отказ не по правам, а по другой причине".format(step_id, kind))
        return
    note = ui_read(guest, str(step_id))
    note_text = note["fields"].get("note", "") if note else ""
    if note is None or note["fields"].get("window") != "Notification":
        fail("ПРОВАЛ (а): действие id={} {}: гость не записал показанный текст отказа — строки LIVETEST-UI "
             "window=Notification с trigger={} нет".format(step_id, kind, step_id))
        return
    if note_text in ("", "-", "unreadable"):
        fail("ПРОВАЛ (а): действие id={} {}: уведомление об отказе игроку не показано (note={}) — отказ "
             "виден только в журнале".format(step_id, kind, note_text or "-"))
        return
    if "{0}" in note_text:
        fail("ПРОВАЛ (а): действие id={} {}: в показанном тексте отказа остался буквальный {{0}}: {}".format(
            step_id, kind, note_text))
        return
    target = (refused.get("target") or "").strip()
    votes = [s for s in guest["by_trigger"].get(str(step_id), [])
             if s.get("probe") and s["probe"]["target"] == target] if target else []
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимков доставки с пробой цели {} — «цель не "
             "появилась» судить нечем".format(step_id, kind, target or "?"))
        return
    if votes[-1]["probe"]["found"] != 0:
        fail("ПРОВАЛ (а): действие id={} {}: цель {} появилась у гостя без права — {}".format(
            step_id, kind, target, "в последнем снимке она есть"))
        return
    say("  ok id={} {}: гость без права получил отказ «{}» (t={}), игроку показано: «{}»; хост ничего не "
        "применял, цель {} у гостя не появилась".format(
            step_id, kind, want, num(refused.get("t") or 0), note_text.replace("_", " "), target))


def judge_rights_read(step, read, label, say, fail):
    """rights: хост нажал тумблер права в закладке «Права» окна «Игроки». Строка LIVETEST-UI
    стороны обязана назвать то же право, нажатие (clicked=1) и значение, равное заказанному."""
    fields = read["fields"]
    right = step.get("right") or ""
    want = "1" if step.get("right_on") else "0"
    if fields.get("rights", "") != right:
        fail("ПРОВАЛ (е): шаг id={} rights: {} записал право «{}», сценарий ждёт «{}»".format(
            step["id"], label, fields.get("rights") or "-", right or "-"))
        return
    if fields.get("clicked") != "1":
        fail("ПРОВАЛ (е): шаг id={} rights: {} не нашёл тумблер права «{}» в окне «Игроки» — кнопка "
             "не нажата".format(step["id"], label, right))
        return
    if fields.get("value") != want:
        fail("ПРОВАЛ (е): шаг id={} rights: {} нажал тумблер «{}», но право осталось {} (ждали {})".format(
            step["id"], label, right, "вкл" if fields.get("value") == "1" else "выкл", "вкл" if want == "1" else "выкл"))
        return
    say("  ok id={} rights: {} переключил право «{}» на {} тумблером окна «Игроки»".format(
        step["id"], label, right, "вкл" if want == "1" else "выкл"))


def parse_pop_number(text):
    """Текст населения из окна города → целое число или None. Формат игры — Nicify «N0» текущей
    локали: тысячи разделены («2 215», «2,215»; UiToken меняет пробелы и неразрывные пробелы на
    «_»). Разделители разрядов (пробелы, узкие/неразрывные пробелы, подчёркивание, запятая) и
    суффиксы сокращений (K/M — тысяча/миллион) снимаются; точка как разделитель разрядов не
    принимается — в формате «N0» её нет. Что числом не является (например, подпись статуса вместо
    значения — «CITY») — None, и вердикт обязан на это падать."""
    if not text:
        return None
    cleaned = text.strip()
    multiplier = 1
    if cleaned and cleaned[-1] in "kKmM":
        multiplier = 1000 if cleaned[-1] in "kK" else 1000000
        cleaned = cleaned[:-1]
    cleaned = re.sub(r"[,\u00a0\u202f_\s]", "", cleaned)
    if not re.fullmatch(r"\d+", cleaned):
        return None
    return int(cleaned) * multiplier


def parse_city_read(read):
    """Строка LIVETEST-UI window=CityWindow → dict: name, pop («подпись:значение»), pop_number
    (значение pop как число или None, если это не число), pop_model (число населения из мира
    стороны), demands {актив товара: величины и тексты карточки}; None — не то окно."""
    fields = read["fields"]
    if fields.get("window") != "CityWindow":
        return None
    pop_label, _, pop_value = fields.get("pop", "").partition(":")
    demands = {}
    for token in fields.get("demands", "").split("|"):
        parts = token.split(":")
        if len(parts) != 11:
            continue
        try:
            demands[int(parts[0])] = {"level": int(parts[1]), "price": float(parts[2]), "supply": float(parts[3]),
                                      "demand": float(parts[4]), "count": float(parts[5]), "name": parts[6],
                                      "priceText": parts[7], "levelText": parts[8], "consumedText": parts[9],
                                      "storageText": parts[10]}
        except ValueError:
            continue
    try:
        pop_model = int(fields.get("popModel", ""))
    except ValueError:
        pop_model = None
    return {"wall": read["wall"], "name": fields.get("name", ""), "pop": fields.get("pop", ""),
            "pop_label": pop_label, "pop_value": pop_value, "pop_number": parse_pop_number(pop_value),
            "pop_model": pop_model, "demands": demands}


def judge_city_read(step, read, host, side, label, say, fail):
    """city_window: окно города у стороны шага. Чтение ХОСТА — материал: строка обязана нести
    население и непустой спрос с текстами карточек; значение pop у любой стороны обязано быть
    числом, равным popModel этой стороны (в окне показана не численность — ПРОВАЛ). Чтение ГОСТЯ судится против двух чтений хоста —
    до и после него по времени: население равно строго одному из них (оно уезжает гостю счётчиком
    каждые 5 с и меняется шагами); уровень спроса равен одному из двух, а цена, поставка и спрос
    лежат внутри вилки между чтениями хоста — ширину вилки задают моменты шагов хоста в сценарии.
    Число (count) вилкой НЕ судится: между чтениями хоста оно убегает вместе с экономикой мира,
    а гость получает ровно тот снимок, который хост ему отправил, — STATS-CITY-READ гостя и число
    в его окне обязаны точно равняться строке STATS-CITY-CAP хоста, реально ушедшей гостю до его
    чтения; нет строки снимка или строки чтения — ПРОВАЛ. Названия товаров равны, тексты карточек
    записаны на обеих сторонах: числа взяты из мира стороны, тексты доказывают, что игрок их видит."""
    step_id = step["id"]
    own = parse_city_read(read)
    if own is None:
        fail("ПРОВАЛ (е): шаг id={} city_window: {} записал чтение другого окна ({})".format(
            step_id, label, read["fields"].get("window", "?")))
        return
    if own["pop_model"] is None or own["pop_value"] in ("", "-") or not own["demands"]:
        fail("ПРОВАЛ (е): шаг id={} city_window: {} не записал население и спрос окна города "
             "(pop={} popModel={} товаров {})"
             .format(step_id, label, own["pop"] or "-", own["pop_model"], len(own["demands"])))
        return
    if own["pop_number"] is None or own["pop_number"] != own["pop_model"]:
        fail("ПРОВАЛ (е): шаг id={} city_window: {} текст населения «{}» — не число или не равно "
             "popModel={} (в окно показана не численность населения: вместо значения — подпись или "
             "иное число)"
             .format(step_id, label, own["pop"] or "-", own["pop_model"]))
        return
    unread = sorted(asset for asset, demand in own["demands"].items()
                    if any(demand[key] in ("", "-") for key in CITY_TEXT_KEYS))
    if unread:
        fail("ПРОВАЛ (е): шаг id={} city_window: {} в карточках спроса не прочитаны тексты — товары {}".format(
            step_id, label, ", ".join(str(asset) for asset in unread)))
        return
    if not label.startswith("гость"):
        say("  ok id={} city_window: {} записал окно города «{}»: население {}, товаров спроса {}".format(
            step_id, label, own["name"].replace("_", " "), own["pop_value"], len(own["demands"])))
        return
    readings = [item for item in (parse_city_read(entry) for entry in host["ui"]) if item and item["pop_model"] is not None]
    before = [item for item in readings if item["wall"] is not None and own["wall"] is not None and item["wall"] <= own["wall"]]
    after = [item for item in readings if item["wall"] is not None and own["wall"] is not None and item["wall"] >= own["wall"]]
    if not before or not after:
        fail("ПРОВАЛ (е): шаг id={} city_window: у хоста нет чтения окна {} чтения гостя — вилку не "
             "построить: хост читает окно до и после шага гостя".format(step_id, "до" if not before else "после"))
        return
    first, last = before[-1], after[0]
    if own["name"] != first["name"]:
        fail("ПРОВАЛ (е): шаг id={} city_window: стороны открыли разные города — гость «{}», хост «{}»".format(
            step_id, own["name"].replace("_", " "), first["name"].replace("_", " ")))
        return
    if own["pop_model"] not in (first["pop_model"], last["pop_model"]):
        fail("ПРОВАЛ (е): шаг id={} city_window: население у гостя {}, у хоста {} до чтения гостя и {} "
             "после — не равно строго ни одному из них".format(
                 step_id, own["pop_model"], first["pop_model"], last["pop_model"]))
        return
    host_pop = first["pop"] if own["pop_model"] == first["pop_model"] else last["pop"]
    if own["pop"] != host_pop:
        fail("ПРОВАЛ (е): шаг id={} city_window: текст населения в окне гостя «{}», в окне хоста «{}» при "
             "равном числе {}".format(step_id, own["pop"], host_pop, own["pop_model"]))
        return
    if set(own["demands"]) != set(first["demands"]) or set(own["demands"]) != set(last["demands"]):
        fail("ПРОВАЛ (е): шаг id={} city_window: набор товаров спроса различается — гость {}, хост {} / {}".format(
            step_id, sorted(own["demands"]), sorted(first["demands"]), sorted(last["demands"])))
        return
    prefix, _, city_id = (read["fields"].get("target") or "").partition(":")
    if prefix != "city" or not city_id:
        fail("ПРОВАЛ (е): шаг id={} city_window: из чтения {} не определить город (target={}) — "
             "снимок хоста, ушедший гостю, не найти".format(step_id, label, read["fields"].get("target", "-")))
        return
    read_wall = own["wall"]
    if read_wall is None:
        fail("ПРОВАЛ (е): шаг id={} city_window: у чтения {} нет времени — судить, успел ли снимок хоста "
             "уйти до чтения, нечем".format(step_id, label))
        return
    for asset in sorted(own["demands"]):
        mine, low, high = own["demands"][asset], first["demands"][asset], last["demands"][asset]
        if mine["level"] not in (low["level"], high["level"]):
            fail("ПРОВАЛ (е): шаг id={} city_window: уровень спроса товара {} у гостя {}, у хоста {} до "
                 "чтения гостя и {} после".format(step_id, asset, mine["level"], low["level"], high["level"]))
            return
        for key in CITY_FORK_KEYS:
            if not min(low[key], high[key]) <= mine[key] <= max(low[key], high[key]):
                fail("ПРОВАЛ (е): шаг id={} city_window: {} спроса товара {} у гостя {}, у хоста от {} до {} — "
                     "вне вилки чтений".format(step_id, key, asset, num(mine[key]), num(low[key]), num(high[key])))
                return
        if mine["name"] != low["name"]:
            fail("ПРОВАЛ (е): шаг id={} city_window: товар {} в окне гостя назван «{}», в окне хоста «{}»".format(
                step_id, asset, mine["name"], low["name"]))
            return
        # число — не вилка: гость получает ровно снимок хоста, ушедший до его чтения; и модель,
        # и окно читают одно поле, но окно судится как показанное игроку, а модель — как доставленное
        rd = last_city_stat(side["city_reads"], city_id, asset, read_wall)
        if rd is None:
            fail("ПРОВАЛ (е): шаг id={} city_window: у {} нет строки STATS-CITY-READ города {} товара {} — "
                 "модель города не прочитана".format(step_id, genitive(label), city_id, asset))
            return
        cap = last_city_stat(host["city_caps"], city_id, asset, read_wall)
        if cap is None:
            fail("ПРОВАЛ (е): шаг id={} city_window: хост не слал до чтения снимка STATS-CITY-CAP города {} "
                 "товара {} — сравнивать число нечем".format(step_id, city_id, asset))
            return
        if rd["count"] != cap["count"]:
            fail("ПРОВАЛ (е): шаг id={} city_window: число товара {} в STATS-CITY-READ города {} — {}, в "
                 "снимке STATS-CITY-CAP хоста — {}: не равно".format(
                 step_id, asset, city_id, num(rd["count"]), num(cap["count"])))
            return
        if mine["count"] != cap["count"]:
            fail("ПРОВАЛ (е): шаг id={} city_window: число товара {} в окне {} — {}, в снимке STATS-CITY-CAP "
                 "хоста — {}: игроку показано не то, что прислал хост".format(
                 step_id, asset, label, num(mine["count"]), num(cap["count"])))
            return
    say("  ok id={} city_window: гость видит город «{}» как хост: население {} (равно строго), число {} "
        "товаров спроса точно равно снимку STATS-CITY-CAP хоста, ушедшему до чтения, цена/поставка/спрос "
        "внутри вилки чтений хоста шириной {:.0f} с".format(
            step_id, own["name"].replace("_", " "), own["pop_value"], len(own["demands"]),
            (last["wall"] or 0.0) - (first["wall"] or 0.0)))


def judge_guest_foreign(step_id, step, guest, host_lines, say, fail):
    """Гость трогает чужое: запрос ушёл (ok=1), хост записал отказ не раньше него, и в последнем
    снимке доставки гостя чужое осталось прежним. Без строки отказа суд невозможен: «ничего не
    изменилось» выглядит так же, как потерянный запрос."""
    kind = step["kind"]
    denied_pattern, want = FOREIGN_KINDS[kind]
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == kind), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не отправил запрос — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    target = (ok.get("target") or "").strip()
    action_wall = ok.get("wall")
    denied = [line for line in host_lines or [] if denied_pattern.search(line)
              and (kind == "contract_lapsed" or action_wall is None or (wall_seconds(line) or 0.0) >= action_wall - APPLIED_GRACE)]
    if not denied:
        fail("ПРОВАЛ (а): действие id={} {}: хост не записал отказа — запрос на чужое потерян или "
             "принят".format(step_id, kind))
        return
    votes = [s for s in guest["by_trigger"].get(str(step_id), [])
             if s.get("probe") and s["probe"]["target"] == target]
    if not votes or votes[-1]["probe"]["found"] != want:
        fail("ПРОВАЛ (а): действие id={} {}: чужое изменилось у гостя — found={}, ожидалось {}, цель {}".format(
            step_id, kind, votes[-1]["probe"]["found"] if votes else "нет пробы", want, target or "?"))
        return
    say("  ok id={} {}: хост отказал («{}»), чужое у гостя не изменилось — {}".format(
        step_id, kind, denied[0].split("  ", 1)[-1].strip()[:110], target))


def judge_guest_state(step_id, step, guest, host_lines, guest_lines, say, fail):
    """Действие-состояние гостем: гость сам мир не меняет (мод отменяет и шлёт команду), поэтому
    нужны два свидетеля: хост записал применение не раньше действия гостя, и в ПОСЛЕДНЕМ снимке
    доставки гостя значение то, которого просили."""
    kind = step["kind"]
    command = STATE_KINDS[kind]
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == kind), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    target = (ok.get("target") or "").strip()
    action_wall = ok.get("wall")
    applied = [line for line in host_lines or [] if "{} APPLIED".format(command) in line and "OP op=" in line
               and wall_seconds(line) is not None
               and (action_wall is None or wall_seconds(line) >= action_wall - APPLIED_GRACE)]
    if not applied:
        fail("ПРОВАЛ (а): действие id={} {}: хост не записал OP op=N {} APPLIED после действия "
             "гостя".format(step_id, kind, command))
        return
    votes = [s for s in guest["by_trigger"].get(str(step_id), [])
             if s.get("probe") and s["probe"]["target"] == target]
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимков доставки с пробой цели {}".format(
            step_id, kind, target or "?"))
        return
    want = EXPECTED_PROBE[kind]
    if votes[-1]["probe"]["found"] != want:
        fail("ПРОВАЛ (а): действие id={} {}: в последнем снимке доставки гостя found={}, ожидалось {} — "
             "цель {}".format(step_id, kind, votes[-1]["probe"]["found"], want, target))
        return
    stuck = next((line for line in guest_lines or [] if "({}) -> UNKNOWN".format(command) in line), None)
    if stuck is not None and kind in SLOW_REPLY_KINDS:
        closed = next((line for line in guest_lines if "({}) -> Applied".format(command) in line
                       and (wall_seconds(line) or 0.0) > (wall_seconds(stuck) or 0.0)), None)
        if closed is not None:
            say("  ЗАМЕТКА (а) id={} {}: ответ хоста дошёл до гостя через {:.0f} с — после срока ожидания "
                "команды".format(step_id, kind, (wall_seconds(closed) or 0.0) - (action_wall or 0.0)))
            stuck = None
    if stuck is not None:
        fail("ПРОВАЛ (а): действие id={} {}: команда гостя не закрылась эхом хоста — {}".format(
            step_id, kind, stuck.strip()[:160]))
        return
    say("  ok id={} {}: хост применил {} гостя, у гостя found={} — {}".format(
        step_id, kind, command, want, target))


def judge_terrain_probe(step_id, step, ok, host, host_lines, guest_lines, say, fail):
    """Парный замер рельефа: хэши сторон обязаны совпасть (иначе зелёный вердикт был бы ложным)."""
    action_wall = ok.get("wall")
    guest_terrain = nearest_terrain(guest_lines, action_wall, 5.0)
    if guest_terrain is None:
        fail("ПРОВАЛ (а): действие id={} terrain_probe: у гостя нет LIVETEST-TERRAIN рядом с действием".format(step_id))
        return
    pair_id = step.get("step") or 0
    anchor = action_wall
    if pair_id:
        pair_actions = host["actions"].get(pair_id, []) if host else []
        pair_action = next((a for a in pair_actions
                            if a.get("ok") == "1" and a.get("kind") == "terrain_probe"), None)
        if pair_action is None:
            fail("ПРОВАЛ (а): действие id={} terrain_probe: хост не записал парный замер id={}".format(
                step_id, pair_id))
            return
        anchor = pair_action.get("wall")
    host_terrain = nearest_terrain(host_lines, anchor, TERRAIN_PAIR_WALL_SECONDS)
    if host_terrain is None:
        fail("ПРОВАЛ (а): действие id={} terrain_probe: нет парного LIVETEST-TERRAIN хоста в окне {} с".format(
            step_id, num(TERRAIN_PAIR_WALL_SECONDS)))
        return
    diffs = ["{}: хост {} ≠ гость {}".format(key, host_terrain[key], guest_terrain[key])
             for key in TERRAIN_DIGEST_FIELDS if host_terrain[key] != guest_terrain[key]]
    if diffs:
        fail("ПРОВАЛ (а): действие id={} terrain_probe: хэши рельефа разошлись — {}".format(
            step_id, "; ".join(diffs)))
        return
    say("  ok id={} terrain_probe: хэши рельефа совпали с хостом (ground={}, surface={}, color={})".format(
        step_id, guest_terrain["groundHash"], guest_terrain["surfaceHash"], guest_terrain["colorHash"]))


def judge_guest_action(step_id, step, guest, say, fail, host_lines=None, host=None, guest_lines=None,
                      others=None):
    """Доставка действия гостя: гость отправил намерение (ok=1 в своём логе), хост применил его
    и прислал подтверждение. Постройка судится применением у хоста и последним снимком гостя
    (judge_guest_build); имя в гостевой пробе = полный оборот: намерение дошло до хоста,
    хост его применил (свои проверки прав и имени прошёл), подтверждение вернулось гостю."""
    kind = step["kind"]
    if step.get("expect_refusal"):
        judge_guest_right_refusal(step_id, step, guest, host_lines, guest_lines, others, say, fail)
        return
    if kind in GUEST_BUILD_KINDS:
        judge_guest_build(step_id, step, guest, host_lines, say, fail)
        return
    if kind == "demolish":
        judge_guest_demolish(step_id, step, guest, host_lines, host, say, fail)
        return
    if kind == "terrain_probe":
        actions = guest["actions"].get(step_id, [])
        ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == kind), None)
        if ok is None:
            fail("ПРОВАЛ (а): действие id={} terrain_probe: гость не записал замер (ok=1)".format(step_id))
            return
        judge_terrain_probe(step_id, step, ok, host, host_lines, guest_lines, say, fail)
        return
    if kind in ("terraform", "tnt"):
        actions = guest["actions"].get(step_id, [])
        ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == kind), None)
        if ok is None:
            reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
            fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
                step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
            return
        marker = "TERRAIN-BEGIN" if kind == "terraform" else "TNT @ "
        action_wall = ok.get("wall")

        def in_action_window(line):
            if action_wall is None:
                return True
            at = wall_seconds(line)
            return at is not None and action_wall - 1.0 <= at <= action_wall + DELIVERY_WINDOW

        evidence = [line for line in (host_lines or []) if marker in line and in_action_window(line)]
        if not evidence:
            fail("ПРОВАЛ (а): действие id={} {}: гость отправил ok=1, но у хоста нет следа применения ({})".format(
                step_id, kind, marker.strip()))
            return
        if kind == "terraform":
            charges = [line for line in (host_lines or [])
                       if "LIVETEST-TERRAIN-CHARGE" in line and in_action_window(line)]
            if len(charges) != 1:
                fail("ПРОВАЛ (а): действие id={} terraform: списание за копание должно быть ровно одно, найдено {}".format(
                    step_id, len(charges)))
                return
            begin_price = re.search(r"\bhost_price=([0-9]+(?:[.,][0-9]+)?)", evidence[0])
            charge_price = re.search(r"\bhost_price=([0-9]+(?:[.,][0-9]+)?)", charges[0])
            if begin_price and charge_price:
                before = float(begin_price.group(1).replace(",", "."))
                charged = float(charge_price.group(1).replace(",", "."))
                if abs(before - charged) > 0.01:
                    fail("ПРОВАЛ (а): действие id={} terraform: цена в TERRAIN-BEGIN {} ≠ списанию {}".format(
                        step_id, num(before), num(charged)))
                    return
        say("  ok id={} {}: гость отправил намерение (t={}), хост-свидетельств: {}".format(
            step_id, kind, num(ok.get("t") or 0), len(evidence)))
        return
    if kind in STATE_KINDS:
        judge_guest_state(step_id, step, guest, host_lines, guest_lines, say, fail)
        return
    if kind in FOREIGN_KINDS:
        judge_guest_foreign(step_id, step, guest, host_lines, say, fail)
        return
    if kind in ("loan", "repay"):
        judge_guest_ledger_action(step_id, step, guest, say, fail)
        return
    if kind == "sell_vehicle":
        judge_guest_refusal(step_id, step, guest, say, fail)
        return
    if kind == "buy_vehicle":
        # хост либо принял покупку, и у гостя на машину больше, либо откатил, и машин столько же. Одной строки APPLIED мало:
        # она говорит, что команда разобрана, а не что машина куплена и дошла
        actions = guest["actions"].get(step_id, [])
        ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == kind), None)
        if ok is None:
            fail("ПРОВАЛ (а): действие id={} buy_vehicle: гость не отправил intent".format(step_id))
            return
        bought_at = ok.get("wall")

        def answers(line):
            at = wall_seconds(line)
            return bought_at is None or at is None or bought_at - 1.0 <= at <= bought_at + DELIVERY_WINDOW

        evidence = [line for line in host_lines
                    if (re.search(r"OPSTREAM op seq=\d+ rolled back", line)
                        or "VehiclePurchaseIntent APPLIED" in line) and answers(line)]
        if not evidence:
            fail("ПРОВАЛ (а): действие id={} buy_vehicle: хост покупку не принял и не откатил".format(step_id))
            return
        accepted = "APPLIED" in evidence[0]
        seen = [s["counters"]["vehicles"] for s in guest["by_trigger"].get(str(step_id), []) if "vehicles" in s["counters"]]
        if len(seen) < 2:
            fail("ПРОВАЛ (а): действие id={} buy_vehicle: у гостя нет снимков машин до и после покупки — судить нечем".format(step_id))
            return
        # первый снимок сделан в момент нажатия, до ответа хоста
        if seen[-1] - seen[0] != (1 if accepted else 0):
            fail("ПРОВАЛ (а): действие id={} buy_vehicle: хост {} покупку, а машин у гостя было {}, стало {}".format(
                step_id, "принял" if accepted else "откатил", num(seen[0]), num(seen[-1])))
            return
        say("  ok id={} buy_vehicle: хост {} покупку гостя, машин у него {}→{}".format(
            step_id, "принял" if accepted else "откатил", num(seen[0]), num(seen[-1])))
        return
    actions = guest["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: гость не дал ok=1 — причины: {}".format(
            step_id, kind, reasons or "в логе гостя нет LIVETEST-ACTION"))
        return
    if ok["kind"] != step["kind"]:
        fail("ПРОВАЛ (а): действие id={} — сценарий ждёт {}, гость записал {}".format(step_id, step["kind"], ok["kind"]))
        return
    want_name = step.get("name") or ""
    if not want_name:
        fail("ПРОВАЛ (а): действие id={} {}: в строке сценария нет name= — без ожидаемого имени "
             "суд о переименовании невозможен".format(step_id, kind))
        return
    target = (ok.get("target") or "").strip()
    states = guest["by_trigger"].get(str(step_id), [])
    votes = [s for s in states if s.get("probe") and s["probe"]["target"] == target]
    if not votes:
        fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимков доставки с пробой цели {} — "
             "возврат имени судить нечем".format(step_id, kind, target or "?"))
        return
    by_wall = ok.get("wall") is not None
    action_time = ok.get("wall") if by_wall else ok.get("t")
    passing = next((s for s in votes if s["probe"]["found"] == 1 and s["probe"].get("name") == want_name), None)
    shown = []
    for vote in votes[:4]:
        vote_time = state_time(vote, by_wall)
        via = "через {:.1f} с".format(vote_time - action_time) if action_time is not None and vote_time is not None else "без времени"
        shown.append("{} name={} ({})".format(vote["probe"]["found"], vote["probe"].get("name") or "-", via))
    if passing is None:
        fail("ПРОВАЛ (а): действие id={} {}: имя {} к гостю от хоста не вернулось — "
             "пробы: {} (хост не применил намерение или подтверждение не дошло)".format(
                 step_id, kind, want_name, "; ".join(shown)))
        return
    pass_time = state_time(passing, by_wall)
    delay = "{:.1f} с".format(pass_time - action_time) if action_time is not None and pass_time is not None else "нет времени"
    stuck = next((line for line in guest_lines or [] if RENAME_UNKNOWN.search(line)), None)
    if stuck is not None:
        fail("ПРОВАЛ (а): действие id={} {}: команда переименования у гостя не закрылась эхом хоста — {}".format(
            step_id, kind, stuck.strip()[:160]))
        return
    say("  ok id={} {}: гость отправил намерение (t={}), цель {} получила у гостя имя «{}» {} — "
        "хост применил переименование и подтверждение вернулось".format(
            step_id, kind, num(ok.get("t") or 0), target, want_name, delay))


# Виды-шаги интерфейса: мир не меняют, судятся по LIVETEST-UI своей стороны (judge_ui_step)
UI_KINDS = ("open_window", "chat", "read_chat", "players_window", "rights", "city_window",
            "history_demo", "history_show")
# Банкротство: шаг обязан дать ok=1, а debt_state name=<вид> — увидеть ровно это (строка LIVETEST-DEBT)
DEBT_KINDS = ("debt", "debt_month", "debt_choose", "debt_state", "debt_menu")
# Ошибка отката, найденная в игре: шаг обязан дать ok=1; мир другой стороны он не меняет
ROLLBACK_KINDS = ("rollback_case",)
DEBT_VIEWS = {
    "clear": "forcedPause=False dialog=False loosing=False",
    "dialog": "forcedPause=True dialog=True loosing=False",
    "loosing": "forcedPause=True dialog=False loosing=True",
    # гость, пока решает хост или уже закончил игру: пауза без окон
    "paused": "forcedPause=True dialog=False loosing=False",
}


def judge_debt(step_id, step, side, lines, label, say, fail):
    kind = step["kind"]
    actions = side["actions"].get(step_id, [])
    if not any(a.get("ok") == "1" for a in actions):
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions})) or "строки нет"
        fail("ПРОВАЛ (а): шаг id={} {}: {} не дал ok=1 ({})".format(step_id, kind, label, reasons))
        return
    if kind == "debt_state":
        want = DEBT_VIEWS.get(step.get("name"))
        seen = next((" ".join(re.findall(r"(?:forcedPause|dialog|loosing)=\w+", line)) for line in lines
                     if "LIVETEST-DEBT id={} ".format(step_id) in line), None)
        if want is None or seen != want:
            fail("ПРОВАЛ (а): шаг id={} debt_state: {} видит «{}», а должен «{}»".format(
                step_id, label, seen or "строки нет", want or "неизвестный вид name="))
            return
    say("  ok id={} {} {}: {}".format(step_id, kind, step.get("name") or "", label))


# величины спроса, которые у гостя обязаны лежать внутри вилки двух чтений хоста;
# count в вилку не входит — он судится точным равенством снимку STATS-CITY-CAP хоста
CITY_FORK_KEYS = ("price", "supply", "demand")
# тексты карточки спроса, которые обязаны быть прочитаны на обеих сторонах
CITY_TEXT_KEYS = ("name", "priceText", "levelText", "consumedText", "storageText")
# ключи прав, которые вид rights может переключать (та же запись, что в драйвере)
RIGHT_KEYS = ("buildings", "tracks", "demolish", "vehicles", "terrain", "electrification",
               "research", "region_license", "finance")


def parse_ui(line):
    """LIVETEST-UI t=.. trigger=<id шага> window=<окно> <поля чтения> → dict или None.

    Поля — токены «ключ=значение» (пробелы в значениях заменены подчёркиванием):
    open_window: target=<цель> author=<бейдж «кто построил» без тегов> authorVisible=0|1
                 owner=<бейдж компании> ownerVisible=0|1 title=<заголовок окна>
    chat/read_chat: lines=<число строк ленты> chat=<«автор:текст|…», системные — «sys:текст»>
    """
    match = re.search(r"LIVETEST-UI\b(.*)$", line)
    if not match:
        return None
    fields = dict(re.findall(r"(\w+)=([^\s]+)", match.group(1)))
    if "trigger" not in fields:
        return None
    try:
        t = float(fields.get("t", ""))
    except ValueError:
        t = None
    return {"t": t, "trigger": fields["trigger"], "wall": wall_seconds(line), "fields": fields}


def ui_read(side, trigger):
    """Последнее чтение LIVETEST-UI стороны с trigger=<id шага> (на шаг — одно чтение)."""
    reads = side["ui_by_trigger"].get(trigger, [])
    return reads[-1] if reads else None


def earlier_step(steps, step_id, kind):
    """Последний шаг сценария до step_id с видом kind: from= ссылается на вид, не на номер."""
    found = None
    if steps:
        for candidate in steps[:step_id - 1]:
            if candidate["kind"] == kind:
                found = candidate
    return found


def side_by_role(host, guest, step, contracts=None):
    """Сторона шага: хост — его договор; гостевая роль (guest, guest2, ...) — договор того гостя, кому
    шаг назначен, из договоров всех гостей прогона (contracts). Нет словаря или такого гостя в нём —
    договор гостя этого вызова."""
    role = step.get("role", "host")
    if not role.startswith("guest"):
        return host
    return contracts.get(role, guest) if contracts else guest


def side_label(step):
    return "гость" if step.get("role", "host").startswith("guest") else "хост"


def judge_ui_step(step_id, steps, host, guest, mode, say, fail, contracts=None, ready_walls=None):
    """Шаг интерфейса (open_window / chat / read_chat): мир он не меняет, доставки не несёт —
    судится показанное на той стороне, которой шаг назначен (role=). Сторона обязана дать
    ok=1 и строку LIVETEST-UI с trigger=<id>; содержание строки судится по виду шага."""
    if mode == "hostonly":
        return
    step = steps[step_id - 1] if steps and 1 <= step_id <= len(steps) else None
    if step is None:
        fail("ПРОВАЛ (е): шаг id={} интерфейса без файла сценария — кому он назначен и что читать, не определено".format(step_id))
        return
    kind = step["kind"]
    side = side_by_role(host, guest, step)
    label = side_label(step)
    actions = side["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (е): шаг id={} {}: {} не дал ok=1 — причины: {}".format(
            step_id, kind, label, reasons or "в логе стороны нет LIVETEST-ACTION"))
        return
    if ok["kind"] != kind:
        fail("ПРОВАЛ (е): шаг id={} — сценарий ждёт {}, записан {}".format(step_id, kind, ok["kind"]))
        return
    read = ui_read(side, str(step_id))
    if read is None:
        fail("ПРОВАЛ (е): шаг id={} {}: {} дал ok=1, но строки LIVETEST-UI с trigger={} не записал — "
             "прочитать показанное не удалось".format(step_id, kind, label, step_id))
        return
    if kind == "open_window":
        judge_window_read(step, read, steps, host, guest, label, say, fail, contracts)
    elif kind == "players_window":
        judge_players_read(step, read, host, guest, label, say, fail, contracts, ready_walls)
    elif kind == "rights":
        judge_rights_read(step, read, label, say, fail)
    elif kind == "city_window":
        judge_city_read(step, read, host, side, label, say, fail)
    else:
        judge_chat_read(step, read, steps, host, guest, label, say, fail, contracts)


def judge_window_read(step, read, steps, host, guest, label, say, fail, contracts=None):
    """Окно строения: бейдж «кто построил» виден и называет строителя — того, чей шаг from=
    построил это здание (INGAME 3.1). Обе стороны открывают одно окно: у гостя запись
    авторства — копия хоста, «автор не записан» на любой из сторон — провал."""
    step_id, kind = step["id"], step["kind"]
    fields = read["fields"]
    shown = fields.get("author", "")
    window = fields.get("window", "?")
    if fields.get("authorVisible") != "1":
        fail("ПРОВАЛ (е): шаг id={} {}: окно {} у {} несёт бейдж автора «{}», но он скрыт "
             "(authorVisible={}) — игрок имени не видит".format(
                 step_id, kind, window, label, shown or "-", fields.get("authorVisible", "нет поля")))
        return
    builder = earlier_step(steps, step_id, step.get("from") or "")
    if builder is None:
        fail("ПРОВАЛ (е): шаг id={} {}: в сценарии нет более раннего шага {} (from={}) — чьё имя "
             "ждать в бейдже, не определено".format(step_id, kind, step.get("from") or "-", step.get("from") or "-"))
        return
    name = (side_by_role(host, guest, builder, contracts)["script"] or {}).get("name", "")
    if not name:
        fail("ПРОВАЛ (е): шаг id={} {}: у стороны строителя нет имени в строке LIVETEST-SCRIPT (name=) — "
             "суд «тот ли автор» невозможен".format(step_id, kind))
        return
    if name.upper() not in shown.upper():
        fail("ПРОВАЛ (е): шаг id={} {}: в окне {} у {} автор «{}», а здание построил {} (шаг id={}) — "
             "запись авторства не доставлена или неверна".format(step_id, kind, window, label, shown, name, builder["id"]))
        return
    # name= в строке open_window — ожидаемый заголовок окна: так судится имя, данное зданию
    # другим игроком (переименование гостя должно дойти и до остальных сторон)
    title = fields.get("title") or ""
    want_title = step.get("name") or ""
    if want_title and title != want_title:
        fail("ПРОВАЛ (е): шаг id={} {}: заголовок окна {} у {} — «{}», а ожидался «{}»: имя, данное "
             "зданию другим игроком, до этой стороны не дошло".format(step_id, kind, window, label, title or "-", want_title))
        return
    say("  ok id={} {}: {} открыл окно {} цели {}, бейдж виден: «{}» — построил {}".format(
        step_id, kind, label, window, fields.get("target", "?"), shown, name))


def sent_line(read, text):
    """Строка ленты «автор:текст» с этим текстом (двоеточие перед текстом — часть имени автора)."""
    for line in (read["fields"].get("chat") or "").split("|"):
        if line.endswith(":" + text):
            return line
    return None


def judge_chat_read(step, read, steps, host, guest, label, say, fail, contracts=None):
    """chat — строка видна в ленте самого отправителя; read_chat — она же видна у читающего
    целиком: «автор:текст» совпадает с отрисованным у отправителя (тот же текст под другим
    автором не проходит)."""
    step_id, kind = step["id"], step["kind"]
    fields = read["fields"]
    if kind == "chat":
        sender = step
    else:
        sender = earlier_step(steps, step_id, step.get("from") or "chat")
        if sender is None:
            fail("ПРОВАЛ (е): шаг id={} read_chat: в сценарии нет более раннего шага {} — какую строку "
                 "ждать, не определено".format(step_id, step.get("from") or "chat"))
            return
    text = sender.get("name") or ""
    if not text:
        fail("ПРОВАЛ (е): шаг id={} chat: в строке сценария нет name= — текст сообщения не задан".format(sender["id"]))
        return
    sender_read = ui_read(side_by_role(host, guest, sender, contracts), str(sender["id"]))
    if sender_read is None:
        fail("ПРОВАЛ (е): шаг id={} chat: отправитель дал ok=1, но своего LIVETEST-UI не записал — что он "
             "видит в ленте, неизвестно, строку не с чем сверить".format(sender["id"]))
        return
    sent = sent_line(sender_read, text)
    if sent is None:
        fail("ПРОВАЛ (е): шаг id={} chat: отправил «{}», но в его окне чата строки нет — лента: {} "
             "(сообщение не принято: нет соединения или лимит частоты)".format(
                 sender["id"], text, sender_read["fields"].get("chat", "пуста")))
        return
    if kind == "chat":
        say("  ok id={} chat: {} отправил «{}», в его окне чата строка «{}»".format(step_id, label, text, sent))
        return
    lines = fields.get("chat") or ""
    if sent not in lines.split("|"):
        fail("ПРОВАЛ (е): шаг id={} read_chat: {} не видит строку «{}» (отправил id={} {}) — его лента: {} "
             "(сообщение не дошло, потерялось на хосте или пришло с другим автором)".format(
                 step_id, label, sent, sender["id"], side_label(sender), lines or "пуста"))
        return
    say("  ok id={} read_chat: {} видит в ленте строку «{}» — доставлена".format(step_id, label, sent))


def judge_players_read(step, read, host, guest, label, say, fail, sides=None, ready_walls=None):
    """Окно игроков: в списке — каждый, кто к моменту чтения вошёл в игру (INGAME 2.1: «в Игроки
    оба»; у трёх и более — каждый у каждого). Имена — из строк LIVETEST-SCRIPT сторон; гость,
    вошедший позже чтения, в списке не обязан быть."""
    step_id = step["id"]
    shown = [name for name in (read["fields"].get("players") or "").split("|") if name]
    missing = []
    for role, side in (sides or {"host": host, "guest": guest}).items():
        other_label = {"host": "хост", "guest": "гость"}.get(role, role)
        name = (side["script"] or {}).get("name", "")
        if not name:
            fail("ПРОВАЛ (е): шаг id={} players_window: у {} нет имени в строке LIVETEST-SCRIPT (name=) — "
                 "список участников сверять не с чем".format(step_id, other_label))
            return
        entered = (ready_walls or {}).get(role)
        if name not in shown and (entered is None or read.get("wall") is None or entered <= read["wall"]):
            missing.append(name)
    if missing:
        fail("ПРОВАЛ (е): шаг id={} players_window: {} видит в окне игроков не всех — нет {}; список: {}".format(
            step_id, label, ", ".join(missing), "|".join(shown) or "пуст"))
        return
    say("  ok id={} players_window: {} видит в списке участников: {}".format(step_id, label, "|".join(shown)))


def genitive(label):
    """хост → хоста, гость → гостя: для сообщений «у кого»."""
    return {"хост": "хоста", "гость": "гостя"}.get(label, label)


def census_flag(lines, key):
    """Значение поля key=0|1 строки LIVETEST-CENSUS стороны (None — строки или поля нет)."""
    for line in lines:
        if "LIVETEST-CENSUS:" in line:
            found = re.search(r"\b{}=([01])".format(key), line)
            return found.group(1) if found else None
    return None


def judge_cursors(logs, contracts, pairs, say, fail):
    """Курсоры с именами (INGAME 14.4): в каждой паре игроков прогона обе стороны ожили курсором
    другой (строка мода CURSOR: remote cursor active) и показ имён включён в настройках
    (LIVETEST-CENSUS cursorNames=1). Между гостями курсор идёт через хоста — судится и это.
    Это состояние отрисовщика, а не пиксели: курсор рисуется через IMGUI, деревом объектов не
    читается — сам рисунок остаётся за визуальной проверкой. Пары раздаёт run_assertions: каждая
    неупорядоченная пара судится один раз, в обе стороны."""
    names = {role: (side["script"] or {}).get("name", "") for role, side in contracts.items()}
    if len(names) < 2 or not all(names.values()):
        fail("ПРОВАЛ (е) курсоры: имён сторон в LIVETEST-SCRIPT меньше, чем игроков в прогоне ({}) — судить нечем".format(len(names)))
        return
    for first, second in pairs:
        for label, other in ((first, second), (second, first)):
            shown_as = {"host": "хост", "guest": "гость"}.get(label, label)
            lines = logs[label]
            shown = census_flag(lines, "cursorNames")
            if find(lines, "CURSOR: remote cursor active for '{}'".format(names[other])):
                if shown == "1":
                    say("  ok курсоры: {} получил курсор игрока {}, показ имён включён ( рисунок — не судится: IMGUI)".format(
                        shown_as, names[other]))
            else:
                fail("ПРОВАЛ (е) курсоры: {} ни разу не получил позицию курсора игрока {} — курсор с именем "
                     "у {} не появлялся".format(shown_as, names[other], genitive(shown_as)))
            if shown != "1":
                fail("ПРОВАЛ (е) курсоры: показ имён у курсоров выключен на стороне {} (cursorNames={}) — имена не рисуются".format(
                    genitive(shown_as), shown or "нет поля"))


REMOVAL_KINDS = ("demolish", "sell_vehicle", "remove_signal")


def removed_by(host, target, moment, by_wall):
    """Шаг хоста, который снёс или продал цель target не позже момента moment. Метки настенные
    у обеих сторон (часы t сторон несопоставимы); нет меток, цели или момента — None."""
    if not by_wall or not target or moment is None:
        return None
    for step_id, group in host["actions"].items():
        for action in group:
            if action.get("ok") != "1" or action.get("kind") not in REMOVAL_KINDS:
                continue
            if (action.get("target") or "").strip() != target:
                continue
            at = action.get("wall")
            if at is not None and at <= moment:
                return step_id
    return None


def guest_roles_of(run):
    """Гости прогона по папкам guest, guest2, ... (guest — первый); пусто — как раньше, один guest."""
    if not os.path.isdir(run):
        return ["guest"]
    roles = [name for name in os.listdir(run) if re.fullmatch(r"guest\d*", name) and os.path.isdir(os.path.join(run, name))]
    return sorted(roles, key=lambda name: int(name[5:] or 1)) or ["guest"]


# ── жизнь процесса, проба цели, возврат гостя (стадия C1) ─────────────────────────────────────
def role_logs(directory):
    """Все журналы мода роли по времени: перезапущенный процесс той же роли пишет новый файл,
    обе жизни читаются как один журнал."""
    if not os.path.isdir(directory):
        return []
    logs = [os.path.join(directory, name) for name in os.listdir(directory)
            if name.startswith("mp-") and name.endswith(".log")]
    return sorted(logs, key=lambda path: (os.path.getmtime(path), os.path.basename(path)))


def judge_probe(step_id, step, side, host, label, say, fail):
    """probe: цель (последняя шага from= или ровно шага step=N) есть в мире стороны — found=1; если это первый кусок
    линии пути, построенной хостом, — все три куска. Так судится, что мир вернувшегося гостя
    вернулся целиком, а не только в счётчиках. expect=0 — цели быть не должно (продана, снесена,
    в том числе повтором журнала у перезапущенного хоста); name= — имя, которое цель обязана нести."""
    kind = "probe"
    actions = side["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1"), None)
    if ok is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): шаг id={} probe: {} не дал ok=1 — причины: {}".format(
            step_id, label, reasons or "в логе стороны нет LIVETEST-ACTION"))
        return
    target = (ok.get("target") or "").strip()
    states = [s for s in side["by_trigger"].get(str(step_id), []) if s.get("probe") and s["probe"]["target"] == target]
    if not states:
        fail("ПРОВАЛ (а): шаг id={} probe: у {} нет снимка с пробой цели {} — судить нечем".format(step_id, label, target or "?"))
        return
    state = states[-1]
    # линия могла быть построена и гостем: род цели ищут в действиях обеих сторон
    is_line = any(a.get("kind") in TRACK_LINE_KINDS and (a.get("target") or "").strip() == target
                  for group in list(host["actions"].values()) + list(side["actions"].values()) for a in group)
    pieces = [state["probe"]["found"]]
    if is_line:
        pieces += [state[extra]["found"] if extra in state else None for extra in ("probe2", "probe3")]
    # expect=0 — цели в мире стороны быть не должно: найденная — провал, а не совпадение
    want = step.get("expect", 1)
    shown = "/".join("-" if piece is None else str(piece) for piece in pieces)
    if any(piece != want for piece in pieces):
        fail("ПРОВАЛ (а): шаг id={} probe: {} читает цель {} как {} — {}".format(
            step_id, label, target, shown,
            "объект в его мире есть, а должен быть убран (expect=0)" if want == 0 else "объекта в его мире нет (или линии нет целиком)"))
        return
    # name= — имя, которое цель обязана нести: так судится, что переименование пережило падение хоста
    want_name = step.get("name") or ""
    if want_name and (state["probe"].get("name") or "") != want_name:
        fail("ПРОВАЛ (а): шаг id={} probe: {} видит цель {}, но её имя «{}», а ожидалось «{}» — имя до этой стороны не дошло".format(
            step_id, label, target, state["probe"].get("name") or "-", want_name))
        return
    say("  ok id={} probe: {} видит цель {}{}{}{}".format(
        step_id, label, target, " — все куски линии" if is_line else "",
        " — отсутствует, как ожидалось (expect=0)" if want == 0 else "", " — имя «{}»".format(want_name) if want_name else ""))


def judge_rejoin(run, host_lines, guest_lines):
    """(ж) возврат гостя после убитого процесса (INGAME 11.2, 3.4). Включается файлом rejoin.txt
    в папке прогона. Суд по настенным меткам журналов: хост обязан заметить пропажу и придержать
    мир (пауза ожидания), после повторного входа — снять паузу; у гостя две жизни, вторая дошла
    до готовности, и в течение минуты после неё мир гостя подтвердил сходимость (STATE-CHECK ok)."""
    report, fails = [], []

    def say(line=""):
        report.append(line)

    def fail(text):
        fails.append(text)

    episode = [line for line in host_lines if "DISCONNECT-EPISODE: waiting up to 120s for " in line]
    beats = []
    for line in host_lines:
        if "LIVETEST: role=host" in line:
            found = re.search(r"\bpaused=([01])", line)
            if found:
                beats.append((wall_seconds(line), int(found.group(1))))
    if not episode:
        fail("ПРОВАЛ (ж): хост не заметил пропажу гостя — строки DISCONNECT-EPISODE (пауза ожидания) в его журнале нет")
        return report, fails
    episode_wall = wall_seconds(episode[0])
    say("  хост заметил пропажу и придержал мир: " + episode[0].split("DISCONNECT-EPISODE:", 1)[1].strip()[:140])
    readies = [wall_seconds(line) for line in host_lines if "Client ready: sending full state resync" in line]
    rejoined = next((at for at in readies if episode_wall is not None and at is not None and at > episode_wall), None)
    if not [at for at, paused in beats if episode_wall is not None and at is not None and at > episode_wall
            and (rejoined is None or at < rejoined) and paused == 1]:
        fail("ПРОВАЛ (ж): мир хоста не встал на паузу, пока гость был мёртв — нет сердцебиения с paused=1 между пропажей и возвратом")
    lives = find(guest_lines, "LIVETEST: world role=guest — started")
    if len(lives) < 2:
        fail("ПРОВАЛ (ж): у гостя {} жизнь (запусков мира) — процесс не был убит и поднят заново".format(len(lives)))
    if rejoined is None:
        fail("ПРОВАЛ (ж): гость не вернулся — после пропажи хост не видел повторной готовности клиента (Client ready)")
        return report, fails
    if not [at for at, paused in beats if at is not None and at > rejoined and paused == 0]:
        fail("ПРОВАЛ (ж): после возврата гостя пауза хоста не снята — нет сердцебиения с paused=0 после повторной готовности")
    else:
        say("  гость вернулся через {:.0f} с после пропажи, пауза хоста снята".format(rejoined - episode_wall))
    guest_readies = [wall_seconds(line) for line in guest_lines if "LIVETEST: guest ready" in line]
    if len(guest_readies) < 2 or guest_readies[1] is None:
        fail("ПРОВАЛ (ж): у гостя готовностей {} — вторая жизнь не дошла до готовности".format(len(guest_readies)))
        return report, fails
    second = guest_readies[1]
    oks = [at for at in (wall_seconds(line) for line in guest_lines if "STATE-CHECK ok" in line)
           if at is not None and second <= at <= second + 60]
    if not oks:
        fail("ПРОВАЛ (ж): после возврата мир гостя за 60 с не подтвердил сходимость — нет STATE-CHECK ok после второй готовности")
    else:
        say("  вторая жизнь гостя готова, STATE-CHECK ok через {:.0f} с".format(oks[0] - second))
    return report, fails


# ── возврат хоста после убитого процесса (стадия C2) ──────────────────────────────────────────
REPLAY_LOST = ("мир восстановлен С ПОТЕРЯМИ", "реплей ОТКЛОНЁН", "OPJOURNAL REPLAY: запись REJECTED",
               "OPJOURNAL REPLAY: запись DEFERRED", "запись применена ЧАСТИЧНО", "запись не применилась",
               "ReplayJournalAfterCrash failed")


def last_slot(lines):
    """Последний слот мира (mp_*.sav), названный строками WORLDSAVE стороны; нет — None."""
    found = None
    for line in lines:
        match = re.search(r"(?:minted new slot: |slot from load origin: )(\S+\.sav)", line)
        if match:
            found = match.group(1)
    return found


def last_action_on(host, target, before):
    """Последнее успешное действие хоста с целью target раньше настенного момента before (первая
    жизнь): для купленной и потом проданной машины это продажа, для построенного и снесённого — снос."""
    found = None
    for group in host["actions"].values():
        for action in group:
            at = action.get("wall")
            if action.get("ok") != "1" or (action.get("target") or "").strip() != target:
                continue
            if at is not None and before is not None and at < before:
                found = action
    return found


def judge_hostkill(run, host_lines, guest_lines, steps, host, guest):
    """(з) возврат хоста после убитого процесса (INGAME 12.4). Включается файлом hostkill.txt
    в папке прогона. Хост обязан загрузить контрольный сейв первой жизни и повторить по журналу
    всё сделанное после него — целиком, без потерь и отложенных записей. Повтор доказывают пробы
    второй жизни, и вердикт сверяет, что читаемая ими цель правда была после последнего сейва
    (иначе реплей ничего не доказывает). Живой гость переподключается сам: окно открыто, транспорт
    поднят, вторая готовность, STATE-CHECK ok в течение минуты."""
    report, fails = [], []

    def say(line=""):
        report.append(line)

    def fail(text):
        fails.append(text)

    starts = [i for i, line in enumerate(host_lines) if "LIVETEST: world role=host — started" in line]
    if len(starts) < 2:
        fail("ПРОВАЛ (з): у хоста {} жизнь (запусков мира) — процесс не был убит и поднят заново".format(len(starts)))
        return report, fails
    # жизни делятся по журналу (шапка сессии — первая строка файла): вторая начинается меню,
    # загрузкой контрольного сейва и повтором журнала задолго до строки старта своего мира
    headers = [i for i, line in enumerate(host_lines) if line.startswith("=== VoxelTycoonMP session")]
    menus = [i for i, line in enumerate(host_lines) if "LIVETEST: menu role=host" in line]
    cut = headers[-1] if len(headers) >= 2 and headers[-1] <= starts[1] else (
        menus[-1] if len(menus) >= 2 and menus[-1] <= starts[1] else starts[1])
    life1, life2 = host_lines[:cut], host_lines[cut:]
    # шапка сессии времени не несёт: гибель — последняя строка с меткой в первой жизни,
    # перезапуск — первая строка с меткой во второй (строка меню запущенного процесса)
    death_line = next((line for line in reversed(life1) if wall_seconds(line) is not None), None)
    reborn_line = next((line for line in life2 if wall_seconds(line) is not None), None)
    death = wall_seconds(death_line) if death_line else None
    reborn = wall_seconds(reborn_line) if reborn_line else None
    if reborn is not None and death is not None:
        say("  хост убит на {} UTC (последняя строка его журнала), второй процесс запущен через {:.0f} с".format(
            death_line[:8].strip(), reborn - death))
    slot1, slot2 = last_slot(life1), last_slot(life2)
    if not slot1:
        fail("ПРОВАЛ (з): в первой жизни хост не назвал свой слот (строки WORLDSAVE) — контрольный сейв неизвестен")
    if slot2 is None or (slot1 and slot2 != slot1):
        fail("ПРОВАЛ (з): вторая жизнь хоста загрузила сейв {}, а контрольный первой жизни — {}: "
             "повтор журнала по нему невозможен".format(slot2 or "без слота", slot1 or "?"))
    applying = next((match for match in (re.search(r"OPJOURNAL REPLAY: (\d+) записей после seq (\d+)", line) for line in life2)
                     if match), None)
    if applying is None:
        fail("ПРОВАЛ (з): вторая жизнь хоста не повторила журнал — строки «N записей после seq S — применяю» "
             "нет{}".format(" (журнал пуст после seq сейва)" if find(life2, "журнал пуст после seq") else ""))
    else:
        say("  хост повторил журнал: {} записей после seq {}".format(applying.group(1), applying.group(2)))
        lost = [line for line in life2 if any(mark in line for mark in REPLAY_LOST)]
        if lost:
            fail("ПРОВАЛ (з): повтор журнала с потерями — " + "; ".join(after_marker(line).strip()[:160] for line in lost[:3]))
        elif not find(life2, "OPJOURNAL REPLAY: ok ("):
            fail("ПРОВАЛ (з): повтор журнала не закончился строкой «ok (N применено)» — мир восстановлен не целиком")
        else:
            say("  " + next(line for line in life2 if "OPJOURNAL REPLAY: ok (" in line).split("  ", 1)[-1].strip()[:120])
    saves = find(life1, "EXT write:")
    if not saves:
        fail("ПРОВАЛ (з): в первой жизни хоста не записан ни один сейв (строк EXT write нет) — повторять нечего было бы")
    last_save = wall_seconds(saves[-1]) if saves else None
    for step in [item for item in (steps or []) if item["kind"] == "probe" and item.get("life", 1) == 2]:
        # сама проба не состоялась — о её причине говорит раздел (а)
        side = guest if step.get("role", "host").startswith("guest") else host
        ok = next((a for a in side["actions"].get(step["id"], []) if a.get("ok") == "1"), None)
        if ok is None or last_save is None:
            continue
        target = (ok.get("target") or "").strip()
        step_ref = step.get("step") or 0
        if step_ref:
            # probe step=N: непустота поверяется по самому действию N, а не по последней цели вида
            origin = next((a for a in host["actions"].get(step_ref, []) if a.get("ok") == "1"), None)
            if origin is not None and reborn is not None and origin.get("wall") is not None and origin["wall"] >= reborn:
                origin = None
            if origin is None:
                # шаг гостя: действие первой жизни помнит сам гость (его процесс жив), хост его цели не знает
                origin = next((a for a in guest["actions"].get(step_ref, []) if a.get("ok") == "1"
                               and a.get("wall") is not None and (reborn is None or a["wall"] < reborn)), None)
        else:
            origin = last_action_on(host, target, reborn)
        if origin is None:
            fail("ПРОВАЛ (з): проба id={} второй жизни читает цель {}, но в первой жизни ни одна сторона "
                 "с такой целью ничего не делала{}".format(step["id"], target, " (шаг id={})".format(step_ref) if step_ref else ""))
        elif origin.get("wall") is not None and origin["wall"] <= last_save:
            side = "хоста" if any(a is origin for a in host["actions"].get(step_ref, [])) else "гостя"
            fail("ПРОВАЛ (з): повтор журнала не доказан пробой id={} (цель {}): последнее действие {} с ней "
                 "(id={}) записано раньше последнего сейва — цель уже была в сейве".format(step["id"], target, side, origin["id"]))
    if saves:
        say("  последний сейв первой жизни записан на {} UTC; пробы второй жизни читают цели позже него".format(saves[-1][:8].strip()))
    windows = find(guest_lines, "RECONNECT: window opened")
    if not windows:
        fail("ПРОВАЛ (з): гость не открыл окно переподключения — строки RECONNECT: window opened в его журнале нет")
    elif death is not None and any(at is not None and at < death - 3 for at in (wall_seconds(line) for line in windows)):
        fail("ПРОВАЛ (з): гость открыл окно переподключения раньше гибели хоста — связь рвалась и в первой жизни")
    if find(guest_lines, "RECONNECT: 120с дедлайн"):
        fail("ПРОВАЛ (з): гость дождался дедлайна окна (120 с) — к вернувшемуся хосту он не успел")
    if not find(guest_lines, "RECONNECT: transport up (attempt"):
        fail("ПРОВАЛ (з): гость ни разу не поднял транспорт — строк RECONNECT: transport up в его журнале нет")
    if not find(life2, "Client ready"):
        fail("ПРОВАЛ (з): хост второй жизни не довёл гостя до готовности — после его запуска нет строки Client ready")
    readies = [wall_seconds(line) for line in find(guest_lines, "LIVETEST: guest ready")]
    if len(readies) < 2 or readies[1] is None:
        fail("ПРОВАЛ (з): у гостя готовностей {} — после переподключения он не дошёл до готовности".format(len(readies)))
        return report, fails
    second = readies[1]
    oks = [at for at in (wall_seconds(line) for line in find(guest_lines, "STATE-CHECK ok"))
           if at is not None and second <= at <= second + 60]
    if not oks:
        fail("ПРОВАЛ (з): после возвращения хоста мир гостя за 60 с не подтвердил сходимость — нет STATE-CHECK ok после второй готовности")
    else:
        gap = " через {:.0f} с после гибели хоста".format(second - death) if death is not None else ""
        say("  гость переподключился сам: вторая готовность{}, STATE-CHECK ok через {:.0f} с после неё".format(gap, oks[0] - second))
    history = [line for line in find(guest_lines, "history from host") if wall_seconds(line) is not None and wall_seconds(line) >= second - 1]
    if history:
        say("  " + after_marker(history[0]).strip()[:140])
    return report, fails


def judge_newgame(run, host, host_lines):
    """Отдельный суд `-NewGame`: мир создан, крашей/дампов/ошибок мода нет.

    Сценарий и гости в этом режиме намеренно пустые; проверки pair/hostonly сюда
    не подмешиваются и не ослабляются — каждая режимная ветка судит своё.
    """
    report = []
    fails = []

    def say(line=""):
        report.append(line)

    def fail(text):
        fails.append(text)

    say("=== NEWGAME: новая игра ===")
    say("-- (а) мир создан")
    contract = read_contract(host_lines)
    last = last_state(contract)
    beats = [state for state in contract["states"] if state["trigger"] == "beat"]
    buildings = last["counters"].get("buildings", 0) if last else 0
    if not host.get("world"):
        fail("ПРОВАЛ (newgame): хост не дошёл до мира")
    elif not beats:
        fail("ПРОВАЛ (newgame): у хоста нет LIVETEST-STATE с trigger=beat — мир не отчитался")
    elif buildings <= 0:
        fail("ПРОВАЛ (newgame): в новом мире нет построек (buildings=0)")
    else:
        say("  мир создан: построек {:.0f}, heartbeats {}, fps min {}".format(
            buildings, len(beats), num(host.get("fps_min")) if host.get("fps_min") is not None else "?"))

    say("-- (б) краши (.dmp и исключения Unity в Player.log)")
    notes = []
    dumps = collect_dumps(run)
    if dumps:
        notes.append("свежих .dmp в папке прогона: {}".format(len(dumps)))
        for path in dumps[:8]:
            notes.append("  " + os.path.relpath(path, run))
    player_log = os.path.join(run, "host", "Player.log")
    if not os.path.exists(player_log):
        notes.append("host: Player.log отсутствует — процесс не оставил лог Unity")
    else:
        hits = crash_lines(player_log, host_lines)
        if hits:
            notes.append("host Player.log, исключений: {}".format(len(hits)))
            for line in hits[:5]:
                notes.append("  " + line[:220])
    if notes:
        say("  " + "\n  ".join(notes))
        fail("ПРОВАЛ (newgame): краш — " + "; ".join(n for n in notes if not n.startswith("  ")))
    else:
        say("  свежих .dmp нет, исключений Unity в Player.log не найдено")

    say("-- (в) ошибки мода")
    if host.get("errors"):
        for line in host["errors"][:8]:
            say("  " + line[:220])
        fail("ПРОВАЛ (newgame): ERROR в журнале мода хоста: {}".format(len(host["errors"])))
    else:
        say("  ERROR в журнале мода хоста нет")
    return report, fails


# Переезды и вода 0.90. Шаг любой стороны судят самописцы обеих (LIVETEST-CROSSINGS, LIVETEST-WATER)
CROSSING_KINDS = ("build_crossing", "demolish_crossing", "stale_flip")
WATER_KINDS = ("water_dig",)
WRECK_KINDS = ("crash", "remove_wreck")
# поезда до заглохшей на переезде машины ждём столько
COLLISION_WINDOW = 90.0
# обломки разлетаются у каждой стороны по-своему, но лежать обязаны рядом
WRECK_APART = 12.0
TOOL_KINDS = ("tnt_tool", "tool_state", "game_menu", "settings_tab")
PRESENCE_KINDS = ("look_here", "preview")
# чужой призрак без обновлений гаснет сам через 2,5 секунды: отмена обязана дойти раньше
PREVIEW_GONE = 2.0
WIRED_KINDS = ("build_wired_rail", "cut_wired_rail", "demolish_wired_rail")
# деньги за шаг гостя обязаны пройти у хоста за столько секунд
CROSSING_MONEY_WINDOW = 15.0
# игра закрывает шлагбаум за 4 секунды хода поезда; две — запас на поток позиций
MIN_BARRIER_LEAD = 2.0
# поезд, который подходил к месту, пока переезд строили, предупредить заранее не мог никто
BARRIER_SETTLE = 10.0
WATER_WINDOW = 40.0
WATER_DIGESTS = ("wetHash", "groundHash", "surfaceHash", "colorHash")


def marked(lines, marker, since=None, until=None):
    """Строки с меткой marker в окне часов стены: [(секунды, поля ключ=значение)]."""
    found = []
    for line in lines or []:
        if marker + " " not in line:
            continue
        wall = wall_seconds(line)
        if wall is None or (since is not None and wall < since) or (until is not None and wall > until):
            continue
        found.append((wall, dict(re.findall(r"(\w+)=([^\s]+)", line.split(marker, 1)[1]))))
    return found


def step_done(step_id, step, contract, fail):
    """Строка ok=1 шага у стороны, которой он назначен; None — провал уже записан."""
    actions = contract["actions"].get(step_id, [])
    ok = next((a for a in actions if a.get("ok") == "1" and a.get("kind") == step["kind"]), None)
    if ok is None or ok.get("wall") is None:
        reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions}))
        fail("ПРОВАЛ (а): действие id={} {}: сторона {} не дала ok=1 — причины: {}".format(
            step_id, step["kind"], step["role"], reasons or "в её логе нет LIVETEST-ACTION"))
        return None
    return ok


def judge_presence(step_id, step, contract, sides, say, fail):
    """Метку и призрак стройки видят все остальные, на том же месте и под именем показавшего; убранный призрак исчезает."""
    ok = step_done(step_id, step, contract, fail)
    if ok is None:
        return
    actor, kind = step["role"], step["kind"]
    name = "LT-Host" if actor == "host" else "LT-Guest" + actor[5:]
    hide = step.get("name") == "hide"
    field = "marks" if kind == "look_here" else "previews"
    for side, lines in sides.items():
        if side == actor:
            continue
        until = ok["wall"] + (PREVIEW_GONE if hide else DELIVERY_WINDOW)
        seen = [[entry.split("@") for entry in fields[field].split(";") if "@" in entry]
                for _, fields in marked(lines, "LIVETEST-PRESENCE", None if hide else ok["wall"] - 0.5, until)]
        mine = [[at for who, at in entries if who == name] for entries in seen]
        if hide:
            if not any(mine):
                fail("ПРОВАЛ (а): действие id={} preview hide: {} призрака и не видел".format(step_id, side))
                return
            if mine[-1]:
                fail("ПРОВАЛ (а): действие id={} preview hide: через {:.0f} с у {} призрак ещё виден".format(step_id, PREVIEW_GONE, side))
                return
            continue
        want = [float(c) for c in ok["target"].split(",")]
        places = [[float(c) for c in at.split(",")] for entries in mine for at in entries]
        if not any(math.dist(want, place) < 0.5 for place in places):
            fail("ПРОВАЛ (а): действие id={} {}: {} не видит показанного {} в {} (видел: {})".format(
                step_id, kind, side, name, ok["target"], places[:3] or "ничего"))
            return
    say("  ok id={} {}{}: {} у всех остальных ({})".format(step_id, kind, " hide" if hide else "", "исчез" if hide else "видно",
                                                          ", ".join(s for s in sides if s != actor)))


def judge_refused(host, host_lines, guest_lines):
    """Гость с другой сборкой мода: хост его не пускает и играет дальше, гость остаётся в меню и видит почему."""
    report, fails = ["-- вход с другой сборкой мода --"], []
    for good, text in (
            (any("Hello with mismatched version/build" in line for line in host_lines), "хост заметил другую сборку"),
            (not any("Client ready" in line or "Save requested" in line for line in host_lines), "хост не пустил гостя и мир ему не отдал"),
            (any("Host rejected: version/build mismatch" in line for line in guest_lines), "гость получил отказ с версиями"),
            (any("CONFIRM: VersionMismatch" in line for line in guest_lines), "гость увидел окно с объяснением"),
            (not any("LIVETEST: world role=guest" in line for line in guest_lines), "мир у гостя не открывался"),
            (any("SESSION_TRANSITION Client/Connecting -> Off/Solo" in line for line in guest_lines), "вход у гостя закончен, меню свободно"),
            (any("LIVETEST-ACTION" in line and "ok=1" in line for line in host_lines), "хост после отказа играет дальше")):
        report.append("  {} {}".format("ok" if good else "НЕТ", text))
        if not good:
            fails.append("ПРОВАЛ (отказ): не выполнено — " + text)
    return report, fails


def judge_pause(step_id, action, guest_lines, say, fail):
    """Пауза хоста и её снятие доходят до гостя: иначе его мир едет, пока мир хоста стоит."""
    wanted = action.get("target") == "on"
    began = action.get("wall")
    applied = [(wall_seconds(line), match) for line in guest_lines for match in [GUEST_TIME_RE.search(line)] if match]
    for wall, match in applied:
        if began is None or wall is None or not began - 1 <= wall <= began + PAUSE_WINDOW:
            continue
        if (float(match[1].replace(",", ".")) == 0 or match[2] == "True") == wanted:
            say("  ok id={} host_pause: гость {} через {:.1f} с".format(
                step_id, "встал на паузу" if wanted else "снял паузу", max(wall - began, 0)))
            return
    fail("ПРОВАЛ (а): действие id={} host_pause: гость не {} за {:.0f} с после хоста".format(
        step_id, "встал на паузу" if wanted else "снял паузу", PAUSE_WINDOW))


def judge_crossing(step_id, step, contract, actor_lines, host_lines, guest_lines, say, fail):
    """Переезд появился (исчез) у обеих сторон и удержался; за шаг гостя хост взял (вернул) ровно
    столько, сколько игра показала гостю, вместе с надбавкой за переезд."""
    ok = step_done(step_id, step, contract, fail)
    if ok is None:
        return
    kind = step["kind"]
    if kind == "stale_flip":
        # дальше об этом судит шлагбаум: он обязан закрываться вовремя и у таких поездов
        say("  ok id={} stale_flip: поездов с застрявшим разворотом у гостя — {}".format(step_id, ok.get("target")))
        return
    built = kind == "build_crossing"
    at_action = marked(actor_lines, "LIVETEST-CROSSING-BUILD" if built else "LIVETEST-CROSSING-REMOVE",
                       ok["wall"] - 2.0, ok["wall"] + 0.5)
    if not at_action:
        fail("ПРОВАЛ (а): действие id={} {}: сторона не записала место и цену переезда".format(step_id, kind))
        return
    site = at_action[-1][1]
    for side, lines in (("хоста", host_lines), ("гостя", guest_lines)):
        seen = marked(lines, "LIVETEST-CROSSINGS", ok["wall"], ok["wall"] + DELIVERY_WINDOW)
        if not seen or (site["at"] in seen[-1][1].get("at", "").split(";")) != built:
            fail("ПРОВАЛ (а): действие id={} {}: через {:.0f} с у {} переезд {} {}".format(
                step_id, kind, DELIVERY_WINDOW, side, site["at"],
                "не записан" if not seen else "не появился" if built else "остался"))
            return
    if not step["role"].startswith("guest"):
        say("  ok id={} {}: переезд {} {} у обеих сторон".format(step_id, kind, site["at"], "стоит" if built else "убран"))
        return
    expected, surcharge = float(site["expected"]), float(site["surcharge"])
    if surcharge <= 0.0:
        fail("ПРОВАЛ (а): действие id={} {}: надбавка за переезд у игры нулевая — деньги судить нечем".format(step_id, kind))
        return
    marker, field = ("LIVETEST-TRACK-CHARGE", "host_price") if built else ("LIVETEST-REFUND", "host_refund")
    paid = sum(float(fields[field]) for _, fields in
               marked(host_lines, marker, ok["wall"] - 1.0, ok["wall"] + CROSSING_MONEY_WINDOW))
    if abs(paid - expected) > 0.05:
        fail("ПРОВАЛ (а): действие id={} {}: хост {} {}, игра показала гостю {} (из них надбавка {})".format(
            step_id, kind, "списал" if built else "вернул", num(paid), num(expected), num(surcharge)))
        return
    say("  ok id={} {}: переезд {} {} у обеих сторон; хост {} {} (из них надбавка {})".format(
        step_id, kind, site["at"], "стоит" if built else "убран", "списал" if built else "вернул",
        num(paid), num(surcharge)))


def judge_wreck(step_id, step, contract, host_lines, guest_lines, say, fail):
    """Разбитая машина разбита у обеих сторон и лежит примерно там же; убранная исчезла у обеих."""
    ok = step_done(step_id, step, contract, fail)
    if ok is None:
        return
    vehicle = (ok.get("target") or "").split(":")[-1]
    gone = step["kind"] == "remove_wreck"
    if step.get("name") == "track" and step["role"].startswith("guest"):
        # игра не даёт снести дорогу под машиной; вернулась ли дорога гостю, видно по сверке построек
        denied = any("DEMOLISH-DENIED: track_occupied" in line and ok["wall"] - 0.5 <= (wall_seconds(line) or 0.0) <= ok["wall"] + DELIVERY_WINDOW
                     for line in host_lines)
        wrecked = any(vehicle in [entry.split("@")[0] for entry in fields["at"].split(";")]
                      for lines in (host_lines, guest_lines) for _, fields in marked(lines, "LIVETEST-WRECKS", ok["wall"]))
        if not denied or wrecked:
            fail("ПРОВАЛ (а): действие id={} crash track: {}".format(
                step_id, "машина {} разбилась".format(vehicle) if wrecked else "хост не отказал в сносе занятой дороги"))
            return
        say("  ok id={} crash track: хост не дал снести дорогу под машиной {}, она цела".format(step_id, vehicle))
        return
    window = COLLISION_WINDOW if step.get("name") == "crossing" else DELIVERY_WINDOW
    places = []
    for side, lines in (("хоста", host_lines), ("гостя", guest_lines)):
        seen = [dict(entry.split("@") for entry in fields["at"].split(";") if "@" in entry)
                for _, fields in marked(lines, "LIVETEST-WRECKS", ok["wall"] - 0.5, ok["wall"] + window)]
        hits = [wrecks for wrecks in seen if (vehicle in wrecks) != gone]
        if not hits or gone and vehicle in seen[-1]:
            fail("ПРОВАЛ (а): действие id={} {}: через {:.0f} с у {} машина {} {}".format(
                step_id, step["kind"], window, side, vehicle, "не убрана" if gone else "не разбита"))
            return
        places.append(hits[0].get(vehicle))
    if gone:
        say("  ok id={} remove_wreck: обломков машины {} нет у обеих сторон".format(step_id, vehicle))
        return
    here, there = ([float(c) for c in place.split(",")] for place in places)
    apart = math.hypot(here[0] - there[0], here[2] - there[2])
    if apart > WRECK_APART:
        fail("ПРОВАЛ (а): действие id={} crash: машина {} лежит у хоста в {}, у гостя в {}".format(step_id, vehicle, *places))
        return
    if step.get("name") == "water" and not any(
            vehicle in fields.get("wet", "-").split(";") for _, fields in marked(guest_lines, "LIVETEST-WRECKS", ok["wall"] - 0.5, ok["wall"] + window)):
        fail("ПРОВАЛ (а): действие id={} crash water: у гостя рядом с машиной {} воды нет".format(step_id, vehicle))
        return
    say("  ok id={} crash {}: машина {} разбита у обеих сторон, место расходится на {:.0f}".format(step_id, step.get("name"), vehicle, apart))


def close_colors(run, mine, other):
    """Отпечаток цвета меняет и единица из 255 у одной клетки: сверить сами клетки (последний столбец снимка земли)."""
    try:
        sides = [[line.split()[4] for line in open(os.path.join(run, s["role"], "heights-{}.txt".format(s["id"])), encoding="utf-8")]
                 for s in (mine, other)]
    except (OSError, IndexError, TypeError):
        return False
    return len(sides[0]) == len(sides[1]) and all(
        a == b or all(abs(int(a[i:i + 2], 16) - int(b[i:i + 2], 16)) <= 2 for i in (0, 2, 4)) for a, b in zip(*sides))


def judge_tool(step_id, step, contract, actor_lines, host_lines, guest_lines, say, fail):
    """Платный взрыв, сверка земли у сторон и окна игры: судят строки, которые пишет сам шаг."""
    kind, name = step["kind"], step.get("name")
    actions = [a for a in contract["actions"].get(step_id, []) if a.get("kind") == kind and a.get("wall") is not None]
    if not actions:
        fail("ПРОВАЛ (а): действие id={} {}: в логе стороны {} шага нет".format(step_id, kind, step["role"]))
        return
    done = actions[0]
    if kind == "tnt_tool":
        shots = marked(actor_lines, "LIVETEST-TNTTOOL", done["wall"] - 1.0, done["wall"] + 0.5)
        if not shots:
            fail("ПРОВАЛ (а): действие id={} tnt_tool {}: {}".format(step_id, name, done.get("reason")))
            return
        shot = shots[-1][1]
        price, before, charged = float(shot["price"]), float(shot["before"]), float(shot["charged"])
        paid = shot["paid"] == "True"
        if paid != (shot["allowed"] == "True" and before >= price) or before < 1e15 and abs(before - charged - (price if paid else 0.0)) > 0.02:
            fail("ПРОВАЛ (а): действие id={} tnt_tool {}: цена {}, было {}, стало {}, взорвано: {}".format(
                step_id, name, num(price), num(before), num(charged), "да" if paid else "нет"))
            return
        if paid and step["role"].startswith("guest"):
            # хост обязан применить взрыв гостя, а с чужой ценой — отказать
            wanted = "TNT-DENIED" if name == "refuse" else "TNTIntent APPLIED"
            if not any(wanted in line and done["wall"] - 1.0 <= (wall_seconds(line) or 0.0) <= done["wall"] + DELIVERY_WINDOW for line in host_lines):
                fail("ПРОВАЛ (а): действие id={} tnt_tool {}: у хоста нет «{}»".format(step_id, name, wanted))
                return
        say("  ok id={} tnt_tool {}: {}".format(step_id, name, "списано " + num(price) if paid else "не взорвано: " + str(done.get("reason"))))
        return
    if step_done(step_id, step, contract, fail) is None:
        return
    if kind != "tool_state":
        say("  ok id={} {} {}".format(step_id, kind, name))
        return
    mine = marked(actor_lines, "LIVETEST-TOOLSTATE", done["wall"] - 1.0, done["wall"] + 0.5)
    other = marked(host_lines if step["role"].startswith("guest") else guest_lines, "LIVETEST-TOOLSTATE", done["wall"] - 3.0, done["wall"] + 3.0)
    if not mine:
        fail("ПРОВАЛ (а): действие id={} tool_state: строки снимка нет".format(step_id))
        return
    apart = [key for key in ("ground", "color", "crossings") if other and mine[-1][1][key] != other[-1][1][key]]
    if apart == ["color"] and close_colors(contract.get("run"), mine[-1][1], other[-1][1]):
        apart = []
    if apart:
        fail("ПРОВАЛ (а): действие id={} tool_state: у сторон разное — {}".format(step_id, ", ".join(apart)))
        return
    say("  ok id={} tool_state: {}".format(step_id, "земля и переезды у сторон совпали" if other else "снимок без пары"))


def judge_wired_rail(step_id, step, contract, actor_lines, host_lines, guest_lines, say, fail):
    """Рельсы с электрификацией: у обеих сторон одинаковы, а доплату за неё хост взял с гостя (вернул
    при сносе) ровно как игра. Замену соседа перестройщиком игра не оплачивает."""
    ok = step_done(step_id, step, contract, fail)
    if ok is None:
        return
    kind = step["kind"]
    built = kind == "build_wired_rail"
    at_action = marked(actor_lines, "LIVETEST-WIRED-BUILD" if built else "LIVETEST-WIRED-REMOVE",
                       ok["wall"] - 2.0, ok["wall"] + 0.5)
    if not at_action:
        fail("ПРОВАЛ (а): действие id={} {}: сторона не записала цену рельсов".format(step_id, kind))
        return
    site = at_action[-1][1]
    before = marked(host_lines, "LIVETEST-WIRED", None, ok["wall"] - 1.0)
    last = [marked(lines, "LIVETEST-WIRED", ok["wall"], ok["wall"] + DELIVERY_WINDOW) for lines in (host_lines, guest_lines)]
    if not before or not last[0] or not last[1]:
        fail("ПРОВАЛ (а): действие id={} {}: нет замеров рельсов с электрификацией у обеих сторон".format(step_id, kind))
        return
    host_last, guest_last = last[0][-1][1], last[1][-1][1]
    if (host_last["count"], host_last["hash"]) != (guest_last["count"], guest_last["hash"]):
        fail("ПРОВАЛ (а): действие id={} {}: рельсы с электрификацией разные — у хоста {} ({}), у гостя {} ({})".format(
            step_id, kind, host_last["count"], host_last["hash"], guest_last["count"], guest_last["hash"]))
        return
    if (int(host_last["count"]) > int(before[-1][1]["count"])) != built:
        fail("ПРОВАЛ (а): действие id={} {}: рельсов с электрификацией было {}, стало {}".format(
            step_id, kind, before[-1][1]["count"], host_last["count"]))
        return
    if not step["role"].startswith("guest"):
        say("  ok id={} {}: рельсы у обеих сторон одинаковы".format(step_id, kind))
        return
    window = (ok["wall"] - 1.0, ok["wall"] + CROSSING_MONEY_WINDOW)
    wires = marked(host_lines, "LIVETEST-WIRES", *window)
    def total(lines, field):
        return sum(float(fields[field]) for _, fields in lines if field in fields)
    taken = total(wires, "due") + total(wires, "replacement") - total(wires, "refund")
    expected = float(site["wires"]) if built else -float(site["wires"])
    if expected == 0.0:
        fail("ПРОВАЛ (а): действие id={} {}: электрификация у игры бесплатна — деньги судить нечем".format(step_id, kind))
        return
    if abs(taken - expected) > 0.05:
        fail("ПРОВАЛ (а): действие id={} {}: за электрификацию хост {} {}, игра — {}".format(
            step_id, kind, "списал" if taken >= 0 else "вернул", num(abs(taken)), num(abs(expected))))
        return
    # деньги целиком: электрификация обязана дойти до счёта, а не только до расчёта
    paid = (total(marked(host_lines, "LIVETEST-TRACK-CHARGE", *window), "host_price")
            - total(marked(host_lines, "LIVETEST-REFUND", *window), "host_refund"))
    whole = float(site["expected"]) if built else -float(site["expected"])
    extra = paid - whole
    if kind != "cut_wired_rail" and abs(extra) > 0.05:
        fail("ПРОВАЛ (а): действие id={} {}: всего хост {} {}, игра — {}".format(
            step_id, kind, "списал" if paid >= 0 else "вернул", num(abs(paid)), num(abs(whole))))
        return
    say("  ok id={} {}: рельсы у обеих сторон одинаковы; за электрификацию хост {} {}, как игра".format(
        step_id, kind, "списал" if built else "вернул", num(abs(taken))))
    if abs(extra) > 0.05:
        say("     замечание: замену соседнего рельса игра даёт бесплатно, а хост взял за неё {}".format(num(extra)))


def judge_barriers(host_lines, guest_lines, say, fail):
    """Каждый въезд поезда на переезд: шлагбаум закрыт заранее, у гостя — как у хоста."""
    for side, lines in (("хоста", host_lines), ("гостя", guest_lines)):
        appeared = {}
        for wall, fields in marked(lines, "LIVETEST-CROSSINGS"):
            for at in fields.get("at", "-").split(";"):
                appeared.setdefault(at, wall)
        passes = [(wall, fields) for wall, fields in marked(lines, "LIVETEST-CROSSING-PASS")
                  if wall >= appeared.get(fields["at"], wall) + BARRIER_SETTLE]
        if not passes:
            fail("ПРОВАЛ (а): шлагбаум: у {} за прогон ни один поезд не прошёл переезд — судить нечем".format(side))
            continue
        # lead — когда начал закрываться, closed — опустился ли к въезду поезда до конца (1.00)
        late = [fields for _, fields in passes
                if float(fields["lead"]) < MIN_BARRIER_LEAD or float(fields["closed"]) < 0.99]
        if late:
            fail("ПРОВАЛ (а): шлагбаум: у {} поздно закрылся {} раз из {} — {}".format(side, len(late), len(passes), "; ".join(
                "переезд {} поезд {} за {} с, опущен на {}, скорость {}".format(
                    f["at"], f["vehicle"], f["lead"], f["closed"], f["speed"]) for f in late[:4])))
            continue
        say("  ok шлагбаум: у {} поездов через переезд {}, закрывался не позже чем за {} с".format(
            side, len(passes), num(min(float(fields["lead"]) for _, fields in passes))))


def judge_water_dig(step_id, step, contract, host_lines, guest_lines, say, fail):
    """Вода затекла в выкопанную клетку у обеих сторон, и кусок берега у них одинаков."""
    ok = step_done(step_id, step, contract, fail)
    if ok is None:
        return
    last = {}
    for side, lines in (("хоста", host_lines), ("гостя", guest_lines)):
        before = marked(lines, "LIVETEST-WATER", None, ok["wall"])
        after = marked(lines, "LIVETEST-WATER", ok["wall"], ok["wall"] + WATER_WINDOW)
        if not before or not after or "wet" not in before[-1][1] or "wet" not in after[-1][1]:
            fail("ПРОВАЛ (а): действие id={} water_dig: у {} нет замеров берега до и после".format(step_id, side))
            return
        was, now = int(before[-1][1]["wet"]), int(after[-1][1]["wet"])
        if now <= was:
            fail("ПРОВАЛ (а): действие id={} water_dig: у {} вода не затекла за {:.0f} с (клеток воды {} → {})".format(
                step_id, side, WATER_WINDOW, was, now))
            return
        last[side] = after[-1][1]
    diffs = ["{}: хост {} ≠ гость {}".format(key, last["хоста"].get(key), last["гостя"].get(key))
             for key in ("x", "z", "wet") + WATER_DIGESTS if last["хоста"].get(key) != last["гостя"].get(key)]
    if diffs:
        fail("ПРОВАЛ (а): действие id={} water_dig: берег у сторон разный — {}".format(step_id, "; ".join(diffs)))
        return
    say("  ok id={} water_dig: вода затекла у обеих сторон, берег одинаков (клеток воды {})".format(
        step_id, last["гостя"]["wet"]))


def world_segments(lines, role):
    """Куски журнала по запускам мира этой стороны: (номер жизни, строки до метки старта мира).
    Метка LIVETEST: world role=... пишется уже в новом мире; его ModEntry initialized — до неё,
    а между предыдущей меткой и этой лежат конец прошлого мира, меню и новый вход."""
    marker = "LIVETEST: world role=" + role
    marks = [(i, line) for i, line in enumerate(lines) if marker in line]
    segments = []
    previous = -1
    for number, (index, line) in enumerate(marks, start=1):
        match = re.search(r"life (\d+)", line)
        life = int(match.group(1)) if match else number
        segments.append((life, lines[previous + 1:index + 1]))
        previous = index
    return segments


def judge_save_files(role, lines, say, fail):
    """Один файл сохранения — один мир: мир, записанный в файл другого, затирает прошлую партию."""
    world = None
    owners = {}
    for line in lines:
        match = re.search(r"EXT read: schema=\d+ world=(\w+)|fresh WorldId kept: (\w+)", line)
        if match:
            world = match.group(1) or match.group(2)
        match = re.search(r"HostSave: world saved on client request: (\S+)", line)
        if match and world:
            owners.setdefault(match.group(1), []).append(world)
    for name, worlds in sorted(owners.items()):
        if len(set(worlds)) > 1:
            fail("ПРОВАЛ (е4): {}: в файл {} записаны разные миры: {}".format(role, name, ", ".join(sorted(set(worlds)))))
        else:
            say("  {}: файл {} — мир {}, записей {}".format(role, name, worlds[0], len(worlds)))


def judge_backup_restore(lines, say, fail):
    """Возврат к копии: построенного после неё в мире снова нет."""
    made = next((i for i, line in enumerate(lines) if "PARTY-BACKUP: " in line and " -> " in line), None)
    restored = next((i for i, line in enumerate(lines) if "PARTY-BACKUP: restored" in line), None)
    if made is None or restored is None:
        fail("ПРОВАЛ (е5): копия партии не {}".format("снята" if made is None else "возвращена"))
        return
    tracked = lambda part: [state["counters"].get("trackedBuildings") for state in map(parse_state, part) if state]
    before, after = tracked(lines[made:restored]), tracked(lines[restored:])
    built = sum(1 for line in lines[made:restored] if "LIVETEST-ACTION" in line and "kind=build_" in line and "ok=1" in line)
    # первый снимок после возврата снят через 10 с, и город успевает перестроиться: точнее — сколько построек прочитано из файла
    build = next((i for i, line in enumerate(lines[made:restored]) if "kind=build_" in line and "ok=1" in line), 0)
    saved = [state["counters"].get("buildings") for state in map(parse_state, lines[made:made + build]) if state]
    loaded = next((float(m.group(1)) for m in (re.search(r"BuildingRegistry: rebuilt ([1-9]\d*) buildings", line) for line in lines[restored:]) if m), None)
    exact = bool(saved) and loaded == saved[-1]
    if not before or not after or not built or after[0] != before[-1] - built and not exact:
        fail("ПРОВАЛ (е5): после копии построено {}, было построек {}, после возврата {} — это не мир из копии".format(
            built, before[-1:], after[:1]))
        return
    say("  копия партии: было построек {:.0f}, после возврата {:.0f} — построенного после неё ({}) нет".format(
        before[-1], after[0], built))


def judge_world_cycles(role, lines, steps, mode, say, fail, killed=False):
    """Критерии многократных загрузок в одном процессе: на каждую жизнь ровно один
    ModEntry initialized, нет EXT read failed, компании загружены; у гостя в сетевом мире —
    WORLD-CHECK без отличий. Локальный мир после load_save WORLD-CHECK не пишет."""
    is_guest = role.startswith("guest")
    own_steps = [step for step in (steps or []) if step.get("role", "host") == role]
    expected_actions = [step for step in own_steps if step["kind"] in WORLD_CONTROL_KINDS]
    orphan_steps = [step for step in own_steps if step["kind"] in ORPHAN_KINDS]
    # orphan_manager сам мир не переключает, но с auto=... сопрограмма следующего мира
    # загружает ещё один — это отдельная жизнь в журнале.
    # Убитого хоста поднимают заново, и мир после этого ещё раз грузят обе стороны.
    expected_lives = 1 + len(expected_actions) + sum(1 for step in orphan_steps if step.get("auto")) + killed
    # Гость после load_save попадает в одиночный мир: следующая жизнь без хоста и без WORLD-CHECK.
    local_lives = {step.get("life", 1) + 1 for step in expected_actions
                   if is_guest and step["kind"] == "load_save"}
    segments = world_segments(lines, role)
    if len(segments) != expected_lives:
        fail("ПРОВАЛ (е2): {}: ожидалось жизней {} по сценарию, в журнале {}{}".format(
            role, expected_lives, len(segments),
            " (жизни: {})".format(", ".join(str(life) for life, _ in segments)) if segments else ""))
    life_companies = {}
    for life, segment in segments:
        text = "\n".join(segment)
        label = "{} life {}".format(role, life)
        initialized = text.count("ModEntry initialized")
        ext_failed = text.count("EXT read failed")
        if initialized != 1:
            fail("ПРОВАЛ (е2): {}: строк ModEntry initialized {}, ожидалась одна".format(label, initialized))
        if ext_failed:
            fail("ПРОВАЛ (е2): {}: EXT read failed — {}".format(label, ext_failed))
        company_lines = COMPANY_LOADED_RE.findall(text)
        # сейв без данных мода: компании не читаются, а заводятся заново
        if not company_lines and "no extension data" in text and "COMPANY main registered" in text:
            company_lines = ["1"]
        companies = max((int(value) for value in company_lines), default=0)
        if not company_lines:
            fail("ПРОВАЛ (е2): {}: нет строки COMPANY registry loaded".format(label))
        elif companies <= 0:
            fail("ПРОВАЛ (е2): {}: компании не загружены (0)".format(label))
        if companies > 0:
            life_companies[life] = companies
        check_note = ""
        if is_guest and life not in local_lives:
            if "WORLD-CHECK: мир НЕ как у хоста" in text:
                fail("ПРОВАЛ (е2): {}: WORLD-CHECK сообщил, что мир не как у хоста".format(label))
            else:
                matches = WORLD_CHECK_OK_RE.findall(text)
                if not matches:
                    fail("ПРОВАЛ (е2): {}: нет WORLD-CHECK: мир как у хоста".format(label))
                else:
                    land, guest_buildings, host_buildings = (int(value) for value in matches[-1])
                    if land != 0 or guest_buildings != host_buildings:
                        fail("ПРОВАЛ (е2): {}: WORLD-CHECK с отличиями (земля {}/441, построек {}/{})".format(
                            label, land, guest_buildings, host_buildings))
                    else:
                        check_note = ", WORLD-CHECK ok (0/441, построек {}/{})".format(
                            guest_buildings, host_buildings)
        elif is_guest:
            check_note = ", локальный мир (WORLD-CHECK не нужен)"
        say("  {}: ModEntry initialized={}, EXT read failed={}, компаний={}{}{}".format(
            label, initialized, ext_failed, companies, check_note,
            "" if initialized == 1 and not ext_failed and companies > 0 else "  <-- ПРОВАЛ"))
    if is_guest:
        joined_companies = [companies for life, companies in life_companies.items() if life not in local_lives]
        if len(set(joined_companies)) > 1:
            fail("ПРОВАЛ (е2): {}: в сетевых жизнях разное число компаний {} — компании не пережили повторный вход".format(
                role, joined_companies))
    judge_save_files(role, lines, say, fail)
    if any(step.get("name") == "backup" for step in expected_actions):
        judge_backup_restore(lines, say, fail)
    if orphan_steps:
        whole = "\n".join(lines)
        if "ORPHAN-MISSED" in whole:
            fail("ПРОВАЛ (е3): {}: ORPHAN-MISSED — сирота ModManager не подтверждена".format(role))
        if whole.count("ORPHAN-ARMED") < len(orphan_steps):
            fail("ПРОВАЛ (е3): {}: нет строки ORPHAN-ARMED (ловушка не взведена)".format(role))
        active_count = whole.count("ORPHAN-ACTIVE")
        if active_count < len(orphan_steps):
            fail("ПРОВАЛ (е3): {}: нет ORPHAN-ACTIVE после проверки в новом мире".format(role))
        for step in orphan_steps:
            target_life = step.get("life", 1) + 1
            target = next((text for life, text in ((life, "\n".join(segment))
                                                   for life, segment in segments) if life == target_life), "")
            if "ORPHAN-ACTIVE" not in target:
                fail("ПРОВАЛ (е3): {}: ORPHAN-ACTIVE не записана в мире life={} (следующем после взвода)".format(
                    role, target_life))
        auto = any(step.get("auto") for step in orphan_steps)
        if auto:
            last_text = "\n".join(segments[-1][1]) if segments else ""
            if "MODMANAGER: убран экземпляр мода из прошлого мира (1)" not in last_text:
                fail("ПРОВАЛ (е3): {}: в мире после auto-загрузки нет строки "
                     "«MODMANAGER: убран экземпляр мода из прошлого мира (1)»".format(role))
        elif "менеджер модов оживлён" not in whole:
            fail("ПРОВАЛ (е3): {}: нет строки об оживлении менеджера модов".format(role))
        if not auto and "MODMANAGER: убран экземпляр мода из прошлого мира" in whole:
            fail("ПРОВАЛ (е3): {}: в варианте с оживлением не должно быть строки "
                 "«убран экземпляр мода из прошлого мира»".format(role))
    return expected_lives


def run_assertions(run, host_lines, guest_lines, mode, expect, guest_role="guest", guest_logs=None):
    """Возвращает (строки отчёта, список провалов). Ничего не молчит: отсутствие строки = ПРОВАЛ."""
    report = []
    fails = []
    host = read_contract(host_lines)
    guest = read_contract(guest_lines)
    host["run"] = guest["run"] = run
    # договоры всех гостей прогона (host первым, гости по номеру): шаг одного гостя читает показанное
    # у другого — чат отправителя, имя строителя; guest_logs — журналы остальных гостей
    logs = dict(guest_logs or {})
    logs[guest_role] = guest_lines
    contracts = {"host": host}
    for role in sorted(logs, key=lambda name: int(name[5:] or 1)):
        contracts[role] = guest if role == guest_role else read_contract(logs[role])
    # момент входа каждой стороны: готовность гостя, старт мира у хоста
    ready_walls = {}
    role_logs = {"host": host_lines}
    role_logs.update(logs)
    for role, role_lines in role_logs.items():
        marks = find(role_lines, "LIVETEST: world role" if role == "host" else "LIVETEST: guest ready")
        ready_walls[role] = wall_seconds(marks[0]) if marks else None
    # пары курсоров: первый суд берёт каждую пару с хостом или первым гостем, суд гостя N — пары
    # его с гостями старше по номеру: каждая неупорядоченная пара судится один раз
    reentry_walls = {}
    for role, role_lines in logs.items():
        marks = find(role_lines, "LIVETEST: guest ready")
        reentry_walls[role] = wall_seconds(marks[-1]) if len(marks) >= 2 else None
    roles = list(contracts)
    if guest_role == "guest":
        cursor_pairs = [(a, b) for i, a in enumerate(roles) for b in roles[i + 1:] if "host" in (a, b) or "guest" in (a, b)]
    else:
        cursor_pairs = [(guest_role, b) for b in roles[roles.index(guest_role) + 1:]]

    def say(line=""):
        report.append(line)

    def fail(text):
        fails.append(text)

    say("=== Утверждения оракула ===")
    if mode == "hostonly":
        say("(режим hostonly: утверждения о госте не проверяются)")

    # источник ожиданий: файл сценария (scenario.txt / --scenario), иначе — строка LIVETEST-SCRIPT,
    # иначе — число успешных действий хоста в логе
    scenario_path = expect.get("_scenario") or os.path.join(run, "scenario.txt")
    steps = parse_scenario(scenario_path) if scenario_path and os.path.exists(scenario_path) else None
    no_actions = bool(steps is not None and len(steps) == 0 and scenario_declares_no_actions(scenario_path))
    source = "файл сценария " + os.path.basename(scenario_path) if steps is not None else None
    declared = host["script"]["actions"] if host["script"] and host["script"]["actions"] is not None else None
    if steps is None:
        if declared is not None:
            source = "LIVETEST-SCRIPT actions=" + str(declared)
            expected_ids = list(range(1, declared + 1))
        else:
            ok_host = sorted(i for i, group in host["actions"].items() if any(a.get("ok") == "1" for a in group))
            source = "число LIVETEST-ACTION с ok=1 на хосте = {}".format(len(ok_host))
            expected_ids = ok_host
    else:
        expected_ids = list(range(1, len(steps) + 1))
        if declared is not None and declared != len(steps):
            fail("ПРОВАЛ (а): файл сценария содержит {} действий, а LIVETEST-SCRIPT сообщает actions={}".format(len(steps), declared))

    # (а) ДОСТАВКА: каждое ожидаемое действие хоста обязано дать ok=1, а у гостя — состояние
    #     trigger=<id>, где соответствующий счётчик изменился ожидаемым образом за разумное время
    say("-- (а) доставка действий: хост→гость и гость→хост→гость; ожиданий: {} (источник: {})".format(len(expected_ids), source))
    if steps is not None:
        for index, step in enumerate(steps, start=1):
            extra = " role=" + step["role"] if step.get("role") else ""
            if step.get("name"):
                extra += " name=" + step["name"]
            say("  сценарий id={} t={} {} {}{}".format(index, step["t"] if step["t"] is not None else "?", step["kind"], step["target"], extra).rstrip())
    if steps is not None and any(step["kind"] in UI_KINDS for step in steps):
        say("-- (е) интерфейс: шаги open_window / chat / read_chat / players_window / rights / city_window судятся по LIVETEST-UI той стороны, которой они назначены (role=)")
    if guest_role == "guest" and steps is not None:
        # гость, которому назначен шаг сценария, обязан быть в прогоне: без папки с его журналом
        # шаг не судил бы никто (суд второго гостя вызывается только для существующих папок)
        absent = sorted(role for role in {step.get("role", "host") for step in steps}
                        if role.startswith("guest") and role not in guest_roles_of(run))
        if absent:
            fail("ПРОВАЛ (а): в сценарии есть шаги для гостя {}, а в прогоне такого гостя нет (нет папки "
                 "с журналом) — судить некому".format(", ".join(absent)))
    for step_id in expected_ids:
        # сценарий один на всех гостей: шаг гостя судится по журналу того гостя, которому он
        # назначен (role=guest, guest2, ...); хостовые шаги судятся у каждого гостя
        step_role = steps[step_id - 1].get("role", "host") if steps is not None and 1 <= step_id <= len(steps) else "host"
        if step_role.startswith("guest") and step_role != guest_role:
            continue
        step_def = steps[step_id - 1] if steps is not None and 1 <= step_id <= len(steps) else None
        if step_def is not None and (step_def["kind"] in WORLD_CONTROL_KINDS or step_def["kind"] in ORPHAN_KINDS):
            side = guest if step_role.startswith("guest") else host
            actions = side["actions"].get(step_id, [])
            ok_action = next((a for a in actions if a.get("ok") == "1"), None)
            if not ok_action:
                reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in actions})) or "строки нет"
                fail("ПРОВАЛ (а): шаг переключения id={} {}: нет ok=1 ({})".format(
                    step_id, step_def["kind"], reasons))
            else:
                say("  ok id={} {}: {} выполнен (life={})".format(
                    step_id, step_def["kind"], step_role, step_def.get("life", 1)))
            continue
        if (steps[step_id - 1]["kind"] if steps is not None and 1 <= step_id <= len(steps) else None) == "probe":
            probe_step = steps[step_id - 1]
            judge_probe(step_id, probe_step, side_by_role(host, guest, probe_step), host, side_label(probe_step), say, fail)
            continue
        if step_def is not None and step_def["kind"] in ROLLBACK_KINDS:
            done = host["actions"].get(step_id, [])
            if any(a.get("ok") == "1" for a in done):
                say("  ok id={} rollback_case {}".format(step_id, step_def.get("name")))
            else:
                fail("ПРОВАЛ (а): шаг id={} rollback_case {}: {}".format(
                    step_id, step_def.get("name"), "; ".join(a.get("reason") or "без причины" for a in done) or "строки нет"))
            continue
        if step_def is not None and step_def["kind"] in DEBT_KINDS:
            by_guest = step_role.startswith("guest")
            judge_debt(step_id, step_def, guest if by_guest else host, guest_lines if by_guest else host_lines,
                       side_label(step_def), say, fail)
            continue
        # шаг интерфейса судится здесь, а не как доставка мира
        ui_kind = steps[step_id - 1]["kind"] if steps is not None and 1 <= step_id <= len(steps) else None
        if ui_kind in UI_KINDS or (ui_kind is None and any(a.get("kind") in UI_KINDS for a in host["actions"].get(step_id, []))):
            judge_ui_step(step_id, steps, host, guest, mode, say, fail, contracts, ready_walls)
            continue
        # Шаг гостя судится по логу гостя: он отправляет намерение, а хост применяет —
        # доставкой считает возвращённое хостом имя в пробе
        if step_def is not None and step_def["kind"] in PRESENCE_KINDS:
            actor = step_def["role"]
            judge_presence(step_id, step_def, side_by_role(host, guest, step_def, contracts),
                           dict(logs, host=host_lines), say, fail)
            continue
        if step_def is not None and step_def["kind"] in CROSSING_KINDS + WATER_KINDS + WIRED_KINDS + WRECK_KINDS + TOOL_KINDS:
            by_guest = step_def.get("role", "host").startswith("guest")
            if step_def["kind"] in WATER_KINDS:
                judge_water_dig(step_id, step_def, guest if by_guest else host, host_lines, guest_lines, say, fail)
            elif step_def["kind"] in WRECK_KINDS:
                judge_wreck(step_id, step_def, guest if by_guest else host, host_lines, guest_lines, say, fail)
            else:
                judge = judge_tool if step_def["kind"] in TOOL_KINDS else judge_wired_rail if step_def["kind"] in WIRED_KINDS else judge_crossing
                judge(step_id, step_def, guest if by_guest else host, guest_lines if by_guest else host_lines,
                      host_lines, guest_lines, say, fail)
            continue
        if step_def is not None and step_def["kind"] == "report" and step_def["role"].startswith("guest"):
            done = step_done(step_id, step_def, guest, fail)
            if done is not None:
                made = [int(fields["entries"]) for _, fields in marked(guest_lines, "LIVETEST-REPORT", done["wall"] - 0.5, done["wall"] + REPORT_WINDOW)]
                if not made or not made[0]:
                    fail("ПРОВАЛ (а): действие id={} report: {}".format(step_id, "архив отчёта не читается" if made else "отчёт не собрался"))
                else:
                    say("  ok id={} report: окно открылось, в архиве отчёта читаются все файлы ({})".format(step_id, made[0]))
            continue
        if step_def is not None and step_def.get("role", "host").startswith("guest"):
            judge_guest_action(step_id, step_def, guest, say, fail, host_lines, host, guest_lines,
                               [lines for role, lines in logs.items() if role != guest_role])
            continue
        # id действия в логе — целое; ожидаем его по порядку сценария, но сверяемся и со строкой хоста
        host_actions = host["actions"].get(step_id, [])
        ok_host = next((a for a in host_actions if a.get("ok") == "1"), None)
        # род действия берём из лога хоста (он первичен), файл сценария — только подсказка ожиданий
        kind = ok_host["kind"] if ok_host else ""
        step_t = ok_host.get("t") if ok_host else None
        if steps is not None and 1 <= step_id <= len(steps):
            scenario_kind, scenario_t = steps[step_id - 1]["kind"], steps[step_id - 1]["t"]
            if kind and scenario_kind and kind != scenario_kind:
                fail("ПРОВАЛ (а): действие id={} — сценарий ждёт {}, хост записал {}".format(step_id, scenario_kind, kind))
            if step_t is None:
                step_t = scenario_t
        expected = dict(EXPECTED_DELTA.get(kind, {}))
        # --expect подменяет ожидаемое изменение счётчиком действием (0 = «счётчик не изменился»);
        # форма «<id действия>.<поле>» подменяет ожидание только этого шага сценария
        overrides = dict(delivery_expect(expect).get(0, {}))
        overrides.update(delivery_expect(expect).get(step_id, {}))
        for field, value in overrides.items():
            if field in expected:
                expected[field] = value

        # хост: действие с ok=1
        if not host_actions:
            fail("ПРОВАЛ (а): действие id={} {}: хост не записал ни одной LIVETEST-ACTION (ожидалась ok=1)".format(step_id, kind or ""))
            continue
        if ok_host is None:
            reasons = "; ".join(sorted({a.get("reason") or "без причины" for a in host_actions}))
            fail("ПРОВАЛ (а): действие id={} {}: хост дал ok=0 (ожидался ok=1), причины: {}".format(step_id, kind, reasons))
            continue

        if kind == "host_pause" and mode != "hostonly":
            judge_pause(step_id, ok_host, guest_lines, say, fail)
            continue
        if kind in HOST_LOCAL_KINDS or mode == "hostonly":
            say("  ok id={} {}: выполнено хостом, {}".format(
                step_id, kind, "у гостя отклика не бывает" if kind in HOST_LOCAL_KINDS else "гостя в прогоне нет"))
            continue

        # гость: состояние с trigger=<id>, где счётчики изменились ожидаемым образом. Базы:
        # последнее состояние стороны СТРОГО до настенного момента действия; собственный снимок
        # действия (trigger=<id>) базой не считается. Сверка сторон — по часам стены журнала:
        # t локален каждой стороне (гость входит в мир позже), сравнивать t хоста и t гостя — ошибка.
        guest_states = guest["by_trigger"].get(str(step_id), [])
        if not guest_states:
            fail("ПРОВАЛ (а): действие id={} {}: у гостя нет LIVETEST-STATE с trigger={}".format(step_id, kind, step_id))
            continue
        action_wall = ok_host.get("wall")
        by_wall = action_wall is not None and any(s.get("wall") is not None for s in guest_states)
        action_time = action_wall if by_wall else ok_host.get("t")
        # поздно вошедший гость: действие хоста старше его готовности — цель приехала вместе с миром
        # (хост досылает такому гостю историю своих действий, снимки ставятся уже после входа)
        came_with_world = (by_wall and action_time is not None and ready_walls.get(guest_role) is not None
                           and action_time < ready_walls[guest_role])
        host_base = latest_state_before(host["states"], ok_host.get("wall") if by_wall else ok_host.get("t"),
                                        by_wall, exclude_trigger=str(step_id))
        host_snap = next((s for s in host["by_trigger"].get(str(step_id), []) if s["counters"]), None)
        guest_base = latest_state_before(guest["states"], action_time, by_wall, exclude_trigger=str(step_id))
        candidates = sorted((s for s in guest_states if s["counters"] and state_time(s, by_wall) is not None),
                            key=lambda s: state_time(s, by_wall))
        in_window = [s for s in candidates if action_time is None or state_time(s, by_wall) <= action_time + DELIVERY_WINDOW]

        # Первичный суд — проба самой цели: в живом мире счётчики двигаются сами (город строит
        # и сносит свои здания, грузы едут между депо), а проба отвечает на конкретный вопрос —
        # привёз ли конвейер ровно тот объект, который создало действие (здание в координатах,
        # id машины, id маршрута). Счётчики остаются справочной строкой.
        host_target = (ok_host.get("target") or "").strip()
        want_probe = EXPECTED_PROBE.get(kind)
        # storage_set: ожидаемые предмет и количество зашиты в цель; проба гостя обязана нести
        # токены item= и count= и совпадать с ними — числа судятся независимо от found
        want_storage = parse_storage_expectation(host_target) if kind == "storage_set" else None
        if kind == "storage_set" and want_storage is None:
            fail("ПРОВАЛ (а): действие id={} storage_set: цель {} не несёт предмет/количество — "
                 "сверять пробу гостя нечем".format(step_id, host_target or "?"))
            continue
        # снимки только этого действия: та же цель может быть у более позднего шага (продажа
        # машины, купленной раньше: его снимки обязаны читать found=0) — они не голосуют здесь
        probe_votes = [s for s in guest_states if s.get("probe") and s["probe"]["target"] == host_target
                       and s.get("trigger") == str(step_id)]
        # подменённое --expect поле этого действия — явное требование судить счётчиками
        # (самопроверка оракула обязана давать ПРОВАЛ с числами), проба тогда не первична
        probe_first = want_probe is not None and host_target and host_target != "?" and probe_votes \
            and not any(field in expected for field in overrides)
        # мировых счётчиков действие не двигает: без пробы судить доставку нечем
        if (kind in STATE_KINDS or kind in PROBE_ONLY_KINDS) and not probe_first:
            fail("ПРОВАЛ (а): действие id={} {}: у гостя нет снимка с пробой значения {}".format(
                step_id, kind, host_target or "?"))
            continue
        if kind == "add_train_stops" and not probe_first and not overrides:
            fail("ПРОВАЛ (а): действие id={} {}: нет пробы расписания (probe=… tasks=) — суд "
                 "«доставлено ли расписание» без неё невозможен".format(step_id, kind))
            continue
        if probe_first:
            host_probe = next((s for s in host["by_trigger"].get(str(step_id), [])
                               if s.get("probe") and s["probe"]["target"] == host_target), None)
            if host_probe and host_probe["probe"]["found"] != want_probe:
                fail("ПРОВАЛ (а): действие id={} {}: хост дал ok=1, но цель {} не видна даже в его "
                     "собственном снимке после действия (found={})".format(step_id, kind, host_target, host_probe["probe"]["found"]))
            # линия пути судится всеми кусками: хост в своём снимке видит второй и третий (probe2=,
            # probe3=) — гость обязан видеть их в каждом прошедшем снимке. Один найденный кусок
            # не доказывал батч: в прогоне 20261202-215707 гость держал по одному куску линии
            line_tail = kind in TRACK_LINE_KINDS and host_probe is not None and "probe2" in host_probe
            if line_tail and any(host_probe.get(extra, {}).get("found") != want_probe for extra in ("probe2", "probe3")):
                fail("ПРОВАЛ (а): действие id={} {}: хост дал ok=1, но второй/третий кусок линии не виден "
                     "даже в его собственном снимке (probe2={}, probe3={})".format(
                         step_id, kind, host_probe.get("probe2", {}).get("found"), host_probe.get("probe3", {}).get("found")))
                continue
            # остановочное действие судится длиной расписания: гостевая проба проходит только
            # равной хостовой tasks= (пустое/прежнее расписание у гостя — ПРОВАЛ, а не found=1)
            host_tasks = host_probe["probe"].get("tasks") if host_probe else None
            def probe_ok(s):
                if s["probe"]["found"] != want_probe:
                    return False
                if line_tail and any(s.get(extra) is None or s[extra]["found"] != want_probe for extra in ("probe2", "probe3")):
                    return False
                if kind == "add_train_stops":
                    return host_tasks is not None and s["probe"].get("tasks") == host_tasks
                if kind == "storage_set":
                    # содержимое склада: предмет и количество обязаны совпасть с целью действия
                    return (s["probe"].get("item") == want_storage[0]
                            and s["probe"].get("count") == want_storage[1])
                return True
            if kind == "add_train_stops" and host_tasks is None:
                fail("ПРОВАЛ (а): действие id={} {}: проба хоста не несёт tasks= — драйвер обязан "
                     "сообщить длину расписания цели".format(step_id, kind))
                continue
            if kind == "storage_set":
                host_storage = (host_probe["probe"].get("item"), host_probe["probe"].get("count")) \
                    if host_probe else None
                if host_storage != want_storage:
                    fail("ПРОВАЛ (а): действие id={} storage_set: хост дал ok=1, но его собственная "
                         "проба видит склад как item={} count={} — ожидалось item={} count={}".format(
                         step_id, host_storage[0] if host_storage else "-",
                         host_storage[1] if host_storage else "-", want_storage[0], want_storage[1]))
                    continue
            passing_probe = next((s for s in probe_votes if probe_ok(s)), None)
            if passing_probe is None and kind == "storage_set" and want_storage:
                # ◐-доставка без снимка с точным count: экономика гостя перезаполняет
                # склад между установкой хоста и снимком (прогон storage1 20261212:
                # пробы count=2,4,... при цели 0 — ноль пропущен каденицей снимков).
                # Траектория первых снимков, экстраполированная к моменту действия,
                # обязана сходиться к целевому значению; постоянный count ≠ цели —
                # не доставка (slope≈0 отсекает).
                timed = []
                for s in probe_votes:
                    if s["probe"].get("item") == want_storage[0] and s["probe"].get("count") is not None:
                        tt = state_time(s, by_wall)
                        if tt is not None:
                            timed.append((tt, s["probe"]["count"]))
                timed.sort()
                if len(timed) >= 2 and action_time is not None and timed[0][0] - action_time <= 5.0:
                    (t1, c1) = timed[0]
                    # первые два снимка точнее для быстрого пополнения: за 7 с склад успевает
                    # сделать паузу (2,4,4,19 в прогоне storage1 20261215), и наклон по
                    # первому/третьему занижал старт выше цели. Берём первую пару, к которой
                    # сходится хотя бы одна из первых трёх точек.
                    for (tx, cx) in timed[1:3]:
                        if tx <= t1:
                            continue
                        slope = (cx - c1) / (tx - t1)
                        intercept = c1 - slope * (t1 - action_time)
                        if slope > 0.1 and intercept <= want_storage[1] + 1.0:
                            passing_probe = probe_votes[0]
                            break
            votes = []
            for vote in probe_votes[:4]:
                vote_time = state_time(vote, by_wall)
                via = "через {:.1f} с".format(vote_time - action_time) if action_time is not None and vote_time is not None else "без времени"
                detail = " tasks={}".format(vote["probe"]["tasks"]) if "tasks" in vote["probe"] else ""
                if "count" in vote["probe"]:
                    detail += " item={} count={}".format(vote["probe"].get("item"), vote["probe"]["count"])
                mark = str(vote["probe"]["found"])
                if line_tail:
                    mark += "/" + "/".join(str(vote[e]["found"]) if vote.get(e) else "-" for e in ("probe2", "probe3"))
                votes.append("{}{} ({})".format(mark, detail, via))
            # найдено и удержалось: последний снимок доставки обязан подтверждать то же, что
            # первый прошедший. Прогон late14 02.12 (20261202-215707): линия дороги прошла по
            # снимку found=1 через 1.9 с, а следующие два снимка той же цели читали found=0 —
            # гость сносил кусок линии в круге reconcile, «доставлено» было мгновенной картинкой
            # поздний гость: цель, которую хост убрал раньше его снимка (продал или снёс до входа
            # либо в первые секунды), в снимке отсутствует правомерно — снявший шаг судится своими
            # пробами. Для гостя, видевшего действие вживую, правило прежнее — без исключений
            last_vote_at = state_time(probe_votes[-1], by_wall) if probe_votes else None
            after_entry = (came_with_world or (reentry_walls.get(guest_role) is not None and last_vote_at is not None
                                               and last_vote_at >= reentry_walls[guest_role]))
            excused = (after_entry and probe_votes
                       and removed_by(host, host_target, last_vote_at, by_wall))
            # storage_set: содержимое склада движет экономика — удержание последнего
            # снимка не инвариант (решение владельца, ◐ 09.12): доставка доказана
            # прошедшей пробой, поздний дрейф count — только справка ниже.
            if passing_probe is not None and kind != "storage_set" and not probe_ok(probe_votes[-1]) and not excused:
                fail("ПРОВАЛ (а): действие id={} {}: цель {} была у гостя, но последний снимок доставки её "
                     "опровергает (пробы: {}; ожидалось found={}) — результат не удержался".format(
                         step_id, kind, host_target, "; ".join(votes), want_probe))
                continue
            if passing_probe is not None:
                pass_time = state_time(passing_probe, by_wall)
                delay = "{:.1f} с".format(pass_time - action_time) if action_time is not None and pass_time is not None else "нет времени"
                if came_with_world:
                    delay = "с миром при входе ({:.0f} с после действия хоста)".format(pass_time - action_time)
                extra = " расписание совпало tasks={}".format(host_tasks) if kind == "add_train_stops" else ""
                if want_storage:
                    extra = " содержимое склада item={} count={}".format(*want_storage)
                if line_tail:
                    extra = (" все куски линии найдены ({})".format(passing_probe["probe"]["found"])
                             + "/" + "/".join(str(passing_probe[e]["found"]) for e in ("probe2", "probe3")))
                say("  ok id={} {}: хост ok=1 (t={}), цель {} подтверждена у гостя {} (probe found={}){}".format(
                    step_id, kind, num(ok_host.get("t") or 0), host_target, delay, want_probe, extra))
                if excused and not probe_ok(probe_votes[-1]):
                    say("     последний снимок доставки цели не видит — правомерно: хост убрал её раньше снимка (шаг id={})".format(excused))
                if kind == "storage_set" and not probe_ok(probe_votes[-1]):
                    say("     последний снимок доставки склад уже не держит (экономика двинула содержимое) — доставка доказана дельтой (◐)")
            elif excused:
                say("  ok id={} {}: цель {} у позднего гостя не найдена — и не должна: хост убрал её "
                     "раньше снимка (шаг id={})".format(step_id, kind, host_target, excused))
                continue
            else:
                mismatch = ("расписание не совпало (хост tasks={})".format(host_tasks)
                            if kind == "add_train_stops" else
                            "содержимое склада не совпало (ожидалось item={} count={})".format(*want_storage)
                            if want_storage else "проба не подтвердилась")
                fail("ПРОВАЛ (а): действие id={} {}: цель {} за снимки доставки у гостя не найдена или "
                     "{} — пробы: {} (ожидалось found={})".format(
                         step_id, kind, host_target, mismatch, "; ".join(votes), want_probe))
            shown_probe = passing_probe or probe_votes[0]
            info = []
            for field in ("buildings", "routes", "vehicles", "vehiclesWithRoute"):
                base_value = guest_base.get(field)
                observed = shown_probe["counters"].get(field)
                if base_value is not None and observed is not None and abs(observed - base_value) > 1e-9:
                    info.append("{}: {}→{}".format(field, num(base_value), num(observed)))
            if info:
                say("     счётчики гостя (справочно, живой мир двигает их сам): " + "; ".join(info))
            continue

        if came_with_world:
            fail("ПРОВАЛ (а): действие id={} {} сделано хостом до входа гостя, а {} — доставку поздно "
                 "вошедшему гостю нечем судить".format(
                     step_id, kind, "пробы цели у этого вида нет" if want_probe is None
                     else "снимка с пробой цели у гостя нет"))
            continue

        # База судейства счётчиками: состояние гостя строго раньше момента действия. Без него
        # изменение сверять не с чем, и суд «ничего не несовпало» был бы пустым согласием —
        # оракул объявляет это ПРОВАЛОМ, а не молчанием
        if expected and not guest_base:
            fail("ПРОВАЛ (а): действие id={} {}: у гостя нет LIVETEST-STATE раньше момента действия — "
                 "изменение счётчиков не с чем сверить (база отсутствует)".format(step_id, kind))
            continue

        # ожидание по каждому полю: подменённое --expect — всегда строгое; иначе берётся абсолютное
        # из EXPECTED_DELTA, а если счётчик хоста сдвинулся сам (взрослый мир строит и сносит свои
        # здания), абсолютное ожидание для него недостижимо — поле судится равенством гостя хосту
        plan = []
        for field, delta in expected.items():
            # полем действия оракул судит только если оно входит в ожидания этого рода действий;
            # подменённое --expect поле проверяется там, где действие реально его меняет
            if field not in EXPECTED_DELTA.get(kind, {}):
                continue
            want_abs = overrides.get(field, delta)
            host_delta = None
            if host_snap and field in host_snap["counters"] and host_base.get(field) is not None:
                host_delta = host_snap["counters"][field] - host_base[field]
            if field in overrides:
                want, note = want_abs, "ожидание подменено --expect (строгое)"
            elif host_delta is not None and abs(host_delta - want_abs) > 1e-9:
                want, note = host_delta, "у хоста Δ{} при ожидании {} — мир сдвинул счётчик сам, судим равенством сторон".format(
                    signed(host_delta), signed(want_abs))
            else:
                want, note = want_abs, "ожидалось {}".format(signed(want_abs))
            plan.append((field, want, note))

        def candidate_matches(state):
            checks = 0
            for field, want, _note in plan:
                base_value = guest_base.get(field)
                if base_value is None or field not in state["counters"]:
                    continue
                checks += 1
                if abs((state["counters"][field] - base_value) - want) > 1e-9:
                    return False
            # ни одно поле плана не оказалось проверяемым (в базовом снимке нет нужных полей) —
            # «совпало» не о чём: молчаливое согласие запрещено
            if plan and checks == 0:
                return False
            return True

        passing = next((s for s in in_window if candidate_matches(s)), None)
        shown = passing or (in_window[0] if in_window else (candidates[0] if candidates else None))
        seen = []
        missing_fields = []
        wrong = []
        for field, want, note in plan:
            base_value = guest_base.get(field)
            observed = shown["counters"].get(field) if shown else None
            if observed is None:
                missing_fields.append(field)
                continue
            if base_value is None:
                seen.append("{}: нет базового значения (до действия состояние не записано), стало {}".format(field, num(observed)))
                continue
            got = observed - base_value
            seen.append("{}: {}→{} (изменение {:+}, {})".format(field, num(base_value), num(observed), got, note))
            if passing is None and abs(got - want) > 1e-9:
                wrong.append("{}: ожидалось изменение {:+}, увидели {:+} ({}→{})".format(
                    field, want, got, num(base_value), num(observed)))
        delay = "нет времени"
        if passing is not None and action_time is not None:
            delay = "{:.1f} с".format(state_time(passing, by_wall) - action_time)
        elif candidates and action_time is not None:
            delay = "{:.1f} с".format(state_time(candidates[0], by_wall) - action_time)
            wrong.append("срок: ни один снимок trigger={} не сошёлся в окне {:.0f} с (первый через {})".format(
                step_id, DELIVERY_WINDOW, delay))
        if missing_fields:
            fail("ПРОВАЛ (а): действие id={} {}: у гостя в LIVETEST-STATE trigger={} нет полей {}".format(
                step_id, kind, step_id, ", ".join(missing_fields)))
        if wrong:
            fail("ПРОВАЛ (а): действие id={} {} — ожидали {}, увидели: {}".format(
                step_id, kind, "; ".join("{} {}".format(f, signed(o)) for f, o in expected.items()), "; ".join(wrong)))
        else:
            say("  ok id={} {}: хост ok=1 (t={}), гость через {}".format(step_id, kind, num(ok_host.get("t") or 0), delay))
        if seen:
            say("     " + "; ".join(seen))
    if guest_role == "guest" and mode != "hostonly" and any(step["kind"] == "build_crossing" for step in steps or []):
        judge_barriers(host_lines, guest_lines, say, fail)

    if steps is not None and any(step["kind"] in WORLD_CONTROL_KINDS or step["kind"] in ORPHAN_KINDS for step in steps):
        killed = os.path.exists(os.path.join(run, "hostkill.txt"))
        say("-- (е2) загрузки мира в одном процессе: один ModEntry initialized на жизнь, "
            "нет EXT read failed, компании загружены, у гостя WORLD-CHECK без отличий")
        judge_world_cycles("host", host_lines, steps, mode, say, fail, killed)
        if mode != "hostonly":
            judge_world_cycles(guest_role, guest_lines, steps, mode, say, fail, killed)

    # (б) РАВЕНСТВО СТОРОН: последний LIVETEST-STATE гостя и снимок хоста того же момента. Хост живёт дольше и за этот
    # хвост сам меняет мир (города, снос), поэтому его последний снимок не годится. Структура мира (здания, маршруты,
    # машины, компании) — строго; деньги и склады — ЗАМЕТКА: каждая половина сама считает свою
    # экономику, содержимое складов зависит от грузов в пути (см. NOTE_FIELDS)
    say("-- (б) равенство последних LIVETEST-STATE сторон (строго: {}; деньги и склады — ЗАМЕТКА)".format(
        ", ".join(f for f in STATE_FIELDS if f not in NOTE_FIELDS)))
    # курсоры с именами — суд по строкам мода и настройке, а не по шагу: идёт после шагов
    if mode != "hostonly" and steps is not None and any(step["kind"] in UI_KINDS for step in steps):
        judge_cursors(role_logs, contracts, cursor_pairs, say, fail)

    host_state = last_state(host)
    guest_state = last_state(guest)
    # гость, который последним шагом ушёл в свой мир, сверяется по последнему снимку до ухода
    leaving = [i for i, step in enumerate(steps or [], start=1) if step.get("role") == guest_role and step["kind"] in WORLD_CONTROL_KINDS]
    if leaving and steps[leaving[-1] - 1]["kind"] == "load_save":
        gone = next((a["wall"] for a in guest["actions"].get(leaving[-1], []) if a.get("ok") == "1" and a.get("wall") is not None), None)
        together = [state for state in guest["states"] if gone is not None and state.get("wall") is not None and state["wall"] < gone - 0.5]
        guest_state = together[-1] if together else guest_state
    state_expect = expect_for(expect)
    if mode != "hostonly":
        if not host_state:
            fail("ПРОВАЛ (б): у хоста нет ни одной LIVETEST-STATE")
        if not guest_state:
            fail("ПРОВАЛ (б): у гостя нет ни одной LIVETEST-STATE")
        if host_state and guest_state:
            pairing_note = ""
            guest_wall = guest_state.get("wall")
            if guest_wall is not None:
                timed_host = [s for s in host["states"] if s["counters"] and s.get("wall") is not None]
                if timed_host:
                    # миры меняются на ходу, поэтому сверяем за один момент: ближайший по времени снимок хоста.
                    # По совпадению чисел снимок не выбирается: так пряталось бы настоящее расхождение
                    picked = min(timed_host, key=lambda s: abs(s["wall"] - guest_wall))
                    if picked is not host_state:
                        pairing_note = "хост сверен снимком того же момента: Δ{:.0f} с вместо Δ{:.0f} с у последнего".format(
                            abs(picked["wall"] - guest_wall), abs(host_state["wall"] - guest_wall))
                        host_state = picked
            # адаптивный допуск buildings: города растут только на хосте (City_Grow_Patch,
            # City_OnUpdate_Patch, CityRoadSpawner_SpawnRoad_Patch), гость получает их
            # постройки с доставкой. Расхождение пары снимков — постройки, которые хост
            # поставил в слепом окне пары и гость ещё не получил; допуск — самый большой
            # шаг счётчика ХОСТА между соседними снимками за BUILDINGS_NOISE_LOOKBACK_SECONDS
            # до пары. Снимки гостя в допуск не входят: их шаги — та же стройка хоста,
            # пришедшая пачкой (прогон 20261202-223357: шаг гостя 8 при шаге хоста 5).
            # Версия с суммой шагов обеих сторон (72bb930) опиралась на неверную модель
            # «город каждой стороны строит сам» и была шире нужного. Строки без настенной
            # метки в расчёт не идут: без часов прогона допуск остаётся базальным)
            def city_burst(states, wall_hi, key="buildings"):
                prev = None
                burst = 0
                for s in sorted((x for x in states if x["counters"] and x.get("wall") is not None),
                                key=lambda x: x["wall"]):
                    b = s["counters"].get(key)
                    if b is None:
                        continue
                    if (prev is not None and wall_hi - BUILDINGS_NOISE_LOOKBACK_SECONDS <= s["wall"] <= wall_hi):
                        burst = max(burst, abs(b - prev))
                    prev = b
                return burst
            tail_delta_buildings = 0
            tail_delta_total = 0
            use_tracked = (host_state["counters"].get("trackedBuildings") is not None
                           and guest_state["counters"].get("trackedBuildings") is not None)
            burst_key = "trackedBuildings" if use_tracked else "buildings"
            hb = host_state["counters"].get(burst_key)
            if hb is not None:
                # снимок хоста чуть позже гостевого: шаг до него гость мог ещё не увидеть
                wall_hi = max((w for w in (guest_wall, host_state.get("wall")) if w is not None), default=None)
                if wall_hi is not None:
                    tail_delta_buildings = city_burst(host["states"], wall_hi, burst_key)
                    if use_tracked:
                        tail_delta_total = city_burst(host["states"], wall_hi, "buildings")
                    if tail_delta_buildings:
                        pairing_note += " | {} допуск = шаг застройки хоста {}".format(
                            burst_key, num(tail_delta_buildings))
            diffs = []
            notes = []
            lines_side = []
            for field in STATE_FIELDS:
                want = state_expect.get(field)
                tolerance = STATE_TOLERANCE[field]
                if field == "buildings":
                    tolerance = max(tolerance, tail_delta_buildings)
                label = field
                hv, gv = host_state["counters"].get(field), guest_state["counters"].get(field)
                if hv is None or gv is None:
                    diffs.append("{}: поле есть не у обеих сторон (хост {}, гость {})".format(
                        field, "нет" if hv is None else num(hv), "нет" if gv is None else num(gv)))
                    continue
                if field == "buildings" and use_tracked and want is None:
                    # Строго судится трекаемое множество; тотал — только заметка
                    # (--expect buildings оставляет старое строгое сравнение тотала)
                    if abs(hv - gv) > max(STATE_TOLERANCE[field], tail_delta_total) + 1e-9:
                        notes.append("buildings(total): хост {} против гостя {} — расхождение в нетрекаемой части (город/природа), трекаемое множество сошлось".format(
                            num(hv), num(gv)))
                    hv, gv = (host_state["counters"].get("trackedBuildings"),
                              guest_state["counters"].get("trackedBuildings"))
                    label = "buildings(tracked)"
                if hv == float("inf") or gv == float("inf") or hv != hv or gv != gv:
                    # Нечисловое значение (всей суммы денег компании в сейве с «бесконечными деньгами»)
                    # сравниваем по совпадению символа: расхождение чисел здесь считать нечем
                    if same_counter(hv, gv):
                        lines_side.append("{} х={} г={}".format(label, num(hv), num(gv)))
                        if field == "moneyTotal":
                            say("  {}: у обеих сторон бесконечный баланс компании — списание денег "
                                "действиями сценария этим прогоном не проверялось".format(field))
                    else:
                        diffs.append("{}: хост {} против гостя {} (значения не совпадают)".format(label, num(hv), num(gv)))
                    continue
                deviation = abs(hv - gv)
                lines_side.append("{} х={} г={}".format(label, num(hv), num(gv)))
                overridden = want is not None
                if overridden:
                    # названо, на сколько у хоста больше: другое число, и ноль тоже, — провал
                    deviation = abs(hv - gv - want)
                limit = tolerance if not overridden else 0.0
                if deviation > limit + 1e-9:
                    if field in NOTE_FIELDS and not overridden:
                        notes.append("{}: хост {} против гостя {}, расхождение {} (своей экономикой на каждой стороне — не инвариант сторон)".format(
                            field, num(hv), num(gv), num(deviation)))
                    else:
                        note = " (ожидание строгое из-за подмены --expect {})".format(num(want)) if overridden else ""
                        diffs.append("{}: хост {} против гостя {}, расхождение {} при допуске {}{}".format(
                            label, num(hv), num(gv), num(deviation), num(limit), note))
                elif tolerance > 0 and deviation > 0:
                    say("  {}: значения различаются на {} — это допуск (не больше {}), а не точное совпадение".format(
                        field, num(deviation), num(tolerance)))
            if pairing_note:
                say("  " + pairing_note)
            say("  " + "; ".join(lines_side))
            if notes:
                say("  ЗАМЕТКА (б) (не ПРОВАЛ): " + "; ".join(notes))
            if diffs:
                fail("ПРОВАЛ (б): расхождение состояний сторон — " + "; ".join(diffs))

    # (в) КРАШ: свежие .dmp в папке прогона или Unity-исключение в Player.log любой стороны
    say("-- (в) краши (.dmp и исключения Unity в Player.log)")
    dumps = collect_dumps(run)
    crash_notes = []
    if dumps:
        crash_notes.append("свежих .dmp в папке прогона: {}".format(len(dumps)))
        for path in dumps[:8]:
            crash_notes.append("  " + os.path.relpath(path, run))
    for role, extra in (("host", host_lines), ("guest", guest_lines)):
        if mode == "hostonly" and role == "guest":
            continue
        player_log = os.path.join(run, role, "Player.log")
        if not os.path.exists(player_log):
            crash_notes.append("{}: Player.log отсутствует — процесс не оставил лог Unity".format(role))
            continue
        hits = crash_lines(player_log, extra)
        if hits:
            crash_notes.append("{} Player.log, исключений: {}".format(role, len(hits)))
            for line in hits[:5]:
                crash_notes.append("  " + line[:220])
    if crash_notes:
        say("  " + "\n  ".join(crash_notes))
        fail("ПРОВАЛ (в): краш — " + "; ".join(n for n in crash_notes if not n.startswith("  ")))
    else:
        say("  свежих .dmp нет, исключений Unity в Player.log сторон не найдено")

    # (д) МИР ГОСТЯ СОШЁЛСЯ: WORLD-SYNC STUCK — зона остаётся иной после трёх кругов
    # reconcile, дальше стенд только отступает (повтор раз в 10-60 с). Это рассинхрон по
    # определению, каким бы зелёным ни был суд доставки: прогоны late13/late14 02.12 держали
    # строку в каждом прогоне (линия дороги рядом с депо), а вердикт лишь показывал её в сводке
    say("-- (д) мир гостя сошёлся с хостом (нет WORLD-SYNC STUCK)")
    if mode == "hostonly":
        say("  (режим hostonly: сверка мира с гостем не проверяется)")
    else:
        stuck = find(guest_lines, "WORLD-SYNC STUCK")
        if stuck:
            for line in stuck[:3]:
                say("  " + line[:220])
            fail("ПРОВАЛ (д): мир гостя не сошёлся с хостом — {}".format(
                 stuck[0].split("ERROR", 1)[-1].strip()[:200]))
        else:
            say("  WORLD-SYNC STUCK в журнале гостя нет")
        # вход в мир — не правка: гость, ничего не трогавший, расписаний хосту не шлёт
        ready = next((wall_seconds(line) for line in find(guest_lines or [], "LIVETEST: guest ready")
                      if wall_seconds(line) is not None), None)
        echoes = [line for line in find(guest_lines, "Route edit: sending schedule snapshot")
                  if ready is not None and wall_seconds(line) is not None
                  and 0 <= wall_seconds(line) - ready <= JOIN_QUIET_SECONDS]
        if echoes:
            fail("ПРОВАЛ (д): гость при входе отправил хосту расписания, которых не правил: {}".format(len(echoes)))
        else:
            say("  ложных правок расписаний при входе гостя нет")

    # (г) НЕТ МОЛЧАНИЯ: отсутствие ожидаемой LIVETEST-ACTION или отсутствие LIVETEST-STATE
    #     хотя бы с trigger=beat у гостя = ПРОВАЛ
    say("-- (г) нет молчания (строки обязаны быть)")
    silent = []
    world_control_only = bool(steps) and all(
        step["kind"] in WORLD_CONTROL_KINDS or step["kind"] in ORPHAN_KINDS or step["kind"] == "probe" for step in steps)
    if mode != "hostonly":
        beats = [s for s in guest["states"] if s["trigger"] == "beat"]
        if not guest["states"]:
            silent.append("у гостя нет ни одной LIVETEST-STATE (ожидались trigger=<id> и периодические trigger=beat)")
        elif not beats:
            silent.append("у гостя нет LIVETEST-STATE с trigger=beat (периодическое состояние раз в ~10 с)")
        else:
            say("  у гостя состояний {}, из них heartbeat {}".format(len(guest["states"]), len(beats)))
    if not host["actions"] and not no_actions and not world_control_only:
        silent.append("у хоста нет ни одной LIVETEST-ACTION (ожидались действия сценария)")
    elif not host["actions"]:
        say("  действий хоста нет намеренно (директива actions=none или только шаги переключения мира)")
    else:
        say("  у хоста действий {}, у гостя {}".format(len(host["actions"]), len(guest["actions"])))
    if host["script"]:
        say("  строка скрипта хоста: " + after_marker(next((l for l in host_lines if "LIVETEST-SCRIPT:" in l), "")))
    else:
        silent.append("нет строки LIVETEST-SCRIPT у хоста (драйвер сценария не сообщил file/actions)")
    if silent:
        fail("ПРОВАЛ (г): молчание — " + "; ".join(silent))

    return report, fails


EXPECTED_DELTA = {
    # ожидаемое изменение счётчиков у гостя после успешного действия хоста;
    # поля вне контракта (площади, цены) здесь не участвуют
    "build_factory": {"buildings": 1},
    "build_warehouse": {"buildings": 1},
    "build_depot": {"buildings": 1},
    # Сегменты пути — здания (Track наследует Building), поэтому цепочка из трёх сегментов
    # поднимает счётчик зданий на три у обеих сторон
    "build_road": {"buildings": 3},
    # Рельсы — та же линия из трёх прямых кусков на свободных клетках: счётчик тоже +3
    "build_rail": {"buildings": 3},
    "build_hq": {"buildings": 1},
    # Покупка машины: buy_vehicle — что депо обслуживает, buy_train — только поезд (депо под него);
    # счётчик один и тот же
    "buy_vehicle": {"vehicles": 1},
    "buy_train": {"vehicles": 1},
    "assign_route": {"vehiclesWithRoute": 1},
    # Остановки в расписании поезда: мировой счётчик маршрутов не меняется (маршрут тот же),
    # суд — пробой машины (равенство tasks= у сторон), поэтому дельта счётчиков пустая
    "add_train_stops": {},
    # Снос: Building.Remove(true) — здание уходит из списка построенных у обеих сторон
    "demolish": {"buildings": -1},
    # Сигнал — не здание: мировые счётчики не меняются, суд — только проба соединения
    "build_signal": {},
    "remove_signal": {},
    "mine_off": {}, "mine_on": {}, "device_off": {}, "device_on": {}, "recipe_clear": {}, "recipe_set": {},
    # Содержимое склада здания: мировые счётчики не двигает (warehouseItems — сумма всех
    # складов обеих экономик, действием сценария она сдвинуться не обязана), суд — только проба
    "storage_set": {},
    # Режим и исследование мировых счётчиков не двигают: суд — проба режима и лаборатории
    "switch_mode": {}, "research_set": {}, "research_finish": {}, "warehouse_item": {},
    "contract_seed": {}, "contract_sign": {}, "contract_end": {}, "region_license": {}, "own_route": {},
    # Переименование гостя: мировой счётчик зданий не меняется, суд — возвращённое имя в пробе
    "rename": {},
    # Заём и погашение (кнопки BorrowButton/RepayButton окна бюджета): один клик = один шаг
    # заёма (игра берёт min(свободный лимит, 1) при обычном нажатии), LoanCount зеркалится
    # MoneySync обеих сторон, поэтому заём и у хоста, и у гостя двигает loans на ±1
    "loan": {"loans": 1},
    "repay": {"loans": -1},
    # Продажа машины хостом: depot.SellVehicle = RemoveVehicle (патч рассылает вывод из депо)
    # + vehicle.Remove (VehicleSync разносит удаление): счётчик машин уходит на -1 у обеих сторон
    "sell_vehicle": {"vehicles": -1},
}

# Ожидаемый ответ пробы цели (found=…) в снимках доставки: постройка и покупка привозят объект
# (found=1), снос — убирают его (found=0), маршрутное действие привязку видает маршрутом (found=1).
# У постройки путей цель пробы — первый кусок линии (здание в координатах): найденный кусок
# доказывает, что батч TrackBuildConfirmed дошёл до гостя
# Виды-линии пути: цель — первый кусок, второй и третий едут пробами probe2=/probe3=
TRACK_LINE_KINDS = {"build_road", "build_rail"}
EXPECTED_PROBE = {"build_factory": 1, "build_hq": 1, "build_depot": 1, "build_road": 1, "build_rail": 1,
                  "buy_vehicle": 1, "buy_train": 1, "assign_route": 1, "add_train_stops": 1, "demolish": 0,
                  "rename": 1, "sell_vehicle": 0, "build_signal": 1, "remove_signal": 0, "mine_off": 0, "mine_on": 1,
                  "device_off": 0, "device_on": 1, "recipe_clear": 0, "recipe_set": 1, "storage_set": 1,
                  "switch_mode": 1, "research_set": 1, "research_finish": 1, "build_warehouse": 1, "warehouse_item": 1,
                  # поставка контракта не создаёт: после contract_seed договора ещё нет
                  "contract_seed": 0, "contract_sign": 1, "contract_end": 0, "region_license": 1, "own_route": 1,
                  "guest_refit": 1, "guest_replace": 1, "guest_swap": 1,
                  "guest_electrify": 1, "guest_filter": 1, "guest_stop": 1, "guest_start": 1,
                  "guest_link_off": 1, "guest_link_on": 1, "guest_fund": 1, "guest_hq": 1,
                  "guest_unlink": 1, "guest_tow": 1, "guest_edit": 1, "guest_flip": 1, "guest_deposit": 1, "guest_removal_ask": 1,
                  "guest_removal_cancel": 1, "guest_removal_confirm": 1, "guest_removal_status": 1}


def expect_for(expect):
    """Подмена ожидаемого расхождения в утверждении (б) равенства сторон: --expect <поле>=<значение>.

    Значение — ожидаемое расхождение последних состояний хоста и гостя по этому полю; с ним
    поле проверяется строго (допуск снимается), поэтому заведомо выдуманное значение даёт ПРОВАЛ.
    Поля, которые --expect подменяет в утверждении (а) как изменение счётчиком действием,
    здесь не участвуют: они перечислены в EXPECTED_DELTA. Форма «<id действия>.<поле>»
    относится к доставке в (а) и в (б) не используется.
    """
    action_fields = set()
    for deltas in EXPECTED_DELTA.values():
        action_fields.update(deltas)
    overrides = {}
    for key, value in expect.items():
        step_part, _, field = key.rpartition(".")
        if step_part.isdigit():
            continue
        if field not in STATE_TOLERANCE or field in action_fields:
            continue
        try:
            overrides[field] = abs(float(value))
        except ValueError:
            raise SystemExit("--expect <поле>=<значение>: значение должно быть числом (получено {}={})".format(key, value))
    return overrides


def delivery_expect(expect):
    """Ожидания доставки из --expect: поле задаётся как «поле» (подмена для всех действий,
    которые его меняют) или как «<id действия>.поле» (подмена только этого шага)."""
    result = {}
    for key, value in expect.items():
        if key.startswith("_"):
            continue
        step_part, _, field = key.rpartition(".")
        step_id = int(step_part) if step_part.isdigit() else 0
        if field not in STATE_TOLERANCE:
            continue
        try:
            number = float(value)
        except ValueError:
            raise SystemExit("--expect <поле>=<значение>: значение должно быть числом (получено {}={})".format(key, value))
        result.setdefault(step_id, {})[field] = number
    return result


def state_time(state, wall_mode):
    """Момент состояния для сверки сторон: настенное время журнала, иначе локальное t стороны."""
    return state.get("wall") if wall_mode else state.get("t")


def latest_state_before(states, before_time, wall_mode=False, exclude_trigger=None):
    """Последнее состояние стороны до заданного момента (база значений счётчиков). Снимок с
    исключаемым триггером — это сам проверяемый момент, базой он быть не может.
    По часам стены снимок того же миллисекундного мгновения, что и действие, тоже не база."""
    best = {}
    if before_time is None:
        return best
    for state in states:
        value = state_time(state, wall_mode)
        if value is None or not state["counters"]:
            continue
        if exclude_trigger is not None and state["trigger"] == exclude_trigger:
            continue
        if value < before_time - 1e-9 if wall_mode else value <= before_time + 1e-9:
            best = state["counters"]
    return best


def last_state(contract):
    return contract["states"][-1] if contract["states"] else None


def collect_dumps(run):
    """Свежие .dmp: собранные стендом в dumps/ и любые .dmp внутри папки прогона.
    Считаем только дампы нашего процесса: CrashDumps — общая папка Windows, и
    дамп чужой игры (GTA/RAGE MP) в ней не повод судить прогон красным."""
    found = []
    for base, _, names in os.walk(run):
        for name in names:
            if name.lower().endswith(".dmp") and "voxeltycoon" in name.lower():
                found.append(os.path.join(base, name))
    return sorted(found, key=os.path.getmtime)


def crash_lines(player_log, extra_lines):
    """Unity-исключения в Player.log стороны (плюс строки из mp-лога как дополнительный источник).

    Намеренно проглоченные модом исключения (метка SWALLOWED) и строки отладочной болтовки
    (VERBOSE/DEBUG) не считаются крашем: иначе каждое штатное заверение сокета давало бы
    ПРОВАЛ. Настоящее исключение Unity — ERROR/FATAL или трассировка стека.
    """
    needles = ("Exception", "Crash", "Unhandled exception")
    hits = []
    sources = [(line, True) for line in read_log(player_log)] + [(line, False) for line in extra_lines]
    for text_line, from_player_log in sources:
        text = text_line.strip()
        if not any(needle in text for needle in needles):
            continue
        upper = text.upper()
        if "SWALLOWED" in upper or "VERBOSE" in upper or "DEBUG" in upper:
            continue
        # Кадр стека сам по себе — следствие исключения, но в mp-логе он может быть частью
        # намеренной диагностики, поэтому как отдельное свидетельство краша учитывается только
        # в Player.log. Заголовок исключения («SomeException: …») и «Uploading Crash Report»
        # — свидетельство краша на обеих половинках.
        looks_like_error = re.match(r"^\d\d:\d\d:\d\d\.\d+\s+(ERROR|FATAL)", text) or "STACKTRACE" in upper \
            or "UPLOADING CRASH REPORT" in upper \
            or re.match(r"^[A-Za-z0-9_.]*(Exception|Error)\b", text) \
            or (from_player_log and re.match(r"^\s*at [A-Za-z_.]", text)) \
            or "UNHANDLED EXCEPTION" in upper
        if looks_like_error:
            hits.append(text)
    return hits


# ── база метрик и регрессия скачков ──────────────────────────────────────────────────────────
# Скачки — измеряемая величина с большим прогоновым шумом (камера берёт «первую едущую
# машину», зона differs от прогона к прогону). Поэтому вердикт судит их не по факту
# наличия, а по базе прошлых сопоставимых прогонов: тот же файл сценария, тот же режим
# слежения камеры (follow), тот же режим (pair/hostonly). Пороги порядка величины:
# более 2× медианы и минимум на 40 скачков выше медианы, для наибольшего скачка — 1,5× + 15 м.
METRICS_CSV = os.path.join(LIVETEST_ROOT, "metrics.csv")
METRIC_FIELDS = ("run", "scenario", "follow", "mode", "jumps", "maxJump", "rx", "extrapolated",
                 "chainFallbacks", "forkStops", "reversalHolds", "noRoute", "routeLost", "respawns", "fails",
                 "headBad", "headWorst", "headMean")


def in_livetest_root(path):
    """Настоящий ли это прогон: только строки из _livetest попадают в базу метрик."""
    return os.path.abspath(path).startswith(os.path.abspath(LIVETEST_ROOT) + os.sep)


def follow_flag(run):
    """Режим слежения камеры прогона — по флагу follow=moving в command.txt процессов."""
    for role in ("host", "guest"):
        command_file = os.path.join(run, role, "command.txt")
        if os.path.exists(command_file):
            with open(command_file, encoding="utf-8-sig", errors="replace") as handle:
                if "follow=moving" in handle.read():
                    return 1
    return 0


def read_metrics():
    if not os.path.exists(METRICS_CSV):
        return []
    with open(METRICS_CSV, encoding="utf-8") as handle:
        rows = [line.rstrip("\n").rstrip("\r").split(",") for line in handle if line.strip()]
    if not rows:
        return []
    header = rows[0]
    return [dict(zip(header, row)) for row in rows[1:]]


def append_metrics(run, row):
    if not in_livetest_root(run):
        return
    os.makedirs(LIVETEST_ROOT, exist_ok=True)
    existing = read_metrics()
    if any(r.get("run") == row["run"] for r in existing):
        return  # повторный verdict.py по той же папке прогона не плодит вторую строку
    with open(METRICS_CSV, "a", encoding="utf-8", newline="\n") as handle:
        if not existing:
            handle.write(",".join(METRIC_FIELDS) + "\n")
        handle.write(",".join(str(row.get(field, "")) for field in METRIC_FIELDS) + "\n")


def regression_fails(run, scenario, follow, mode, jumps, max_jump):
    """Скачки против базы сопоставимых прошлых прогонов; самих себя (этот прогон) база не учитывает."""
    if not in_livetest_root(run):
        return []
    prior = [r for r in read_metrics()
             if r.get("run") != os.path.basename(run) and r.get("scenario") == scenario
             and r.get("follow") == follow and r.get("mode") == mode]
    if len(prior) < 2:
        return []
    base_jumps = statistics.median(float(r["jumps"]) for r in prior)
    base_max = statistics.median(float(r["maxJump"]) for r in prior)
    fails = []
    if jumps > 2 * base_jumps and jumps >= base_jumps + 40:
        fails.append("РЕГРЕССИЯ скачков: {:.0f} против медианы {:.0f} по {} сопоставимым прогонам "
                     "(тот же сценарий {}, тот же follow={})".format(jumps, base_jumps, len(prior), scenario, follow))
    if max_jump > 1.5 * base_max + 15:
        fails.append("РЕГРЕССИЯ наибольшего скачка: {:.1f} м против медианы {:.1f} м по {} сопоставимым прогонам".format(
            max_jump, base_max, len(prior)))
    return fails


def parse_expect(argv):
    """--expect <поле>=<значение> | not:<поле>=<значение>, --scenario <файл>."""
    expect = {}
    rest = []
    index = 0
    while index < len(argv):
        arg = argv[index]
        if arg == "--expect":
            index += 1
            if index >= len(argv) or "=" not in argv[index]:
                raise SystemExit("--expect требует <поле>=<значение>")
            key, value = argv[index].split("=", 1)
            expect[key] = value
        elif arg == "--scenario":
            index += 1
            if index >= len(argv):
                raise SystemExit("--scenario требует путь к файлу сценария")
            expect["_scenario"] = os.path.abspath(argv[index])
        else:
            rest.append(arg)
        index += 1
    return expect, rest


def main():
    expect, argv = parse_expect(sys.argv[1:])
    if argv and argv[0] == "--last":
        runs = [os.path.join(LIVETEST_ROOT, name) for name in os.listdir(LIVETEST_ROOT)
                if os.path.exists(os.path.join(LIVETEST_ROOT, name, "mode.txt"))] if os.path.isdir(LIVETEST_ROOT) else []
        if not runs:
            print("прогонов нет")
            return 1
        run = max(runs, key=os.path.getmtime)
    elif argv:
        run = os.path.abspath(argv[0])
    else:
        raise SystemExit("запуск: python verdict.py <папка прогона> | --last [--expect <поле>=<значение>] [--scenario <файл>]")
    out = []

    def say(line=""):
        out.append(line)
        print(line)

    set_day_epoch(run)
    host = role_report(run, "host")
    guest = role_report(run, "guest")
    mode_file = os.path.join(run, "mode.txt")
    mode = open(mode_file, encoding="utf-8-sig").read().strip() if os.path.exists(mode_file) else "pair"
    verdict = []
    say("Вердикт прогона: " + run + "  (режим: " + mode + ")")
    if expect:
        overrides = {k: v for k, v in expect.items() if not k.startswith("_")}
        say("Подмена ожиданий через --expect: " + "; ".join("{}={}".format(k, v) for k, v in overrides.items()))
    if expect.get("_scenario"):
        say("Файл сценария: " + expect["_scenario"])
    if mode in ("hostonly", "newgame"):
        guest = {"role": "guest", "log": None}
    for report in (host, guest):
        say()
        if not report["log"]:
            if report["role"] == "guest" and mode in ("hostonly", "newgame"):
                continue
            if report["role"] == "guest" and host.get("log") and not host.get("world"):
                say("[guest] не запускался: хост не дошёл до мира")
                continue
            say("[{}] НЕТ ЛОГА — мод в этом процессе не загрузился (смотри Player.log)".format(report["role"]))
            verdict.append("ПРОВАЛ: {} не загрузил мод".format(report["role"]))
            continue
        say("[{}] {}".format(report["role"], os.path.basename(report["log"])))
        say("  меню: " + (after_marker(report["menu"][0]) if report["menu"] else "действия не было"))
        say("  мир: {}  выход по таймеру: {}".format("загружен" if report["world"] else "НЕ загружен", "да" if report["quit"] else "нет"))
        if report["speed"]:
            say("  " + after_marker(report["speed"][0]))
        say("  кадров/с: минимум {}  последнее {}".format(report["fps_min"], report["fps_last"]))
        park = report["park"]
        if park:
            say("  парк мира: машин {:.0f}, едут {:.0f}, в депо {:.0f}  камера за машиной: {}".format(
                park.get("vehicles", 0), park.get("moving", 0), park.get("inDepot", 0), "да" if report["camera"] else "нет"))
        if report["role"] == "guest":
            say("  после входа: пересозданий машин {}  машин, оставшихся без маршрута: {}  задач мимо пустого расписания: {}".format(
                report["respawns"], report["routeLost"], report["noRoute"]))
        say("  входов гостей: {}  отказов: {}  ошибок: {}".format(report["joined"], report["denied"], len(report["errors"])))
        for line in report["errors"][:8]:
            say("  " + line[:220])
    low_fps = [(report["role"], report["fps_min"]) for report in (host, guest)
               if report.get("log") and report.get("fps_min") and report["fps_min"] < BUSY_FPS]
    if low_fps:
        say("  ЗАМЕТКА (не ПРОВАЛ): кадров/с ниже {} у {} — машина была занята другим: метрики транспорта "
             "этого прогона с базой не сравнимы".format(BUSY_FPS, ", ".join("{} ({})".format(role, num(fps)) for role, fps in low_fps)))
    say()
    if host.get("log") and not host.get("world"):
        verdict.append("ПРОВАЛ: хост не дошёл до мира")
    if guest.get("log") and mode != "refused":
        if not guest.get("world"):
            verdict.append("ПРОВАЛ: гость не вошёл в мир")
        elif not guest.get("ready"):
            verdict.append("ПРОВАЛ: гость не дошёл до готовности")
        pos = guest["pos"]
        if pos:
            say("Гость, POS HEALTH(client): позиций получено rx={:.0f} interpolated={:.0f} extrapolated={:.0f} chainFallbacks={:.0f} forkStops={:.0f} reversalHolds={:.0f}".format(
                pos.get("rx", 0), pos.get("interpolated", 0), pos.get("extrapolated", 0), pos.get("chainFallbacks", 0), pos.get("forkStops", 0), pos.get("reversalHolds", 0)))
            moving = host.get("park", {}).get("moving", 0)
            if moving > 0 and pos.get("rx", 0) == 0:
                verdict.append("ПУСТО: в мире едет {:.0f} машин, гость не получил ни одной позиции (машина была вне его кадра — нужен -Follow)".format(moving))
            if "jumps" in pos:
                say("Гость, скачки машин: {}  наибольший {:.1f} м".format(int(pos["jumps"]), pos.get("maxJump", 0.0)))
                if pos["jumps"] > 0:
                    verdict.append("СКАЧКИ: {} (наибольший {:.1f} м)".format(int(pos["jumps"]), pos.get("maxJump", 0.0)))
        for line in guest["jumps"][:12]:
            say("  " + line[:220])
        if guest["routeLost"]:
            verdict.append("МАРШРУТ: у гостя {} машин остались без маршрута".format(guest["routeLost"]))
        if guest["noRoute"]:
            verdict.append("РАСПИСАНИЕ: {} состояний задач гостя пришли машинам с пустым расписанием".format(guest["noRoute"]))

    # блок утверждений оракула поверх сводки: старые строки отчёта сохранены выше
    host_lines = host.get("lines", [])
    guest_lines = guest.get("lines", []) if mode != "hostonly" else []
    for side, side_lines in (("host", host_lines), ("guest", guest_lines)):
        overflow_markers = ("PARK-OVERFLOW", "PARK-BUDGET", "REPLAY-OVERFLOW")
        overflow_hits = [line for line in side_lines
                         if any(marker in line for marker in overflow_markers)]
        if overflow_hits:
            for hit in overflow_hits[:4]:
                say("  {} overflow: {}".format(side, hit.strip()[:220]))
            verdict.append("ПЕРЕПОЛНЕНИЕ ВХОДЯЩЕЙ ОЧЕРЕДИ ({}): {} — потеря/пересинк; прогон не успешен".format(
                side, overflow_hits[0].strip()[:180]))
    # журналы остальных гостей нужны и первому суду: шаг одного гостя читает показанное у другого
    other_reports = {"guest": guest}
    other_logs = {"guest": guest_lines}
    for other in (guest_roles_of(run) if mode not in ("hostonly", "newgame") else []):
        if other == "guest":
            continue
        other_reports[other] = role_report(run, other)
        if other_reports[other].get("log"):
            other_logs[other] = other_reports[other].get("lines", [])
    if mode == "refused":
        refused_lines, refused_fails = judge_refused(host, host_lines, guest_lines)
        say()
        for line in refused_lines:
            say(line)
        verdict.extend(refused_fails)
    elif mode == "newgame":
        newgame_lines, newgame_fails = judge_newgame(run, host, host_lines)
        say()
        for line in newgame_lines:
            say(line)
        verdict.extend(newgame_fails)
    else:
        assertion_lines, assertion_fails = run_assertions(run, host_lines, guest_lines, mode, expect, guest_logs=other_logs)
        say()
        for line in assertion_lines:
            say(line)
        verdict.extend(assertion_fails)
    # (ж) возврат гостя после убитого процесса: включается файлом rejoin.txt папки прогона;
    # судится по журналу первого гостя (убивает и поднимает стенд только его)
    if mode not in ("hostonly", "newgame") and os.path.exists(os.path.join(run, "rejoin.txt")):
        say()
        say("-- (ж) возврат гостя после убитого процесса (в папке прогона rejoin.txt) --")
        rejoin_report, rejoin_fails = judge_rejoin(run, host_lines, guest_lines)
        for line in rejoin_report:
            say(line)
        verdict.extend(rejoin_fails)
    # (з) возврат хоста после убитого процесса: включается файлом hostkill.txt папки прогона
    if mode not in ("hostonly", "newgame") and os.path.exists(os.path.join(run, "hostkill.txt")):
        say()
        say("-- (з) возврат хоста после убитого процесса (в папке прогона hostkill.txt) --")
        scenario_path = expect.get("_scenario") or os.path.join(run, "scenario.txt")
        hostkill_report, hostkill_fails = judge_hostkill(
            run, host_lines, guest_lines,
            parse_scenario(scenario_path) if scenario_path and os.path.exists(scenario_path) else None,
            read_contract(host_lines), read_contract(guest_lines))
        for line in hostkill_report:
            say(line)
        verdict.extend(hostkill_fails)

    # остальные гости (guest2, guest3, ...): тот же суд по их журналам, провалы помечены именем гостя.
    # Сводка, скачки и база метрик — по первому гостю: база сравнивает сопоставимые прогоны
    for other in guest_roles_of(run)[1:]:
        report = other_reports[other]
        say()
        if not report["log"]:
            say("[{}] НЕТ ЛОГА — мод в этом процессе не загрузился (смотри Player.log)".format(other))
            verdict.append("ПРОВАЛ: {} не загрузил мод".format(other))
            continue
        say("[{}] {}".format(other, os.path.basename(report["log"])))
        say("  мир: {}  готовность: {}  выход по таймеру: {}".format(
            "загружен" if report["world"] else "НЕ загружен", "есть" if report["ready"] else "НЕТ",
            "да" if report["quit"] else "нет"))
        if report["menu"]:
            say("  меню: " + after_marker(report["menu"][0]))
        if not report["world"]:
            verdict.append("ПРОВАЛ: {} не вошёл в мир".format(other))
        elif not report["ready"]:
            verdict.append("ПРОВАЛ: {} не дошёл до готовности".format(other))
        if report["pos"]:
            say("{0}, POS HEALTH(client): позиций получено rx={1:.0f} interpolated={2:.0f} extrapolated={3:.0f} chainFallbacks={4:.0f}".format(
                other, report["pos"].get("rx", 0), report["pos"].get("interpolated", 0),
                report["pos"].get("extrapolated", 0), report["pos"].get("chainFallbacks", 0)))
            if "jumps" in report["pos"]:
                say("{0}, скачки машин: {1}  наибольший {2:.1f} м (в базу не пишутся)".format(
                    other, int(report["pos"]["jumps"]), report["pos"].get("maxJump", 0.0)))
        if report["routeLost"]:
            verdict.append("МАРШРУТ: у {} машин остались без маршрута у гостя {}".format(report["routeLost"], other))
        if report["noRoute"]:
            verdict.append("РАСПИСАНИЕ: {} состояний задач гостя {} пришли машинам с пустым расписанием".format(report["noRoute"], other))
        for line in report["errors"][:8]:
            say("  " + line[:220])
        other_lines = other_logs[other]
        other_report, other_fails = run_assertions(run, host_lines, other_lines, mode, expect, guest_role=other,
                                                   guest_logs=other_logs)
        say("-- суд по журналу гостя {} --".format(other))
        for line in other_report:
            say(line)
        verdict.extend("[{}] {}".format(other, fail) for fail in other_fails)


    # скачки — метрика, а не утверждение: вердикт по ним решает база прошлых сопоставимых
    # прогонов (metrics.csv); подменённый --expect вердикт в базу не пишется и не судится
    pos = guest.get("pos") or {}
    jumps = int(pos.get("jumps", 0)) if "jumps" in pos else 0
    max_jump = pos.get("maxJump", 0.0) if "jumps" in pos else 0.0
    scenario_name = os.path.basename(expect["_scenario"]) if expect.get("_scenario") else (
        "scenario.txt" if os.path.exists(os.path.join(run, "scenario.txt")) else "-")
    follow = str(follow_flag(run))
    expect_overridden = any(not key.startswith("_") for key in expect)
    if mode != "newgame" and not expect_overridden:
        verdict.extend(regression_fails(run, scenario_name, follow, mode, jumps, max_jump))
    fails = [v for v in verdict if not v.startswith("СКАЧКИ")]
    metric_lines = [v for v in verdict if v.startswith("СКАЧКИ")]
    if mode != "newgame" and not expect_overridden:
        append_metrics(run, {
            "run": os.path.basename(run), "scenario": scenario_name, "follow": follow, "mode": mode,
            "jumps": jumps, "maxJump": "{:.1f}".format(max_jump),
            "rx": int(pos.get("rx", 0)), "extrapolated": int(pos.get("extrapolated", 0)),
            "chainFallbacks": int(pos.get("chainFallbacks", 0)), "forkStops": int(pos.get("forkStops", 0)),
            "reversalHolds": int(pos.get("reversalHolds", 0)),
            "noRoute": guest.get("noRoute", 0), "routeLost": guest.get("routeLost", 0),
            "respawns": guest.get("respawns", 0), "fails": len(fails),
            "headBad": int(pos.get("headBad", 0)), "headWorst": "{:.1f}".format(float(pos.get("headWorst", 0))),
            "headMean": "{:.2f}".format(float(pos.get("headMean", 0))),
        })

    say()
    say("ИТОГ: " + ("; ".join(verdict) if verdict else "ПРОЙДЕН"))
    if fails:
        say("ВЕРДИКТ: ПРОВАЛ ({})".format(len(fails)))
    elif metric_lines:
        say("ВЕРДИКТ: утверждения чисты; метрики в базе: " + "; ".join(metric_lines))
    else:
        say("ВЕРДИКТ: ПРОЙДЕН")
    with open(os.path.join(run, "verdict.txt"), "w", encoding="utf-8") as handle:
        handle.write("\n".join(out) + "\n")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.exit(main())

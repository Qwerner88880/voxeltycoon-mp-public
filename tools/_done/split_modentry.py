#!/usr/bin/env python3
# Splits src/VoxelTycoonMP/ModEntry.cs into partial-class files under
# src/VoxelTycoonMP/ModEntry/. Safety contract:
#   1) block boundaries computed exactly as in split_modentry_analyze.py
#   2) every block 0..N assigned to exactly one output file (asserted)
#   3) concatenating blocks 0..N in order must reproduce the original class
#      body byte-for-byte (asserted) before the original is replaced
import os, sys

SRC = r"E:\steam\steamapps\common\VoxelTycoon\mp_poc_work\src\VoxelTycoonMP\ModEntry.cs"
OUT_DIR = r"E:\steam\steamapps\common\VoxelTycoon\mp_poc_work\src\VoxelTycoonMP\ModEntry"

# file name -> (description, block indices)
FILES = [
    ("ModEntry.cs",
     "Ядро: объявление класса, вложенные типы, всё состояние (поля/константы/свойства), таблица патчей.",
     list(range(0, 138)) + [284, 287, 294]),
    ("ModEntry.Lifecycle.cs",
     "Жизненный цикл мода: Initialize/Deinitialize, чтение-запись состояния, старт игры, пауза при потере хоста.",
     [138, 139, 140, 144, 145, 146, 147, 148, 149, 150, 151, 152, 202]),
    ("ModEntry.Update.cs",
     "Кадровый насос: OnUpdate (drain inbox'ов), health-логи, побочные тики (UI/автосейв/хоткеи), бинарный груз.",
     [153, 154, 155, 156, 226, 227, 228, 197]),
    ("ModEntry.Dispatch.cs",
     "Маршрутизатор сообщений Handle() и его обвязка: join-gate буфер, версионные снапшоты, релей.",
     [218, 190, 191, 229, 238, 271]),
    ("ModEntry.Intents.cs",
     "Интенты устройств/экономики: фильтры, рецепты, склады, шахты, кредиты, город, HQ, замена вагонов, эвакуатор.",
     [235, 236, 204, 242, 243, 244, 245, 246, 247, 248, 249, 250, 251, 252, 253, 254, 255, 256, 257, 258, 259]),
    ("ModEntry.Hosting.cs",
     "Хост-сессия: старт/стоп хостинга, сейвы по запросу, join-gate (OnClientReady), liveness, replay-флаш, эпизоды отключения.",
     [141, 142, 143, 230, 231, 232, 239, 240, 198, 205, 273, 272, 274, 265, 266, 267, 268, 269, 270, 223, 224, 225]),
    ("ModEntry.ClientSession.cs",
     "Клиентская сессия: выход, потеря хоста, сброс статики, реконнект-меню, resume-слот, crash-recovery журнала.",
     [233, 285, 286, 260, 261, 262, 263, 264, 241, 172, 173]),
    ("ModEntry.Dependencies.cs",
     "Движок отложенных операций: очереди подтверждений, зависимости, recovery-тик, экспирация, диагностика.",
     [157, 158, 159, 160, 161, 162, 163, 170, 171, 174, 175, 176, 177, 178, 179, 180, 181, 182, 183, 185, 186, 187, 188, 189, 193, 194, 195, 196, 199, 200, 201]),
    ("ModEntry.FleetResync.cs",
     "Полный ресинк строений: флит-чанки, реестр ключей, запросы недостающего, приём флита клиентом.",
     [206, 207, 208, 209, 210, 211, 212, 213, 214, 215, 216, 217, 184, 192]),
    ("ModEntry.BuildApply.cs",
     "Применение чужих строек на клиенте: TryApplyRemoteBuild, цена/подтверждение, резолв ссылок.",
     [219, 220, 221, 278, 279, 280, 281, 282, 283]),
    ("ModEntry.Vehicles.cs",
     "Клиентские операции с вагонами: покупка, вкл/выкл, правка состава, чистка зомби.",
     [203, 222, 275, 276, 277]),
    ("ModEntry.Notifications.cs",
     "Уведомления: применённые строения/треки, снос владельцев, статические тосты.",
     [164, 165, 166, 167, 168, 169, 234, 237, 293]),
    ("ModEntry.PlayerList.cs",
     "Хостовые диалоги: список игроков, разрешения, тумблеры.",
     [288, 289, 290, 291, 292]),
]

with open(SRC, "r", encoding="utf-8-sig") as f:
    text = f.read()
lines = text.split("\n")

class_open = next(i for i, l in enumerate(lines) if l == "{")
class_close = max(i for i, l in enumerate(lines) if l.strip() == "}")
header = lines[:class_open]          # usings + namespace + class decl
body = lines[class_open + 1 : class_close]
trailer = lines[class_close + 1:]   # expected empty or ['']
if any(l.strip() for l in trailer):
    # непустой хвост молча терялся бы при os.remove оригинала
    sys.exit(f"unexpected lines after class close: {trailer!r}")

# --- block detection (identical to analyzer) ---
blocks = []
in_block = False
for i, l in enumerate(body):
    stripped = l.strip()
    is_member_line = l.startswith("\t") and not l.startswith("\t\t") and stripped != "" and not stripped.startswith("//")
    if not in_block:
        if is_member_line or (stripped.startswith("//") and l.startswith("\t") and not l.startswith("\t\t")):
            blocks.append(i)
            in_block = True
    else:
        if l == "":
            in_block = False
starts = blocks
ends = [(starts[k + 1] if k + 1 < len(starts) else len(body)) - 1 for k in range(len(starts))]

# --- coverage assertions ---
assigned = {}
for name, _desc, idxs in FILES:
    for b in idxs:
        if b in assigned:
            sys.exit(f"block {b} assigned twice: {assigned[b]} and {name}")
        if not 0 <= b < len(starts):
            sys.exit(f"block {b} out of range (n={len(starts)})")
        assigned[b] = name
missing = [b for b in range(len(starts)) if b not in assigned]
if missing:
    sys.exit(f"unassigned blocks: {missing}")

# --- reassembly self-check: blocks in order == original body ---
reassembled = []
for k in range(len(starts)):
    reassembled.extend(body[starts[k] : ends[k] + 1])
if reassembled != body:
    sys.exit("SELF-CHECK FAILED: reassembled body != original body")

# --- write partial files ---
os.makedirs(OUT_DIR, exist_ok=True)
using_block = [l for l in header if l.startswith("using")]
namespace_line = next(l for l in header if l.startswith("namespace"))

written = 0
for name, desc, idxs in FILES:
    parts = []
    parts.extend(using_block)
    parts.append("")
    parts.append(namespace_line)
    parts.append("")
    parts.append(f"// {desc}")
    decl = "public partial class ModEntry : Mod" if name == "ModEntry.cs" else "public partial class ModEntry"
    parts.append(decl)
    parts.append("{")
    for b in idxs:
        chunk = body[starts[b] : ends[b] + 1]
        parts.extend(chunk)
    while parts and parts[-1] == "":
        parts.pop()
    parts.append("}")
    path = os.path.join(OUT_DIR, name)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(parts) + "\n")
    n = sum(ends[b] - starts[b] + 1 for b in idxs)
    written += n
    print(f"{name:32s} blocks={len(idxs):3d} body_lines={n}")

os.remove(SRC)
print(f"\nOK: {len(starts)} blocks, {written} body lines distributed; original removed")
print(f"original body lines: {len(body)}")

#!/usr/bin/env python3
# Генератор файлов локализации мода + инварианты сборки.
#
# 1. Извлекает словари RU/EN из MpStrings.cs; при расхождении ключей — exit 1.
# 2. Пишет mp-en/mp-ru .strings.json и манифесты mp-<код>.strings для КАЖДОЙ
#    локали игры (ru → русский json, остальные → английский json). Ключи
#    попадают в каждую локаль напрямую через AddString — без CopyMissingStrings
#    и его лог-шума на 300 строк.
# 3. Инварианты (exit 1 при нарушении):
#    a) каждый id в Reject/RejectApply/NotePartialApply есть в _reasonIdToKey;
#    b) каждый value _reasonIdToKey — существующий ключ словаря;
#    c) любой литерал "mp_…" вне MpStrings.cs — существующий ключ словаря;
#    d) обратное направление (a–c): ключ словаря, не используемый нигде в src/,
#       — мёртвый (раздувает генерируемые файлы всех локалей игры).
#    --check проверяет только эти инварианты по репозиторию: не ищет игру,
#    не читает Content/base/localization и ничего не пишет. Для обычной
#    генерации игра задаётся --game-dir (csproj передаёт $(GameDir)).
# Подключён в VoxelTycoonMP.csproj (AfterBuild, Release): забыть перегенерить
# или добавить непереведённый ключ невозможно — сборка падает.
import json
import re
import subprocess
import sys
from pathlib import Path

# Репозиторий локализация лежит в tools/ → корень репозитория. Для обычной
# генерации Content игры берём из --game-dir; без него — рядом с репозиторием
# (layout из README, когда репозиторий лежит внутри папки игры).
REPO_ROOT = Path(__file__).resolve().parents[1]
SRC = REPO_ROOT / "src"
PREFIX = "multiplayer_poc/"

errors = []

args = sys.argv[1:]
CHECK = False
game_dir = None
i = 0
while i < len(args):
    arg = args[i]
    if arg == "--check":
        CHECK = True
    elif arg == "--game-dir" or arg.startswith("--game-dir="):
        if arg == "--game-dir":
            i += 1
            if i >= len(args):
                print("usage: gen_locales.py [--check] [--game-dir PATH]", file=sys.stderr)
                sys.exit(2)
            game_dir = Path(args[i])
        else:
            game_dir = Path(arg.split("=", 1)[1])
    else:
        print("usage: gen_locales.py [--check] [--game-dir PATH]", file=sys.stderr)
        sys.exit(2)
    i += 1
if not CHECK and game_dir is None:
    game_dir = REPO_ROOT.parent
GAME_ROOT = game_dir.resolve() if game_dir is not None else REPO_ROOT.parent
OUT_DIR = GAME_ROOT / "Content" / "multiplayer_poc" / "localization"
GAME_LOCALES = GAME_ROOT / "Content" / "base" / "localization"

# Каталог вывода может отсутствовать после переезда проекта — создаём.
if not CHECK:
    OUT_DIR.mkdir(parents=True, exist_ok=True)

def fail(msg):
    errors.append(msg)

# ── 1. Словари из MpStrings.cs ────────────────────────────────────────────
mpstrings = next(SRC.rglob("MpStrings.cs")).read_text(encoding="utf-8")

def extract_bundle(var):
    # и `new Dictionary<string, string>`, и сокращённое `new()`
    m = re.search(rf'{var} = new(?: Dictionary<string, string>)?(?:\(\))?\s*\{{(.*?)\n\t}};', mpstrings, re.S)
    if not m:
        fail(f"bundle {var} not found in MpStrings.cs")
        return {}
    out = {}
    for km in re.finditer(r'\["([^"]+)"\]\s*=\s*"((?:[^"\\]|\\.)*)"', m.group(1)):
        key, val = km.group(1), km.group(2)
        # C#-литерал → значение: \" → ", \n → перевод строки, \t → таб, \\ → \
        # однопроходный анэскейп: замены по одному префиксу ломали бы цепочки вида \\n
        val = re.sub(r'\\(.)', lambda m: {'n': '\n', 't': '\t', '"': '"'}.get(m.group(1), m.group(1)), val)
        out[PREFIX + key] = val
    return out

en = extract_bundle("_en")
ru = extract_bundle("_ru")

only_en = set(en) - set(ru)
only_ru = set(ru) - set(en)
if only_en or only_ru:
    fail(f"RU/EN key mismatch: en-only={sorted(only_en)}, ru-only={sorted(only_ru)}")

known_keys = set(en) | set(ru)

# ── 3a. id причин на местах вызова ↔ карта _reasonIdToKey ─────────────────
map_m = re.search(r'_reasonIdToKey = new(?: Dictionary<string, string>)?(?:\(\))?\s*\{(.*?)\n\t};', mpstrings, re.S)
if not map_m:
    fail("_reasonIdToKey not found")
    id_map = {}
else:
    id_map = dict(re.findall(r'\["([a-z_]+)"\]\s*=\s*"(mp_[a-z0-9_]+)"', map_m.group(1)))

used_ids = set()
# \$? — причина может быть и интерполированной строкой: RejectApply($"apply_error: {ex.Message}")
# \s* — строку причины перенос длинных строк может увести на следующую строку после скобки
id_re = re.compile(r'(?:Reject|RejectApply|NotePartialApply)\(\s*\$?"([a-z_]+)(?:"|: )')
for f in SRC.rglob("*.cs"):
    if f.name == "MpStrings.cs":
        continue
    used_ids |= set(id_re.findall(f.read_text(encoding="utf-8")))

for i in sorted(used_ids - set(id_map)):
    fail(f"reason id '{i}' used in code but missing in _reasonIdToKey")

# ── 3b. значения карты — существующие ключи ────────────────────────────────
for i, key in sorted(id_map.items()):
    if PREFIX + key not in known_keys:
        fail(f"_reasonIdToKey[{i}] points to unknown key '{key}'")

# ── 3c. любой mp_-литерал вне MpStrings — известный ключ ──────────────────
for f in SRC.rglob("*.cs"):
    if f.name == "MpStrings.cs":
        continue
    for lit in set(re.findall(r'"(mp_[a-z0-9_]+)"', f.read_text(encoding="utf-8"))):
        if PREFIX + lit not in known_keys:
            fail(f"unknown key literal '{lit}' in {f.relative_to(SRC)}")

# ── 3d. обратное направление 3c: мёртвых ключей в словарях нет ────────────
# Корпус «использования» — значения _reasonIdToKey (живы по 3b), литералы и
# комментарии остальных .cs и самого MpStrings вне словарей _ru/_en. Ключ
# считается живым при вхождении ХОТЬ ПОДСТРОКОЙ: консервативно, чтобы префикс
# живого ключа (mp_no ⊂ "mp_no_link") не давал ложных тревог. Динамической
# склейки "mp_…"+x в моде нет — проверено аудитом 035-F4.
mpstrings_outside = re.sub(
    r'_(?:ru|en) = new(?: Dictionary<string, string>)?(?:\(\))?\s*\{.*?\n\t};', '', mpstrings, flags=re.S)
used_corpus = mpstrings_outside + "\n" + "\n".join(
    f.read_text(encoding="utf-8") for f in SRC.rglob("*.cs") if f.name != "MpStrings.cs")
for prefixed in sorted(set(en) | set(ru)):
    key = prefixed[len(PREFIX):]
    if key in id_map.values() or key in used_corpus:
        continue
    fail(f"dictionary key '{key}' is not used anywhere in src/ (dead key)")

# ── 2. Запись файлов ───────────────────────────────────────────────────────
if not errors and not CHECK:
    for lang, data in (("en", en), ("ru", ru)):
        out = OUT_DIR / f"mp-{lang}.strings.json"
        out.write_text(json.dumps(dict(sorted(data.items())), ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    # Манифесты на каждую локаль игры: ru → ru-json, всё остальное → en-json.
    made = []
    for locale_file in sorted(GAME_LOCALES.glob("*.locale")):
        try:
            code = json.loads(locale_file.read_text(encoding="utf-8")).get("LanguageCode")
        except Exception as ex:
            fail(f"cannot parse {locale_file.name}: {ex}")
            continue
        if not code:
            continue
        items = f"multiplayer_poc/mp-{'ru' if code == 'ru' else 'en'}.strings.json"
        manifest = {
            "Items": None,
            "ItemsUri": items,
            "LocaleUri": f"base/{locale_file.stem}.locale",
        }
        (OUT_DIR / f"mp-{code}.strings").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        made.append(code)

    # Пустой набор локалей — сломанный/перемещённый GAME_LOCALES. Без этой проверки
    # «чистка устаревших» ниже удалила бы ВСЕ манифесты, а скрипт вышел бы с 0 —
    # сборка прошла бы с удалённой локализацией.
    if not made:
        fail(f"no game locales found in {GAME_LOCALES}")
    else:
        # Убираем манифесты локалей, которых в игре больше нет.
        valid = {f"mp-{c}.strings" for c in made}
        for stale in OUT_DIR.glob("mp-*.strings"):
            if stale.name not in valid:
                stale.unlink()

    print(f"mp-en.strings.json: {len(en)} keys; mp-ru.strings.json: {len(ru)} keys; manifests: {len(made)} locales")

if errors:
    for e in errors:
        print("ERROR:", e)
    sys.exit(1)
if CHECK:
    print(f"locales check OK: mp-en {len(en)} keys; mp-ru {len(ru)} keys; files not written")
else:
    print("all invariants OK")

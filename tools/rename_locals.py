"""Переименование ЛОКАЛЬНЫХ переменных внутри методов по спецификации (этап 2 чистки).

Использование:
    python tools/rename_locals.py spec.json           # применить
    python tools/rename_locals.py spec.json --check   # только проверить, ничего не писать
    python tools/rename_locals.py --worksheet <file.cs> [<method>]
        # рабочий лист: методы файла и строки объявлений локалов в стиле декомпилятора

spec.json:
    [ {"file": "src/VoxelTycoonMP/TrackSync.cs",
       "method": "BuildSegmentsInner",            # имя метода (объявление, не вызов)
       "renames": {"num": "totalPrice", "xyz2": "position"}} , ... ]

Гарантии:
  * меняются только целые идентификаторы в теле метода, вне строк/комментариев/символов,
    не после '.' (обращение к члену) и не как именованный аргумент 'name:';
  * отказ, если новое имя уже встречается в теле (локал перекрыл бы поле/свойство —
    тихая смена семантики) или старое имя не найдено;
  * параметры методов этим не переименовывать (имена параметров Harmony-патчей
    связывают патч с методом игры) — инструмент не отличает их, это правило автора.
Итог проверяется tools/il_compare.py: локалы безымянны в IL -> IL обязан совпасть.
"""
import json
import re
import sys

IDENT = re.compile(r'[A-Za-z_][A-Za-z0-9_]*')
DECOMP = re.compile(r'^(num\d*|flag\d*|val\d*|obj\d*|text\d*|array\d*|list\d*|value\d+|item\d+|result\d+|ex\d+|[a-z][A-Za-z]*\d+)$')
MODIFIERS = frozenset('public private internal protected static override virtual sealed abstract async unsafe extern new partial'.split())
KEYWORDS = set('abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while var when'.split())


def code_mask(s):
    """Маска: True там, где код (не строка/комментарий/символ)."""
    mask = [True] * len(s)
    i, n = 0, len(s)
    while i < n:
        c = s[i]
        if s.startswith('//', i):
            j = s.find('\n', i)
            j = n if j < 0 else j
            for k in range(i, j):
                mask[k] = False
            i = j
        elif s.startswith('/*', i):
            j = s.find('*/', i + 2)
            j = n if j < 0 else j + 2
            for k in range(i, j):
                mask[k] = False
            i = j
        elif c == '@' and i + 1 < n and s[i + 1] == '"':
            j = i + 2
            while j < n:
                if s[j] == '"' and (j + 1 >= n or s[j + 1] != '"'):
                    break
                j += 2 if s[j] == '"' else 1
            for k in range(i, min(j + 1, n)):
                mask[k] = False
            i = j + 1
        elif c == '$' and i + 1 < n and s[i + 1] == '"':
            # интерполированная строка: выражения в {} — код
            j = i + 2
            mask[i] = mask[i + 1] = False
            depth = 0
            while j < n:
                ch = s[j]
                if depth == 0:
                    if ch == '\\':
                        mask[j] = False
                        if j + 1 < n:
                            mask[j + 1] = False
                        j += 2
                        continue
                    if ch == '"':
                        mask[j] = False
                        break
                    if ch == '{' and j + 1 < n and s[j + 1] == '{':
                        mask[j] = mask[j + 1] = False
                        j += 2
                        continue
                    if ch == '{':
                        depth = 1
                        mask[j] = False
                        j += 1
                        continue
                    mask[j] = False
                else:
                    if ch == '"' or ch == "'":
                        # вложенный литерал внутри дырки: он не код, а скобки/кавычки
                        # внутри него не должны влиять на глубину
                        k = j + 1
                        while k < n and s[k] != ch:
                            k += 2 if s[k] == '\\' else 1
                        end = min(k + 1, n)
                        for q in range(j, end):
                            mask[q] = False
                        j = end
                        continue
                    if ch == '{':
                        depth += 1
                    elif ch == '}':
                        depth -= 1
                        if depth == 0:
                            mask[j] = False
                j += 1
            i = j + 1
        elif c == '"':
            j = i + 1
            while j < n and s[j] != '"':
                j += 2 if s[j] == '\\' else 1
            for k in range(i, min(j + 1, n)):
                mask[k] = False
            i = j + 1
        elif c == "'":
            j = i + 1
            while j < n and s[j] != "'":
                j += 2 if s[j] == '\\' else 1
            for k in range(i, min(j + 1, n)):
                mask[k] = False
            i = j + 1
        else:
            i += 1
    return mask


def find_methods(s, mask):
    """[(name, decl_start, body_open, body_close)] для методов/конструкторов/аксессоров-блоков."""
    out = []
    # тип-кортеж в возвращаемом значении: «static (int, int) Foo(...» — без группы TUPLE
    # бэктрекинг регулярки съедает «static» как имя метода, а скобки кортежа как параметры.
    # TYPE_PREFIX допускает и кортеж внутри дженерика: «List<(string key, int id)> Foo(...»
    TUPLE = r'(?:\((?:[^()\n]|\([^()\n]*\))*\)[ \t]*)?'
    TYPE_PREFIX = r'(?:[\w.\[\],?<>\s]|\((?:[^()\n]|\([^()\n]*\))*\))*?'
    decl = re.compile(r'(?m)^[ \t]*(?:\[[^\]\n]*\][ \t]*\n[ \t]*)*(?:(?:' + '|'.join(MODIFIERS) + r')\s+)+' + TUPLE + TYPE_PREFIX + r'\b([A-Za-z_]\w*)\s*(?:<[^>\n]*>)?\s*\(')
    for m in decl.finditer(s):
        if not mask[m.start(1)]:
            continue
        if m.group(1) in MODIFIERS:
            # имя метода не бывает ключевым словом-модификатором: отсекает ложные
            # совпадения вида «static (...) Prop { get; set; }» после неудачного TUPLE
            continue
        # скобки параметров
        i = m.end() - 1
        depth = 0
        while i < len(s):
            if mask[i]:
                if s[i] == '(':
                    depth += 1
                elif s[i] == ')':
                    depth -= 1
                    if depth == 0:
                        break
            i += 1
        j = i + 1
        while j < len(s) and s[j] in ' \t\r\n':
            j += 1
        # where-ограничения / : base(...)
        while j < len(s) and s[j] not in '{;=':
            j += 1
        if j >= len(s) or s[j] != '{':
            continue
        close = match_brace(s, mask, j)
        if close > 0:
            out.append((m.group(1), m.start(), j, close))
    return out


def match_brace(s, mask, open_idx):
    depth = 0
    for k in range(open_idx, len(s)):
        if not mask[k]:
            continue
        if s[k] == '{':
            depth += 1
        elif s[k] == '}':
            depth -= 1
            if depth == 0:
                return k
    return -1


def rename_in_body(s, mask, start, end, renames, extra_taken=()):
    body = s[start:end]
    bmask = mask[start:end]
    idents = [(m.start(), m.end(), m.group(0)) for m in IDENT.finditer(body) if bmask[m.start()]]
    present = set(t for _, _, t in idents) | set(extra_taken)
    errors = []
    for old, new in renames.items():
        if old not in present:
            errors.append('old name "%s" not found' % old)
        if new in present and new not in renames:
            errors.append('new name "%s" already used in method' % new)
        if new in KEYWORDS or not IDENT.fullmatch(new):
            errors.append('bad new name "%s"' % new)
    if len(set(renames.values())) != len(renames):
        errors.append('duplicate target names')
    if errors:
        return None, errors
    out = []
    last = 0
    count = 0
    replaced = set()
    for a, b, tok in idents:
        if tok not in renames:
            continue
        k = a - 1
        while k >= 0 and body[k] in ' \t':
            k -= 1
        if k >= 0 and body[k] == '.':
            continue
        k2 = b
        while k2 < len(body) and body[k2] in ' \t':
            k2 += 1
        if k2 < len(body) and body[k2] == ':' and not body.startswith('::', k2):
            # именованный аргумент / метка — но не тернарный «? x : y»
            prev = body[:a].rstrip()
            if prev.endswith('(') or prev.endswith(','):
                continue
        out.append(body[last:a])
        out.append(renames[tok])
        last = b
        count += 1
        replaced.add(tok)
    missing = [old for old in renames if old not in replaced]
    if missing:
        # вхождения были только после '.' или именованным аргументом — их менять нельзя,
        # а молчаливый ноль замен выдавал запись за применённую вопреки гарантии отказа
        return None, ['old name "%s" not found' % old for old in missing]
    out.append(body[last:])
    return ''.join(out), count


def apply(spec_path, check_only):
    with open(spec_path, encoding='utf-8') as f:
        spec = json.load(f)
    by_file = {}
    for e in spec:
        by_file.setdefault(e['file'], []).append(e)
    total = 0
    failed = 0
    for path, entries in by_file.items():
        with open(path, encoding='utf-8', newline='') as f:
            s = f.read()
        file_failed = False
        for e in entries:
            mask = code_mask(s)
            methods = [m for m in find_methods(s, mask) if m[0] == e['method']]
            if 'index' in e:
                methods = methods[e['index']:e['index'] + 1]
            if len(methods) != 1:
                print('FAIL %s::%s — found %d methods (use "index")' % (path, e['method'], len(methods)))
                failed += 1
                file_failed = True
                continue
            _, dstart, op, cl = methods[0]
            params = set(IDENT.findall(s[dstart:op]))
            new_body, res = rename_in_body(s, mask, op, cl + 1, e['renames'], params)
            if new_body is None:
                print('FAIL %s::%s — %s' % (path, e['method'], '; '.join(res)))
                failed += 1
                file_failed = True
                continue
            s = s[:op] + new_body + s[cl + 1:]
            total += res
        # отказ касается только этого файла: общий флаг оставлял бы часть файлов
        # записанными, часть нет, и повторный запуск падал бы на применённых записях
        if not check_only and not file_failed:
            with open(path, 'w', encoding='utf-8', newline='') as f:
                f.write(s)
    print('%s: %d identifier occurrences in %d methods%s' % ('CHECK' if check_only else 'APPLIED', total, len(spec), '' if not failed else ' — %d FAILED (nothing written for failing files)' % failed))
    return 1 if failed else 0


def worksheet(path, only=None):
    with open(path, encoding='utf-8', newline='') as f:
        s = f.read()
    mask = code_mask(s)
    lines = s.split('\n')
    line_of = lambda idx: s.count('\n', 0, idx)
    for name, dstart, op, cl in find_methods(s, mask):
        if only and name != only:
            continue
        body = s[op:cl]
        bmask = mask[op:cl]
        decls = []
        seen = set()
        for m in re.finditer(r'\b(?:var|[A-Za-z_][\w\.]*(?:<[^;()=]*?>)?(?:\[\])?\??)\s+([A-Za-z_]\w*)\s*(?==[^=]|;|\s+in\b|\)\s*$)|\bout\s+var\s+([A-Za-z_]\w*)|\bcatch\s*\(\s*\w+\s+([A-Za-z_]\w*)', body):
            nm = m.group(1) or m.group(2) or m.group(3)
            if not bmask[m.start()] or nm in seen or not DECOMP.match(nm):
                continue
            seen.add(nm)
            ln = line_of(op + m.start())
            decls.append((ln + 1, nm, lines[ln].strip()[:170]))
        if decls:
            print('### %s  (lines %d-%d)' % (name, line_of(dstart) + 1, line_of(cl) + 1))
            first, last = line_of(op), line_of(cl)
            for ln, nm, code in decls:
                print('  %5d %-14s %s' % (ln, nm, code))
                word = re.compile(r'(?<![\w\.])' + nm + r'(?!\w)')
                uses = 0
                for k in range(ln, last + 1):
                    if uses >= USES:
                        break
                    if word.search(lines[k]):
                        print('        | %s' % lines[k].strip()[:160])
                        uses += 1


USES = 2
GENERIC = set('num flag val obj text array list item value result'.split())


def auto_strip(out_spec, files):
    """Спека: содержательные имена с числовым суффиксом (building10, track8, ex2) -> без
    суффикса, если в методе нет другого идентификатора с тем же корнем. Родовые корни
    (num/flag/val/obj/text/...) не трогаем — им нужны настоящие имена (ручной шаг)."""
    spec = []
    for path in files:
        with open(path, encoding='utf-8', newline='') as f:
            s = f.read()
        mask = code_mask(s)
        counts = {}
        for name, dstart, op, cl in find_methods(s, mask):
            counts[name] = counts.get(name, 0) + 1
        seen = {}
        for name, dstart, op, cl in find_methods(s, mask):
            idx = seen.get(name, 0)
            seen[name] = idx + 1
            body = s[op:cl]
            bmask = mask[op:cl]
            toks = [m.group(0) for m in IDENT.finditer(body) if bmask[m.start()]]
            # параметры сигнатуры тоже заняты (локал с именем параметра — CS0136)
            present = set(toks) | set(IDENT.findall(s[dstart:op]))
            by_root = {}
            for t in present:
                m = re.fullmatch(r'([a-z][A-Za-z]*?)(\d+)', t)
                root = m.group(1) if m else t
                by_root.setdefault(root, set()).add(t)
            renames = {}
            for root, names in by_root.items():
                if root in GENERIC or root in KEYWORDS or len(names) != 1:
                    continue
                (only,) = names
                if only == root or not re.fullmatch(r'[a-z][A-Za-z]*\d+', only):
                    continue
                # только локалы: должно быть объявление в теле
                if not re.search(r'(?:\b[A-Za-z_][\w\.<>\[\],?]*\s+|\bout\s+var\s+|\bcatch\s*\(\s*\w+\s+)' + only + r'\s*(?:=|;|\)|\bin\b)', body):
                    continue
                renames[only] = root
            if renames:
                e = {'file': path.replace(chr(92), '/'), 'method': name, 'renames': renames}
                if counts[name] > 1:
                    e['index'] = idx
                spec.append(e)
    with open(out_spec, 'w', encoding='utf-8') as f:
        json.dump(spec, f, ensure_ascii=False, indent=1)
    print('auto-strip spec: %d methods, %d renames' % (len(spec), sum(len(e['renames']) for e in spec)))


if __name__ == '__main__':
    if len(sys.argv) >= 3 and sys.argv[1] == '--auto-strip':
        import glob
        auto_strip(sys.argv[2], [f for f in glob.glob('src/**/*.cs', recursive=True) if '/obj/' not in f.replace(chr(92), '/') and '/bin/' not in f.replace(chr(92), '/')])
    elif len(sys.argv) >= 3 and sys.argv[1] == '--worksheet':
        worksheet(sys.argv[2], sys.argv[3] if len(sys.argv) > 3 else None)
    elif len(sys.argv) >= 2:
        sys.exit(apply(sys.argv[1], '--check' in sys.argv))
    else:
        sys.exit(__doc__)

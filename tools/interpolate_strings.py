"""Сложение строк -> интерполяция, только там, где IL не меняется.

    python tools/interpolate_strings.py <снимок il_compare>

`"a " + name + " b"` -> `$"a {name} b"`. На .NET Framework 4.8 интерполяция с нестроковой
подстановкой компилируется в string.Format (упаковка значений, разбор формата при каждом
вызове), а со строковыми — в тот же string.Concat, что и сложение. Поэтому правило одно:
строка остаётся преобразованной, только если метод после сборки дал тот же IL. Всё остальное
возвращается как было — и цепочки с числами, и любая ошибка разбора выражения.

Преобразуются цепочки, которые начинаются со строкового литерала (до первой строки `+`
может быть арифметикой) и целиком лежат в одной строке файла.
"""
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')
sys.path.insert(0, os.path.join(ROOT, 'tools'))
import il_compare  # noqa: E402

ERR = re.compile(r'^(.*?\.cs)\((\d+),\d+\): error')
METHOD = re.compile(r'^\t+(?:\[[^\]]*\]\s*)*(?:(?:public|private|internal|protected|static|override|virtual|async|sealed|new|unsafe)\s+)+[\w<>\[\],\.\?\s\(\)]*?\b(\w+)\s*(?:<[^<>()]*>)?\s*\([^;]*$')
ACCESSOR = re.compile(r'^\t+(?:public|private|internal|protected)[^=(;]*\b(\w+)\s*$')
STOP = (',', ';', ')', ']', '}', '?', ':', '=', '<', '>', '&', '|', '!', '*', '/', '-', '%')


def read_string(s, i):
    """s[i] == '"' (обычный литерал). Возвращает индекс за закрывающей кавычкой."""
    j = i + 1
    while j < len(s):
        if s[j] == '\\':
            j += 2
            continue
        if s[j] == '"':
            return j + 1
        j += 1
    return -1


def read_operand(s, i):
    """Операнд сложения с позиции i: до ' + ' или ограничителя на нулевой глубине.
    Возвращает (конец, текст) либо (-1, None), если разобрать не удалось."""
    depth = 0
    j = i
    while j < len(s):
        c = s[j]
        if c == '"':
            if j > 0 and s[j - 1] in '$@':
                return -1, None
            j = read_string(s, j)
            if j < 0:
                return -1, None
            continue
        if c == "'":
            k = s.find("'", j + 2 if s[j + 1:j + 2] == '\\' else j + 1)
            if k < 0:
                return -1, None
            j = k + 1
            continue
        if c in '([{':
            depth += 1
        elif c in ')]}':
            if depth == 0:
                break
            depth -= 1
        elif depth == 0:
            if s.startswith(' + ', j):
                break
            if c in STOP or s.startswith(' as ', j) or s.startswith(' is ', j):
                # '<' и '>' внутри обобщённого вызова Foo<T>(x) — не ограничитель
                if c in '<>' and re.match(r'<[\w\[\], .?]+>\(', s[j:]) and c == '<':
                    k = s.index('>', j)
                    j = k + 1
                    continue
                break
        j += 1
    text = s[i:j].strip()
    return (j, text) if text else (-1, None)


def convert_chain(s, i):
    """s[i] — кавычка литерала, начинающего цепочку. Возвращает (конец, новый текст) или None."""
    parts = []  # ('lit', text) | ('expr', text)
    j = i
    while True:
        if s[j] == '"':
            end = read_string(s, j)
            if end < 0:
                return None
            rest = s[end:]
            if rest.startswith(' + ') or not rest or rest[0] in STOP:
                parts.append(('lit', s[j + 1:end - 1]))
                j = end
            else:
                return None  # "abc".Length и т.п.
        else:
            end, text = read_operand(s, j)
            if end < 0:
                return None
            if re.fullmatch(r"'(\\.|[^'\\])'", text):
                ch = text[1:-1]
                if ch.startswith('\\') and ch not in ("\\'",):
                    return None
                parts.append(('lit', "'" if ch == "\\'" else ('\\"' if ch == '"' else ch)))
            else:
                parts.append(('expr', text))
            j = end
        if s.startswith(' + ', j):
            j += 3
            if j >= len(s):
                return None
            continue
        break
    if not any(k == 'expr' for k, _ in parts):
        return None
    out = ['$"']
    for kind, text in parts:
        if kind == 'lit':
            out.append(text.replace('{', '{{').replace('}', '}}'))
        else:
            # двоеточие и запятая верхнего уровня в подстановке читаются как формат/выравнивание
            wrap = bool(re.search(r'[:,]', re.sub(r'\([^()]*\)|\[[^\[\]]*\]|"(?:[^"\\]|\\.)*"', '', text)))
            out.append('{' + ('(' + text + ')' if wrap else text) + '}')
    out.append('"')
    return j, ''.join(out)


def convert_line(line):
    code_end = len(line)
    out = []
    i = 0
    changed = False
    while i < code_end:
        c = line[i]
        if line.startswith('//', i):
            break
        if c == '"':
            prefixed = i > 0 and line[i - 1] in '$@'
            chain_start = not prefixed and (i < 3 or not line[:i].endswith(' + '))
            if chain_start:
                res = convert_chain(line, i)
                if res:
                    end, text = res
                    out.append(text)
                    i = end
                    changed = True
                    continue
            end = read_string(line, i)
            if end < 0:
                return None
            out.append(line[i:end])
            i = end
            continue
        if c == "'":
            k = line.find("'", i + 2 if line[i + 1:i + 2] == '\\' else i + 1)
            if k < 0:
                return None
            out.append(line[i:k + 1])
            i = k + 1
            continue
        out.append(c)
        i += 1
    return ''.join(out) + line[i:] if changed else None


def method_map(lines):
    """Для каждой строки — имя метода (или None вне методов)."""
    result = []
    name = None
    indent = None
    for i, ln in enumerate(lines):
        s = ln.rstrip('\r')
        m = METHOD.match(s)
        if m and '=' not in s.split('(')[0]:
            name, indent = m.group(1), len(s) - len(s.lstrip('\t'))
        else:
            a = ACCESSOR.match(s)
            if a and i + 1 < len(lines) and lines[i + 1].strip() == '{' and (indent is None or len(s) - len(s.lstrip('\t')) <= indent):
                name, indent = a.group(1), len(s) - len(s.lstrip('\t'))
        result.append(name)
        if indent is not None and s == '\t' * indent + '}':
            name, indent = None, None
    return result


def build():
    r = subprocess.run(['dotnet', 'build', os.path.join(SRC, 'VoxelTycoonMP.csproj'), '-c', 'IlCheck', '-p:Optimize=true', '-p:Deterministic=true',
                        '-o', os.path.join(ROOT, '_ilcheck', 'bin_current'), '--nologo', '-v', 'q'],
                       capture_output=True, text=True, encoding='utf-8', errors='replace')
    errors = set()
    for ln in (r.stdout + r.stderr).splitlines():
        m = ERR.match(ln.strip())
        if m:
            errors.add((os.path.normcase(os.path.abspath(m.group(1))), int(m.group(2)) - 1))
    return errors


def changed_method_names(before):
    after = il_compare.parse(il_compare.disassemble(os.path.join(ROOT, '_ilcheck', 'bin_current', 'VoxelTycoonMP.dll')))
    names = set()
    for key in set(before) | set(after):
        if before.get(key) == after.get(key):
            continue
        cls, _, sig = key.partition('::')
        m = re.search(r"([\w.'<>`$]+)\s*(?:<[^()]*>)?\s*\(", sig)
        raw = m.group(1).strip("'") if m else ''
        lam = re.match(r'<(\w+)>', raw)
        if lam:
            raw = lam.group(1)
        raw = re.sub(r'^(get_|set_|add_|remove_)', '', raw)
        if raw in ('.ctor', '.cctor', ''):
            names.add(None)  # инициализаторы полей — строки вне методов
            names.add(cls.split('/')[0].split('.')[-1])
        else:
            names.add(raw)
    return names


def main():
    snapshot = sys.argv[1]
    with open(os.path.join(ROOT, '_ilcheck', snapshot + '.il'), encoding='utf-8') as f:
        before = il_compare.parse(f.read())
    files = {}
    state = {}  # (path, line) -> True, пока преобразование в силе
    for d, _, fs in os.walk(SRC):
        if os.sep + 'obj' in d or os.sep + 'bin' in d:
            continue
        for fn in fs:
            if not fn.endswith('.cs'):
                continue
            p = os.path.join(d, fn)
            raw = open(p, 'rb').read()
            lines = raw.decode('utf-8-sig').split('\n')
            conv = {}
            for i, ln in enumerate(lines):
                body = ln.rstrip('\r')
                if '" + ' not in body and ' + "' not in body:
                    continue
                new = convert_line(body)
                if new:
                    conv[i] = new + ('\r' if ln.endswith('\r') else '')
            if conv:
                files[p] = (raw.startswith(b'\xef\xbb\xbf'), lines, conv, method_map(lines))
                for i in conv:
                    state[(p, i)] = True
    total = len(state)

    def write():
        for p, (bom, lines, conv, _) in files.items():
            out = [conv[i] if state.get((p, i)) else ln for i, ln in enumerate(lines)]
            open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(out).encode('utf-8'))

    by_norm = {os.path.normcase(os.path.abspath(p)): p for p in files}
    ok = False
    for attempt in range(12):
        write()
        errors = build()
        if errors:
            n = 0
            for path, line in errors:
                key = (by_norm.get(path), line)
                if state.get(key):
                    state[key] = False
                    n += 1
            print('attempt %d: %d error lines, %d reverted' % (attempt, len(errors), n))
            if not n:
                print('ошибки вне преобразованных строк:', sorted(errors)[:5])
                for k in state:
                    state[k] = False
                write()
                return 1
            continue
        names = changed_method_names(before)
        if not names:
            ok = True
            break
        n = 0
        for (p, i), on in list(state.items()):
            if on and files[p][3][i] in names:
                state[(p, i)] = False
                n += 1
        print('attempt %d: %d changed method names, %d lines reverted' % (attempt, len(names), n))
        if not n:
            print('IL всё ещё отличается, а возвращать нечего:', sorted(str(x) for x in names)[:10])
            # M-106: раньше break с сохранёнными IL-меняющими конверсиями давал exit 0 —
            # откатываем всё и честно выходим с ошибкой (как ветка ошибок сборки)
            for k in state:
                state[k] = False
            write()
            return 1
    if not ok:
        # Выход по исчерпанию попыток минует write() с уже изменённым state: на диске
        # могли остаться несобираемые строки при выходном коде 0. Сверяем финальной
        # сборкой; несобираемый результат откатывается целиком.
        write()
        if build():
            print('не собирается и после %d попыток — возвращаю все исходные строки' % (attempt + 1))
            for k in state:
                state[k] = False
            write()
            return 1
    kept = sum(1 for v in state.values() if v)
    print('converted lines kept: %d of %d candidates' % (kept, total))
    return 0


if __name__ == '__main__':
    sys.exit(main())

"""Декомпиляторская запись -> обычная, без смены IL.

    python tools/modernize_syntax.py

1. Анонимные методы: `delegate (T a, U b) { … }` -> `(a, b) => { … }`, `delegate { … }` -> `() => { … }`.
   Безымянный delegate подходит к делегату с любым числом параметров, лямбда — нет, поэтому для
   каждой строки перебираются варианты () / _ / (_, _) / (_, _, _) и типизированный список, пока
   сборка не пройдёт; не прошёл ни один — строка остаётся как была.
2. Размер массива при инициализаторе: `new T[3] { a, b, c }` -> `new T[] { a, b, c }`.

После запуска `python tools/il_compare.py compare <снимок>` обязан дать changed=0: лямбда и
анонимный метод компилируются одинаково.
"""
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')
ERR = re.compile(r'^(.*?\.cs)\((\d+),\d+\): error')
TYPED = re.compile(r'\bdelegate\s*\(([^()]*)\)')
BARE = re.compile(r'\bdelegate(?=\s*$|\s*\{)')
ARRAY = re.compile(r'\bnew ((?:\w+\.)*\w+(?:<[^<>()]+>)?)\[\d+\](\s*\{)')
BARE_VARIANTS = ['() =>', '_ =>', '(_, _) =>', '(_, _, _) =>']


def cs_files():
    for d, _, fs in os.walk(SRC):
        if os.sep + 'obj' in d or os.sep + 'bin' in d:
            continue
        for f in fs:
            if f.endswith('.cs'):
                yield os.path.join(d, f)


def build_errors():
    r = subprocess.run(['dotnet', 'build', os.path.join(SRC, 'VoxelTycoonMP.csproj'), '-c', 'IlCheck', '-p:Optimize=true',
                        '-o', os.path.join(ROOT, '_ilcheck', 'bin_syntax'), '--nologo', '-v', 'q'],
                       capture_output=True, text=True, encoding='utf-8', errors='replace')
    errors = set()
    for ln in (r.stdout + r.stderr).splitlines():
        m = ERR.match(ln.strip())
        if m:
            errors.add((os.path.normcase(os.path.abspath(m.group(1))), int(m.group(2)) - 1))
    return errors


def untyped(params):
    names = [p.strip().split()[-1] for p in params.split(',') if p.strip()]
    if any(p.strip().startswith(('ref ', 'out ', 'in ')) for p in params.split(',')):
        return None
    return names[0] if len(names) == 1 else '(' + ', '.join(names) + ')'


def line_mask(line, in_block=False):
    """Маска: True на позициях кода (вне строковых/символьных литералов и комментариев,
    включая блочные /* */). Возвращает (маска, in_block на конце строки): многострочный
    /* */ вызывающий код протягивает по строкам файла."""
    mask = [True] * len(line)
    i, n = 0, len(line)
    in_str = False
    while i < n:
        c = line[i]
        if in_block:
            j = line.find('*/', i)
            if j < 0:
                return [False] * n, True
            for k in range(i, j + 2):
                mask[k] = False
            i = j + 2
            in_block = False
            continue
        if in_str:
            mask[i] = False
            if c == '\\' and i + 1 < n:
                mask[i + 1] = False
                i += 2
                continue
            if c == '"':
                in_str = False
            i += 1
            continue
        if c == '"':
            mask[i] = False
            in_str = True
            i += 1
            continue
        if c == "'":
            j = i + 1 + (1 if i + 1 < n and line[i + 1] == '\\' else 0) + 1
            j = line.find("'", min(j, n))
            j = n if j < 0 else j + 1
            for k in range(i, j):
                mask[k] = False
            i = j
            continue
        if line.startswith('//', i):
            for k in range(i, n):
                mask[k] = False
            return mask, False
        if line.startswith('/*', i):
            mask[i] = mask[i + 1] = False
            in_block = True
            i += 2
            continue
        i += 1
    return mask, in_block


def render(line, state, mask):
    """state: для типизированных 0 = без типов, 1 = с типами, 2 = как было;
    для безымянных 0..3 = варианты BARE_VARIANTS, 4 = как было."""
    m = TYPED.search(line)
    if m and mask[m.start()]:
        if state >= 2:
            return line
        short = untyped(m.group(1))
        if state == 0 and short is not None:
            return line[:m.start()] + short + ' =>' + line[m.end():]
        return line[:m.start()] + '(' + m.group(1) + ') =>' + line[m.end():]
    m = BARE.search(line)
    if m and mask[m.start()]:
        if state >= len(BARE_VARIANTS):
            return line
        return line[:m.start()] + BARE_VARIANTS[state] + line[m.end():]
    return line


def unsize_arrays(line, mask):
    """new T[3] { -> new T[] { — только вне литералов и комментариев, как и лямбды."""
    return ARRAY.sub(
        lambda m: 'new %s[]%s' % (m.group(1), m.group(2)) if mask[m.start()] else m.group(0),
        line)


def main():
    files = {}
    state = {}
    for p in cs_files():
        raw = open(p, 'rb').read()
        text = raw.decode('utf-8-sig')
        lines = text.split('\n')
        hit = False
        in_block = False
        for i, ln in enumerate(lines):
            body = ln.rstrip('\r')
            mask, in_block = line_mask(body, in_block)
            # приведение (ThreadStart)delegate оставляем: лямбле после приведения нужны скобки
            if re.search(r'\)\s*delegate\b', body):
                continue
            if render(body, 0, mask) != body:
                state[(p, i)] = 0
                hit = True
        if hit or ARRAY.search(text):
            files[p] = (raw.startswith(b'\xef\xbb\xbf'), lines)

    def write():
        for p, (bom, lines) in files.items():
            out = []
            in_block = False
            for i, ln in enumerate(lines):
                cr = '\r' if ln.endswith('\r') else ''
                body = ln[:-1] if cr else ln
                blk_start = in_block
                mask, in_block = line_mask(body, blk_start)
                if (p, i) in state:
                    new = render(body, state[(p, i)], mask)
                    if new != body:
                        body = new
                        # render сдвигает позиции — маску для ARRAY-замены считаем заново
                        mask, in_block = line_mask(body, blk_start)
                body = unsize_arrays(body, mask)
                out.append(body + cr)
            open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(out).encode('utf-8'))

    def write_originals():
        for p, (bom, lines) in files.items():
            open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(lines).encode('utf-8'))

    by_norm = {os.path.normcase(os.path.abspath(p)): p for p in files}
    ok = False
    for attempt in range(8):
        write()
        errors = build_errors()
        if not errors:
            ok = True
            break
        bumped = 0
        for path, line in errors:
            p = by_norm.get(path)
            # ошибка может указывать на строку тела лямбды — ищем ближайшую изменённую строку выше
            for back in range(0, 60):
                key = (p, line - back)
                if key in state and state[key] < 5:
                    state[key] += 1
                    bumped += 1
                    break
        print('attempt %d: %d error lines, %d relaxed' % (attempt, len(errors), bumped))
        if not bumped:
            print('ошибки вне изменённых строк:', sorted(errors)[:5])
            return 1
    if not ok:
        # Исчерпали попытки, ошибки сборки остались: на диске несобираемые исходники,
        # а main проваливался бы на return 0. Откатываем всё и выходим с ошибкой.
        write_originals()
        print('ошибки сборки не устранены за %d попыток — возвращаю исходные строки:' % (attempt + 1))
        for e in sorted(errors)[:10]:
            print('  ', e)
        return 1
    typed_done = sum(1 for (p, i), s in state.items() if TYPED.search(files[p][1][i]) and s < 2)
    bare_done = sum(1 for (p, i), s in state.items() if not TYPED.search(files[p][1][i]) and s < len(BARE_VARIANTS))
    print('lambdas: typed=%d bare=%d kept-as-delegate=%d' % (typed_done, bare_done, len(state) - typed_done - bare_done))
    return 0


if __name__ == '__main__':
    sys.exit(main())

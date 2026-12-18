"""Убирает декомпиляторские двойные приведения `(T)(object)expr`.

    python tools/strip_casts.py            # применить
    python tools/strip_casts.py --restore  # вернуть исходники из сохранённой копии

Для каждого вхождения пробует по порядку: без приведений -> одно приведение `(T)expr` ->
как было. Критерий — сборка без ошибок; равенство поведения после этого проверяется
отдельно: `python tools/il_compare.py compare <снимок>` обязан дать changed=0 (снятое
приведение может молча сменить перегрузку или оператор ==, и это видно только в IL).
Вхождения в методах, которые il_compare назвал изменёнными, возвращаются вручную
через --keep "Имя метода" (можно несколько раз).
"""
import os
import re
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')
BACKUP_DIR = os.path.join(ROOT, '_ilcheck', 'strip_casts_orig')
PATTERN = re.compile(r'\((?:\w+\.)*\w+(?:<[^>()]+>)?\)\(object\)')
ERR = re.compile(r'^(.*?\.cs)\((\d+),\d+\): error')


def cs_files():
    for d, _, fs in os.walk(SRC):
        if os.sep + 'obj' in d or os.sep + 'bin' in d:
            continue
        for f in fs:
            if f.endswith('.cs'):
                yield os.path.join(d, f)


def build_errors():
    r = subprocess.run(['dotnet', 'build', os.path.join(SRC, 'VoxelTycoonMP.csproj'), '-c', 'IlCheck', '-p:Optimize=true',
                        '-o', os.path.join(ROOT, '_ilcheck', 'bin_casts'), '--nologo', '-v', 'q'],
                       capture_output=True, text=True, encoding='utf-8', errors='replace')
    errors = set()
    for ln in (r.stdout + r.stderr).splitlines():
        m = ERR.match(ln.strip())
        if m:
            errors.add((os.path.normcase(os.path.abspath(m.group(1))), int(m.group(2))))
    return errors


def method_spans(text, names):
    """Строки (0-based) тел методов с данными именами."""
    lines = text.split('\n')
    keep = set()
    for i, ln in enumerate(lines):
        if any(re.search(r'\b%s\s*\(' % re.escape(n), ln) for n in names) and re.match(r'^\t+(?:\[.*\]\s*)?(?:public|private|internal|protected|static)', ln):
            indent = len(ln) - len(ln.lstrip('\t'))
            j = i
            while j < len(lines) and lines[j].rstrip() != '\t' * indent + '}':
                keep.add(j)
                j += 1
    return keep


def save_backup(originals):
    """Копия исходников до ПЕРВОГО применения — база для --restore. Повторные прогоны
    (например, с --keep) копию не перезаписывают: откат ведёт к состоянию до первой правки."""
    os.makedirs(BACKUP_DIR, exist_ok=True)
    for p, (bom, text) in originals.items():
        dst = os.path.join(BACKUP_DIR, os.path.relpath(p, SRC))
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        open(dst, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + text.encode('utf-8'))


def restore():
    """--restore: вернуть исходники из копии, сохранённой при применении."""
    if not os.path.isdir(BACKUP_DIR):
        print('нет сохранённой копии: %s' % BACKUP_DIR)
        return 1
    n = 0
    for d, _, fs in os.walk(BACKUP_DIR):
        for f in fs:
            src = os.path.join(d, f)
            with open(src, 'rb') as fh:
                data = fh.read()
            with open(os.path.join(SRC, os.path.relpath(src, BACKUP_DIR)), 'wb') as fh:
                fh.write(data)
            n += 1
    shutil.rmtree(BACKUP_DIR)
    print('восстановлено файлов: %d' % n)
    return 0


def main():
    if '--restore' in sys.argv:
        return restore()
    keep_names = [sys.argv[i + 1] for i, a in enumerate(sys.argv) if a == '--keep']
    originals = {}
    for p in cs_files():
        raw = open(p, 'rb').read()
        text = raw.decode('utf-8-sig')
        if PATTERN.search(text):
            originals[p] = (raw.startswith(b'\xef\xbb\xbf'), text)
    if originals and not os.path.isdir(BACKUP_DIR):
        save_backup(originals)
    # состояние на строку: 0 = без приведений, 1 = одно приведение, 2 = как было
    state = {}
    for p, (_, text) in originals.items():
        kept = method_spans(text, keep_names) if keep_names else set()
        for i, ln in enumerate(text.split('\n')):
            if PATTERN.search(ln):
                state[(p, i)] = 2 if i in kept else 0

    def write():
        for p, (bom, text) in originals.items():
            lines = text.split('\n')
            for i, ln in enumerate(lines):
                s = state.get((p, i))
                if s == 0:
                    lines[i] = PATTERN.sub('', ln)
                elif s == 1:
                    lines[i] = PATTERN.sub(lambda m: m.group(0)[:-len('(object)')], ln)
            open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(lines).encode('utf-8'))

    ok = False
    for attempt in range(6):
        write()
        errors = build_errors()
        if not errors:
            ok = True
            break
        bumped = 0
        by_norm = {os.path.normcase(os.path.abspath(p)): p for p in originals}
        for path, line in errors:
            key = (by_norm.get(path), line - 1)
            if key in state and state[key] < 2:
                state[key] += 1
                bumped += 1
        print('attempt %d: %d error lines, %d occurrences relaxed' % (attempt, len(errors), bumped))
        if not bumped:
            print('ошибки сборки вне строк с приведениями — возвращаю исходники')
            for k in state:
                state[k] = 2
            write()
            for e in sorted(errors)[:10]:
                print('  ', e)
            return 1
    if not ok:
        # Исчерпали попытки с остаточными ошибками: без отката main возвращал 0,
        # оставляя на диске несобираемые исходники. Откатываем, как в ветке not bumped.
        print('ошибки сборки не устранены за %d попыток — возвращаю исходники' % (attempt + 1))
        for k in state:
            state[k] = 2
        write()
        for e in sorted(errors)[:10]:
            print('  ', e)
        return 1
    counts = [sum(1 for v in state.values() if v == s) for s in (0, 1, 2)]
    print('lines: без приведений=%d, одно приведение=%d, оставлено=%d' % tuple(counts))
    return 0


if __name__ == '__main__':
    sys.exit(main())

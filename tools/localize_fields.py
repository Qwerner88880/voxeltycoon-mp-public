"""Поля partial-класса — в тот файл, который ими пользуется.

    python tools/localize_fields.py src/VoxelTycoonMP/ModEntry ModEntry.cs          # отчёт
    python tools/localize_fields.py src/VoxelTycoonMP/ModEntry ModEntry.cs --apply

Поле (или const), объявленное в «ядре» partial-класса и используемое ровно в одном другом
partial-файле, переносится в начало класса в том файле вместе со своим комментарием. Поля,
нужные нескольким файлам, остаются в ядре. Поведение не меняется; il_compare покажет разницу
только в порядке инициализаторов полей в конструкторах (.ctor / .cctor) — переносить можно
лишь поля, чьи инициализаторы не читают другие поля класса (скрипт это проверяет).
"""
import os
import re
import sys

DECL = re.compile(r'^\t(?:\[[^\]]*\]\s*)*(?:(?:private|internal|public|protected|static|readonly|const|volatile)\s+)+[\w<>\[\],\.\?\s\(\)]+?\s+(\w+)(\s*=\s*[^;]*)?;$')


def read(p):
    raw = open(p, 'rb').read()
    text = raw.decode('utf-8-sig')
    return raw.startswith(b'\xef\xbb\xbf'), ('\r\n' if '\r\n' in text else '\n'), text.replace('\r\n', '\n')


def write(p, bom, nl, text):
    open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + text.replace('\n', nl).encode('utf-8'))


def main():
    folder, core_name = sys.argv[1], sys.argv[2]
    apply = '--apply' in sys.argv
    core_path = os.path.join(folder, core_name)
    bom, nl, core = read(core_path)
    others = {}
    for f in sorted(os.listdir(folder)):
        if f.endswith('.cs') and f != core_name:
            others[f] = read(os.path.join(folder, f))

    lines = core.split('\n')
    fields = []  # (name, first_line, last_line_exclusive, has_initializer_text)
    i = 0
    while i < len(lines):
        m = DECL.match(lines[i])
        if m and '(' not in lines[i].split('=')[0]:
            start = i
            while start > 0 and lines[start - 1].startswith('\t//') or start > 0 and lines[start - 1].startswith('\t///'):
                start -= 1
            fields.append((m.group(1), start, i + 1, m.group(2) or ''))
        i += 1
    names = [f[0] for f in fields]
    # Поля с инициализаторами есть и в соседних partial-файлах: проверка зависимостей
    # только по ядру пропускала перенос, меняющий порядок инициализации между частями.
    sibling_fields = []
    for _, _, text in others.values():
        for ln in text.split('\n'):
            m = DECL.match(ln)
            if m and '(' not in ln.split('=')[0]:
                sibling_fields.append((m.group(1), m.group(2) or ''))
    all_names = names + [n for n, _ in sibling_fields]
    all_inits = [(n, init) for n, _, _, init in fields] + sibling_fields

    moves = {}  # file -> [(name, block)]
    kept = 0
    blocked = []
    for name, a, b, init in fields:
        rx = re.compile(r'(?<![\w.])%s\b' % re.escape(name))
        users = [f for f, (_, _, text) in others.items() if rx.search(text)]
        # используется ли в самом ядре вне своего объявления
        core_rest = '\n'.join(lines[:a] + lines[b:])
        if len(users) != 1 or rx.search(core_rest):
            kept += 1
            continue
        # инициализатор не должен читать другие поля класса (порядок инициализации изменится)
        reads = [n for n in all_names if n != name and re.search(r'(?<![\w.])%s\b' % re.escape(n), init)]
        dependents = [n for n, other_init in all_inits if n != name and rx.search(other_init)]
        if reads or dependents:
            blocked.append((name, reads + dependents))
            kept += 1
            continue
        moves.setdefault(users[0], []).append((name, a, b))

    for f, items in sorted(moves.items()):
        print('%-34s %3d: %s' % (f, len(items), ', '.join(n for n, _, _ in items)[:150]))
    print('перенести: %d; остаются в ядре: %d; не трогаю из-за зависимостей инициализаторов: %s' % (sum(len(v) for v in moves.values()), kept, blocked))
    if not apply:
        return

    remove = set()
    for f, items in moves.items():
        obom, onl, text = others[f]
        block = []
        for name, a, b in items:
            block.extend(lines[a:b])
            block.append('')
            for k in range(a, b):
                remove.add(k)
            if b < len(lines) and lines[b] == '':
                remove.add(b)
        m = re.search(r'^(?:public|internal) (?:(?:static|sealed) )*partial class \w+[^\n]*\n\{\n', text, re.M)
        assert m, f
        text = text[:m.end()] + '\n'.join(block) + '\n' + text[m.end():]
        write(os.path.join(folder, f), obom, onl, text)
    write(core_path, bom, nl, '\n'.join(l for k, l in enumerate(lines) if k not in remove))


if __name__ == '__main__':
    main()

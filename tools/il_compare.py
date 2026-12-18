"""Сверка IL двух сборок VoxelTycoonMP: доказательство, что чистка кода не изменила поведение.

Использование:
    python tools/il_compare.py snapshot <name>     # собрать src и сохранить IL как эталон <name>
    python tools/il_compare.py compare <name>      # собрать src и сравнить с эталоном <name>
    python tools/il_compare.py compare <name> --split
        # для разбиения больших функций: печатает, какие инструкции пропали и какие
        # появились суммарно по всем изменённым/новым/удалённым методам
    python tools/il_compare.py compare <name> --flow-only
        # для правок вида (T)(x is T ? x : null) -> x as T: изменённые методы допустимы,
        # если мультимножество инструкций БЕЗ приведений/ветвлений/локалов совпало —
        # т.е. не добавилось и не пропало ни одного вызова, поля, константы, строки

Сборка — отдельной конфигурацией IlCheck (Optimize=true, без деплоя в игру).
Нормализация IL: убираются RVA/размеры/заголовки, метки IL_xxxx перенумеровываются по
порядку (смещения сдвигаются от любой правки размера), имена локалов не учитываются.
Одинаковый нормализованный IL = идентичное поведение метода (имена захваченных
локалов в полях замыканий учитываются: их переименование даёт changed).
"""
import os
import re
import subprocess
import sys
from collections import OrderedDict

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')
WORK = os.path.join(ROOT, '_ilcheck')

LABEL_DEF = re.compile(r'^(\s*)(IL_[0-9a-f]{4}):\s*')
LABEL_REF = re.compile(r'\bIL_[0-9a-f]{4}\b')


def build(out_dir):
    cmd = ['dotnet', 'build', os.path.join(SRC, 'VoxelTycoonMP.csproj'), '-c', 'IlCheck',
           '-p:Optimize=true', '-p:Deterministic=true', '-o', out_dir, '--nologo', '-v', 'q']
    r = subprocess.run(cmd, capture_output=True, text=True, encoding='utf-8', errors='replace')
    if r.returncode != 0:
        print(r.stdout[-4000:])
        print(r.stderr[-2000:])
        sys.exit('BUILD FAILED')
    return os.path.join(out_dir, 'VoxelTycoonMP.dll')


def disassemble(dll):
    if os.name == 'nt':
        # ilspycmd кодирует вывод кодировкой консоли: без консоли (пайпы, git-bash)
        # это OEM cp866 — кириллица в ldstr превращается в мусор, а «—» необратимо
        # в «-» (нет в cp866), и сравнение ловит ложные changed по всем файлам.
        # Прогон через cmd с chcp 65001 даёт UTF-8 при любом вызывающем шелле.
        dll = dll.replace('/', os.sep)
        if ' ' in dll:
            sys.exit('il_compare: путь с пробелами сломает кавычки cmd: ' + dll)
        r = subprocess.run('cmd /c "chcp 65001 >NUL && ilspycmd -il ' + dll + '"', capture_output=True)
        out = r.stdout.decode('utf-8', errors='replace')
        err = r.stderr.decode('utf-8', errors='replace')
    else:
        r = subprocess.run(['ilspycmd', '-il', dll], capture_output=True, text=True, encoding='utf-8', errors='replace')
        out = r.stdout
        err = r.stderr
    if r.returncode != 0:
        sys.exit('ilspycmd failed: ' + err[-2000:])
    return out


def normalize_body(lines):
    labels = {}
    for ln in lines:
        m = LABEL_DEF.match(ln)
        if m and m.group(2) not in labels:
            labels[m.group(2)] = 'L%d' % len(labels)
    out = []
    for ln in lines:
        s = ln.strip()
        # блобы атрибутов (имя класса итератора с его номером и т.п.)
        if re.match(r'^[0-9a-f]{2}( [0-9a-f]{2})*$', s):
            continue
        if not s or s.startswith('// Method begins at RVA') or s.startswith('// Header size') or s.startswith('// Code size'):
            continue
        # локалы: [0] int32 num -> [0] int32
        if s.startswith('.locals') or re.match(r'^\[\d+\]', s):
            s = re.sub(r'(\[\d+\]\s+[^,\)]+?)\s+[A-Za-z_][\w<>$`]*(\s*[,\)])', r'\1\2', s)
        # поля замыканий/итераторов: убираем только номера класса и поля (они сдвигаются от
        # любого добавленного метода или поля), имена захваченных локалов остаются. Раньше всё
        # обращение заменялось на «_»: перестановка двух аргументов одного типа в лямбде
        # давала changed=0 в строгом режиме. Переименование захваченного локала теперь
        # показывает changed в методах, которые его используют, — сверять глазами
        s = re.sub(r"('<>c__DisplayClass)[\w]*('::)'?([\w<>]+)'?", r"\1_\2\3", s)
        s = re.sub(r"'<([\w]+)>5__\d+'", r"'<\1>5__'", s)
        s = LABEL_DEF.sub(lambda m: labels.get(m.group(2), m.group(2)) + ': ', s)
        s = LABEL_REF.sub(lambda m: labels.get(m.group(0), m.group(0)), s)
        out.append(s)
    return '\n'.join(out)


def parse(il_text):
    methods = OrderedDict()
    class_stack = []
    # компилятор нумерует лямбды и классы замыканий порядковым номером метода в типе:
    # добавление любого метода сдвигает номера у всех следующих — убираем этот номер
    il_text = re.sub(r"(<>c__DisplayClass|>b__|<>9__)\d+_", r"\1", il_text)
    # классы итераторов/async: <NextCandidates>d__82
    il_text = re.sub(r">d__\d+", ">d__", il_text)
    # кеш делегатов на статические методы: '<>O'::'<7>__FindVehiclePublic'
    il_text = re.sub(r"'<\d+>__", "'<>__", il_text)
    lines = il_text.splitlines()
    i = 0
    while i < len(lines):
        ln = lines[i]
        st = ln.strip()
        if st.startswith('.class '):
            name = st.split()[-1]
            class_stack.append(name)
        elif st.startswith('} // end of class'):
            if class_stack:
                class_stack.pop()
        elif st.startswith('.method '):
            header = [st]
            j = i + 1
            while j < len(lines) and lines[j].strip() != '{':
                header.append(lines[j].strip())
                j += 1
            depth = 0
            body = []
            k = j
            while k < len(lines):
                s = lines[k].strip()
                if s == '{' or s.endswith(' {'):
                    depth += 1
                if s.startswith('}'):
                    depth -= 1
                    if depth == 0:
                        break
                body.append(lines[k])
                k += 1
            key = '/'.join(class_stack) + '::' + ' '.join(header)
            n = 2
            base = key
            while key in methods:
                key = base + '#%d' % n
                n += 1
            methods[key] = normalize_body(body)
            i = k
        i += 1
    return methods


def snapshot(name):
    os.makedirs(WORK, exist_ok=True)
    dll = build(os.path.join(WORK, 'bin_' + name))
    il = disassemble(dll)
    # newline='': текстовый режим превратил бы \r\n в \r\r\n, и parse снимка
    # получил бы лишние пустые строки в заголовках — ключи разошлись бы с живым разбором
    with open(os.path.join(WORK, name + '.il'), 'w', encoding='utf-8', newline='') as f:
        f.write(il)
    print('snapshot %s: %d methods' % (name, len(parse(il))))


def compare(name):
    with open(os.path.join(WORK, name + '.il'), encoding='utf-8') as f:
        before = parse(f.read())
    dll = build(os.path.join(WORK, 'bin_current'))
    after = parse(disassemble(dll))
    removed = [k for k in before if k not in after]
    added = [k for k in after if k not in before]
    changed = [k for k in before if k in after and before[k] != after[k]]
    print('methods: before=%d after=%d | changed=%d added=%d removed=%d' % (len(before), len(after), len(changed), len(added), len(removed)))
    for title, items in (('CHANGED', changed), ('ADDED', added), ('REMOVED', removed)):
        for k in items[:200]:
            print('  %s %s' % (title, k[:220]))
    if '--diff' in sys.argv:
        import difflib
        for k in changed[:20]:
            print('=' * 100)
            print(k[:200])
            for d in difflib.unified_diff(before[k].splitlines(), after[k].splitlines(), lineterm='', n=2):
                print(d)
    if '--split' in sys.argv:
        return split_delta(before, after, changed, added, removed)
    if '--flow-only' in sys.argv and not added and not removed:
        bad = [k for k in changed if core_instructions(before[k]) != core_instructions(after[k])]
        print('flow-only: changed=%d, with non-flow differences=%d' % (len(changed), len(bad)))
        for k in bad[:50]:
            print('  NONFLOW ' + k[:200])
        return 0 if not bad else 1
    return 0 if not (changed or added or removed) else 1


# b(?!ox): box — упаковка значения, не ветвление; без отсечения выпадал из core_instructions
FLOW = re.compile(r'^(isinst|castclass|b(?!ox)[a-z]+(\.un)?(\.s)?|br(\.s)?|leave(\.s)?|ldnull|dup|pop|nop|ldloc(\.\d|\.s)?|stloc(\.\d|\.s)?|ldloca(\.s)?|ldarg(\.\d|\.s)?|switch|endfinally)$')


def core_instructions(body):
    from collections import Counter
    c = Counter()
    for ln in body.splitlines():
        ln = re.sub(r'^L\d+:\s*', '', ln).strip()
        if not ln or ln.startswith(('.', '[', ')', '(', '{', '}', '//', 'catch', 'finally', 'fault')):
            continue
        if FLOW.match(ln.split()[0]):
            continue
        c[ln] += 1
    return c


def split_delta(before, after, changed, added, removed):
    # Разбиение функции: старое тело = новое тело + вынесенные методы. Суммируем
    # инструкции (без ветвлений/локалов/аргументов) по всем затронутым методам до и
    # после и печатаем разницу. Честное разбиение даёт в разнице только вызовы новых
    # методов, их ret и константы возврата bool — ни одного пропавшего вызова игры.
    from collections import Counter
    old = Counter()
    new = Counter()
    # лямбды переезжают вместе с кодом и меняют имя (<OnUpdate>b__387_0 -> <Tick>b__394_0)
    anon = lambda body: re.sub(r"'<\w*>(b|9)__(\d+)'", r"'<>" + chr(92) + "1__" + chr(92) + "2'", body)
    for k in changed + removed:
        old += core_instructions(anon(before[k]))
    for k in changed + added:
        new += core_instructions(anon(after[k]))
    lost = old - new
    gained = new - old
    print('split: instructions before=%d after=%d' % (sum(old.values()), sum(new.values())))
    for title, c in (('LOST', lost), ('GAINED', gained)):
        for ins, n in sorted(c.items()):
            print('  %s x%d  %s' % (title, n, ins[:200]))
    return 0 if not lost else 1


if __name__ == '__main__':
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    if sys.argv[1] == 'snapshot':
        snapshot(sys.argv[2])
    else:
        sys.exit(compare(sys.argv[2]))

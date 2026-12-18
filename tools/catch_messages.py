"""Сообщения в catch: вместо имени файла — что именно не удалось.

    python tools/catch_messages.py            # отчёт: сколько каких catch
    python tools/catch_messages.py --apply    # "File.cs: " + ex.Message -> "Метод: Вызов failed: " + ex.Message
    python tools/catch_messages.py --silent   # список catch без единой записи в лог (file:line метод | тело)

Имя «вызова» — первый вызов вида A.B( или B( в теле соответствующего try. Меняется только
текст строки лога; il_compare после правки обязан показать разницу лишь в ldstr.
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')
FILE_PREFIX = re.compile(r'"(\w+)\.cs(?: [\w ]+)?: " \+ (\w+)\.Message')
METHOD = re.compile(r'^\t+(?:\[[^\]]*\]\s*)*(?:(?:public|private|internal|protected|static|override|virtual|async|sealed|new)\s+)+[\w<>\[\],\.\?\s\(\)]*?\b(\w+)\s*\([^;]*$')
ACCESSOR = re.compile(r'^\t+(?:public|private|internal|protected)[^=(;]*\b(\w+)\s*$')
CALL = re.compile(r'(?<![\w.])((?:[A-Za-z_]\w*\??\.)*[A-Za-z_]\w*)\s*(?:<[^<>()]*>)?\(')
CLASS = re.compile(r'^\t*(?:(?:public|private|internal|protected|static|sealed|abstract|partial)\s+)*(?:class|struct)\s+(\w+)')
KEYWORDS = {'if', 'while', 'for', 'foreach', 'switch', 'lock', 'using', 'catch', 'return', 'new', 'typeof', 'nameof', 'default', 'sizeof', 'checked', 'unchecked', 'await', 'throw'}


def cs_files():
    for d, _, fs in os.walk(SRC):
        if os.sep + 'obj' in d or os.sep + 'bin' in d:
            continue
        for f in sorted(fs):
            if f.endswith('.cs'):
                yield os.path.join(d, f)


def indent_of(line):
    return len(line) - len(line.lstrip('\t'))


def block_end(lines, open_index):
    """Индекс строки с закрывающей скобкой блока, открытого в строке open_index ('{')."""
    ind = indent_of(lines[open_index])
    j = open_index + 1
    while j < len(lines) and not (lines[j].rstrip('\r') == '\t' * ind + '}' or lines[j].rstrip('\r').startswith('\t' * ind + '}') and indent_of(lines[j]) == ind):
        j += 1
    return j


TRIVIAL = {'IsNullOrEmpty', 'Exists', 'GetType', 'Contains', 'ContainsKey', 'TryGetValue', 'Add', 'ToString', 'Combine', 'Max', 'Min', 'Equals', 'Format', 'Concat', 'Join', 'Clear', 'Remove'}


def first_call(body_lines, skip_trivial=False):
    for ln in body_lines:
        code = ln.split('//')[0]
        code = re.sub(r'"(?:[^"\\]|\\.)*"', '""', code)
        for m in CALL.finditer(code):
            name = m.group(1).replace('?', '')
            parts = name.split('.')
            if parts[-1] in KEYWORDS or parts[0] in KEYWORDS:
                continue
            if parts[0] in ('MpLog',):
                continue
            if skip_trivial and (parts[-1] in TRIVIAL or len(parts) == 1 and parts[0][:1].isupper() and 'new ' + parts[0] in code):
                continue
            return '.'.join(parts[-2:]) if len(parts) > 1 else parts[0]
    return None


def scan(path):
    """-> (lines, [(catch_line, try_body_lines, catch_body_range, method_name)])"""
    raw = open(path, 'rb').read()
    text = raw.decode('utf-8-sig')
    lines = text.split('\n')
    found = []
    method = None
    method_indent = 99
    classes = []  # (отступ, имя)
    for i, ln in enumerate(lines):
        s = ln.rstrip('\r')
        c = CLASS.match(s)
        if c:
            ind = indent_of(s)
            classes = [x for x in classes if x[0] < ind] + [(ind, c.group(1))]
        m = METHOD.match(s)
        if m and '=' not in s.split('(')[0] and m.group(1) not in KEYWORDS:
            method, method_indent = m.group(1), indent_of(s)
        else:
            a = ACCESSOR.match(s)
            if a and i + 1 < len(lines) and lines[i + 1].strip() == '{' and indent_of(s) <= method_indent:
                method, method_indent = a.group(1), indent_of(s)
        st = s.strip()
        if st == 'catch' or st.startswith('catch (') or st.startswith('catch('):
            ind = indent_of(s)
            # тело catch
            if i + 1 >= len(lines) or lines[i + 1].strip() != '{':
                continue
            cend = block_end(lines, i + 1)
            # тело try: идём вверх до 'try' с тем же отступом
            k = i - 1
            while k >= 0 and not (lines[k].strip() == 'try' and indent_of(lines[k]) == ind):
                k -= 1
            # берём тело до закрывающей скобки try, а не до строки перед этим catch:
            # у вторых catch того же try в диапазон попадало тело предыдущего catch
            try_body = lines[k + 2:block_end(lines, k + 1)] if k >= 0 else []
            owner = [x for x in classes if x[0] < method_indent]
            qualified = (owner[-1][1] + '.' + method) if owner and method else method
            found.append((i, try_body, (i + 2, cend), qualified))
    return raw, lines, found


def main():
    apply = '--apply' in sys.argv
    silent = '--silent' in sys.argv
    total = named = replaced = 0
    silent_rows = []
    for path in cs_files():
        raw, lines, found = scan(path)
        pending = []  # (строка, match, метка, тело try)
        claimed = set()
        # вложенные catch: строка лога принадлежит самому внутреннему — идём с конца
        for ci, try_body, (b0, b1), method in reversed(found):
            total += 1
            body = lines[b0:b1]
            body_text = '\n'.join(body)
            if 'MpLog.' not in body_text and 'throw' not in body_text:
                rel = os.path.relpath(path, ROOT).replace(os.sep, '/')
                silent_rows.append('%s:%d %s | try: %s | catch: %s' % (rel, ci + 1, method, first_call(try_body) or '?', ' '.join(x.strip() for x in body)[:60]))
            for bi in range(b0, b1):
                m = FILE_PREFIX.search(lines[bi])
                if not m or bi in claimed:
                    continue
                claimed.add(bi)
                named += 1
                # вызов называем виновником, только когда в try ровно один оператор:
                # иначе первый вызов блока — не обязательно тот, что упал
                statements = [x for x in try_body if x.strip() and x.strip() not in ('{', '}')]
                call = first_call(try_body) if len(statements) == 1 else None
                label = (method or m.group(1)) + (': ' + call + ' failed: ' if call else ' failed: ')
                if call and method and call.split('.')[-1] == method.split('.')[-1]:
                    label = method + ' failed: '
                pending.append([bi, m, label, try_body])
        # одинаковые метки в одном файле (несколько catch в методе) различаем ближайшим
        # вызовом, а если и он совпал — номером
        seen = {}
        for item in pending:
            seen.setdefault(item[2], []).append(item)
        for label, items in list(seen.items()):
            if len(items) > 1:
                for item in items:
                    near = first_call(item[3], skip_trivial=True)
                    if near and label.endswith(' failed: ') and ': ' not in label[:-len(' failed: ')]:
                        item[2] = label[:-len(' failed: ')] + ' failed near ' + near + ': '
        seen = {}
        for item in pending:
            seen.setdefault(item[2], []).append(item)
        for label, items in seen.items():
            if len(items) > 1:
                for number, item in enumerate(items[1:], 2):
                    item[2] = label[:-2] + ' (#%d): ' % number
        if apply:
            for bi, m, label, _ in sorted(pending, key=lambda x: -x[1].start()):
                lines[bi] = lines[bi][:m.start()] + '"' + label + '" + ' + m.group(2) + '.Message' + lines[bi][m.end():]
                replaced += 1
        if apply and pending:
            bom = raw.startswith(b'\xef\xbb\xbf')
            open(path, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(lines).encode('utf-8'))
    if silent:
        print('\n'.join(silent_rows))
    print('catch всего: %d; с именем файла вместо описания: %d; без записи в лог: %d; заменено: %d' % (total, named, len(silent_rows), replaced))


CATCH_HEAD = re.compile(r'^(\t+)catch(?:\s*\(\s*([\w.]+)(?:\s+(\w+))?\s*\))?\s*$')


def swallow():
    """Каждому catch без записи в лог и без поясняющего комментария — MpLog.Swallowed("место", ex)."""
    added = skipped = 0
    for path in cs_files():
        if os.path.basename(path) == 'MpLog.cs':
            continue
        raw, lines, found = scan(path)
        text = raw.decode('utf-8-sig')
        has_system = re.search(r'^using System;', text, re.M) is not None
        has_net = re.search(r'^using VoxelTycoonMP\.Net;', text, re.M) is not None or re.search(r'^namespace VoxelTycoonMP\.Net\b', text, re.M) is not None
        log = 'MpLog' if has_net else 'VoxelTycoonMP.Net.MpLog'
        plan = []  # [catch_line, body_start, var, where, try_body]
        for ci, try_body, (b0, b1), method in found:
            body = lines[b0:b1]
            body_text = '\n'.join(body)
            head = CATCH_HEAD.match(lines[ci].rstrip('\r'))
            if 'MpLog.' in body_text or 'throw' in body_text or '//' in body_text or not head or not method:
                continue
            var = head.group(3)
            if var and re.search(r'\b%s\b' % re.escape(var), body_text):
                skipped += 1  # исключение уже куда-то передаётся (Fault(ex) и т.п.)
                continue
            statements = [x for x in try_body if x.strip() and x.strip() not in ('{', '}')]
            call = first_call(try_body) if len(statements) == 1 else None
            where = method + (': ' + call if call and call.split('.')[-1] != method.split('.')[-1] else '')
            plan.append([ci, b0, var, where, try_body, head])
        seen = {}
        for item in plan:
            seen.setdefault(item[3], []).append(item)
        for where, items in list(seen.items()):
            if len(items) > 1:
                for item in items:
                    near = first_call(item[4], skip_trivial=True)
                    if near and ': ' not in where:
                        item[3] = where + ' near ' + near
        seen = {}
        for item in plan:
            seen.setdefault(item[3], []).append(item)
        for where, items in seen.items():
            if len(items) > 1:
                for number, item in enumerate(items[1:], 2):
                    item[3] = where + ' (#%d)' % number
        for ci, b0, var, where, _, head in sorted(plan, key=lambda x: -x[0]):
            cr = '\r' if lines[ci].endswith('\r') else ''
            indent = head.group(1)
            name = var or 'swallowed'
            if not var:
                type_name = head.group(2) or ('Exception' if has_system else 'System.Exception')
                lines[ci] = indent + 'catch (' + type_name + ' ' + name + ')' + cr
            lines.insert(b0, indent + '\t' + log + '.Swallowed("' + where + '", ' + name + ');' + cr)
            added += 1
        if plan:
            bom = raw.startswith(b'\xef\xbb\xbf')
            open(path, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(lines).encode('utf-8'))
    print('Swallowed added: %d; skipped (exception already used): %d' % (added, skipped))


if __name__ == '__main__':
    if '--swallow' in sys.argv:
        swallow()
    else:
        main()

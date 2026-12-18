"""Убирает из комментариев ссылки на историю правок, оставляя саму причину.

    python tools/strip_provenance.py          # отчёт: сколько строк изменится
    python tools/strip_provenance.py --apply

«// (баг-лист v184, R3) окно гасится только при пустых бэклогах» -> «// окно гасится…».
Читателю кода важна причина, а номер аудита/версии/раунда ему ничего не говорит —
происхождение правки остаётся в истории git. Пометки с содержанием («(ревью v182: граница S
раздувалась)») не трогаются: вырезается только чистая ссылка. Код не меняется — il_compare
после правки обязан дать changed=0.
"""
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, 'src')

WORD = r'(?:аудит|баг-лист|ревью|верификация архитектуры|верификация|roadmap|план|раунд|фаза|Этап|этап|самопроверка)'
TOKEN = (r'(?:раунд|фазы|фаза|карты|п\.|критично-\d+|плей-фичи|горячие пути|попутно|HIGH|дизайн-вопрос \d+|lanes|этап \d+'
         r'|v?\d[\w.\-/]*|№\w+|§[\d.]+|[A-ZА-ЯЁ]\d+\w?)')
PAREN = re.compile(r'\s*\(' + WORD + r'(?:[ ,;]+' + TOKEN + r')*\)')
VERSION_PAREN = re.compile(r'\s*\(v1\d\d(?:-правка)?\)')
LEAD_VERSION = re.compile(r'^(\s*///?\s*(?:<summary>)?)v1\d\d(?:-правка)?:\s*')


def split_comment(line):
    """(код, комментарий) — по первому // вне строкового литерала; комментария нет -> (line, None)."""
    in_str = False
    i = 0
    while i < len(line) - 1:
        c = line[i]
        if c == '"' and (i == 0 or line[i - 1] != '\\'):
            in_str = not in_str
        elif not in_str and c == '/' and line[i + 1] == '/':
            return line[:i], line[i:]
        i += 1
    return line, None


def clean(comment):
    new = PAREN.sub('', comment)
    new = VERSION_PAREN.sub('', new)
    new = LEAD_VERSION.sub(r'\1', new)
    if new == comment:
        return comment
    new = re.sub(r'^(///|//(?!/))\s+([,.;:—-])\s*', r'\1 ', new)  # знак, оставшийся в начале
    new = re.sub(r'^(///|//(?!/))(?=[^\s/])', r'\1 ', new)
    new = re.sub(r'  +', ' ', new)
    new = re.sub(r' ([,.;:])', r'\1', new)
    return new.rstrip()


def main():
    apply = '--apply' in sys.argv
    changed_lines = files = dropped = 0
    for d, _, fs in os.walk(SRC):
        if os.sep + 'obj' in d or os.sep + 'bin' in d:
            continue
        for f in fs:
            if not f.endswith('.cs'):
                continue
            p = os.path.join(d, f)
            raw = open(p, 'rb').read()
            bom = raw.startswith(b'\xef\xbb\xbf')
            text = raw.decode('utf-8-sig')
            out = []
            touched = False
            for line in text.split('\n'):
                cr = '\r' if line.endswith('\r') else ''
                body = line[:-1] if cr else line
                code, comment = split_comment(body)
                if comment is not None:
                    new = clean(comment)
                    if new != comment:
                        touched = True
                        changed_lines += 1
                        if new.strip() in ('//', '///') and not code.strip():
                            dropped += 1
                            continue  # в строке была только ссылка
                        body = (code + new) if code.strip() else (code + new)
                out.append(body + cr)
            if touched:
                files += 1
                if apply:
                    open(p, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + '\n'.join(out).encode('utf-8'))
    print('lines changed: %d (dropped entirely: %d) in %d files' % (changed_lines, dropped, files))


if __name__ == '__main__':
    main()

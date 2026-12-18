"""Точечные текстовые правки с сохранением окончаний строк файла (CRLF/LF)."""


def replace_exact(path, pairs):
    raw = open(path, 'rb').read().decode('utf-8')
    crlf = '\r\n' in raw
    s = raw.replace('\r\n', '\n')
    for old, new in pairs:
        n = s.count(old)
        if n != 1:
            raise SystemExit('replace_exact: %d matches in %s for: %r' % (n, path, old[:80]))
        s = s.replace(old, new)
    if crlf:
        s = s.replace('\n', '\r\n')
    open(path, 'wb').write(s.encode('utf-8'))

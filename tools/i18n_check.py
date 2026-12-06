#!/usr/bin/env python3
"""Checks Vibelight's translations against the texts in the code.

The app's texts are written in English, wrapped in T("...") (see Moonlight.Tpk/I18n.cs); Tx("...") is a local
helper that translates only for the screen (the stream summary, also logged in English). This script collects them
from Moonlight.Tpk/**/*.cs, plus the string literals on lines marked "// i18n" (lists translated where they are
shown), and compares them with every Moonlight.Tpk/i18n/<language>.json:

    python tools/i18n_check.py            report missing, unused and broken texts of every language
    python tools/i18n_check.py --strict   the same, and a missing text fails too
    python tools/i18n_check.py --new fr   create i18n/fr.json with every text to translate (empty = English)
    python tools/i18n_check.py --sync es  add the missing texts to i18n/es.json (empty) and drop the unused ones

A translation keeps the {0}, {1}... of its text; "_language" is the language's own name, shown in the settings.
Exit status 1 when a translation breaks a placeholder (or with --strict, when a language misses texts). A missing
text is only a warning: the TV shows it in English, and a new feature need not wait for every language.
"""
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
APP = ROOT / 'Moonlight.Tpk'
LANG_DIR = APP / 'i18n'

CALL = re.compile(r'(?<![\w.])Tx?\(|I18n\.T\(')
LITERAL = re.compile(r'"((?:[^"\\\n]|\\.)*)"')
PLACEHOLDER = re.compile(r'\{(\d+)(?:[:,][^}]*)?\}')
ESCAPES = {'"': '"', '\\': '\\', 'n': '\n', 't': '\t', "'": "'", 'r': '\r', '0': '\0'}


def unescape(body):
    out, i = [], 0
    while i < len(body):
        c = body[i]
        if c == '\\' and i + 1 < len(body):
            n = body[i + 1]
            if n == 'u':
                out.append(chr(int(body[i + 2:i + 6], 16)))
                i += 6
                continue
            out.append(ESCAPES.get(n, n))
            i += 2
            continue
        out.append(c)
        i += 1
    return ''.join(out)


def literal_chain(src, pos):
    """The string made of "..." + "..." starting at pos (after the call's parenthesis), or None."""
    parts = []
    while True:
        while pos < len(src) and src[pos] in ' \t\r\n':
            pos += 1
        if src.startswith('$"', pos) or src.startswith('@"', pos):
            return 'interpolated', pos
        m = LITERAL.match(src, pos)
        if not m:
            return (''.join(parts) if parts else None), pos
        parts.append(unescape(m.group(1)))
        pos = m.end()
        while pos < len(src) and src[pos] in ' \t\r\n':
            pos += 1
        if pos < len(src) and src[pos] == '+':
            pos += 1
            continue
        return ''.join(parts), pos


def collect():
    texts, problems = {}, []
    for path in sorted(APP.rglob('*.cs')):
        if {'bin', 'obj'} & set(path.relative_to(APP).parts):
            continue
        src = path.read_text(encoding='utf-8')
        rel = path.relative_to(ROOT).as_posix()
        for m in CALL.finditer(src):
            if '//' in src[src.rfind('\n', 0, m.start()) + 1:m.start()]:
                continue   # in a comment
            text, _ = literal_chain(src, m.end())
            line = src.count('\n', 0, m.start()) + 1
            if text == 'interpolated':
                problems.append(f'{rel}:{line}: T($"...") cannot be translated: use T("... {{0}}", value)')
            elif text is not None:
                texts.setdefault(text, f'{rel}:{line}')
        for n, line in enumerate(src.splitlines(), 1):
            if '// i18n' in line:
                for lm in LITERAL.finditer(line.split('//')[0]):
                    texts.setdefault(unescape(lm.group(1)), f'{rel}:{n}')
    return texts, problems


def placeholders(s):
    return sorted(set(PLACEHOLDER.findall(s)))


def load(path):
    return json.loads(path.read_text(encoding='utf-8'))


def write(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8', newline='\n')


def main(argv):
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')   # the Windows console is not UTF-8
    strict = '--strict' in argv
    argv = [a for a in argv if a != '--strict']
    texts, problems = collect()
    if len(argv) == 2 and argv[0] in ('--new', '--sync'):
        path = LANG_DIR / f'{argv[1]}.json'
        if argv[0] == '--new' and path.exists():
            sys.exit(f'{path} already exists: use --sync')
        old = load(path) if path.exists() else {'_language': argv[1]}
        data = {'_language': old.get('_language', argv[1])}
        for t in texts:
            data[t] = old.get(t, '')
        write(path, data)
        empty = sum(1 for t in texts if not data[t])
        print(f'{path.relative_to(ROOT)}: {len(texts)} texts, {empty} to translate')
        return 0
    if argv:
        print(__doc__)
        return 2
    print(f'{len(texts)} texts in the code')
    bad = bool(problems)
    for p in problems:
        print('  ' + p)
    for path in sorted(LANG_DIR.glob('*.json')):
        data = load(path)
        name = data.get('_language', '?')
        missing = [t for t in texts if not data.get(t)]
        unused = [k for k in data if k != '_language' and k not in texts]
        broken = [k for k, v in data.items() if k in texts and v and placeholders(k) != placeholders(v)]
        print(f'{path.name} ({name}): {len(texts) - len(missing)}/{len(texts)} translated, '
              f'{len(missing)} missing, {len(unused)} unused, {len(broken)} broken placeholders')
        for t in missing:
            print(f'  missing  {texts[t]}: {t!r}')
        for k in unused:
            print(f'  unused   {k!r}')
        for k in broken:
            print(f'  broken   {k!r} -> {data[k]!r}')
        bad = bad or bool(broken) or (strict and bool(missing))
    return 1 if bad else 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))

"""English pages (X.en.md) keep the Chinese page's heading anchors, so every link written as `page.md#中文锚点` works in both
languages: each English heading gets ` { #<the Chinese heading's id> }`, in order. The ids are taken from the Chinese page
rendered with the site's own toc settings (mkdocs.yml: pymdownx.slugs.slugify, case lower).

    python tools/docs/en_anchors.py            every docs/**/X.en.md with its X.md
    python tools/docs/en_anchors.py --check    only report, change nothing (exit 1 on a mismatch)

Refused for a page whose English headings differ in number or level from the Chinese ones (the page is listed).
Run it again after an English page is edited: the anchors it wrote are replaced, not doubled.
"""
import glob
import os
import re
import sys

import markdown
from pymdownx.slugs import slugify

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FENCE = re.compile(r'^\s*(```|~~~)')
HEADING = re.compile(r'^(#{1,6})\s+(.*?)\s*$')
OWN_ID = re.compile(r'\s*\{\s*#[^}]*\}\s*$')


def headings(text):
    """(line index, level) of every ATX heading outside fenced code"""
    out, fenced = [], False
    for i, line in enumerate(text.split('\n')):
        if FENCE.match(line):
            fenced = not fenced
            continue
        m = HEADING.match(line)
        if m and not fenced:
            out.append((i, len(m.group(1))))
    return out


def chinese_ids(text):
    md = markdown.Markdown(extensions=['toc', 'attr_list', 'md_in_html', 'tables', 'footnotes', 'admonition',
                                       'pymdownx.superfences', 'pymdownx.details'],
                           extension_configs={'toc': {'slugify': slugify(case='lower'), 'permalink': False}})
    html = md.convert(text)
    return [(int(l), i) for l, i in re.findall(r'<h([1-6])[^>]*\bid="([^"]+)"', html)]


def main():
    check = '--check' in sys.argv
    bad = []
    for en in sorted(glob.glob(os.path.join(ROOT, 'docs', '**', '*.en.md'), recursive=True)):
        zh = en[:-len('.en.md')] + '.md'
        if not os.path.isfile(zh):
            continue
        zt = open(zh, encoding='utf-8-sig').read().replace('\r\n', '\n')
        raw = open(en, 'rb').read()
        crlf = b'\r\n' in raw
        et = raw.decode('utf-8-sig').replace('\r\n', '\n')
        ids, hs = chinese_ids(zt), headings(et)
        rel = os.path.relpath(en, ROOT)
        if [lv for lv, _ in ids] != [lv for _, lv in hs]:
            bad.append('%s: headings differ (Chinese %d %s, English %d %s)' % (
                rel, len(ids), ''.join(str(l) for l, _ in ids), len(hs), ''.join(str(l) for _, l in hs)))
            continue
        lines = et.split('\n')
        changed = 0
        for (i, _), (_, hid) in zip(hs, ids):
            new = OWN_ID.sub('', lines[i]) + ' { #' + hid + ' }'
            if new != lines[i]:
                lines[i] = new
                changed += 1
        if changed and not check:
            out = '\n'.join(lines)
            open(en, 'wb').write((out.replace('\n', '\r\n') if crlf else out).encode('utf-8'))
        print('%s: %d headings, %d anchors %s' % (rel, len(hs), changed, 'to write' if check else 'written'))
    if bad:
        print('\n'.join(bad))
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())

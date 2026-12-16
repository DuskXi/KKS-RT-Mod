"""One line from a parity.py l2 report (json): the marks that decide and the verdict.

    python parity_brief.py report.json
"""
import json
import sys


def main():
    with open(sys.argv[1], encoding='utf-8') as f:
        d = json.load(f)
    vals = {k: round(d[k], 3) for k in ('mean', 'p99', 'skin_de', 'exposure_stops') if k in d}
    j = d.get('judgement') or {}
    marks = {c['name']: round(c['mark'], 3) for c in j.get('checks', [])}
    print('%s marks %s -> %s' % (vals, marks, 'PASS' if j.get('passed') else ('FAIL' if j else '(no floor)')))


if __name__ == '__main__':
    main()

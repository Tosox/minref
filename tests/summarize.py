"""Condense a tests/run.py log to its distinct verdicts, compiler errors and verify differences.

  python tests/run.py ... > log; python tests/summarize.py log
"""
import re, sys

KEEP = re.compile(r"PASS|FAIL|error CS|error NU|warning NETSDK|expected:|actual:|only in|^\s{6}\S")
seen = []
for line in open(sys.argv[1], encoding="utf-8", errors="replace"):
    if not KEEP.search(line):
        continue
    line = re.sub(r" \[[A-Z]:\\.*$", "", line.rstrip())                 # trailing [project path]
    line = re.sub(r"[A-Z]:\\[^ ]*?minref-tests\\", "", line)            # work directory prefix
    if line not in seen:
        seen.append(line)
for line in seen[:60]:
    print(line[:240])

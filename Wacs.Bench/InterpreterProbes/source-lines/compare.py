#!/usr/bin/env python3
"""Compares the rows `LineHost lines` prints with a DWARF dumper's .debug_line output.

usage: compare.py DUMPER_TXT LINEHOST_TSV

A row is (address, line, column, file name, is_stmt, end_sequence). Prints the
number of rows and the first difference, and exits 1 if there is one.
"""
import re
import sys

expected = []
files = {}
version = 4
for line in open(sys.argv[1]):
    m = re.match(r"\s+version: (\d+)", line)
    if m:
        version = int(m.group(1))
        files = {}
        dirs = {}
        current = None
    m = re.match(r"include_directories\[\s*(\d+)\] = \"(.*)\"", line)
    if m:
        dirs[int(m.group(1))] = m.group(2)
    m = re.match(r"file_names\[\s*(\d+)\]:", line)
    if m:
        current = int(m.group(1))
    m = re.match(r"\s+name: \"(.*)\"", line)
    if m and current is not None:
        files[current] = [m.group(1), 0]
    m = re.match(r"\s+dir_index: (\d+)", line)
    if m and current is not None:
        files[current][1] = int(m.group(1))
    m = re.match(r"(0x[0-9a-f]+)\s+(\d+)\s+(\d+)\s+(\d+)\s+\d+\s+\d+\s+\d+\s*(.*)", line)
    if m:
        name, d = files[int(m.group(4))]
        directory = dirs.get(d, "") if (version >= 5 or d > 0) else ""
        if directory and directory != "." and not name.startswith("/"):
            name = directory + "/" + name
        flags = m.group(5).split()
        expected.append((int(m.group(1), 16), int(m.group(2)), int(m.group(3)), name,
                         "is_stmt" in flags, "end_sequence" in flags))

actual = []
for line in open(sys.argv[2]):
    if line.startswith("#"):
        continue
    address, row, column, name, flags = line.rstrip("\n").split("\t")
    if name.startswith("./"):
        name = name[2:]
    flags = flags.split()
    actual.append((int(address, 16), int(row), int(column), name, "is_stmt" in flags, "end_sequence" in flags))

print(f"dumper rows: {len(expected)}  reader rows: {len(actual)}")
for i, (e, a) in enumerate(zip(expected, actual)):
    if e != a:
        print(f"row {i} differs:\n  dumper {e}\n  reader {a}")
        sys.exit(1)
if len(expected) != len(actual):
    sys.exit(1)
print("identical")

#!/usr/bin/env python3
"""Split the generated CoHTML stub against a handwritten semantic shim.

gen_stubs.py emits one definition for every P/Invoke entry point, all returning
0/NULL. The shim implements the object graph the managed side actually drives.
Two definitions of the same symbol cannot coexist, so the generated stub is
filtered down to the entry points the shim does not provide.

Usage: filter_cohtml_stub.py <shim.cpp> <stub.cpp> <out.cpp>
"""
import re
import sys

DEF = re.compile(
    r'^(?P<ret>void\s*\*|void|const\s+char\s*\*|int32_t|uint32_t|uint64_t|int64_t'
    r'|int8_t|uint8_t|float|double)\s*(?P<name>(?:CSharp|SWIG)\w+)\s*\(')


def defined_symbols(path):
    names = set()
    for line in open(path, encoding='utf-8', errors='replace'):
        m = DEF.match(line)
        if m:
            names.add(m.group('name'))
    return names


def main():
    shim, stub, out = sys.argv[1], sys.argv[2], sys.argv[3]
    provided = defined_symbols(shim)
    kept = 0
    dropped = 0
    with open(out, 'w', encoding='utf-8') as dst:
        for line in open(stub, encoding='utf-8', errors='replace'):
            m = DEF.match(line)
            if m and m.group('name') in provided:
                dropped += 1
                continue
            dst.write(line)
            kept += 1
    print(f'cohtml stub: {dropped} overridden by shim, {kept} lines kept')


if __name__ == '__main__':
    main()

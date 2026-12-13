#!/usr/bin/env python3
"""Check a folder of original Cities: Skylines II files against game-manifest.tsv, and save a verified copy.

  gamecheck.py verify <game folder> [--quick]
  gamecheck.py import <game folder> <store folder>

The game folder is the one that holds Cities2_Data (Steam: steamapps/common/Cities Skylines II).
Only Cities2_Data is read (without its Windows plugins). Folders with Steam-emulator files are refused:
the kit is for copies downloaded from Steam by their owner.
"base" files are required. Each DLC/content pack (Cities2_Data/Content/<pack>) is optional, but if
its folder exists every file in it must match. Nothing is ever written into the game folder.
"""
import hashlib, os, shutil, sys, json, time
from concurrent.futures import ThreadPoolExecutor

KIT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MANIFEST = os.path.join(KIT, 'game-manifest.tsv')
STAMP = '.cs2-mac-kit-verified.json'


def load_manifest():
    rows = []
    for line in open(MANIFEST, encoding='utf-8'):
        if line.startswith('#') or not line.strip():
            continue
        h, size, group, path = line.rstrip('\n').split('\t', 3)
        rows.append((path, h, int(size), group))
    return rows


def sha256(path):
    d = hashlib.sha256()
    with open(path, 'rb') as f:
        while True:
            b = f.read(8 << 20)
            if not b:
                return d.hexdigest()
            d.update(b)


def check(root, quick=False, progress=True):
    """Returns (ok, report dict). quick = size only (used on the saved copy, which was hashed on import)."""
    rows = load_manifest()
    packs = sorted({g[4:] for _, _, _, g in rows if g.startswith('dlc:')})
    present = {p for p in packs if os.path.isdir(os.path.join(root, 'Cities2_Data', 'Content', p))}
    want = [r for r in rows if r[3] == 'base' or r[3][4:] in present]
    missing, wrong_size, todo = [], [], []
    for path, h, size, g in want:
        full = os.path.join(root, path)
        if not os.path.isfile(full):
            missing.append(path)
        elif os.path.getsize(full) != size:
            wrong_size.append(path)
        else:
            todo.append((path, h, size))
    changed = []
    if not quick and todo:
        total = sum(s for _, _, s in todo) or 1
        done = [0, time.time()]

        def one(item):
            path, h, size = item
            ok = sha256(os.path.join(root, path)) == h
            done[0] += size
            if progress and time.time() - done[1] > 5:
                done[1] = time.time()
                print(f'  checked {done[0] / total:6.1%} of {total / 1e9:.1f} GB', flush=True)
            return path, ok

        with ThreadPoolExecutor(max_workers=6) as ex:
            for path, ok in ex.map(one, todo):
                if not ok:
                    changed.append(path)
    report = {
        'packs_present': sorted(present),
        'packs_absent': sorted(set(packs) - present),
        'missing': missing, 'wrong_size': wrong_size, 'changed': changed,
        'files_checked': len(want), 'mode': 'size' if quick else 'sha256',
    }
    return not (missing or wrong_size or changed), report


def print_report(ok, r):
    for key, label in (('missing', 'missing'), ('wrong_size', 'wrong size'), ('changed', 'different content')):
        for p in r[key][:25]:
            print(f'  {label}: {p}')
        if len(r[key]) > 25:
            print(f'  ... and {len(r[key]) - 25} more {label}')
    print(f"  DLC/content packs found: {', '.join(r['packs_present']) or 'none'}")
    if ok:
        print(f"OK: {r['files_checked']} files match game version 1.6.2f1 ({r['mode']}).")
    else:
        print('NOT OK: this folder is not an unmodified copy of game version 1.6.2f1.')
        print('  A different game version (after an update) shows as many "different content" files: see README, "Game updated".')


# Files that only cracked releases carry (a Steam emulator and its config); never present in a Steam download.
EMULATOR_SIGNS = ('steam_emu.ini', 'steam_api64.rne', 'steam_api.rne', 'steam_settings', 'cream_api.ini',
                  'SmartSteamEmu.ini', 'ColdClientLoader.ini', 'CODEX.ini', 'steam_interfaces.txt')


def emulator_files(root):
    found = []
    for base, dirs, files in os.walk(root):
        if os.path.join('Cities2_Data', 'Content') in base:
            dirs[:] = []
            continue
        for n in files + dirs:
            if n in EMULATOR_SIGNS or n.lower().endswith('.rne') or n.endswith('_Achievements'):
                found.append(os.path.relpath(os.path.join(base, n), root))
    return found


def main(argv):
    if len(argv) < 3 or argv[1] not in ('verify', 'import'):
        print(__doc__)
        return 2
    src = os.path.abspath(os.path.expanduser(argv[2]))
    if not os.path.isdir(os.path.join(src, 'Cities2_Data', 'Managed')):
        print(f'No Cities2_Data in {src}: point at the game folder itself (the one that holds Cities2_Data).')
        return 1
    emu = emulator_files(src)
    if emu:
        print('This folder contains Steam-emulator files, which only cracked copies carry:')
        for p in emu[:10]:
            print('  ' + p)
        print('The kit only works with the game as Steam downloads it for its owner. See README, step 2.')
        return 1
    if argv[1] == 'verify':
        ok, r = check(src, quick='--quick' in argv)
        print_report(ok, r)
        return 0 if ok else 1
    store = os.path.abspath(os.path.expanduser(argv[3])) if len(argv) > 3 else os.path.expanduser('~/CS2Mac/original')
    print(f'Checking {src} ...')
    ok, r = check(src)
    print_report(ok, r)
    if not ok:
        return 1
    if os.path.realpath(store) == os.path.realpath(src):
        print('The game folder is already the saved copy.')
    else:
        print(f'Copying to {store} ...')
        os.makedirs(store, exist_ok=True)
        for path, _, _, g in load_manifest():
            if g != 'base' and g[4:] not in r['packs_present']:
                continue
            dst = os.path.join(store, path)
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            if not (os.path.isfile(dst) and os.path.getsize(dst) == os.path.getsize(os.path.join(src, path))):
                shutil.copy2(os.path.join(src, path), dst)
        ok2, r2 = check(store)
        if not ok2:
            print_report(ok2, r2)
            print('The copy does not match (disk problem?). Nothing was stamped.')
            return 1
    with open(os.path.join(store, STAMP), 'w') as f:
        json.dump({'version': '1.6.2f1', 'packs': r['packs_present'], 'source': src,
                   'time': time.strftime('%Y-%m-%d %H:%M:%S')}, f, indent=1)
    print(f'Saved and verified: {store}')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))

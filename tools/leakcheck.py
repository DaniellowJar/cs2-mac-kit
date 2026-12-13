#!/usr/bin/env python3
"""Refuse to export the kit if it carries anything from the game, Unity, Valve or a crack.

  leakcheck.py <kit folder> [<game Cities2_Data> [<built .app>]]

Fails (exit 1) when a file that would be published:
  - is binary (only text source is allowed: code, scripts, small text lists),
  - has the same SHA-256 as any file of the game or of the built app,
  - shares a long run of lines with any text file of the game (UI scripts, configs),
  - is larger than 400 KB,
  - names crack/emulator files, or holds a local path (your home folder, a mounted volume).
Only files git would publish are checked (git ls-files plus untracked, not ignored).
"""
import hashlib, os, subprocess, sys

LIMIT = 400 * 1024
RUN = 6                      # identical consecutive non-trivial lines that count as copied text
FORBIDDEN = ('steam_emu', '.rne', 'SmartSteamEmu', 'cream_api', 'CODEX', os.path.expanduser('~') + '/', '/Volumes/')
ALLOW_FORBIDDEN = {'tools/leakcheck.py', 'tools/gamecheck.py'}   # they name the patterns they look for
TEXT_EXT = {'.cs', '.csproj', '.py', '.sh', '.zsh', '.mm', '.m', '.c', '.cpp', '.h', '.rs', '.toml', '.lock', '.swift',
            '.json', '.md', '.txt', '.tsv', '.diff', '.patch', '.plist', '.gitignore', ''}


def sha(p):
    h = hashlib.sha256()
    with open(p, 'rb') as f:
        for b in iter(lambda: f.read(1 << 20), b''):
            h.update(b)
    return h.hexdigest()


def kit_files(kit):
    out = subprocess.run(['git', '-C', kit, 'ls-files', '--cached', '--others', '--exclude-standard'],
                         capture_output=True, text=True, check=True).stdout.split('\n')
    return [f for f in out if f]


def walk(root):
    for base, dirs, files in os.walk(root, followlinks=False):
        for n in files:
            p = os.path.join(base, n)
            if os.path.isfile(p) and not os.path.islink(p):
                yield p


def norm_lines(text):
    return [l.strip() for l in text.splitlines() if len(l.strip()) > 24]


OWN_APP_FILES = {'src/app/Info.plist', 'src/app/DefaultPreferences.plist'}  # installed into the app by setup.sh


def main():
    kit = os.path.abspath(sys.argv[1])
    refs = [os.path.abspath(a) for a in sys.argv[2:]]
    files = kit_files(kit)
    problems = []

    for rel in files:
        p = os.path.join(kit, rel)
        if not os.path.isfile(p):
            continue
        ext = os.path.splitext(rel)[1].lower()
        data = open(p, 'rb').read()
        if not data:
            continue  # empty files match every other empty file
        if len(data) > LIMIT and rel != 'game-manifest.tsv':
            problems.append(f'too large ({len(data)} B): {rel}')
        if ext not in TEXT_EXT or b'\0' in data[:8192]:
            problems.append(f'binary or unexpected file type: {rel}')
            continue
        text = data.decode('utf-8', 'replace')
        if rel not in ALLOW_FORBIDDEN and rel != 'game-manifest.tsv':
            for w in FORBIDDEN:
                if w in text:
                    problems.append(f'contains "{w}": {rel}')

    if refs:
        kit_hashes = {sha(os.path.join(kit, r)): r for r in files if os.path.isfile(os.path.join(kit, r)) and os.path.getsize(os.path.join(kit, r))}
        kit_lines = {}
        for r in files:
            p = os.path.join(kit, r)
            if os.path.isfile(p) and r != 'game-manifest.tsv':
                ls = norm_lines(open(p, 'rb').read().decode('utf-8', 'replace'))
                for i in range(len(ls) - RUN + 1):
                    kit_lines.setdefault(hash(tuple(ls[i:i + RUN])), r)
        n_ref = 0
        for root in refs:
            for p in walk(root):
                n_ref += 1
                size = os.path.getsize(p)
                if size <= LIMIT * 4:
                    h = sha(p)
                    if h in kit_hashes and kit_hashes[h] not in OWN_APP_FILES:
                        problems.append(f'identical to {p}: {kit_hashes[h]}')
                if p.endswith(('.js', '.json', '.html', '.css', '.txt', '.xml', '.cs', '.config')) and size < 50 << 20:
                    ls = norm_lines(open(p, 'rb').read().decode('utf-8', 'replace'))
                    for i in range(len(ls) - RUN + 1):
                        k = hash(tuple(ls[i:i + RUN]))
                        if k in kit_lines:
                            problems.append(f'{RUN}+ lines shared with {p}: {kit_lines[k]}')
                            break
        print(f'compared with {n_ref} reference files')

    for x in sorted(set(problems)):
        print('LEAK? ' + x)
    print(f'{len(files)} kit files checked: ' + ('OK, nothing from the game or other vendors found.' if not problems else f'{len(set(problems))} problem(s).'))
    return 1 if problems else 0


if __name__ == '__main__':
    sys.exit(main())

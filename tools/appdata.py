#!/usr/bin/env python3
"""Small edits to the copied game data so the Mac player accepts it (run with the kit's venv python).

  appdata.py <app Data folder>

- globalgamemanagers: BuildSettings.m_GraphicsAPIs [Direct3D11 (2)] -> [Metal (16)]
- ScriptingAssemblies.json: list Cs2Driver.dll (type 16, a user assembly)
- RuntimeInitializeOnLoads.json: run Cs2DriverBoot.Boot at startup
Each edit is skipped if it is already present, so the step can be repeated.
"""
import json, os, sys
import UnityPy

data = sys.argv[1]

# 1. graphics API list: patch the bytes in place (re-saving the file with UnityPy would drop data it cannot parse)
path = os.path.join(data, 'globalgamemanagers')
env = UnityPy.load(path)
bs = next((o for o in env.objects if o.type.name == 'BuildSettings'), None)
if bs is None:
    sys.exit('BuildSettings not found in globalgamemanagers')
apis = bs.read_typetree()['m_GraphicsAPIs']
if apis != [16]:
    if apis != [2]:
        sys.exit(f'unexpected graphics API list {apis}')
    raw = bs.get_raw_data()
    # m_GraphicsAPIs is an int array: count 1, then the value 2 (Direct3D11); find that exact 8-byte run
    needle = (1).to_bytes(4, 'little') + (2).to_bytes(4, 'little')
    hits = [i for i in range(len(raw) - 7) if raw[i:i + 8] == needle]
    if len(hits) != 1:
        sys.exit(f'graphics API list: {len(hits)} candidate positions, expected 1')
    blob = bytearray(open(path, 'rb').read())
    at = bs.byte_start + hits[0] + 4
    assert blob[at:at + 4] == (2).to_bytes(4, 'little')
    blob[at:at + 4] = (16).to_bytes(4, 'little')
    open(path, 'wb').write(blob)
    print('graphics APIs [2] -> [16] (Metal) at byte', at)

# 2. scripting assemblies
path = os.path.join(data, 'ScriptingAssemblies.json')
sa = json.load(open(path))
if 'Cs2Driver.dll' not in sa['names']:
    sa['names'].append('Cs2Driver.dll')
    sa['types'].append(16)
    json.dump(sa, open(path, 'w'), indent=4)
    print('ScriptingAssemblies: + Cs2Driver.dll')

# 3. runtime initialize
path = os.path.join(data, 'RuntimeInitializeOnLoads.json')
ri = json.load(open(path))
entry = {'assemblyName': 'Cs2Driver', 'nameSpace': '', 'className': 'Cs2DriverBoot', 'methodName': 'Boot',
         'loadTypes': 0, 'isUnityClass': False}
if entry not in ri['root']:
    ri['root'].append(entry)
    json.dump(ri, open(path, 'w'), indent=4)
    print('RuntimeInitializeOnLoads: + Cs2DriverBoot.Boot')

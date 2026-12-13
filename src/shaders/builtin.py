"""Convert the game's D3D11-only unity_builtin_extra (blit, GUI and other engine shaders) to Metal.

usage: builtin.py check            translate and compile-check, write nothing to the app
       builtin.py apply <DataDir>  rewrite Resources/unity_builtin_extra in a private app
"""
import os, sys, collections, subprocess, concurrent.futures as cf
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import UnityPy, shader, dxbc

REL = os.path.join('Resources', 'unity_builtin_extra')
mode = sys.argv[1]
if mode == 'apply' and '/port/_build' in os.path.realpath(sys.argv[2]):
    sys.exit('refusing to modify original game data')
brokenfile = os.path.join(dxbc.HERE, 'builtin-broken.txt')
broken = set(open(brokenfile).read().split()) if mode == 'apply' and os.path.exists(brokenfile) else set()
pool = cf.ThreadPoolExecutor(8)
env = UnityPy.load(os.path.join(shader.ORIG, REL))
target = UnityPy.load(os.path.join(sys.argv[2], REL)) if mode == 'apply' else None
targets = {o.path_id: o for o in target.objects if o.type.name == 'Shader'} if target else {}
errors, msls, owner, n = collections.Counter(), {}, {}, 0
for o in env.objects:
    if o.type.name != 'Shader':
        continue
    t = o.read_typetree()
    name = t['m_ParsedForm']['m_Name']
    try:
        out = shader.convert_shader(t, pool, broken)
    except Exception as e:
        errors['SHADER %s: %s' % (name, str(e)[:80])] += 1
        continue
    if out is None:
        continue
    plan, results = out
    n += 1
    for key, c, pb, msl, digest, err in results:
        if err:
            errors['%s: %s' % (name, err[:90])] += 1
        else:
            msls[digest] = msl
            owner[digest] = name
    if mode == 'apply':
        shader.rebuild(t, plan, results)
        targets[o.path_id].save_typetree(t)
if mode == 'apply':
    blob = target.file.save()
    open(os.path.join(sys.argv[2], REL), 'wb').write(blob)
    print('wrote', REL, len(blob))
print('shaders', n, 'unique programs', len(msls), 'stubbed', sum(errors.values()))
for e, k in errors.most_common(20):
    print('  %4d %s' % (k, e))
if mode == 'check':
    d = os.path.join(dxbc.HERE, 'msl-builtin')
    os.makedirs(d, exist_ok=True)
    for f in os.listdir(d):
        os.remove(os.path.join(d, f))
    digests = list(msls)
    for i, h in enumerate(digests):
        open(os.path.join(d, '%05d.metal' % i), 'w').write(msls[h])
    failed = os.path.join(d, 'failed.txt')
    subprocess.run([os.path.join(dxbc.HERE, 'mslcheck'), d, failed], check=True)
    bad = [digests[int(f.split('.')[0])] for f in open(failed).read().split()]
    open(brokenfile, 'w').write('\n'.join(bad))
    print('rejected by compiler:', len(bad), sorted({owner[h] for h in bad}))

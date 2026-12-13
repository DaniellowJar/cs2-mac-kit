"""Convert every D3D11 ComputeShader variant to Unity's Metal layout.

usage: compute.py check               translate all, compile-check, report (writes nothing to the app)
       compute.py apply <DataDir>     rewrite the ComputeShader objects in a private app's data files
"""
import sys, os, struct, subprocess, collections, concurrent.futures as cf
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import UnityPy
import dxbc

FILES = ['globalgamemanagers.assets', 'resources.assets', 'sharedassets0.assets']


def names_for(kernel_variant, cbs_all):
    """Build RDEF inputs from the serialized binding table + the bytecode's declarations."""
    code = bytes(kernel_variant['code'])
    code = code[code.index(b'DXBC'):]
    decl = dxbc.declarations(code)
    cbuffers, bindings = [], []
    for c, meta in zip(kernel_variant['cbs'], cb_metas(kernel_variant, cbs_all)):
        variables = [(p['name'], p['offset'], p['type'], p['rowCount'], p['colCount'], p['arraySize'])
                     for p in meta['params']]
        # cover registers the shader declares but the name table does not describe
        size = max(meta['byteSize'], 16 * decl['b'].get(c['bindPoint'], 0))
        covered = set()
        for _, off, _, rows, cols, array in variables:
            length = max(array, 1) * (16 * cols if rows > 1 else 16) if (array or rows > 1) else 4 * cols
            covered.update(range(off // 16, (off + length - 1) // 16 + 1))
        variables += [('_unnamed%d' % r, 16 * r, 0, 1, 4, 0) for r in range(size // 16) if r not in covered]
        variables.sort(key=lambda v: v[1])
        cbuffers.append((c['name'], size, variables))
        bindings.append((c['name'], dxbc.T_CB, 0, 0, 0, c['bindPoint'], 1))
    seen = set()
    textured = kernel_variant['textures']
    for group, key in (('textures', 't'), ('inBuffers', 't'), ('outBuffers', 'u')):
        for r in kernel_variant[group]:
            reg = r['bindPoint']
            if reg < 0 or reg not in decl[key] or (key, reg) in seen:
                continue
            seen.add((key, reg))
            typ, ret, dim, stride = decl[key][reg]
            bindings.append((r['name'], typ, ret, dim, stride, reg, 1))
            if typ in (dxbc.T_STRUCT, dxbc.T_UAVSTRUCT, dxbc.T_APPEND, dxbc.T_CONSUME, dxbc.T_COUNTER):
                # HLSLcc reads a structured buffer's stride from a same-named constant buffer entry
                cbuffers.append((r['name'], stride, [('$Element', 0, 5, 1, min(stride // 4, 4), 0)]))
    missing = [k + str(r) for k in 'tu' for r in decl[k] if (k, r) not in seen]
    if missing:
        raise RuntimeError('unnamed registers ' + ','.join(missing))
    # samplers: paired with a texture, or Unity "builtin" inline samplers
    used = set()
    for r in textured:
        s = r['samplerBindPoint']
        if s >= 0 and s in decl['s'] and s not in used:
            used.add(s)
            bindings.append(('sampler' + r['name'], dxbc.T_SAMP, 0, 0, 0, s, 1))
    for smp in kernel_variant['builtinSamplers']:
        s = smp['bindPoint']
        if s in decl['s'] and s not in used:
            used.add(s)
            bindings.append((builtin_sampler_name(smp['sampler']), dxbc.T_SAMP, 0, 0, 0, s, 1))
    left = [s for s in decl['s'] if s not in used]
    if left:
        raise RuntimeError('unnamed samplers %s' % left)
    return code, decl, cbuffers, bindings


def cb_metas(uv, cbs_all):
    """The serialized constant buffer each of this variant's cbs refers to (cbVariantIndices, else by name)."""
    idx = uv.get('cbVariantIndices') or []
    out = []
    for i, c in enumerate(uv['cbs']):
        if i < len(idx) and idx[i] < len(cbs_all) and cbs_all[idx[i]]['name'] == c['name']:
            out.append(cbs_all[idx[i]])
        else:
            out.append(next(m for m in cbs_all if m['name'] == c['name']))
    return out


def builtin_sampler_name(bits):
    # Unity inline sampler state: filter (bits 0-1), wrap (bits 2-3), compare (bit 8)
    filt = ['Point', 'Linear', 'Trilinear', 'Point'][bits & 3]
    wrap = ['Repeat', 'Clamp', 'Mirror', 'MirrorOnce'][(bits >> 2) & 3]
    return 'sampler_%s%s%s' % (filt, wrap, 'Compare' if bits & 0x100 else '')


def convert_variant(uv, cbs_all):
    code, decl, cbuffers, bindings = names_for(uv, cbs_all)
    msl, facts = dxbc.translate(dxbc.with_rdef(code, dxbc.rdef(decl['version'], cbuffers, bindings)))
    msl = dxbc.relayout(msl, cbuffers)
    args = dxbc.msl_args(msl)
    tgs = next(f for f in facts if f[0] == 'tgs')
    x, y, z = int(tgs[1]), int(tgs[2]), int(tgs[3])
    layout = collections.defaultdict(dict)
    sizes = {}
    for f in facts:
        if f[0] == 'cb':
            pass          # offsets stay as in D3D (see dxbc.relayout)
    uavtex = {f[1]: int(f[2]) for f in facts if f[0] == 'tex'}
    samp = {f[1]: int(f[3]) for f in facts if f[0] == 'tex'}

    def slot(name, kinds):
        for k in kinds:
            if name in args[k]:
                return args[k][name]
        raise RuntimeError('no Metal slot for %s' % name)

    new = dict(uv)

    def cbname(n):   # HLSLcc calls D3D's $Globals block "Globals"; Unity's data keeps "$Globals"
        return next((a for a in ([n, 'Globals', '_Globals'] if n == '$Globals' else [n]) if a in args['buffer']), None)
    new['cbs'] = [dict(c, bindPoint=args['buffer'][cbname(c['name'])]) for c in uv['cbs'] if cbname(c['name'])]
    unbound = set(dxbc.constant_args(msl)) - {cbname(c['name']) for c in uv['cbs']}
    if unbound:
        raise RuntimeError('constant buffers with no binding: %s' % sorted(unbound))
    for group in ('textures', 'inBuffers', 'outBuffers'):
        out = []
        for r in uv[group]:
            n = r['name']
            if n in args['texture']:
                s = samp.get(n, -1)
                if r['samplerBindPoint'] >= 0 and 'sampler' + n in args['sampler']:
                    s = args['sampler']['sampler' + n]
                out.append(dict(r, bindPoint=args['texture'][n], samplerBindPoint=s if r['samplerBindPoint'] >= 0 else -1))
            elif n in args['buffer']:
                out.append(dict(r, bindPoint=args['buffer'][n]))
            # else: optimised out of this kernel
        new[group] = out
    new['builtinSamplers'] = [dict(s, bindPoint=args['sampler'][builtin_sampler_name(s['sampler'])])
                              for s in uv['builtinSamplers']
                              if builtin_sampler_name(s['sampler']) in args['sampler']]
    header = struct.pack('<IIIHHHH', 0xdeadcafe, 2, 20, x, y, z, 1)
    new['code'] = header + msl.encode() + b'\0'
    new['threadGroupSize'] = [x, y, z]
    return new, msl, layout, sizes


BROKEN = set()   # kernel variant labels whose MSL the Metal compiler rejected (from a check run)


def convert_shader(tree):
    """-> (new_variant or None, list of error strings, [msl])"""
    src = next((v for v in tree['variants'] if v['targetRenderer'] == 2), None)
    if src is None:
        return None, [], []
    errors, msls, kernels = [], [], []
    offsets, sizes = collections.defaultdict(dict), {}
    for k in src['kernels']:
        uvs = []
        for i, uv in enumerate(k['uniqueVariants']):
            try:
                if '%s/%s#%d' % (tree['m_Name'], k['name'], i) in BROKEN:
                    raise RuntimeError('rejected by the Metal compiler')
                new, msl, layout, sz = convert_variant(uv, src['constantBuffers'])
                for meta in cb_metas(uv, src['constantBuffers']):
                    j = next(n for n, c in enumerate(src['constantBuffers']) if c is meta)
                    offsets[j].update(layout.get(meta['name'], {}))
                    if meta['name'] in sz:
                        sizes[j] = max(sz[meta['name']], sizes.get(j, 0))
                msls.append(('%s/%s#%d' % (tree['m_Name'], k['name'], i), msl))
                uvs.append(new)
            except Exception as e:
                errors.append('%s/%s#%d: %s' % (tree['m_Name'], k['name'], i, str(e)[:200]))
                uvs.append(None)
        kernels.append((k, uvs))
    constant_buffers = []
    for j, c in enumerate(src['constantBuffers']):
        params = [dict(p, offset=offsets[j].get(p['name'], p['offset'])) for p in c['params']]
        constant_buffers.append(dict(c, byteSize=sizes.get(j, c['byteSize']), params=params))
    out_kernels = []
    for k, uvs in kernels:
        # a failed variant keeps the kernel present but doing nothing
        stub = struct.pack('<IIIHHHH', 0xdeadcafe, 2, 20, 1, 1, 1, 1) + \
            b'#include <metal_stdlib>\nusing namespace metal;\nkernel void computeMain()\n{\n}\n\0'
        uvs = [u if u is not None else dict(o, code=stub, cbs=[], textures=[], builtinSamplers=[],
                                            inBuffers=[], outBuffers=[], threadGroupSize=[1, 1, 1])
               for u, o in zip(uvs, k['uniqueVariants'])]
        out_kernels.append(dict(k, uniqueVariants=uvs))
    return dict(src, targetRenderer=16, kernels=out_kernels, constantBuffers=constant_buffers), errors, msls


def main():
    mode = sys.argv[1]
    data = sys.argv[2] if len(sys.argv) > 2 else os.environ['CS2KIT_GAME_DATA']
    if mode == 'apply' and os.path.realpath(data) == os.path.realpath(os.environ.get('CS2KIT_GAME_DATA', '/nonexistent')):
        sys.exit('refusing to modify original game data')
    allerr, total, msl_all = [], 0, []
    broken = os.path.join(dxbc.HERE, 'compute-broken.txt')
    if mode == 'apply' and os.path.exists(broken):
        BROKEN.update(open(broken).read().split('\n'))
    for name in FILES:
        env = UnityPy.load(os.path.join(data, name))
        objs = [o for o in env.objects if o.type.name == 'ComputeShader']
        if not objs:
            continue
        trees = [o.read_typetree() for o in objs]
        with cf.ThreadPoolExecutor(8) as ex:
            results = list(ex.map(convert_shader, trees))
        for o, t, (variant, errors, msls) in zip(objs, trees, results):
            allerr += errors
            msl_all += msls
            if variant is None:
                continue
            total += 1
            if mode == 'apply':
                t['variants'] = [variant]
                o.save_typetree(t)
        if mode == 'apply':
            f = env.file
            blob = f.save()
            open(os.path.join(data, name), 'wb').write(blob)
            print('wrote', name, len(blob))
    print('layout-verified constants:', dxbc.CHECKED[0])
    print('compute shaders converted:', total, 'kernel variants translated:', len(msl_all), 'failed:', len(allerr))
    kinds = collections.Counter(e.split(': ', 1)[1][:60] for e in allerr)
    for k, n in kinds.most_common(8):
        print('  %4d  %s   e.g. %s' % (n, k, next(e for e in allerr if k in e).split(':')[0]))
    if mode == 'check':
        out = os.path.join(dxbc.HERE, 'msl-compute')
        os.makedirs(out, exist_ok=True)
        names = []
        for i, (label, msl) in enumerate(msl_all):
            fn = '%04d.metal' % i
            names.append(label)
            open(os.path.join(out, fn), 'w').write(msl)
        open(os.path.join(out, 'labels.txt'), 'w').write('\n'.join(names))
        failed = os.path.join(out, 'failed.txt')
        subprocess.run([os.path.join(dxbc.HERE, 'mslcheck'), out, failed], check=True)
        bad = [names[int(f.split('.')[0])] for f in open(failed).read().split()]
        open(broken, 'w').write('\n'.join(bad))
        print('rejected by compiler:', len(bad))


if __name__ == "__main__":
    main()

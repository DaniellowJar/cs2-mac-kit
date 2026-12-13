"""Convert D3D11 vertex/fragment programs of Unity Shader objects to Unity's Metal blob layout.

usage: shader.py check [NameFilter]   translate + Metal compile-check, write nothing to the app
       shader.py apply <DataDir>      rewrite Shader objects in a private app's data files
"""
import re, sys, os, struct, subprocess, collections, hashlib, concurrent.futures as cf
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import lz4.block
import UnityPy
import dxbc
import ushader as us
from compute import builtin_sampler_name

FILES = ['globalgamemanagers.assets', 'resources.assets', 'sharedassets0.assets']
ORIG = os.environ['CS2KIT_GAME_DATA']  # the verified original Cities2_Data (read only)
VS_METAL, FS_METAL = 23, 24
STUB = {'progVertex': '#include <metal_stdlib>\nusing namespace metal;\nvertex float4 xlatMtlMain() { return float4(0.0); }\n',
        'progFragment': '#include <metal_stdlib>\nusing namespace metal;\nfragment void xlatMtlMain() { discard_fragment(); }\n'}
SEMANTIC = {'POSITION': 0, 'NORMAL': 1, 'TANGENT': 2, 'COLOR': 3, 'BLENDWEIGHTS': 12, 'BLENDINDICES': 13}


# ---- reading D3D -------------------------------------------------------------------------------
def code_entry(e):
    r = us.R(e)
    assert r.u() == us.VERSION
    typ = r.u()
    stats = [r.u() for _ in range(4)]
    keywords = [r.s() for _ in range(r.u())]
    n = r.u()
    data = e[r.i:r.i + n]
    j = data.index(b'DXBC')
    return typ, keywords, data[j:j + struct.unpack_from('<I', data, j + 24)[0]]


class Params:
    def __init__(self):
        self.cbs = {}        # name -> [size, {member: (type, rows, cols, matrix, array, offset)}]
        self.cbind = {}      # name -> slot
        self.tex = {}        # name -> (slot, sampler)
        self.buf = {}        # name -> slot
        self.uav = {}        # name -> slot
        self.samplers = {}   # slot -> bits

    def cb(self, name, size=0):
        c = self.cbs.setdefault(name, [0, {}])
        c[0] = max(c[0], size)
        return c[1]

    def add_common(self, g, names):
        for c in g['m_ConstantBuffers']:
            m = self.cb(names[c['m_NameIndex']], c['m_Size'])
            for p in c['m_VectorParams']:
                m[names[p['m_NameIndex']]] = (p['m_Type'], 1, p['m_Dim'], 0, p['m_ArraySize'], p['m_Index'])
            for p in c['m_MatrixParams']:
                m[names[p['m_NameIndex']]] = (p['m_Type'], p['m_RowCount'], 4, 1, p['m_ArraySize'], p['m_Index'])
        for p in g['m_ConstantBufferBindings']:
            self.cbind[names[p['m_NameIndex']]] = p['m_Index']
        for p in g['m_TextureParams']:
            self.tex[names[p['m_NameIndex']]] = (p['m_Index'], p['m_SamplerIndex'])
        for p in g['m_BufferParams']:
            self.buf[names[p['m_NameIndex']]] = p['m_Index']
        for p in g['m_UAVParams']:
            self.uav[names[p['m_NameIndex']]] = p['m_Index']
        for p in g['m_Samplers']:
            self.samplers[p['bindPoint']] = p['sampler']

    def add_blob(self, e):
        r = us.R(e)
        assert r.u() == us.VERSION
        for c in range(r.u()):
            name = r.s()
            if c == 0 and name == '':
                r.u(), r.u(), r.u()
                continue
            m = self.cb(name, r.u())
            for _ in range(r.u()):
                member = r.s()
                typ, rows, cols, matrix, array, offset = (r.u() for _ in range(6))
                m[member] = (typ, rows, cols, matrix, array, offset)
            for _ in range(r.u()):     # struct arrays, flattened to their first element's members
                sname = r.s()
                soff, sarray, ssize, nm = (r.u() for _ in range(4))
                members_in = []
                for _ in range(nm):
                    mn = r.s()
                    members_in.append((mn,) + tuple(r.u() for _ in range(6)))
                m['\x01' + sname] = (soff, sarray, ssize, tuple(members_in))
        if r.i >= len(e):
            return
        for _ in range(r.u()):
            name, typ, a, b = r.s(), r.u(), r.u(), r.u()
            if typ == 0:
                r.u()
                self.tex[name] = (a, struct.unpack('<i', struct.pack('<I', b))[0])
            elif typ == 1:
                self.cbind[name] = a
            elif typ == 2:
                self.buf[name] = a
            elif typ == 3:
                self.uav[name] = a
            elif typ == 4:
                self.samplers[a] = b


def reflect_input(code, params):
    decl = dxbc.declarations(code)
    cbuffers, bindings, named = [], [], set()
    byslot = {slot: name for name, slot in params.cbind.items()}
    for slot, vec4s in decl['b'].items():
        name = byslot.get(slot)
        if name is None:
            raise RuntimeError('unnamed cbuffer b%d' % slot)
        size, members = params.cbs.get(name, (0, {}))
        size = (max(size, 16 * vec4s) + 15) & ~15
        variables, covered = [], set()
        for key, (soff, sarray, ssize, _) in ((k, v) for k, v in members.items() if k[0] == '\x01'):
            regs = max(sarray, 1) * ssize // 16      # one indexable block per struct array
            variables.append(('_struct' + key[1:], soff, 5, 1, 4, regs))
            covered |= set(range(soff // 16, soff // 16 + regs))
        plain = ((k, v) for k, v in members.items() if k[0] != '\x01')
        for member, (typ, rows, cols, matrix, array, off) in sorted(plain, key=lambda kv: kv[1][5]):
            length = max(array, 1) * 16 * cols if matrix else (16 * (array - 1) + 4 * cols if array else 4 * cols)
            regs = set(range(off // 16, (off + length - 1) // 16 + 1))
            variables.append((member, off, typ, rows if matrix else 1, cols, array))
            covered |= regs
        variables += [('_unnamed%d' % r, 16 * r, 0, 1, 4, 0) for r in range(size // 16) if r not in covered]
        variables.sort(key=lambda v: v[1])
        cbuffers.append((name, size, variables))
        bindings.append((name, dxbc.T_CB, 0, 0, 0, slot, 1))
    seen = set()
    for key, table in (('t', params.tex), ('t', params.buf), ('u', params.uav)):
        for name, info in table.items():
            slot = info[0] if isinstance(info, tuple) else info
            if slot not in decl[key] or (key, slot) in seen:
                continue
            seen.add((key, slot))
            typ, ret, dim, stride = decl[key][slot]
            bindings.append((name, typ, ret, dim, stride, slot, 1))
            if typ in (dxbc.T_STRUCT, dxbc.T_UAVSTRUCT, dxbc.T_APPEND, dxbc.T_CONSUME, dxbc.T_COUNTER):
                cbuffers.append((name, stride, [('$Element', 0, 5, 1, min(stride // 4, 4), 0)]))
    for slot in decl['u']:       # bound by register number only (e.g. HDRP's full screen debug buffer)
        if ('u', slot) not in seen:
            seen.add(('u', slot))
            typ, ret, dim, stride = decl['u'][slot]
            name = '_FullScreenDebugBuffer' if slot == 1 else '_unnamedUAV%d' % slot
            bindings.append((name, typ, ret, dim, stride, slot, 1))
            if stride:
                cbuffers.append((name, stride, [('$Element', 0, 5, 1, min(stride // 4, 4), 0)]))
    missing = [k + str(s) for k in 'tu' for s in decl[k] if (k, s) not in seen]
    if missing:
        raise RuntimeError('unnamed registers ' + ','.join(missing))
    used = set()
    for name, (slot, s) in params.tex.items():
        if s >= 0 and s in decl['s'] and s not in used and ('t', slot) in seen:
            used.add(s)
            bindings.append(('sampler' + name, dxbc.T_SAMP, 0, 0, 0, s, 1))
    for s in decl['s']:
        if s not in used:
            if s not in params.samplers:
                raise RuntimeError('unnamed sampler s%d' % s)
            bindings.append((builtin_sampler_name(params.samplers[s]), dxbc.T_SAMP, 0, 0, 0, s, 1))
    return decl, cbuffers, bindings


# ---- writing Metal -----------------------------------------------------------------------------
def pstr(s):
    b = s.encode()
    return struct.pack('<I', len(b)) + b + b'\0' * (-len(b) % 4)


def param_blob(cbs, records):
    out = struct.pack('<II', us.VERSION, 1 + len(cbs)) + struct.pack('<4I', 0, 0, 0, 0)
    for name, size, members, structs in cbs:
        out += pstr(name) + struct.pack('<II', size, len(members))
        for m, vals in members:
            out += pstr(m) + struct.pack('<6I', *vals)
        out += struct.pack('<I', len(structs))
        for sname, soff, sarray, ssize, inner in structs:
            out += pstr(sname) + struct.pack('<4I', soff, sarray, ssize, len(inner))
            for member in inner:
                out += pstr(member[0]) + struct.pack('<6I', *member[1:])
    out += struct.pack('<I', len(records))
    for name, typ, a, b, extra in records:
        out += pstr(name) + struct.pack('<III', typ, a, b & 0xffffffff)
        if typ == 0:
            out += struct.pack('<I', extra)
    return out


def metal_code_entry(gputype, keywords, msl, attributes):
    name = b'xlatMtlMain\0'
    head = struct.pack('<4I', 0xf00dcafe, 0x30, 6, 0x30 + len(name)) + struct.pack('<4I', 0, 0, 0, 0) + \
        struct.pack('<IIiI', 0, 37, -1, 0)
    code = head + name + msl.encode() + b'\0'
    out = struct.pack('<II4I', us.VERSION, gputype, 0, 0, 0, 0) + struct.pack('<I', len(keywords))
    out += b''.join(pstr(k) for k in keywords)
    out += struct.pack('<I', len(code)) + code + b'\0' * (-len(code) % 4)
    mask, pairs = 0, []
    for semantic, index, attr in attributes:
        source = SEMANTIC.get(semantic, 4 + index if semantic == 'TEXCOORD' else None)
        if source is None:
            raise RuntimeError('vertex semantic ' + semantic)
        mask |= 1 << source
        pairs.append((source, 13 + attr))
    out += struct.pack('<II', mask, len(pairs)) + b''.join(struct.pack('<II', *p) for p in sorted(pairs))
    return out


UDIM = {2: 4, 3: 4, 4: 4, 5: 10, 6: 5, 7: 11, 8: 6, 9: 8, 10: 12}  # D3D SRV dim -> (Unity dim << 1 | ms)


def convert_program(stage, code, params, keywords):
    """-> (code_entry_bytes, param_blob_bytes, msl)"""
    decl, cbuffers, bindings = reflect_input(code, params)
    msl, facts = dxbc.translate(dxbc.with_rdef(code, dxbc.rdef(decl['version'], cbuffers, bindings)))
    msl = dxbc.relayout(msl, cbuffers)
    return pack_program(stage, msl, params, cbuffers, bindings, keywords)


def pack_program(stage, msl, params, cbuffers, bindings, keywords):
    args = dxbc.msl_args(msl)
    layout, sizes = collections.defaultdict(list), {}
    # offsets stay as in D3D (see dxbc.relayout)
    stage_letter = 'V' if stage == 'progVertex' else 'F'
    cbs, records = [], []
    for name, size, variables in cbuffers:
        mname = stage_letter + 'Globals' if name == '$Globals' else name
        if mname not in args['buffer'] or name not in params.cbs:
            continue
        offsets = dict(layout.get(name, []))
        offsets.update(layout.get(mname, []))
        members, structs = [], []
        for m, v in params.cbs[name][1].items():
            if m[0] == '\x01':
                soff, sarray, ssize, inner = v
                structs.append((m[1:], offsets.get('_struct' + m[1:], soff), sarray, ssize, inner))
                continue
            typ, rows, cols, matrix, array, off = v
            noff = offsets.get(m, offsets.get('hlslcc_mtx%dx%d%s' % (rows, cols, m), off))
            members.append((m, (typ, rows if matrix else 1, cols, matrix, array, noff)))
        cbs.append((mname, sizes.get(mname, sizes.get(name, size)), members, structs))
        records.append((mname, 1, args['buffer'][mname], 0, 0))
    srv = {b[0]: b for b in bindings}
    for name, (slot, s) in params.tex.items():
        if name in args['texture'] and name in srv:
            smp = args['sampler'].get('sampler' + name, -1)
            records.append((name, 0, args['texture'][name], smp, UDIM.get(srv[name][3], 4)))
    for name in params.buf:
        if name in args['buffer']:
            records.append((name, 2, args['buffer'][name], 0, 0))
    for name in params.uav:
        if name in args['buffer']:
            records.append((name, 3, args['buffer'][name], 0, 0))
        elif name in args['texture']:
            records.append((name, 3, args['texture'][name], 0, 0))
    unbound = set(dxbc.constant_args(msl)) - {r[0] for r in records if r[1] == 1}
    if unbound:
        raise RuntimeError('constant buffers with no binding: %s' % sorted(unbound))
    attributes = []
    if stage == 'progVertex':
        import re
        for sem, idx, attr in re.findall(r'\b([A-Z]+?)(\d*)\s*\[\[\s*attribute\((\d+)\)', msl):
            attributes.append((sem, int(idx or 0), int(attr)))
    gputype = VS_METAL if stage == 'progVertex' else FS_METAL
    return metal_code_entry(gputype, keywords, msl, attributes), param_blob(cbs, records), msl


# ---- tessellated shaders: vertex + hull + domain -> one plain vertex function ---------------------
def _split_entry(msl):
    i = msl.index('xlatMtlMain(')
    ls = msl.rfind('\n', 0, i) + 1
    j = msl.index('{', i)
    body = msl[j + 1:msl.rindex('}')]
    return msl[:ls], msl[ls:j], body


def _args(sig):
    inside = sig[sig.index('xlatMtlMain(') + len('xlatMtlMain('):sig.rindex(')')]
    out = []
    for line in inside.split('\n'):
        line = line.strip().rstrip(',').strip()
        if line:
            out.append(line)
    return out


def _argname(a):
    return re.match(r'(.*?)\s*\[\[', a).group(1).split()[-1]


def _structs(head):
    return {m.group(1): m.group(0) for m in re.finditer(r'struct (\w+)\n\{.*?\n\};', head, re.S)}


def merge_tess(vs, ds):
    """HLSLcc turns vertex+hull into a compute kernel and the domain stage into a post-tessellation vertex
    function, which Unity's closed Metal backend wires together. We do not know that wiring, so draw the
    patch without tessellation: every control point is this vertex and the tess coord is its own corner."""
    vh, vsig, vbody = _split_entry(vs)
    dh, dsig, dbody = _split_entry(ds)
    vst, dst = _structs(vh), _structs(dh)
    extra = ''
    for name, text in dst.items():
        if name in vst:
            if vst[name] != text:
                raise RuntimeError('tessellation merge: struct %s differs between stages' % name)
        else:
            extra += text + '\n\n'
    vargs, dargs = _args(vsig), _args(dsig)
    names = {_argname(a) for a in vargs}
    used = {k: set(int(n) for n in re.findall(r'\[\[\s*%s\s*\((\d+)\)' % k, ' '.join(vargs))) for k in ('buffer', 'texture', 'sampler')}
    merged = [a for a in vargs if 'stage_in' not in a]
    for a in dargs:
        if 'position_in_patch' in a or _argname(a) in names:
            continue
        m = re.search(r'\[\[\s*(buffer|texture|sampler)\s*\((\d+)\)', a)
        if m:
            kind, n = m.group(1), int(m.group(2))
            if n in used[kind]:
                n = max(used[kind]) + 1
                a = re.sub(r'(\[\[\s*%s\s*\()\d+' % kind, lambda mm: mm.group(1) + str(n), a)
            used[kind].add(n)
        merged.append(a)
        names.add(_argname(a))
    merged += [a for a in vargs if 'stage_in' in a]
    pragma = re.compile(r'^\s*#pragma.*$', re.M)
    vbody, dbody = pragma.sub('', vbody), pragma.sub('', dbody)
    vh = pragma.sub('', vh)
    if 'output' not in vbody or 'return output;' not in vbody:
        raise RuntimeError('tessellation merge: no output in vertex body')
    vbody = re.sub(r'\s*Mtl_VertexOut output;', '', vbody, count=1)
    vbody = vbody.replace('return output;', '')
    vbody = re.sub(r'\boutput\b', 'vsOut', vbody)
    dbody = dbody.replace('input.cp[', 'dsin.cp[')
    dbody = re.sub(r'(dsin\.cp\[\d\]\.CUSTOM_INSTANCE_ID0)\.x\b', r'\1', dbody)   # a uint in the vertex output
    if re.search(r'\binput\b', dbody):
        raise RuntimeError('tessellation merge: domain stage reads something other than control points')
    entry = ('struct Mtl_HullInShim\n{\n    Mtl_VertexOut cp[3];\n};\n\n'
             'vertex Mtl_VertexOutPostTess xlatMtlMain(\n    ' + ',\n    '.join(merged) + ')\n{\n'
             '    Mtl_VertexOut vsOut;\n    {' + vbody + '}\n'
             '    Mtl_HullInShim dsin;\n    dsin.cp[0] = vsOut;\n    dsin.cp[1] = vsOut;\n    dsin.cp[2] = vsOut;\n'
             '    const float3 mtl_TessCoord = float3(1.0, 0.0, 0.0);\n    {' + dbody + '}\n}\n')
    return vh + extra + entry


def convert_tess(vs_code, ds_code, pv, pd, keywords):
    """-> (code_entry_bytes, param_blob_bytes, msl). Register numbers belong to each stage, constant buffer
    members are shared by name, so both stages are translated against the union of the members."""
    for name in set(pv.cbs) & set(pd.cbs):
        u = dict(pd.cbs[name][1]); u.update(pv.cbs[name][1])
        size = max(pv.cbs[name][0], pd.cbs[name][0])
        pv.cbs[name] = [size, u]
        pd.cbs[name] = [size, dict(u)]
    parts = []
    allcb, allbind = {}, {}
    for code, params in ((vs_code, pv), (ds_code, pd)):
        decl, cbuffers, bindings = reflect_input(code, params)
        msl, facts = dxbc.translate(dxbc.with_rdef(code, dxbc.rdef(decl['version'], cbuffers, bindings)))
        parts.append(dxbc.relayout(msl, cbuffers))
        for c in cbuffers:
            allcb.setdefault(c[0], c)
        for b in bindings:
            allbind.setdefault(b[0], b)
    msl = merge_tess(*parts)
    both = Params()
    for p in (pd, pv):
        for name, v in p.cbs.items():
            both.cbs.setdefault(name, [0, {}])
            both.cbs[name][0] = max(both.cbs[name][0], v[0])
            both.cbs[name][1].update(v[1])
        both.tex.update(p.tex); both.buf.update(p.buf); both.uav.update(p.uav)
    return pack_program('progVertex', msl, both, list(allcb.values()), list(allbind.values()), keywords)


def stub_program(stage, keywords):
    gputype = VS_METAL if stage == 'progVertex' else FS_METAL
    return metal_code_entry(gputype, keywords, STUB[stage], []), param_blob([], []), STUB[stage]


# ---- whole shader ------------------------------------------------------------------------------
def convert_shader(t, pool, BROKEN):
    if 4 not in t['platforms'] or 14 in t['platforms']:
        return None
    pi4 = t['platforms'].index(4)
    old = us.entries(us.segments(t, pi4))
    pf = t['m_ParsedForm']
    jobs, plan = {}, []
    for si, ss in enumerate(pf['m_SubShaders']):
        for pn, p in enumerate(ss['m_Passes']):
            names = {i: n for n, i in p['m_NameIndices']}
            for stage in ('progVertex', 'progFragment'):
                g = p[stage]
                for ti, (tier, ptier) in enumerate(zip(g['m_PlayerSubPrograms'], g['m_ParameterBlobIndices'])):
                    for k, (sub, pidx) in enumerate(zip(tier, ptier)):
                        extra = None
                        dsg = p['progDomain']
                        if stage == 'progVertex' and any(dsg['m_PlayerSubPrograms']):
                            dsub, dpidx = dsg['m_PlayerSubPrograms'][ti][k], dsg['m_ParameterBlobIndices'][ti][k]
                            extra = (dsub['m_BlobIndex'], dpidx, dsg['m_CommonParameters'])
                        key = (stage, sub['m_BlobIndex'], pidx, pn, si) + ((extra[0], extra[1]) if extra else ())
                        if key not in jobs:
                            jobs[key] = (stage, sub['m_BlobIndex'], pidx, g['m_CommonParameters'], names, extra)
                        plan.append((si, pn, stage, ti, k, key))

    def run(key):
        stage, bi, pidx, common, names, extra = jobs[key]
        keywords = []
        try:
            typ, keywords, code = code_entry(old[bi])
            params = Params()
            params.add_common(common, names)
            params.add_blob(old[pidx])
            dcode, dparams = b'', None
            if extra:
                dtyp, dkw, dcode = code_entry(old[extra[0]])
                dparams = Params()
                dparams.add_common(extra[2], names)
                dparams.add_blob(old[extra[1]])
            digest = hashlib.sha1(code + dcode + repr((params.__dict__, dparams.__dict__ if dparams else 0, keywords, stage)).encode()).hexdigest()
            if digest in BROKEN:
                raise RuntimeError('rejected by the Metal compiler')
            if extra:
                c, pb, msl = convert_tess(code, dcode, params, dparams, keywords)
            else:
                c, pb, msl = convert_program(stage, code, params, keywords)
            return key, c, pb, msl, digest, None
        except Exception as e:
            c, pb, msl = stub_program(stage, keywords)
            return key, c, pb, msl, None, '%s: %s' % (type(e).__name__, str(e)[:160])

    return plan, list(pool.map(run, list(jobs)))


def rebuild(t, plan, results):
    entries, index = [], {}

    def add(b):
        h = hashlib.sha1(b).digest()
        if h not in index:
            index[h] = len(entries)
            entries.append(b)
        return index[h]

    mapped = {key: (add(c), add(pb)) for key, c, pb, *_ in results}
    pf = t['m_ParsedForm']
    for si, pn, stage, ti, k, key in plan:
        g = pf['m_SubShaders'][si]['m_Passes'][pn][stage]
        sub = g['m_PlayerSubPrograms'][ti][k]
        sub['m_BlobIndex'], g['m_ParameterBlobIndices'][ti][k] = mapped[key]
        sub['m_GpuProgramType'] = VS_METAL if stage == 'progVertex' else FS_METAL
    for ss in pf['m_SubShaders']:
        for p in ss['m_Passes']:
            for stage in ('progVertex', 'progFragment'):
                common = p[stage]['m_CommonParameters']
                for key in common:
                    common[key] = []
            for st in ('progHull', 'progDomain'):     # merged into the vertex function
                if any(p[st]['m_PlayerSubPrograms']):
                    p[st]['m_PlayerSubPrograms'] = [[] for _ in p[st]['m_PlayerSubPrograms']]
                    p[st]['m_ParameterBlobIndices'] = [[] for _ in p[st]['m_ParameterBlobIndices']]
            if 'm_Platforms' in p:
                p['m_Platforms'] = [14 if x == 4 else x for x in p['m_Platforms']]
    # segments of bounded size; the entry table leads segment 0
    table = 4 + 12 * len(entries)
    segs, cur, rows = [], bytearray(), []
    for e in entries:
        base = table if not segs else 0
        if cur and base + len(cur) + len(e) > 4 << 20:
            segs.append(bytes(cur))
            cur, base = bytearray(), 0
        rows.append((base + len(cur), len(e), len(segs)))
        cur += e + b'\0' * (-len(e) % 4)
    segs.append(bytes(cur))
    segs[0] = struct.pack('<I', len(entries)) + b''.join(struct.pack('<III', *r) for r in rows) + segs[0]
    blob, off, cl, dl = bytearray(), [], [], []
    for s in segs:
        c = lz4.block.compress(s, mode='high_compression', store_size=False)
        off.append(len(blob))
        cl.append(len(c))
        dl.append(len(s))
        blob += c
    t['platforms'] = [14]
    t['offsets'], t['compressedLengths'], t['decompressedLengths'] = [off], [cl], [dl]
    t['compressedBlob'] = list(blob) if isinstance(t['compressedBlob'], list) else bytes(blob)


def main():
    mode = sys.argv[1]
    flt = sys.argv[2] if mode == 'check' and len(sys.argv) > 2 else None
    data = sys.argv[2] if mode == 'apply' else ORIG
    if mode == 'apply' and '/port/_build' in os.path.realpath(data):
        sys.exit('refusing to modify original game data')
    brokenfile = os.path.join(dxbc.HERE, 'shader-broken.txt')
    BROKEN = set()
    if mode == 'apply' and os.path.exists(brokenfile):
        BROKEN.update(open(brokenfile).read().split())
    pool = cf.ThreadPoolExecutor(8)
    errors, msls, nshaders, nprog = collections.Counter(), {}, 0, 0
    examples = {}
    for name in FILES:
        env = UnityPy.load(os.path.join(ORIG, name))      # always convert from the original bytes
        target = UnityPy.load(os.path.join(data, name)) if mode == 'apply' else None
        targets = {o.path_id: o for o in target.objects if o.type.name == 'Shader'} if target else {}
        for o in env.objects:
            if o.type.name != 'Shader':
                continue
            t = o.read_typetree()
            sname = t['m_ParsedForm']['m_Name']
            if flt and flt not in sname:
                continue
            out = convert_shader(t, pool, BROKEN)
            if out is None:
                continue
            plan, results = out
            nshaders += 1
            for key, c, pb, msl, digest, err in results:
                nprog += 1
                if err:
                    errors[err[:90]] += 1
                    examples.setdefault(err[:90], sname)
                else:
                    msls[digest] = msl
            if mode == 'apply':
                rebuild(t, plan, results)
                targets[o.path_id].save_typetree(t)
        if mode == 'apply' and targets:
            blob = target.file.save()
            open(os.path.join(data, name), 'wb').write(blob)
            print('wrote', name, len(blob), flush=True)
    print('layout-verified constants:', dxbc.CHECKED[0])
    print('shaders', nshaders, 'programs', nprog, 'translated unique', len(msls), 'failed', sum(errors.values()))
    for e, n in errors.most_common(10):
        print('  %5d  %s   e.g. %s' % (n, e, examples[e]))
    if mode == 'check':
        out = os.path.join(dxbc.HERE, 'msl-shader')
        os.makedirs(out, exist_ok=True)
        for f in os.listdir(out):
            os.remove(os.path.join(out, f))
        digests = list(msls)
        for i, d in enumerate(digests):
            open(os.path.join(out, '%05d.metal' % i), 'w').write(msls[d])
        failed = os.path.join(out, 'failed.txt')
        subprocess.run([os.path.join(dxbc.HERE, 'mslcheck'), out, failed], check=True)
        bad = [digests[int(f.split('.')[0])] for f in open(failed).read().split()]
        open(brokenfile, 'w').write('\n'.join(bad))
        print('rejected by compiler:', len(bad))


if __name__ == '__main__':
    main()

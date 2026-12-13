"""DXBC helpers: declaration scan, RDEF synthesis from Unity's serialized names, HLSLcc call."""
import os, re, struct, subprocess, tempfile, hashlib, json, threading

HERE = os.path.dirname(os.path.abspath(__file__))
DX2MSL = os.path.join(HERE, 'hlslcc', 'dx2msl')

# SHEX opcodes
CUSTOMDATA, RES, CB, SAMPLER = 53, 88, 89, 90
UAV_TYPED, UAV_RAW, UAV_STRUCT, RES_RAW, RES_STRUCT = 156, 157, 158, 161, 162
# D3D_SHADER_INPUT_TYPE
T_CB, T_TEX, T_SAMP, T_UAVTYPED, T_STRUCT, T_UAVSTRUCT, T_RAW, T_UAVRAW = 0, 2, 3, 4, 5, 6, 7, 8
T_APPEND, T_CONSUME, T_COUNTER = 9, 10, 11
# resource dimension token -> D3D_SRV_DIMENSION
SRVDIM = {1: 1, 2: 2, 3: 4, 4: 6, 5: 8, 6: 9, 7: 3, 8: 5, 9: 7, 10: 10}


def chunks(b):
    n = struct.unpack_from('<I', b, 28)[0]
    out = []
    for off in struct.unpack_from('<%dI' % n, b, 32):
        size = struct.unpack_from('<I', b, off + 4)[0]
        out.append((b[off:off + 4], b[off + 8:off + 8 + size]))
    return out


def declarations(b):
    """{'t': {reg:(type,ret,dim,stride)}, 'u': {...}, 's': {reg:mode}, 'b': {reg:size_in_vec4}}"""
    body = next(d for k, d in chunks(b) if k in (b'SHEX', b'SHDR'))
    tok = struct.unpack('<%dI' % (len(body) // 4), body)
    d = {'t': {}, 'u': {}, 's': {}, 'b': {}, 'version': tok[0]}
    i = 2
    while i < len(tok):
        t = tok[i]
        op = t & 0x7ff
        ln = tok[i + 1] if op == CUSTOMDATA else (t >> 24) & 0x7f
        if ln == 0:
            break
        if op in (RES, CB, SAMPLER, UAV_TYPED, UAV_RAW, UAV_STRUCT, RES_RAW, RES_STRUCT):
            j = i + 1
            ext = t >> 31
            while ext:                      # extended opcode tokens
                ext = tok[j] >> 31
                j += 1
            operand = tok[j]
            if operand >> 31:
                j += 1
            reg = tok[j + 1]
            after = j + 2
            dim = (t >> 11) & 0x1f
            if op == CB:
                d['b'][reg] = tok[after]
            elif op == SAMPLER:
                d['s'][reg] = (t >> 11) & 0xf
            elif op == RES:
                d['t'][reg] = (T_TEX, tok[after] & 0xf, SRVDIM[dim], (t >> 16) & 0x7f)
            elif op == RES_RAW:
                d['t'][reg] = (T_RAW, 6, 1, 0)
            elif op == RES_STRUCT:
                d['t'][reg] = (T_STRUCT, 6, 1, tok[after])
            elif op == UAV_TYPED:
                d['u'][reg] = (T_UAVTYPED, tok[after] & 0xf, SRVDIM[dim], 0)
            elif op == UAV_RAW:
                d['u'][reg] = (T_UAVRAW, 6, 1, 0)
            elif op == UAV_STRUCT:
                counter = (t >> 23) & 1
                d['u'][reg] = (T_COUNTER if counter else T_UAVSTRUCT, 6, 1, tok[after])
        i += ln
    # imm_atomic_alloc/consume on a structured UAV whose declaration lacks the counter bit: HLSLcc then
    # declares no `<name>_counter` buffer. Mark the (single) plain structured UAV as having a counter.
    uses = False
    i = 2
    while i < len(tok):
        t = tok[i]
        op = t & 0x7ff
        ln = tok[i + 1] if op == CUSTOMDATA else (t >> 24) & 0x7f
        if ln == 0:
            break
        if op in (178, 179):
            uses = True
        i += ln
    if uses:
        plain = [r for r, v in d['u'].items() if v[0] == T_UAVSTRUCT]
        for r in plain:     # with several, all are marked (an unused counter argument is harmless)
            d['u'][r] = (T_COUNTER,) + d['u'][r][1:]
    return d


# Unity param type -> D3D_SHADER_VARIABLE_TYPE  (float,int,bool,half,short,uint)
SVT = {0: 3, 1: 2, 2: 1, 3: 3, 4: 2, 5: 19}


def rdef(version_token, cbuffers, bindings):
    """cbuffers: [(name, bytesize, [(var, offset, type, rows, cols, array)])]
    bindings: [(name, type, rettype, dim, stride, bind, count)]"""
    HEAD = 28
    sm5 = ((version_token >> 4) & 0xf) >= 5
    vsize = 40 if sm5 else 24        # variable records are shorter before shader model 5
    cbdesc_off = HEAD
    bind_off = cbdesc_off + 24 * len(cbuffers)
    var_off = bind_off + 32 * len(bindings)
    nvars = sum(len(c[2]) for c in cbuffers)
    type_off = var_off + vsize * nvars
    str_off = type_off + 16 * nvars
    strings = bytearray()
    cache = {}

    def s(x):
        if x not in cache:
            cache[x] = str_off + len(strings)
            strings.extend(x.encode() + b'\0')
        return cache[x]

    cbd, bd, vd, td = bytearray(), bytearray(), bytearray(), bytearray()
    vi = 0
    for name, size, variables in cbuffers:
        cbd += struct.pack('<6I', s(name), len(variables), var_off + vsize * vi, size, 0, 0)
        for var, off, utype, rows, cols, array in variables:
            matrix = rows > 1
            klass = 3 if matrix else (1 if cols > 1 else 0)
            one = (cols - 1) * 16 + rows * 4 if matrix else cols * 4
            stride = cols * 16 if matrix else 16
            total = (array - 1) * stride + one if array > 0 else one
            vd += struct.pack('<6I', s(var), off, total, 2, type_off + 16 * vi, 0) + (b'\0' * 16 if sm5 else b'')
            td += struct.pack('<6HI', klass, SVT[utype], rows if matrix else 1, cols, array, 0, 0)
            vi += 1
    for name, typ, ret, dim, stride, bind, count in bindings:
        flags = 0
        bd += struct.pack('<8I', s(name), typ, ret, dim, stride if stride else 0xffffffff, bind, count, flags)
    return struct.pack('<7I', len(cbuffers), cbdesc_off, len(bindings), bind_off, version_token & 0xffff, 0, 0) \
        + bytes(cbd) + bytes(bd) + bytes(vd) + bytes(td) + bytes(strings)


def with_rdef(b, blob):
    parts = [(k, d) for k, d in chunks(b) if k != b'RDEF']
    parts.insert(0, (b'RDEF', blob + b'\0' * (-len(blob) % 4)))
    n = len(parts)
    off = 32 + 4 * n
    offs, body = [], bytearray()
    for k, d in parts:
        offs.append(off + len(body))
        body += k + struct.pack('<I', len(d)) + d
    total = off + len(body)
    return b'DXBC' + b[4:20] + struct.pack('<III', 1, total, n) + struct.pack('<%dI' % n, *offs) + bytes(body)


def translate(dxbc):
    """-> (msl:str, facts:list[list[str]]) or raises RuntimeError"""
    cache = os.path.join(HERE, 'cache', hashlib.sha1(dxbc).hexdigest())
    if os.path.exists(cache):
        msl, facts = json.load(open(cache))
    else:
        msl, facts = _translate(dxbc)
        os.makedirs(os.path.dirname(cache), exist_ok=True)
        tmp = '%s.%d.tmp' % (cache, threading.get_ident())
        json.dump([msl, facts], open(tmp, 'w'))
        os.replace(tmp, cache)
    return fixups(msl), facts


def fixups(msl):
    """Repairs for HLSLcc Metal output the Metal compiler rejects."""
    # debug-overlay variants read a primitive id that is never declared
    msl = msl.replace('input.SV_PrimitiveID0', '0u')
    # uint output packed from the wrong swizzle width
    msl = re.sub(r'as_type<uint>\((\w+)\.([xyzw])[xyzw]\)', r'as_type<uint>(\1.\2)', msl)

    # bitfieldInsert called with a scalar source against vector width/offset/base
    msl = re.sub(r'bitFieldInsert\((uint([234]))\(([^()]*)\), (uint[234])\(([^()]*)\), (as_type<uint>\([^()]*\)|\w+), (uint[234]\([^()]*\))\)',
                 lambda m: 'bitFieldInsert(%s(%s), %s(%s), %s(%s), %s)' % (m.group(1), m.group(3), m.group(4), m.group(5), m.group(1), m.group(6), m.group(7)), msl)
    # uint vector swizzle assigned to a float interpolant: reinterpret the bits
    def u2f(m):
        v = m.group(2)
        if re.search(r'\buint[234] %s\b' % re.escape(v), msl):
            return '%s = as_type<float%s>(%s.%s);' % (m.group(1), len(m.group(3)), v, m.group(3))
        return m.group(0)
    msl = re.sub(r'(output\.\w+) = (\w+)\.([xyzw]{2,3});', u2f, msl)

    # Metal's stencil view returns the stencil value in .x (D3D's Texture2D<uint2> keeps it in .y)
    if os.environ.get('CS2_NO_STENCIL_FIX') != '1':
        msl = re.sub(r'(_StencilTexture\.read\([^;]*?\))\.y\b', r'\1.x', msl)

    def lod(m):
        tex, coord = m.group(1), m.group(2)
        used = re.search(r'\b%s\.(?:sample\w*|gather\w*)\(\s*(\w+)' % re.escape(tex), msl)
        if used:
            smp = used.group(1)
        elif re.search(r'\bsampler_?%s\b' % re.escape(tex.lstrip('_')), msl):
            smp = 'sampler' + ('' if tex.startswith('_') else '_') + tex      # texture is only queried, never sampled
        else:
            smp = None
        if smp is None:
            return m.group(0)
        return 'float2(%s.calculate_clamped_lod(%s, %s))' % (tex, smp, coord)

    return re.sub(r'textureQueryLod\((\w+),\s*([\w.]+)\)', lod, msl)


def _translate(dxbc):
    with tempfile.TemporaryDirectory() as t:
        src, out = os.path.join(t, 'a.dxbc'), os.path.join(t, 'a.metal')
        open(src, 'wb').write(dxbc)
        p = subprocess.run([DX2MSL, src, out], capture_output=True, text=True, errors='replace', timeout=120)
        if p.returncode or not os.path.exists(out):
            raise RuntimeError('dx2msl rc=%s %s' % (p.returncode, p.stderr[-300:]))
        # HLSLcc can emit the same inline sampler declaration twice
        seen, lines = set(), []
        for line in open(out).read().split('\n'):
            key = line.strip()
            if key.startswith('constexpr sampler '):
                if key in seen:
                    continue
                seen.add(key)
            lines.append(line)
        return '\n'.join(lines), [l.split('\t') for l in p.stdout.splitlines()]


def msl_args(msl):
    """name -> slot for each of buffer/texture/sampler in the entry point signature."""
    found = {'buffer': {}, 'texture': {}, 'sampler': {}}
    for name, kind, slot in re.findall(r'([A-Za-z_]\w*)\s*\[\[\s*(buffer|texture|sampler)\s*\((\d+)\)\s*\]\]', msl):
        found[kind][name] = int(slot)
    return found


def constant_args(msl):
    """Names of the `constant X& name [[ buffer(n) ]]` entry point arguments."""
    return re.findall(r'\bconstant\s+\w+\s*&\s*(\w+)\s*\[\[\s*buffer', msl)


CHECKED = [0]     # members whose final offset was verified


def verify_layout(name, lines, offsets):
    """Independently apply Metal's alignment rules to the rewritten struct; every member must land on
    its original D3D offset."""
    off = 0
    for line in lines:
        typ, member, arr = re.match(r'\s*(\w+)\s+(\w+)\s*((?:\[\d+\])*);', line).groups()
        count = 1
        for n in re.findall(r'\d+', arr):
            count *= int(n)
        m = re.fullmatch(r'(packed_)?(float|int|uint|half|short|ushort|bool|char)([234])?(?:x([234]))?', typ)
        if not m:
            raise RuntimeError('layout check: unknown type ' + typ)
        packed, base, n, rows = m.groups()
        scalar = {'half': 2, 'short': 2, 'ushort': 2, 'bool': 1, 'char': 1}.get(base, 4)
        if rows:
            vec = scalar * (4 if rows == '3' else int(rows))
            size, align = vec * int(n), vec
        elif n:
            size = align = scalar * (4 if n == '3' else int(n))
            if packed:
                size, align = scalar * int(n), scalar
        else:
            size = align = scalar
        off = (off + align - 1) // align * align
        if base != 'char':
            key = member if member in offsets else re.sub(r'^hlslcc_mtx\dx\d', '', member)
            if offsets[key] != off:
                raise RuntimeError('layout check: %s.%s at %d, expected %d' % (name, member, off, offsets[key]))
        off += size * count


def relayout(msl, cbuffers):
    """Force every constant-buffer struct into the original D3D layout (explicit padding, packed
    vectors where needed), so the offsets Unity writes are the offsets the shader reads.
    cbuffers: the RDEF input [(name, size, [(var, offset, type, rows, cols, array)])].
    Raises RuntimeError when a member cannot be placed."""
    for name, size, variables in cbuffers:
        if variables and variables[0][0] == '$Element':
            continue
        names = ['VGlobals', 'FGlobals', 'Globals', '_Globals'] if name == '$Globals' else [name]
        match = None
        for n in names:
            match = re.search(r'(struct %s_Type\s*\{\n)(.*?)(\n\};)' % re.escape(n), msl, re.S)
            if match:
                break
        if not match:
            continue
        offsets = {v[0]: v[1] for v in variables}
        members = []
        for line in match.group(2).split('\n'):
            m = re.match(r'\s*(\w+)\s+(\w+)\s*((?:\[\d+\])*);', line)
            if not m:
                raise RuntimeError('unparsed struct line in %s: %s' % (name, line.strip()[:60]))
            typ, member, arr = m.groups()
            key = member if member in offsets else re.sub(r'^hlslcc_mtx\dx\d', '', member)
            if key not in offsets:
                raise RuntimeError('unknown member %s.%s' % (name, member))
            members.append((offsets[key], typ, member, arr))
        members.sort()
        out, cur = [], 0
        for i, (off, typ, member, arr) in enumerate(members):
            following = members[i + 1][0] if i + 1 < len(members) else None
            if off < cur:
                raise RuntimeError('overlapping member %s.%s' % (name, member))
            if off > cur:
                out.append('    char _pad%d[%d];' % (cur, off - cur))
            count = 1
            for n in re.findall(r'\d+', arr):
                count *= int(n)
            vec = re.fullmatch(r'(float|int|uint|half)([234])', typ)
            mat = re.fullmatch(r'(float|half)([234])x([234])', typ)
            if vec:
                scalar = 2 if vec.group(1) == 'half' else 4
                n = int(vec.group(2))
                aligned = scalar * (4 if n == 3 else n)
                if not arr and (off % aligned or (following is not None and following < off + aligned)):
                    typ, step = 'packed_' + typ, scalar * n
                else:
                    step = aligned
                    if off % aligned:
                        raise RuntimeError('misaligned array %s.%s' % (name, member))
                length = step * count
            elif mat:
                rows = int(mat.group(3))
                length = int(mat.group(2)) * (16 if rows in (3, 4) else 8) * count
                if off % 16:
                    raise RuntimeError('misaligned matrix %s.%s' % (name, member))
            else:
                scalar = {'half': 2, 'bool': 1, 'short': 2}.get(typ, 4)
                if off % scalar:
                    raise RuntimeError('misaligned scalar %s.%s' % (name, member))
                length = scalar * count
            out.append('    %s %s%s;' % (typ, member, arr))
            cur = off + length
        if size > cur:
            out.append('    char _pad%d[%d];' % (cur, size - cur))
        verify_layout(name, out, offsets)
        msl = msl[:match.start(2)] + '\n'.join(out) + msl[match.end(2):]
        CHECKED[0] += len(members)
    return msl

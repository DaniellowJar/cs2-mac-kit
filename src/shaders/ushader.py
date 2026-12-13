"""Unity 2022.3 compiled-shader blob helpers (segments, entries, parameter tables)."""
import struct, lz4.block

VERSION = 0x0C0A75BA


def segments(t, p):
    return [lz4.block.decompress(bytes(t['compressedBlob'][o:o + c]), uncompressed_size=d)
            for o, c, d in zip(t['offsets'][p], t['compressedLengths'][p], t['decompressedLengths'][p])]


def entries(parts):
    n = struct.unpack_from('<I', parts[0], 0)[0]
    return [parts[s][o:o + l] for o, l, s in (struct.unpack_from('<III', parts[0], 4 + 12 * i) for i in range(n))]


class R:
    def __init__(self, b):
        self.b, self.i = b, 0

    def u(self):
        v = struct.unpack_from('<I', self.b, self.i)[0]
        self.i += 4
        return v

    def s(self):
        n = self.u()
        assert n < 400, ('bad string', n, self.i)
        v = self.b[self.i:self.i + n].decode()
        self.i += (n + 3) & ~3
        return v

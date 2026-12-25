"""CAAB ESF reader / writer with exact round-trip (Atlas3K's EsfTree layout, plus a writer).

Node kinds:
  Rec(name, version, kind, groups)  kind: 'short' / 'long' header, nested = list of groups (else one group)
  Val(type, raw)                    primitive (raw bytes as stored)
  Arr(type, data)                   typed array (data bytes)
Header: magic, 2 x u32 (kept), name-table offset; root record at 16; then the record-name table, utf16 and ascii
string tables (kept in file order). Sizes are CA's big-endian uleb128 (7 bits per byte, high bit = more).
"""
import struct

SIZES = {0x01: 1, 0x02: 1, 0x06: 1, 0x16: 1, 0x1a: 1, 0x23: 1, 0x03: 2, 0x07: 2, 0x10: 2, 0x17: 2, 0x1b: 2, 0x24: 2,
         0x18: 3, 0x1c: 3, 0x26: 9, 0x04: 4, 0x08: 4, 0x0a: 4, 0x0e: 4, 0x0f: 4, 0x21: 4, 0x25: 4, 0x05: 8, 0x09: 8, 0x0b: 8,
         0x0c: 8, 0x0d: 12, 0x12: 0, 0x13: 0, 0x14: 0, 0x15: 0, 0x19: 0, 0x1d: 0}


class Rec:
    """tbyte: the record's type byte (0x80 record | 0x40 nested | 0x20 long header; short headers add version/name bits)."""
    def __init__(self, name, version, tbyte, nested, groups):
        self.name, self.version, self.tbyte, self.nested, self.groups = name, version, tbyte, nested, groups
        self.widths = (0, 0, [])          # size / group-count / per-group size field widths as read (0 = minimal)
    @property
    def children(self): return self.groups[0] if self.groups else []
    def find(self, name): return [c for g in self.groups for c in g if isinstance(c, Rec) and c.name == name]


class Val:
    __slots__ = ("type", "raw")
    def __init__(self, type, raw): self.type, self.raw = type, raw
    def int(self):
        t, r = self.type, self.raw
        if t in (0x12, 0x15): return 1
        if t in (0x13, 0x14, 0x19): return 0
        if t in (0x01, 0x06, 0x16): return r[0]
        if t in (0x02, 0x1a): return struct.unpack("<b", r)[0]
        if t in (0x03, 0x1b): return struct.unpack("<h", r)[0]
        if t in (0x07, 0x17, 0x10): return struct.unpack("<H", r)[0]
        if t == 0x18: return r[0] << 16 | r[1] << 8 | r[2]
        if t == 0x1c: v = r[0] << 16 | r[1] << 8 | r[2]; return v - (1 << 24) if v & 0x800000 else v
        if t == 0x04: return struct.unpack("<i", r)[0]
        if t in (0x08, 0x0e, 0x0f): return struct.unpack("<I", r)[0]
        raise ValueError(f"type {t:#x} not int")
    def __repr__(self): return f"Val({self.type:#04x},{self.raw.hex()})"


class Arr:
    def __init__(self, type, data, width=0): self.type, self.data, self.width = type, data, width


def uleb_read(b, p):
    v = 0
    while True:
        c = b[p]; p += 1; v = v << 7 | (c & 0x7F)
        if not c & 0x80: return v, p


def uleb_width(b, p):
    q = p
    while b[q] & 0x80: q += 1
    return q - p + 1


def uleb(v, width=0):
    """CA's uleb; width > minimal pads with leading 0x80 bytes (CA reserves size fields, e.g. 5 bytes for big records)."""
    out = [v & 0x7F]; v >>= 7
    while v: out.append(0x80 | (v & 0x7F)); v >>= 7
    while len(out) < width: out.append(0x80)
    return bytes(reversed(out))


class Esf:
    def __init__(self, b):
        self.magic = b[:4]; self.h4 = b[4:12]
        p = struct.unpack_from("<I", b, 12)[0]
        n = struct.unpack_from("<H", b, p)[0]; p += 2; self.names = []
        for _ in range(n):
            l = struct.unpack_from("<H", b, p)[0]; p += 2; self.names.append(b[p:p + l].decode("latin1")); p += l
        self.utf16 = []
        c = struct.unpack_from("<I", b, p)[0]; p += 4
        for _ in range(c):
            l = struct.unpack_from("<H", b, p)[0]; p += 2; s = b[p:p + 2 * l].decode("utf-16le"); p += 2 * l
            self.utf16.append((s, struct.unpack_from("<I", b, p)[0])); p += 4
        self.ascii = []
        c = struct.unpack_from("<I", b, p)[0]; p += 4
        for _ in range(c):
            l = struct.unpack_from("<H", b, p)[0]; p += 2; s = b[p:p + l].decode("latin1"); p += l
            self.ascii.append((s, struct.unpack_from("<I", b, p)[0])); p += 4
        self.trailer = b[p:]
        self._b = b
        q = [16]
        self.root = self._node(q, True)
        del self._b

    def _node(self, q, root=False):
        b, p = self._b, q[0]; t = b[p]
        if t & 0x80:
            long = bool(t & 0x20) or root
            if long: name = struct.unpack_from("<H", b, p + 1)[0]; ver = b[p + 3]; p += 4
            else: ver = (t & 0x1E) >> 1; name = (t & 1) << 8 | b[p + 1]; p += 2
            sw = uleb_width(b, p); size, p = uleb_read(b, p)
            nested = bool(t & 0x40); groups = []; gws = []; cw = 0
            if nested:
                cw = uleb_width(b, p); cnt, p = uleb_read(b, p); end = p + size
                for _ in range(cnt):
                    gws.append(uleb_width(b, p)); gs, p = uleb_read(b, p); ge = p + gs; g = []
                    q[0] = p
                    while q[0] < ge: g.append(self._node(q))
                    p = q[0]; groups.append(g)
                p = end
            else:
                end = p + size; g = []; q[0] = p
                while q[0] < end: g.append(self._node(q))
                p = q[0]; groups.append(g)
            q[0] = p
            r = Rec(self.names[name], ver, t, nested, groups); r.widths = (sw, cw, gws); return r
        if t >= 0x40:
            p += 1; w = uleb_width(b, p); n, p = uleb_read(b, p); a = Arr(t, b[p:p + n]); a.width = w; q[0] = p + n; return a
        s = SIZES[t]; v = Val(t, b[p + 1:p + 1 + s]); q[0] = p + 1 + s; return v

    def to_bytes(self):
        idx = {n: i for i, n in enumerate(self.names)}
        body = self._write(self.root, idx, True)
        out = bytearray(self.magic + self.h4 + struct.pack("<I", 16 + len(body)) + body)
        out += struct.pack("<H", len(self.names))
        for n in self.names: e = n.encode("latin1"); out += struct.pack("<H", len(e)) + e
        out += struct.pack("<I", len(self.utf16))
        for s, i in self.utf16: out += struct.pack("<H", len(s)) + s.encode("utf-16le") + struct.pack("<I", i)
        out += struct.pack("<I", len(self.ascii))
        for s, i in self.ascii: e = s.encode("latin1"); out += struct.pack("<H", len(e)) + e + struct.pack("<I", i)
        return bytes(out + self.trailer)

    def _write(self, n, idx, root=False):
        if isinstance(n, Val): return bytes([n.type]) + n.raw
        if isinstance(n, Arr): return bytes([n.type]) + uleb(len(n.data), n.width) + n.data
        t = n.tbyte; name = idx[n.name]; sw, cw, gws = n.widths
        if n.nested:
            parts = []
            for i, g in enumerate(n.groups):
                gb = b"".join(self._write(c, idx) for c in g); parts.append(uleb(len(gb), gws[i] if i < len(gws) else 0) + gb)
            payload = b"".join(parts); head_extra = uleb(len(n.groups), cw)
        else:
            payload = b"".join(self._write(c, idx) for c in n.children); head_extra = b""
        if root or t & 0x20: head = bytes([t]) + struct.pack("<H", name) + bytes([n.version])
        else: head = bytes([t & 0xE0 | (n.version << 1) | (name >> 8), name & 0xFF])
        return head + uleb(len(payload), sw) + head_extra + payload


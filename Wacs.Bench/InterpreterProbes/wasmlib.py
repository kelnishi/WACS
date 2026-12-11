import struct
def ru(b, i):
    r = s = 0
    while True:
        c = b[i]; i += 1; r |= (c & 0x7f) << s; s += 7
        if c < 0x80: return r, i
def rs(b, i):
    r = s = 0
    while True:
        c = b[i]; i += 1; r |= (c & 0x7f) << s; s += 7
        if c < 0x80:
            if c & 0x40: r -= 1 << s
            return r, i
def eu(v):
    o = bytearray()
    while True:
        c = v & 0x7f; v >>= 7
        if v: o.append(c | 0x80)
        else: o.append(c); return bytes(o)

BLOCK, LOOP, IF, ELSE, END = 2, 3, 4, 5, 0x0b
class Ins:
    __slots__ = ('op', 'sub', 'imm', 'start', 'end')
    def __repr__(s): return f'<{s.op:#x} {s.imm}>'

def decode(b, i, end):
    out = []
    while i < end:
        n = Ins(); n.start = i; op = b[i]; i += 1; n.op = op; n.sub = None; n.imm = None
        if op in (BLOCK, LOOP, IF): n.imm, i = rs(b, i)
        elif op in (0x0c, 0x0d, 0x10, 0x12, 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0xd2): n.imm, i = ru(b, i)
        elif op == 0x0e:
            c, i = ru(b, i); t = []
            for _ in range(c + 1):
                v, i = ru(b, i); t.append(v)
            n.imm = t
        elif op in (0x11, 0x13):
            t, i = ru(b, i); tb, i = ru(b, i); n.imm = (t, tb)
        elif op == 0x1c:
            c, i = ru(b, i); i += c
        elif 0x28 <= op <= 0x3e:
            a, i = ru(b, i)
            if a & 0x40: _, i = ru(b, i)
            off, i = ru(b, i); n.imm = off
        elif op in (0x3f, 0x40): _, i = ru(b, i)
        elif op == 0x41 or op == 0x42: n.imm, i = rs(b, i)
        elif op == 0x43: n.imm = struct.unpack_from('<f', b, i)[0]; i += 4
        elif op == 0x44: n.imm = struct.unpack_from('<d', b, i)[0]; i += 8
        elif op == 0xd0: _, i = rs(b, i)
        elif op == 0xfc:
            s, i = ru(b, i); n.sub = s
            k = {8: 2, 9: 1, 10: 2, 11: 1, 12: 2, 13: 1, 14: 2, 15: 1, 16: 1, 17: 1}.get(s, 0)
            for _ in range(k): _, i = ru(b, i)
        elif op in (0, 1, 5, 0x0b, 0x0f, 0x1a, 0x1b, 0xd1) or 0x45 <= op <= 0xc4: pass
        else: raise Exception(f'unhandled opcode {op:#x} at {i}')
        n.end = i; out.append(n)
    return out

class Module: pass
def parse(b):
    m = Module(); m.b = b; m.sections = []; m.types = []; m.imp_funcs = []; m.imp_globals = 0; m.func_types = []; m.nglobals = 0; m.bodies = []
    i = 8
    while i < len(b):
        sid = b[i]; n, j = ru(b, i + 1); m.sections.append((sid, j, j + n)); i = j + n
    for sid, s, e in m.sections:
        if sid == 1:
            c, k = ru(b, s)
            for _ in range(c):
                assert b[k] == 0x60; k += 1
                pc, k = ru(b, k); k += pc; rc, k = ru(b, k); k += rc
                m.types.append((pc, rc))
        elif sid == 2:
            c, k = ru(b, s)
            for _ in range(c):
                l, k = ru(b, k); k += l; l, k = ru(b, k); k += l; kind = b[k]; k += 1
                if kind == 0: t, k = ru(b, k); m.imp_funcs.append(t)
                elif kind in (1, 2):
                    if kind == 1: k += 1
                    fl = b[k]; k += 1; _, k = ru(b, k)
                    if fl & 1: _, k = ru(b, k)
                elif kind == 3: k += 2; m.imp_globals += 1
        elif sid == 3:
            c, k = ru(b, s)
            for _ in range(c): t, k = ru(b, k); m.func_types.append(t)
        elif sid == 6: m.nglobals, _ = ru(b, s)
        elif sid == 10:
            c, k = ru(b, s)
            for _ in range(c):
                sz, k = ru(b, k); bend = k + sz; lc, p = ru(b, k); nloc = 0
                for _ in range(lc): cnt, p = ru(b, p); p += 1; nloc += cnt
                m.bodies.append((k, p, bend, nloc)); k = bend
    return m

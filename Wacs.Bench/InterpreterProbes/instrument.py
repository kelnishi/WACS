import sys, os
from wasmlib import *
src, dst = sys.argv[1], sys.argv[2]
b = open(src, 'rb').read(); m = parse(b)
base = m.imp_globals + m.nglobals; nc = 0
def counter():
    global nc
    g = eu(base + nc); nc += 1
    return b'\x23' + g + b'\x42\x01\x7c\x24' + g
bodies = []
for (bs, cs, be, nloc) in m.bodies:
    ins = decode(b, cs, be); o = bytearray(b[bs:cs]); o += counter()
    for idx, n in enumerate(ins):
        o += b[n.start:n.end]
        if n.op in (BLOCK, LOOP, IF, ELSE, 0x0d) or (n.op == END and idx != len(ins) - 1): o += counter()
    bodies.append(bytes(o))
out = bytearray(b[:8]); seen = set(s[0] for s in m.sections)
def sec(sid, payload): return bytes([sid]) + eu(len(payload)) + payload
newglob = b''.join(b'\x7e\x01\x42\x00\x0b' for _ in range(nc))
newexp = b''.join(eu(len(f'__c{i}')) + f'__c{i}'.encode() + b'\x03' + eu(base + i) for i in range(nc))
for sid, s, e in m.sections:
    if sid == 6:
        c, k = ru(b, s); out += sec(6, eu(c + nc) + b[k:e] + newglob)
    elif sid == 7:
        c, k = ru(b, s); out += sec(7, eu(c + nc) + b[k:e] + newexp)
    elif sid == 10:
        out += sec(10, eu(len(bodies)) + b''.join(eu(len(x)) + x for x in bodies))
    elif sid == 0 and b[s + 1:s + 5] == b'name': pass
    else: out += b[s - len(eu(e - s)) - 1:e]
assert 6 in seen and 7 in seen
open(dst, 'wb').write(out); print('counters', nc, 'funcs', len(bodies))

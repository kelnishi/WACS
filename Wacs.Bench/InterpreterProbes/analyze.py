import sys, json, collections
from wasmlib import *
b = open(sys.argv[1], 'rb').read(); m = parse(b)
counts = [int(x) for x in json.load(open(sys.argv[2]))]
iters = int(sys.argv[3])
nimp = len(m.imp_funcs)
def ftype(f): return m.types[m.imp_funcs[f]] if f < nimp else m.types[m.func_types[f - nimp]]
def btype(imm):
    if imm == -64: return (0, 0)
    if imm < 0: return (0, 1)
    return m.types[imm]
I32BIN = set(range(0x6a, 0x79)); I64BIN = set(range(0x7c, 0x8b))
ICMP = set(range(0x46, 0x50)) | set(range(0x51, 0x5b)); FCMP = set(range(0x5b, 0x67))
COMM = {0x6a, 0x6c, 0x71, 0x72, 0x73, 0x7c, 0x7e, 0x83, 0x84, 0x85} | ICMP
EQZ = {0x45, 0x50}
UNOP = {0x67, 0x68, 0x69, 0x79, 0x7a, 0x7b} | set(range(0x8b, 0x92)) | set(range(0x99, 0xa0)) | set(range(0xa7, 0xc5))
FBIN = set(range(0x92, 0x99)) | set(range(0xa0, 0xa7))
CTRL = {BLOCK, LOOP, IF, ELSE, END, 0x0c, 0x0d, 0x0e, 0x0f, 0x00}
TIERS = ['R1', 'R2', 'R3']
cost = {t: collections.Counter() for t in TIERS}
stack_all = 0; stack_struct = 0; opclass = collections.Counter()
def add(cat, n, tiers=TIERS):
    for t in tiers: cost[t][cat] += n
class E:
    __slots__ = ('k', 'c', 'v', 'p', 'kind')
    def __init__(s, k, c, v=None, p=-1, kind=None): s.k = k; s.c = c; s.v = v; s.p = p; s.kind = kind
ci = 0
for fi, (bs, cs, be, nloc) in enumerate(m.bodies):
    ins = decode(b, cs, be); cnt = counts[ci]; ci += 1; dead = False
    st = []; ctl = [(BLOCK, 0, ftype(fi + nimp)[1], 0, False)]
    def kpop(e, r2_elide, r3_elide=True):
        # const charged at push for R1; at consumption for R2/R3
        if e.k == 'K':
            if not r2_elide: cost['R2']['const'] += e.c
            if not r3_elide: cost['R3']['const'] += e.c
    def pop(n):
        if n == 0: return []
        assert len(st) >= n, f'underflow f{fi}'
        r = st[-n:]; del st[-n:]; return r
    for si, n in enumerate(ins):
        op = n.op; last = si == len(ins) - 1
        c = 0 if dead else cnt
        stack_all += c
        if op in (BLOCK, LOOP, END, 0x01): stack_struct += c
        # ---- control structure (tracked even when dead)
        if op in (BLOCK, LOOP, IF):
            np_, nr = btype(n.imm)
            if op == IF and not dead:
                e = pop(1)[0]; fused = e.k == 'T' and e.kind == 'cmp' and e.p == si - 1
                add('branch', c)
                if fused: add('cmp', -e.c, ['R2', 'R3'])
                kpop(e, False)
            ctl.append((op, len(st) - (0 if dead else np_), nr, np_, dead))
            cnt = counts[ci]; ci += 1; opclass['struct'] += c if op != IF else 0; opclass['branch'] += c if op == IF else 0
            continue
        if op == ELSE:
            cop, h, nr, np_, edead = ctl[-1]
            if not dead:
                add('branch', c)
                for e in st[len(st) - nr:] if nr else []:
                    if e.k in 'LK': add('move', c); kpop(e, True)
            del st[h:]; st.extend(E('T', 0, kind='merge') for _ in range(np_))
            dead = edead; cnt = counts[ci]; ci += 1; opclass['branch'] += c; continue
        if op == END:
            cop, h, nr, np_, edead = ctl.pop()
            if not dead:
                for e in st[len(st) - nr:] if nr else []:
                    if e.k in 'LK': add('move', c); kpop(e, True)
                if last: add('return', c)
            del st[h:]; st.extend(E('T', 0, kind='merge') for _ in range(nr))
            dead = edead
            if not last: cnt = counts[ci]; ci += 1
            opclass['struct'] += c; continue
        if dead:
            if op == 0x0d: ci += 1
            continue
        # ---- live straight-line
        if op == 0x01: opclass['struct'] += c
        elif op == 0x00: add('other', c); dead = True
        elif op in (0x0c, 0x0d):
            tgt = ctl[-1 - n.imm]; ar = tgt[3] if tgt[0] == LOOP else tgt[2]
            if op == 0x0d:
                e = pop(1)[0]; fused = e.k == 'T' and e.kind == 'cmp' and e.p == si - 1
                if fused: add('cmp', -e.c, ['R2', 'R3'])
                kpop(e, False)
            add('branch', c); opclass['branch'] += c
            if op == 0x0c:
                for e in st[len(st) - ar:] if ar else []:
                    if e.k in 'LK': add('move', c); kpop(e, True)
                dead = True
            else: cnt = counts[ci]; ci += 1
        elif op == 0x0e: kpop(pop(1)[0], False); add('branch', c); opclass['branch'] += c; dead = True
        elif op == 0x0f: add('return', c); opclass['call/ret'] += c; dead = True
        elif op in (0x10, 0x11):
            np_, nr = ftype(n.imm) if op == 0x10 else m.types[n.imm[0]]
            if op == 0x11: kpop(pop(1)[0], False)
            for e in pop(np_):
                if e.k == 'L': add('argmove', c, ['R1', 'R2'])
                kpop(e, False, True)
            add('call', c); opclass['call/ret'] += c
            st.extend(E('T', c, p=si, kind='call') for _ in range(nr))
        elif op == 0x1a: pop(1); opclass['drop'] += c
        elif op in (0x1b, 0x1c):
            a, bb, cd = pop(3); kpop(a, False); kpop(bb, False); kpop(cd, False)
            if cd.k == 'T' and cd.kind == 'cmp' and cd.p == si - 1: add('cmp', -cd.c, ['R3'])
            add('select', c); opclass['select'] += c; st.append(E('T', c, p=si, kind='pure'))
        elif op == 0x20: st.append(E('L', c, v=n.imm)); opclass['local.get'] += c
        elif op in (0x21, 0x22):
            x = n.imm; e = pop(1)[0]; opclass['local.set/tee'] += c
            for o in st:
                if o.k == 'L' and o.v == x: add('move', c); o.k = 'T'; o.kind = 'mat'; o.p = -1
            if e.k == 'T' and e.kind in ('pure', 'cmp', 'load', 'call') and e.p >= 0 and not any(
                    j.op in CTRL or (j.op in (0x20, 0x21, 0x22) and j.imm == x) for j in ins[e.p + 1:si]):
                if e.kind == 'call': add('move', c, ['R1', 'R2'])
            elif e.k == 'K': kpop(e, False, False)
            else: add('move', c)
            if op == 0x22: st.append(E('L', c, v=x))
        elif op == 0x23: add('global', c); opclass['global'] += c; st.append(E('T', c, p=si, kind='pure'))
        elif op == 0x24: kpop(pop(1)[0], False); add('global', c); opclass['global'] += c
        elif 0x28 <= op <= 0x35:
            kpop(pop(1)[0], True); add('load', c); opclass['load'] += c; st.append(E('T', c, p=si, kind='load'))
        elif 0x36 <= op <= 0x3e:
            a, v = pop(2); kpop(a, True); kpop(v, op not in (0x38, 0x39)); add('store', c); opclass['store'] += c
        elif op == 0x3f: add('other', c); st.append(E('T', c, p=si, kind='pure'))
        elif op == 0x40: kpop(pop(1)[0], False); add('other', c); st.append(E('T', c, p=si, kind='pure'))
        elif 0x41 <= op <= 0x44: cost['R1']['const'] += c; opclass['const'] += c; st.append(E('K', c, v=n.imm))
        elif op in EQZ or op in UNOP:
            kpop(pop(1)[0], False); cat = 'cmp' if op in EQZ else 'arith'; add(cat, c); opclass[cat] += c
            st.append(E('T', c, p=si, kind='cmp' if op in EQZ else 'pure'))
        elif op in I32BIN or op in I64BIN or op in ICMP or op in FCMP or op in FBIN:
            l, r = pop(2); isint = op not in FCMP and op not in FBIN
            kpop(r, isint); kpop(l, isint and op in COMM and r.k != 'K')
            cat = 'cmp' if (op in ICMP or op in FCMP) else 'arith'; add(cat, c); opclass[cat] += c
            st.append(E('T', c, p=si, kind='cmp' if cat == 'cmp' else 'pure'))
        elif op == 0xfc:
            if n.sub <= 7: kpop(pop(1)[0], False); st.append(E('T', c, p=si, kind='pure'))
            elif n.sub in (8, 10, 11): [kpop(e, False) for e in pop(3)]
            add('other', c)
        else: raise Exception(f'analysis: unhandled {op:#x}')
assert ci == len(counts), (ci, len(counts))
tot = stack_all; ns = tot - stack_struct
print(f'iterations (normaliser): {iters:,}')
print(f'stack instructions executed: {tot:,}  = {tot / iters:,.0f} per iteration')
print(f'  excluding block/loop/end/nop: {ns:,}  = {ns / iters:,.0f} per iteration')
print('\nstack opcode mix (% of all executed):')
for k, v in sorted(opclass.items(), key=lambda kv: -kv[1]): print(f'  {k:14} {100 * v / tot:5.1f}%')
print()
for t in TIERS:
    s = sum(cost[t].values())
    print(f'{t}: {s / iters:,.0f} ops/iter   reduction vs all stack ops {tot / s:.2f}x, vs non-structural {ns / s:.2f}x')
print('\nremaining ops by category (% of tier total):')
cats = sorted(set().union(*[cost[t].keys() for t in TIERS]), key=lambda k: -cost['R2'][k])
print(f'  {"":10}' + ''.join(f'{t:>8}' for t in TIERS))
for k in cats: print(f'  {k:10}' + ''.join(f'{100 * cost[t][k] / sum(cost[t].values()):7.1f}%' for t in TIERS))

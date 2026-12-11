import sys, struct
from wasmlib import *
A = '(ushort)w'; B = '(ushort)(w >> 16)'; C = '(ushort)(w >> 32)'; Dd = '(ushort)(w >> 48)'
OPS = []  # (name, body, advance)
def op(name, body, adv=True): OPS.append((name, body, adv))
op('halt', 'HALT', False)
op('trap', 'Trap();')
op('mov', f'fp[{A}] = fp[{B}];')
op('const', f'fp[{A}] = x;')
BIN = {'add': 'a + b', 'sub': 'a - b', 'mul': 'a * b', 'and': 'a & b', 'or': 'a | b', 'xor': 'a ^ b',
       'shl': 'a << (int)(b & 31)', 'shr_u': 'a >> (int)(b & 31)', 'shr_s': '(uint)((int)a >> (int)(b & 31))'}
for n, e in BIN.items():
    op(n + '_rr', f'uint a = (uint)fp[{B}], b = (uint)fp[{C}]; fp[{A}] = (uint)({e});')
    op(n + '_ri', f'uint a = (uint)fp[{B}], b = (uint)x; fp[{A}] = (uint)({e});')
for sfx, bsrc in (('_rr', f'(uint)fp[{C}]'), ('_ri', '(uint)x')):
    op('div_u' + sfx, f'uint a = (uint)fp[{B}], b = {bsrc}; if (b == 0) Trap(); fp[{A}] = a / b;')
    op('rem_s' + sfx, f'uint a = (uint)fp[{B}], b = {bsrc}; if (b == 0) Trap(); fp[{A}] = b == 0xFFFFFFFFu ? 0u : (uint)((int)a % (int)b);')
CMP = {'eq': 'a == b', 'ne': 'a != b', 'lt_s': '(int)a < (int)b', 'lt_u': 'a < b', 'gt_s': '(int)a > (int)b', 'gt_u': 'a > b',
       'le_s': '(int)a <= (int)b', 'le_u': 'a <= b', 'ge_s': '(int)a >= (int)b', 'ge_u': 'a >= b'}
CMPN = list(CMP)
INV = {'eq': 'ne', 'ne': 'eq', 'lt_s': 'ge_s', 'ge_s': 'lt_s', 'lt_u': 'ge_u', 'ge_u': 'lt_u', 'gt_s': 'le_s', 'le_s': 'gt_s', 'gt_u': 'le_u', 'le_u': 'gt_u'}
MIR = {'eq': 'eq', 'ne': 'ne', 'lt_s': 'gt_s', 'gt_s': 'lt_s', 'lt_u': 'gt_u', 'gt_u': 'lt_u', 'le_s': 'ge_s', 'ge_s': 'le_s', 'le_u': 'ge_u', 'ge_u': 'le_u'}
BR = 'pc += 3 * (long)(int)'
for n, e in CMP.items():
    op(n + '_rr', f'uint a = (uint)fp[{B}], b = (uint)fp[{C}]; fp[{A}] = ({e}) ? 1UL : 0UL;')
    op(n + '_ri', f'uint a = (uint)fp[{B}], b = (uint)x; fp[{A}] = ({e}) ? 1UL : 0UL;')
    op('br_' + n + '_rr', f'uint a = (uint)fp[{A}], b = (uint)fp[{B}]; if ({e}) {BR}x; else pc += 3;', False)
    op('br_' + n + '_ri', f'uint a = (uint)fp[{A}], b = (uint)x; if ({e}) {BR}(x >> 32); else pc += 3;', False)
op('eqz', f'fp[{A}] = (uint)fp[{B}] == 0 ? 1UL : 0UL;')
op('br', f'{BR}x;', False)
op('br_z', f'if ((uint)fp[{A}] == 0) {BR}x; else pc += 3;', False)
op('br_nz', f'if ((uint)fp[{A}] != 0) {BR}x; else pc += 3;', False)
op('br_table', f'uint i = (uint)fp[{A}], n = (uint)(x >> 32); int* t = st->brtab + (uint)x; pc += 3 * (long)t[i < n ? i : n];', False)
op('select', f'fp[{A}] = (uint)fp[{Dd}] != 0 ? fp[{B}] : fp[{C}];')
EA = lambda r, sz: f'ulong ea = (ulong)(uint)fp[{r}] + (uint)x; if (ea + {sz} > st->memLen) Trap();'
op('load32', EA(B, 4) + f' fp[{A}] = *(uint*)(mem + ea);')
op('load8_u', EA(B, 1) + f' fp[{A}] = *(mem + ea);')
op('load16_s', EA(B, 2) + f' fp[{A}] = (uint)(int)*(short*)(mem + ea);')
op('load16_u', EA(B, 2) + f' fp[{A}] = *(ushort*)(mem + ea);')
for n, sz, t in (('store32', 4, 'uint'), ('store64', 8, 'ulong'), ('store8', 1, 'byte'), ('store16', 2, 'ushort')):
    op(n + '_rr', EA(A, sz) + f' *({t}*)(mem + ea) = ({t})fp[{B}];')
    if n != 'store64': op(n + '_ri', EA(A, sz) + f' *({t}*)(mem + ea) = ({t})(x >> 32);')
op('gget', f'fp[{A}] = st->globals[{B}];')
op('gset_r', f'st->globals[{A}] = fp[{B}];')
op('gset_i', f'st->globals[{A}] = x;')
FD = lambda r: f'*(double*)(fp + {r})'
op('f64_lt', f'fp[{A}] = {FD(B)} < {FD(C)} ? 1UL : 0UL;')
op('f64_ge', f'fp[{A}] = {FD(B)} >= {FD(C)} ? 1UL : 0UL;')
op('f64_div', f'double r = {FD(B)} / {FD(C)}; {FD(A)} = r;')
op('trunc_f64_u', f'double d = {FD(B)}; if (!(d > -1.0 && d < 4294967296.0)) Trap(); fp[{A}] = (uint)d;')
op('demote', f'fp[{A}] = BitConverter.SingleToUInt32Bits((float){FD(B)});')
op('conv_i32_u', f'double r = (double)(uint)fp[{B}]; {FD(A)} = r;')
op('call', f'st->sp->pc = pc + 3; st->sp->fp = fp; st->sp++; fp += {A}; pc = (ulong*)x;', False)
op('callhost', f'fp[{A}] = (uint)Host.ClockMs();')
op('enter', f'for (int i = {A}; i < {B}; i++) fp[i] = 0;')
op('ret', 'st->sp--; fp = st->sp->fp; pc = st->sp->pc;', False)
op('ret_v', f'ulong v = fp[{A}]; fp[0] = v; st->sp--; fp = st->sp->fp; pc = st->sp->pc;', False)
OPID = {n: i for i, (n, _, _) in enumerate(OPS)}

# ---------------- C# generation
DISP = 'Ldarg_0(); Ldarg_1(); Ldarg_2(); Ldarg_3(); Ldarg_0(); Ldind_I(); Tail(); Calli(new StandAloneMethodSig(System.Reflection.CallingConventions.Standard, typeof(void), typeof(ulong*), typeof(ulong*), typeof(byte*), typeof(State*))); Ret();'
o = ['using System; using System.Runtime.CompilerServices; using InlineIL; using static InlineIL.IL.Emit;', 'static unsafe partial class Vm {',
     f'public const int OP_CALL = {OPID["call"]}; public const int NOPS = {len(OPS)};']
for n, body, adv in OPS:
    if body == 'HALT': o.append(f'static void t_{n}(ulong* pc, ulong* fp, byte* mem, State* st) {{ }}'); continue
    o.append(f'static void t_{n}(ulong* pc, ulong* fp, byte* mem, State* st) {{ ulong w = pc[1]; ulong x = pc[2]; {body} {"pc += 3; " if adv else ""}{DISP} }}')
o.append('public static ulong[] Handlers() { return new ulong[] {' + ', '.join(f'(ulong)(delegate*<ulong*, ulong*, byte*, State*, void>)&t_{n}' for n, _, _ in OPS) + '}; }')
for cnt in (False, True):
    o.append(f'[MethodImpl(MethodImplOptions.NoInlining)] public static void RunSwitch{"Count" if cnt else ""}(ulong* pc, ulong* fp, byte* mem, State* st) {{ while (true) {{ {"st->count++; " if cnt else ""}ulong w = pc[1]; ulong x = pc[2]; switch ((uint)pc[0]) {{')
    for i, (n, body, adv) in enumerate(OPS):
        if body == 'HALT': o.append(f' case {i}: return;'); continue
        o.append(f' case {i}: {{ {body} {"pc += 3; " if adv else ""}break; }}')
    o.append(' default: Trap(); break; } } }')
o.append('public static readonly string[] Names = {' + ', '.join(f'"{n}"' for n, _, _ in OPS) + '}; }')
open('Gen.cs', 'w').write('\n'.join(o))

# ---------------- compiler
b = open(sys.argv[1], 'rb').read(); m = parse(b)
nimp = len(m.imp_funcs)
def ftype(f): return m.types[m.imp_funcs[f]] if f < nimp else m.types[m.func_types[f - nimp]]
def btype(imm):
    if imm == -64: return (0, 0)
    if imm < 0: return (0, 1)
    return m.types[imm]
code = [['halt', 0, 0, 0, 0, 0]]; brtab = []; fixups = []; callfix = []; fentry = {}
stats = {'ctl_alias_moves': 0, 'dst_fused': 0, 'cmp_fused': 0}
class Label:
    def __init__(s): s.pos = None
I32BINN = {0x6a: 'add', 0x6b: 'sub', 0x6c: 'mul', 0x6e: 'div_u', 0x6f: 'rem_s', 0x71: 'and', 0x72: 'or', 0x73: 'xor', 0x74: 'shl', 0x75: 'shr_s', 0x76: 'shr_u'}
COMMN = {'add', 'mul', 'and', 'or', 'xor'}
LOADN = {0x28: 'load32', 0x2d: 'load8_u', 0x2e: 'load16_s', 0x2f: 'load16_u'}
STOREN = {0x36: 'store32', 0x37: 'store64', 0x3a: 'store8', 0x3b: 'store16'}
FBINN = {0x63: 'f64_lt', 0x66: 'f64_ge', 0xa3: 'f64_div'}
UNN = {0xab: 'trunc_f64_u', 0xb6: 'demote', 0xb8: 'conv_i32_u'}
maxframe = 0
for fi, (bs, cs, be, nlocx) in enumerate(m.bodies):
    np_, nres = ftype(fi + nimp); nloc = np_ + nlocx; assert nres <= 1
    ins = decode(b, cs, be); st = []; live = True; last = None  # last = (idx, kind) for top-of-stack producer
    fentry[fi + nimp] = len(code)
    def emit(name, a=0, bb=0, c=0, d=0, x=0):
        code.append([name, a, bb, c, d, x]); return len(code) - 1
    def bind(l):
        global last
        l.pos = len(code); last = None
    def slot(p):
        global maxframe
        maxframe = max(maxframe, nloc + p + 1); return nloc + p
    def reg(e, p):
        if e[0] == 'L': return e[1]
        if e[0] == 'K': emit('const', slot(p), x=e[1])
        return slot(p)
    def mat(p):  # force entry at stack position p into its slot
        e = st[p]
        if e[0] == 'L': emit('mov', slot(p), e[1])
        elif e[0] == 'K': emit('const', slot(p), x=e[1])
        st[p] = ('T',)
    def push_t(idx=None, kind='dst'):
        global last
        st.append(('T',)); last = (idx, kind) if idx is not None else None
    def top_producer():
        return last if last and last[0] == len(code) - 1 and st and st[-1][0] == 'T' else None
    def brfix(idx, l, hi=False): fixups.append((idx, l, hi))
    def take_cond(invert):
        # pops condition; returns closure emitting a conditional branch to a label
        tp = top_producer(); e = st.pop(); p = len(st)
        if tp and tp[1] == 'cmp':
            name, a, bb, c, d, x = code.pop(); stats['cmp_fused'] += 1
            if name == 'eqz':
                nm = 'br_nz' if invert else 'br_z'
                return lambda l: brfix(emit(nm, bb), l)
            base, form = name.rsplit('_', 1)
            if invert: base = INV[base]
            if form == 'rr': return lambda l: brfix(emit('br_' + base + '_rr', bb, c), l)
            return lambda l: brfix(emit('br_' + base + '_ri', bb, x=x), l, True)
        r = reg(e, p); nm = 'br_z' if invert else 'br_nz'
        return lambda l: brfix(emit(nm, r), l)
    def ctl_entry_mat():
        for p, e in enumerate(st):
            if e[0] == 'L': mat(p); stats['ctl_alias_moves'] += 1
    def move_results(h0, ar):
        H = len(st)
        for i in range(ar):
            sp_, dp = H - ar + i, h0 + i; e = st[sp_]
            if e[0] == 'L': emit('mov', slot(dp), e[1])
            elif e[0] == 'K': emit('const', slot(dp), x=e[1])
            elif sp_ != dp: emit('mov', slot(dp), slot(sp_))
    if nloc > np_: emit('enter', np_, nloc)
    ctl = [dict(kind=BLOCK, h0=0, nr=nres, end=Label(), els=None, loop=None, live=True, has_else=False)]
    for si, n in enumerate(ins):
        o_ = n.op; lastins = si == len(ins) - 1
        if o_ in (BLOCK, LOOP, IF):
            npar, nr = btype(n.imm); assert npar == 0
            if not live: ctl.append(dict(kind=o_, live=False, h0=0, nr=nr)); continue
            ent = dict(kind=o_, nr=nr, end=Label(), els=None, loop=None, live=True, has_else=False)
            if o_ == IF:
                tp = top_producer(); cond_is_cmp = tp and tp[1] == 'cmp'
                if cond_is_cmp:
                    br = take_cond(True); ctl_entry_mat()
                else:
                    ce = st.pop(); ctl_entry_mat(); st.append(ce); last = None; br = take_cond(True)
                ent['els'] = Label(); br(ent['els'])
            else: ctl_entry_mat()
            ent['h0'] = len(st)
            if o_ == LOOP: ent['loop'] = Label(); bind(ent['loop'])
            ctl.append(ent); last = None; continue
        if o_ == ELSE:
            ent = ctl[-1]
            if not ent['live']: continue
            if live:
                move_results(ent['h0'], ent['nr']); brfix(emit('br'), ent['end'])
            bind(ent['els']); ent['has_else'] = True; del st[ent['h0']:]; live = True; continue
        if o_ == END:
            ent = ctl.pop()
            if not ent['live']: continue
            if live: move_results(ent['h0'], ent['nr'])
            if ent['kind'] == IF and not ent['has_else']: bind(ent['els'])
            bind(ent['end']); del st[ent['h0']:]; st.extend([('T',)] * ent['nr']); live = True
            if lastins:
                if nres: emit('ret_v', slot(0))
                else: emit('ret')
            continue
        if not live: continue
        if o_ == 0x01: pass
        elif o_ == 0x00: emit('trap'); live = False
        elif o_ in (0x0c, 0x0d):
            tgt = ctl[-1 - n.imm]; ar = 0 if tgt['kind'] == LOOP else tgt['nr']; lab = tgt['loop'] if tgt['kind'] == LOOP else tgt['end']
            if o_ == 0x0c:
                move_results(tgt['h0'], ar); brfix(emit('br'), lab); live = False
            else:
                inplace = ar == 0 or (len(st) - 1 == tgt['h0'] + ar and all(e[0] == 'T' for e in st[-1 - ar:-1]))
                if inplace: take_cond(False)(lab)
                else:
                    skip = Label(); take_cond(True)(skip); move_results(tgt['h0'], ar); brfix(emit('br'), lab); bind(skip)
            last = None
        elif o_ == 0x0e:
            e = st.pop(); r = reg(e, len(st)); labs = []
            for d_ in n.imm:
                tgt = ctl[-1 - d_]; assert tgt['kind'] == LOOP or tgt['nr'] == 0
                labs.append(tgt['loop'] if tgt['kind'] == LOOP else tgt['end'])
            idx = emit('br_table', r); brtab.append((idx, labs)); live = False
        elif o_ == 0x0f:
            if nres: e = st[-1]; emit('ret_v', reg(e, len(st) - 1))
            else: emit('ret')
            live = False
        elif o_ == 0x10:
            cp, cr = ftype(n.imm); H = len(st)
            for p in range(H - cp, H): mat(p)
            del st[H - cp:]; base = slot(H - cp)
            if n.imm < nimp: emit('callhost', base)
            else: callfix.append((emit('call', base), n.imm))
            last = None
            if cr: push_t()
        elif o_ == 0x1a: st.pop(); last = None
        elif o_ == 0x1b:
            c3 = st.pop(); b3 = st.pop(); a3 = st.pop(); p = len(st)
            ra, rb, rc = reg(a3, p), reg(b3, p + 1), reg(c3, p + 2); push_t(emit('select', slot(p), ra, rb, rc))
        elif o_ == 0x20: st.append(('L', n.imm))
        elif o_ in (0x21, 0x22):
            x_ = n.imm; tp = top_producer(); e = st.pop(); p = len(st)
            al = [i for i, q in enumerate(st) if q == ('L', x_)]
            for i in al: mat(i)
            if tp and not al: code[tp[0]][1] = x_; stats['dst_fused'] += 1
            elif e[0] == 'K': emit('const', x_, x=e[1])
            elif e[0] == 'L':
                if e[1] != x_: emit('mov', x_, e[1])
            else: emit('mov', x_, slot(p))
            last = None
            if o_ == 0x22: st.append(('L', x_))
        elif o_ == 0x23: push_t(emit('gget', slot(len(st)), n.imm))
        elif o_ == 0x24:
            e = st.pop()
            if e[0] == 'K': emit('gset_i', n.imm, x=e[1])
            else: emit('gset_r', n.imm, reg(e, len(st)))
            last = None
        elif o_ in LOADN:
            e = st.pop(); p = len(st); r = reg(e, p); push_t(emit(LOADN[o_], slot(p), r, x=n.imm))
        elif o_ in STOREN:
            v = st.pop(); a_ = st.pop(); p = len(st); ra = reg(a_, p)
            if v[0] == 'K' and o_ != 0x37: emit(STOREN[o_] + '_ri', ra, x=n.imm | ((v[1] & 0xffffffff) << 32))
            else: emit(STOREN[o_] + '_rr', ra, reg(v, p + 1), x=n.imm)
            last = None
        elif o_ == 0x41: st.append(('K', n.imm & 0xffffffff, True))
        elif o_ == 0x42: st.append(('K', n.imm & 0xffffffffffffffff, False))
        elif o_ == 0x44: st.append(('K', struct.unpack('<Q', struct.pack('<d', n.imm))[0], False))
        elif o_ == 0x45:
            e = st.pop(); p = len(st); push_t(emit('eqz', slot(p), reg(e, p)), 'cmp')
        elif o_ in I32BINN or 0x46 <= o_ <= 0x4f:
            iscmp = o_ not in I32BINN; nm = CMPN[o_ - 0x46] if iscmp else I32BINN[o_]
            r = st.pop(); l = st.pop(); p = len(st)
            if l[0] == 'K' and r[0] != 'K' and (iscmp or nm in COMMN):
                l, r = r, l
                if iscmp: nm = MIR[nm]
                # operands swapped: r is the const, l the former rhs (its slot is p+1 if T)
                rl = l[1] if l[0] == 'L' else slot(p + 1)
                push_t(emit(nm + '_ri', slot(p), rl, x=r[1]), 'cmp' if iscmp else 'dst')
            elif r[0] == 'K': push_t(emit(nm + '_ri', slot(p), reg(l, p), x=r[1]), 'cmp' if iscmp else 'dst')
            else:
                rl = reg(l, p); rr = reg(r, p + 1); push_t(emit(nm + '_rr', slot(p), rl, rr), 'cmp' if iscmp else 'dst')
        elif o_ in FBINN:
            r = st.pop(); l = st.pop(); p = len(st); rl = reg(l, p); rr = reg(r, p + 1); push_t(emit(FBINN[o_], slot(p), rl, rr))
        elif o_ in UNN:
            e = st.pop(); p = len(st); push_t(emit(UNN[o_], slot(p), reg(e, p)))
        else: raise Exception(f'unhandled op {o_:#x}')
for idx, l, hi in fixups:
    d = (l.pos - idx) & 0xffffffff
    code[idx][5] = (code[idx][5] & 0xffffffff) | (d << 32) if hi else d
bt = []
for idx, labs in brtab:
    code[idx][5] = len(bt) | ((len(labs) - 1) << 32); bt.extend(l.pos - idx for l in labs)
for idx, f in callfix: code[idx][5] = fentry[f]
# module data
run_f = None; mem_pages = 1; globs = []; segs = []
for sid, s, e in m.sections:
    if sid == 7:
        c, k = ru(b, s)
        for _ in range(c):
            l, k = ru(b, k); nm = b[k:k + l].decode(); k += l; kind = b[k]; k += 1; ix, k = ru(b, k)
            if nm == 'run' and kind == 0: run_f = ix
    elif sid == 5: c, k = ru(b, s); fl = b[k]; mem_pages, _ = ru(b, k + 1)
    elif sid == 6:
        c, k = ru(b, s)
        for _ in range(c):
            k += 2; assert b[k] == 0x41; v, k = rs(b, k + 1); assert b[k] == 0x0b; k += 1; globs.append(v & 0xffffffff)
    elif sid == 11:
        c, k = ru(b, s)
        for _ in range(c):
            assert b[k] == 0; assert b[k + 1] == 0x41; off, k = rs(b, k + 2); assert b[k] == 0x0b; k += 1; ln, k = ru(b, k); segs.append((off, b[k:k + ln])); k += ln
out = bytearray(struct.pack('<I', len(code)))
for name, a, bb, c, d, x in code: out += struct.pack('<QQQ', OPID[name], a | bb << 16 | c << 32 | d << 48, x & 0xffffffffffffffff)
out += struct.pack('<I', len(bt)) + b''.join(struct.pack('<i', v) for v in bt)
out += struct.pack('<III', fentry[run_f], mem_pages, len(globs)) + b''.join(struct.pack('<Q', g) for g in globs)
out += struct.pack('<I', len(segs))
for off, data in segs: out += struct.pack('<II', off, len(data)) + data
open('prog.bin', 'wb').write(out)
nstack = sum(len(decode(b, cs, be)) for bs, cs, be, _ in m.bodies)
print(f'{nstack} stack instrs -> {len(code)} register instrs; brtab {len(bt)}; maxframe {maxframe}; {stats}; {len(OPS)} opcodes')

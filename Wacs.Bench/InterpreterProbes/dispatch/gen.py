N = 64
C = [(2*k+3) for k in range(N)]
o = []
w = o.append
w('''using System; using System.Diagnostics; using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.InteropServices;
using InlineIL; using static InlineIL.IL.Emit;
abstract unsafe class VOp { public ulong Operand; public abstract int Exec(ulong* fp, int pc); }
sealed unsafe class VLoop : VOp { public override int Exec(ulong* fp, int pc) { return --fp[64] == 0 ? -1 : 0; } }''')
for k in range(N):
    w(f'sealed unsafe class V{k} : VOp {{ public override int Exec(ulong* fp, int pc) {{ fp[(ushort)(Operand >> 16)] += {C[k]}; return pc + 1; }} }}')
w('static unsafe partial class Probe {')
# A: byte switch, hardcoded slot
w('[MethodImpl(MethodImplOptions.NoInlining)] public static void SwitchByte(byte* start, ulong* fp) { byte* pc = start; while (true) { switch (*pc++) {')
for k in range(N): w(f' case {k}: fp[{k}] += {C[k]}; break;')
w(f' case {N}: if (--fp[64] == 0) return; pc = start; break; }} }} }}')
# B: word switch, operand decode
w('[MethodImpl(MethodImplOptions.NoInlining)] public static void SwitchWord(ulong* start, ulong* fp) { ulong* pc = start; while (true) { ulong ins = *pc++; switch ((byte)ins) {')
for k in range(N): w(f' case {k}: fp[(ushort)(ins >> 16)] += {C[k]}; break;')
w(f' case {N}: if (--fp[64] == 0) return; pc = start; break; }} }} }}')
DISP = 'Ldarg_0(); Ldarg_1(); Ldarg_2(); Ldarg_3(); Ldarg_0(); Ldind_I(); Tail(); Calli(new StandAloneMethodSig(System.Reflection.CallingConventions.Standard, typeof(void), typeof(ulong*), typeof(ulong*), typeof(byte*), typeof(nuint))); Ret();'
# C: tail threaded, operand decode, 2 words
for k in range(N):
    w(f'static void T{k}(ulong* pc, ulong* fp, byte* mem, nuint st) {{ fp[(ushort)(pc[1] >> 16)] += {C[k]}; pc += 2; {DISP} }}')
w(f'static void TLoop(ulong* pc, ulong* fp, byte* mem, nuint st) {{ if (--fp[64] == 0) return; pc = (ulong*)fp[65]; {DISP} }}')
# D: tail threaded, hardcoded, 1 word
for k in range(N):
    w(f'static void H{k}(ulong* pc, ulong* fp, byte* mem, nuint st) {{ fp[{k}] += {C[k]}; pc += 1; {DISP} }}')
w(f'static void HLoop(ulong* pc, ulong* fp, byte* mem, nuint st) {{ if (--fp[64] == 0) return; pc = (ulong*)fp[65]; {DISP} }}')
# E: call threaded
for k in range(N):
    w(f'static ulong* C{k}(ulong* pc, ulong* fp) {{ fp[(ushort)(pc[1] >> 16)] += {C[k]}; return pc + 2; }}')
w('static ulong* CLoop(ulong* pc, ulong* fp) { return --fp[64] == 0 ? null : (ulong*)fp[65]; }')
def tbl(name, pre, sig):
    w(f'[MethodImpl(MethodImplOptions.NoInlining)] public static ulong[] {name}() {{ return new ulong[] {{')
    for k in range(N): w(f' (ulong)(delegate*<{sig}>)&{pre}{k},')
    w(f' (ulong)(delegate*<{sig}>)&{pre}Loop }}; }}')
tbl('TableT', 'T', 'ulong*, ulong*, byte*, nuint, void')
tbl('TableH', 'H', 'ulong*, ulong*, byte*, nuint, void')
tbl('TableC', 'C', 'ulong*, ulong*, ulong*')
w('public static VOp[] TableV() { return new VOp[] {')
for k in range(N): w(f' new V{k}(),')
w(' new VLoop() }; }')
w('public static VOp NewV(int k) { switch (k) {')
for k in range(N): w(f' case {k}: return new V{k}();')
w(' default: return new VLoop(); } }')
w('}')
open('Gen.cs', 'w').write('\n'.join(o))

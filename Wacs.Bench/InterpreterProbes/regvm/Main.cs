using System; using System.Diagnostics; using System.IO; using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.InteropServices; using System.Security.Cryptography;
unsafe struct Frame { public ulong* pc; public ulong* fp; }
unsafe struct State { public Frame* sp; public ulong* globals; public int* brtab; public ulong memLen; public long count; }
static class Host
{
    public static long Script = -1; static long calls; static readonly Stopwatch sw = Stopwatch.StartNew();
    [MethodImpl(MethodImplOptions.NoInlining)] public static int ClockMs() { calls++; return Script >= 0 ? (int)(calls * Script) : (int)sw.ElapsedMilliseconds; }
}
static unsafe partial class Vm
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Trap() => throw new Exception("wasm trap");
    [MethodImpl(MethodImplOptions.NoInlining)] static void RunTail(ulong* pc, ulong* fp, byte* mem, State* st) => ((delegate*<ulong*, ulong*, byte*, State*, void>)(*pc))(pc, fp, mem, st);
    static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0] : "switch"; string path = args.Length > 1 ? args[1] : "prog.bin";
        if (args.Length > 2) Host.Script = long.Parse(args[2]);
        if (RuntimeFeature.IsDynamicCodeSupported)
            foreach (var mi in typeof(Vm).GetMethods(BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public)) RuntimeHelpers.PrepareMethod(mi.MethodHandle);
        var r = new BinaryReader(File.OpenRead(path)); int n = r.ReadInt32();
        ulong* code = (ulong*)NativeMemory.AllocZeroed((nuint)n * 24); ulong[] h = Handlers(); bool tail = mode == "tail";
        for (int i = 0; i < n; i++)
        {
            ulong op = r.ReadUInt64(), w = r.ReadUInt64(), x = r.ReadUInt64();
            if (op == OP_CALL) x = (ulong)(code + 3 * x);
            code[3 * i] = tail ? h[op] : op; code[3 * i + 1] = w; code[3 * i + 2] = x;
        }
        int nbt = r.ReadInt32(); int* bt = (int*)NativeMemory.AllocZeroed((nuint)(nbt + 1) * 4); for (int i = 0; i < nbt; i++) bt[i] = r.ReadInt32();
        int entry = r.ReadInt32(); int pages = r.ReadInt32(); int ng = r.ReadInt32();
        ulong* globals = (ulong*)NativeMemory.AllocZeroed((nuint)(ng + 1) * 8); for (int i = 0; i < ng; i++) globals[i] = r.ReadUInt64();
        ulong memLen = (ulong)pages * 65536; byte* mem = (byte*)NativeMemory.AllocZeroed((nuint)memLen);
        int nseg = r.ReadInt32();
        for (int i = 0; i < nseg; i++) { uint off = r.ReadUInt32(); int len = r.ReadInt32(); r.ReadBytes(len).CopyTo(new Span<byte>(mem + off, len)); }
        ulong* regs = (ulong*)NativeMemory.AllocZeroed(1 << 20); Frame* frames = (Frame*)NativeMemory.AllocZeroed(1 << 16);
        State st = default; st.globals = globals; st.brtab = bt; st.memLen = memLen; st.sp = frames;
        st.sp->pc = code; st.sp->fp = regs; st.sp++;   // return lands on instr 0 = halt
        var sw = Stopwatch.StartNew();
        if (tail) RunTail(code + 3 * entry, regs, mem, &st);
        else if (mode == "count") RunSwitchCount(code + 3 * entry, regs, mem, &st);
        else RunSwitch(code + 3 * entry, regs, mem, &st);
        sw.Stop();
        float score = BitConverter.UInt32BitsToSingle((uint)regs[0]);
        string hash = Convert.ToHexString(SHA256.HashData(new ReadOnlySpan<byte>(mem, (int)memLen))).Substring(0, 16);
        Console.WriteLine($"mode={mode} run()={score} wall_ms={sw.ElapsedMilliseconds} ops={st.count} memhash={hash}");
        return 0;
    }
}

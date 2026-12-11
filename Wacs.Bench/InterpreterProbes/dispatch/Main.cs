using System; using System.Diagnostics; using System.Reflection; using System.Runtime.CompilerServices; using System.Runtime.InteropServices;
static unsafe partial class Probe
{
    const int N = 64;
    static double Time(Action a, long dispatches, out double best)
    {
        best = double.MaxValue;
        for (int r = 0; r < 4; r++) { var sw = Stopwatch.StartNew(); a(); sw.Stop(); best = Math.Min(best, sw.Elapsed.TotalSeconds); }
        return best * 1e9 / dispatches;
    }
    static ulong Sum(ulong* fp) { ulong s = 0; for (int i = 0; i < N; i++) s = s * 31 + fp[i]; return s; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void RunTail(ulong* pc, ulong* fp) => ((delegate*<ulong*, ulong*, byte*, nuint, void>)(*pc))(pc, fp, null, 0);
    [MethodImpl(MethodImplOptions.NoInlining)] static void RunCall(ulong* pc, ulong* fp) { do { pc = ((delegate*<ulong*, ulong*, ulong*>)(*pc))(pc, fp); } while (pc != null); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void RunVirt(VOp[] prog, ulong* fp) { int pc = 0; do { pc = prog[pc].Exec(fp, pc); } while (pc >= 0); }

    static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("PROBE_NOPREP") == null && RuntimeFeature.IsDynamicCodeSupported)
            foreach (var m in typeof(Probe).GetMethods(BindingFlags.NonPublic | BindingFlags.Static))
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
        ulong[] tT = TableT(), tH = TableH(), tC = TableC();
        long target = 400_000_000;
        Console.WriteLine($"{"L",7} {"pattern",8} | {"swByte",7} {"swWord",7} {"tail-op",7} {"tail-hc",7} {"callthr",7} {"virtual",7}   (ns per dispatch)");
        foreach (int L in new[] { 16, 256, 4096, 65536 })
        foreach (string pat in new[] { "random", "skewed" })
        {
            var rng = new Random(12345 + L);
            int[] ops = new int[L], slots = new int[L];
            for (int i = 0; i < L; i++)
            {
                // skewed: 8 hot opcodes carry 80% of dispatches, as in a real interpreter profile
                ops[i] = pat == "random" ? rng.Next(N) : (rng.Next(100) < 80 ? rng.Next(8) : rng.Next(N));
                slots[i] = rng.Next(N);
            }
            long loops = Math.Max(1, target / (L + 1)); long disp = loops * (L + 1);
            byte* bc = (byte*)NativeMemory.AllocZeroed((nuint)(L + 1));
            ulong* wc = (ulong*)NativeMemory.AllocZeroed((nuint)(L + 1) * 8);
            ulong* tc = (ulong*)NativeMemory.AllocZeroed((nuint)(L + 1) * 16);
            ulong* hc = (ulong*)NativeMemory.AllocZeroed((nuint)(L + 1) * 8);
            ulong* cc = (ulong*)NativeMemory.AllocZeroed((nuint)(L + 1) * 16);
            ulong* fp = (ulong*)NativeMemory.AllocZeroed(128 * 8);
            var vp = new VOp[L + 1];
            for (int i = 0; i <= L; i++)
            {
                int op = i < L ? ops[i] : N; ulong operand = i < L ? (ulong)slots[i] << 16 : 0;
                bc[i] = (byte)op; wc[i] = (ulong)op | operand;
                tc[2 * i] = tT[op]; tc[2 * i + 1] = operand; hc[i] = tH[op];
                cc[2 * i] = tC[op]; cc[2 * i + 1] = operand;
                vp[i] = NewV(op); vp[i].Operand = operand;
            }
            double b; var res = new double[6]; var sums = new ulong[6];
            void Reset(ulong* start) { new Span<ulong>(fp, 128).Clear(); fp[64] = (ulong)loops; fp[65] = (ulong)start; }
            res[0] = Time(() => { Reset(null); SwitchByte(bc, fp); }, disp, out b); sums[0] = Sum(fp);
            res[1] = Time(() => { Reset(null); SwitchWord(wc, fp); }, disp, out b); sums[1] = Sum(fp);
            res[2] = Time(() => { Reset(tc); RunTail(tc, fp); }, disp, out b); sums[2] = Sum(fp);
            res[3] = Time(() => { Reset(hc); RunTail(hc, fp); }, disp, out b); sums[3] = Sum(fp);
            res[4] = Time(() => { Reset(cc); RunCall(cc, fp); }, disp, out b); sums[4] = Sum(fp);
            res[5] = Time(() => { Reset(null); RunVirt(vp, fp); }, disp, out b); sums[5] = Sum(fp);
            bool ok = sums[1] == sums[2] && sums[2] == sums[4] && sums[4] == sums[5] && sums[0] == sums[3];
            Console.WriteLine($"{L,7} {pat,8} | {res[0],7:F2} {res[1],7:F2} {res[2],7:F2} {res[3],7:F2} {res[4],7:F2} {res[5],7:F2}   {(ok ? "ok" : "CHECKSUM MISMATCH")}");
        }
    }
}

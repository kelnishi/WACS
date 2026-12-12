using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;

namespace LineHost
{
    /// <summary>
    /// Usage:
    ///   LineHost lines MODULE                    the line table, one row per line:
    ///                                            address, line, column, file, flags
    ///   LineHost bench MODULE                    parse time and retained memory of the table
    ///   LineHost trap MODE MODULE EXPORT ARG     run to a trap and print what the trace holds
    ///                                            MODE is poly, switch, regvm or regvm-tail
    /// </summary>
    public static class Program
    {
        // The payload of each custom section by name, and of the code section under "code".
        private static Dictionary<string, (int Start, int Length)> Sections(byte[] wasm)
        {
            var found = new Dictionary<string, (int, int)>();
            int pos = 8;
            while (pos < wasm.Length)
            {
                byte id = wasm[pos++];
                int size = (int)Uleb(wasm, ref pos);
                int end = pos + size;
                if (id == 10) found["code"] = (pos, size);
                else if (id == 0)
                {
                    int p = pos;
                    int nameLength = (int)Uleb(wasm, ref p);
                    string name = System.Text.Encoding.UTF8.GetString(wasm, p, nameLength);
                    found[name] = (p + nameLength, end - p - nameLength);
                }
                pos = end;
            }
            return found;
        }

        private static ulong Uleb(byte[] data, ref int pos)
        {
            ulong v = 0; int shift = 0; byte b;
            do { b = data[pos++]; v |= (ulong)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
            return v;
        }

        private static LineTable ReadTable(byte[] wasm, Dictionary<string, (int Start, int Length)> s)
        {
            ReadOnlySpan<byte> Get(string name) =>
                s.TryGetValue(name, out var r) ? wasm.AsSpan(r.Start, r.Length) : ReadOnlySpan<byte>.Empty;
            return DwarfLines.Read(Get(".debug_line"), Get(".debug_line_str"), Get(".debug_str"));
        }

        public static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "lines")
            {
                byte[] wasm = File.ReadAllBytes(args[1]);
                var s = Sections(wasm);
                var table = ReadTable(wasm, s);
                Console.WriteLine($"# code section payload at file offset 0x{s["code"].Start:x}");
                foreach (var row in table.Rows)
                    Console.WriteLine($"0x{row.Address:x}\t{row.Line}\t{row.Column}\t{table.Files[row.File]}\t" +
                        ((row.Flags & LineRow.IsStmt) != 0 ? "is_stmt" : "") +
                        ((row.Flags & LineRow.EndSequence) != 0 ? " end_sequence" : ""));
                return 0;
            }
            if (args.Length >= 2 && args[0] == "bench")
            {
                byte[] wasm = File.ReadAllBytes(args[1]);
                var s = Sections(wasm);
                ReadTable(wasm, s);                                  // warm the JIT
                double best = double.MaxValue;
                for (int i = 0; i < 10; i++)
                {
                    var sw = Stopwatch.StartNew();
                    ReadTable(wasm, s);
                    best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                }
                long before = GC.GetTotalMemory(true);
                var table = ReadTable(wasm, s);
                table.Rows.TrimExcess();
                table.Rows.Sort((a, b) => a.Address.CompareTo(b.Address));
                long retained = GC.GetTotalMemory(true) - before;
                int Size(string name) => s.TryGetValue(name, out var r) ? r.Length : 0;
                Console.WriteLine(
                    $"module_bytes={wasm.Length} code_bytes={Size("code")} debug_line_bytes={Size(".debug_line")}" +
                    $" debug_line_str_bytes={Size(".debug_line_str")} debug_str_bytes={Size(".debug_str")}" +
                    $" rows={table.Rows.Count} files={table.Files.Count} parse_ms={best:0.00} retained_bytes={retained}");
                GC.KeepAlive(table);
                return 0;
            }
            if (args.Length >= 5 && args[0] == "trap")
            {
                var runtime = new WasmRuntime();
                switch (args[1])
                {
                    case "poly": break;
                    case "switch": runtime.UseSwitchRuntime = true; break;
                    case "regvm": runtime.UseRegisterInterpreter = true; break;
                    case "regvm-tail":
                        runtime.UseRegisterInterpreter = true;
                        runtime.RegisterDispatch = RegisterDispatch.TailThreaded;
                        break;
                    default: Console.Error.WriteLine($"unknown mode {args[1]}"); return 2;
                }
                Module module;
                using (var fs = File.OpenRead(args[2]))
                    module = BinaryModuleParser.ParseWasm(fs);
                var inst = runtime.InstantiateModule(module, new RuntimeOptions());
                runtime.RegisterModule("m", inst);
                runtime.TryGetExportedFunction(("m", args[3]), out var addr);
                var invoke = runtime.CreateStackInvoker(addr, new InvokerOptions { SynchronousExecution = true });
                try
                {
                    var results = invoke(new[] { new Value(int.Parse(args[4])) });
                    Console.WriteLine($"mode={args[1]} returned {results[0]}");
                }
                catch (TrapException e)
                {
                    int frames = e.WasmFrames == null ? -1 : e.WasmFrames.Length;
                    Console.WriteLine($"mode={args[1]} trap=\"{e.Message}\" frames={frames}");
                    if (frames > 0)
                        Console.WriteLine(WasmStackTrace.FormatVerbose(e.WasmFrames, module, runtime.RuntimeStore));
                }
                return 0;
            }
            Console.Error.WriteLine("usage: LineHost lines MODULE | bench MODULE | trap MODE MODULE EXPORT ARG");
            return 2;
        }
    }
}

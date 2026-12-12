// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Text;
using Wacs.Core.Types.Defs;
using Xunit;

namespace Wacs.Compilation.Test
{
    /// <summary>The three execution engines every differential case runs on.</summary>
    internal enum EngineMode
    {
        Switch,
        RegSwitch,
        RegTail,
    }

    /// <summary>
    /// One runtime configured for one engine, plus a log of the outcomes a case records.
    /// A case body drives the environment the same way on each engine; the logs are then
    /// compared line by line.
    /// </summary>
    internal sealed class DiffEnv
    {
        public readonly EngineMode Mode;
        public readonly WasmRuntime Runtime;
        public readonly List<string> Log = new List<string>();

        public DiffEnv(EngineMode mode)
        {
            Mode = mode;
            Runtime = new WasmRuntime();
            switch (mode)
            {
                case EngineMode.Switch:
                    Runtime.UseSwitchRuntime = true;
                    break;
                case EngineMode.RegSwitch:
                    Runtime.UseRegisterInterpreter = true;
                    Runtime.RegisterDispatch = RegisterDispatch.Switch;
                    break;
                case EngineMode.RegTail:
                    Runtime.UseRegisterInterpreter = true;
                    Runtime.RegisterDispatch = RegisterDispatch.TailThreaded;
                    break;
            }
        }

        public bool IsReg => Mode != EngineMode.Switch;

        public ModuleInstance Load(string name, string wat)
        {
            var module = TextModuleParser.ParseWat(wat);
            var inst = Runtime.InstantiateModule(module);
            Runtime.RegisterModule(name, inst);
            return inst;
        }

        public FunctionInstance Func(string module, string export)
        {
            var addr = Runtime.GetExportedFunction((module, export));
            return (FunctionInstance)Runtime.RuntimeStore[addr];
        }

        public MemoryInstance Memory(string module, string export)
            => Runtime.GetExportedMemory((module, export));

        public Value[] Invoke(string module, string export, params object[] args)
        {
            var addr = Runtime.GetExportedFunction((module, export));
            var invoker = Runtime.CreateInvoker(addr, new InvokerOptions { SynchronousExecution = true });
            return invoker(args);
        }

        /// <summary>
        /// Invokes an export and records its results, or the exception class, in the log.
        /// Returns the recorded line.
        /// </summary>
        public string Call(string module, string export, params object[] args)
            => Call(module, export, false, args);

        /// <summary>
        /// As <see cref="Call(string,string,object[])"/>, recording a NaN result as "nan" without
        /// its bits. For an arithmetic operation with two NaN operands, WebAssembly allows the
        /// sign and payload of either operand in the result, and which one the machine
        /// instruction keeps depends on the processor and on the operand order the JIT picks.
        /// </summary>
        public string CallNanOpen(string module, string export, params object[] args)
            => Call(module, export, true, args);

        private string Call(string module, string export, bool nanOpen, object[] args)
        {
            string line;
            try
            {
                line = Format(Invoke(module, export, args), nanOpen);
            }
            catch (Exception e)
            {
                line = Classify(e);
            }
            Log.Add($"{export}({string.Join(",", Array.ConvertAll(args, FormatArg))}) = {line}");
            return line;
        }

        /// <summary>Hash of an exported memory's whole contents plus its page count.</summary>
        public string MemHash(string module, string export)
        {
            var mem = Memory(module, export);
            ulong h = 14695981039346656037UL;
            foreach (var b in mem.Data) h = (h ^ b) * 1099511628211UL;
            return $"mem[{mem.Data.Length / 65536}]={h:x16}";
        }

        private static string FormatArg(object o)
            => o is IFormattable f ? f.ToString(null, System.Globalization.CultureInfo.InvariantCulture) : o.ToString() ?? "";

        public void Note(string text) => Log.Add(text);

        /// <summary>
        /// On the register engines, asserts that an export was (or was not) compiled to
        /// register code. On the switch engine the register compiler never runs.
        /// </summary>
        public void ExpectReg(string module, string export, bool compiled)
        {
            var fn = Func(module, export);
            if (!IsReg)
            {
                Assert.Null(fn.RegCompiled);
                return;
            }
            Assert.Equal(compiled ? 1 : 2, fn.RegCompileState);
            Assert.Equal(compiled, fn.RegCompiled != null);
        }

        public static string Format(Value[] values, bool nanOpen = false)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(Format(values[i], nanOpen));
            }
            return sb.Append(']').ToString();
        }

        public static string Format(Value v, bool nanOpen = false)
        {
            if (nanOpen && v.Type == ValType.F32 && float.IsNaN(v.Data.Float32)) return "f32:nan";
            if (nanOpen && v.Type == ValType.F64 && double.IsNaN(v.Data.Float64)) return "f64:nan";
            if (v.Type == ValType.I32) return $"i32:{v.Data.Int32}";
            if (v.Type == ValType.I64) return $"i64:{v.Data.Int64}";
            // A NaN result is recorded with its quiet bit set. WebAssembly leaves the bits of a
            // NaN result open, and whether an operation quiets a signaling NaN depends on the
            // machine instruction the JIT picks for it (f64.trunc differs between dispatchers).
            if (v.Type == ValType.F32)
            {
                int bits = BitConverter.SingleToInt32Bits(v.Data.Float32);
                if (float.IsNaN(v.Data.Float32)) bits |= 0x0040_0000;
                return $"f32:0x{bits:x8}";
            }
            if (v.Type == ValType.F64)
            {
                long bits = BitConverter.DoubleToInt64Bits(v.Data.Float64);
                if (double.IsNaN(v.Data.Float64)) bits |= 0x0008_0000_0000_0000L;
                return $"f64:0x{bits:x16}";
            }
            return v.Type.ToString();
        }

        private static readonly (string Needle, string Class)[] MessageClasses =
        {
            ("out of bounds memory", "out-of-bounds memory access"),
            ("out of bounds", "out-of-bounds access"),
            ("null structure reference", "null reference"),
            ("null array reference", "null reference"),
            ("divide by zero", "integer divide by zero"),
            ("integer overflow", "integer overflow"),
            ("overflow", "integer overflow"),
            ("invalid conversion", "invalid conversion to integer"),
            ("nan or infinity", "invalid conversion to integer"),
            ("unreachable", "unreachable"),
            ("indirect call type mismatch", "indirect call type mismatch"),
            ("undefined element", "undefined element"),
            ("uninitialized element", "undefined element"),
            ("null reference", "null reference"),
            ("exhausted", "stack exhausted"),
        };

        /// <summary>
        /// Exception type plus a message class. Engines word the same failure differently
        /// (an opcode prefix, an address, a depth count), so the message is reduced to
        /// the class a WebAssembly embedder would match on; an unknown message keeps its
        /// text with numbers removed.
        /// </summary>
        public static string Classify(Exception e)
        {
            while (e is AggregateException agg && agg.InnerException != null) e = agg.InnerException;
            var raw = e.Message ?? "";
            int nl = raw.IndexOf('\n');
            if (nl >= 0) raw = raw.Substring(0, nl);
            var lower = raw.ToLowerInvariant();
            foreach (var (needle, cls) in MessageClasses)
                if (lower.Contains(needle))
                    return $"EXC {e.GetType().Name}: {cls}";
            var msg = Regex.Replace(raw, @"0x[0-9a-fA-F]+|-?\d+", "#").Replace(" #", "").Replace("#", "");
            return $"EXC {e.GetType().Name}: {msg.Trim()}";
        }
    }

    internal static class RegDiff
    {
        /// <summary>
        /// Runs the case body on the switch runtime, on the register interpreter with the
        /// switch dispatcher, and on the register interpreter with tail-threaded handlers.
        /// Fails if the three logs differ. Returns the switch runtime's log.
        /// </summary>
        public static List<string> Run(Action<DiffEnv> body)
        {
            var logs = new List<string>[3];
            var modes = new[] { EngineMode.Switch, EngineMode.RegSwitch, EngineMode.RegTail };
            for (int m = 0; m < 3; m++)
            {
                var env = new DiffEnv(modes[m]);
                body(env);
                logs[m] = env.Log;
            }
            for (int m = 1; m < 3; m++)
            {
                if (logs[0].Count != logs[m].Count)
                    Assert.Fail($"{modes[m]} logged {logs[m].Count} lines, Switch logged {logs[0].Count}\n" + Dump(logs));
                for (int i = 0; i < logs[0].Count; i++)
                    if (logs[0][i] != logs[m][i])
                        Assert.Fail($"{modes[m]} differs from Switch at line {i}\n" + Dump(logs));
            }
            return logs[0];
        }

        /// <summary>Runs the body on the three engines without comparing; returns the logs in engine order.</summary>
        public static List<string>[] RunEach(Action<DiffEnv> body)
        {
            var logs = new List<string>[3];
            var modes = new[] { EngineMode.Switch, EngineMode.RegSwitch, EngineMode.RegTail };
            for (int m = 0; m < 3; m++)
            {
                var env = new DiffEnv(modes[m]);
                body(env);
                logs[m] = env.Log;
            }
            return logs;
        }

        private static string Dump(List<string>[] logs)
        {
            var sb = new StringBuilder();
            string[] names = { "Switch", "RegSwitch", "RegTail" };
            for (int m = 0; m < 3; m++)
            {
                sb.AppendLine($"--- {names[m]}");
                foreach (var l in logs[m]) sb.AppendLine("  " + l);
            }
            return sb.ToString();
        }

        /// <summary>One module, one export, a list of argument tuples; returns the shared log.</summary>
        public static List<string> Calls(string wat, bool expectReg, string export, params object[][] argSets)
            => Run(env =>
            {
                env.Load("m", wat);
                env.ExpectReg("m", export, expectReg);
                foreach (var a in argSets) env.Call("m", export, a);
            });
    }
}

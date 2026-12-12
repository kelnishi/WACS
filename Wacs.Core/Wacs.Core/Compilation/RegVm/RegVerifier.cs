// Copyright 2025 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Generic;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Compilation.RegVm
{
    /// <summary>
    /// Checks compiled register code before it runs: every operand an instruction
    /// reads holds a value of the class the instruction expects (numeric, in the
    /// unmanaged file, or reference, in the managed one) on every path that reaches
    /// it. The check reads only the emitted words and the op shapes, and shares no
    /// state with <see cref="RegCompiler"/>, so a compiler fault that puts a value in
    /// the wrong file fails here and the function stays on the switch runtime.
    /// </summary>
    internal static class RegVerifier
    {
        // Slot states. Undefined and Mixed are both unreadable; Mixed records that
        // the paths into a join disagree.
        private const byte Undefined = 0, Numeric = 1, Reference = 2, Mixed = 3;

#if NET8_0_OR_GREATER
        private static Dictionary<ulong, int>? _byHandler;

        private static Dictionary<ulong, int> ByHandler()
        {
            var map = _byHandler;
            if (map != null) return map;
            map = new Dictionary<ulong, int>();
            var handlers = RegDispatcher.Handlers;
            for (int i = 0; i < handlers.Length; i++)
                map[(ulong)handlers[i]] = i;
            _byHandler = map;
            return map;
        }
#endif

        private static byte Class(ValType t) => t.IsRefType() ? Reference : Numeric;

        private sealed class Failure : Exception
        {
            public Failure(string message) : base(message) { }
        }

        public static bool Verify(RegFunction rf, ValType[] locals) => Verify(rf, locals, out _);

        /// <summary>As <see cref="Verify(RegFunction, ValType[])"/>, with the reason for a rejection.</summary>
        public static bool Verify(RegFunction rf, ValType[] locals, out string? reason)
        {
            try
            {
                Run(rf, locals);
                reason = null;
                return true;
            }
            catch (Failure f)
            {
                reason = f.Message;
                return false;
            }
        }

        private static void Run(RegFunction rf, ValType[] locals)
        {
            var code = rf.Words;
            int frame = rf.FrameSize;
            var types = rf.Mod.Instance.Types;
            var results = rf.ResultTypes;

#if NET8_0_OR_GREATER
            var byHandler = rf.Threaded ? ByHandler() : null;
#endif

            // A numeric local is zeroed by the call; a reference local holds nothing
            // until the code writes its null.
            var entry = new byte[frame];
            for (int i = 0; i < rf.ParamCount; i++) entry[i] = Class(rf.ParamTypes[i]);
            for (int i = 0; i < locals.Length; i++)
                entry[rf.ParamCount + i] = locals[i].IsRefType() ? Undefined : Numeric;

            var states = new Dictionary<int, byte[]> { [0] = entry };
            var work = new Stack<int>();
            work.Push(0);
            var s = new byte[frame];

            while (work.Count > 0)
            {
                int pc = work.Pop();
                if (pc < 0 || pc + 3 > code.Length) throw new Failure($"control reaches word {pc}, outside the code");
                Array.Copy(states[pc], s, frame);

                int opi;
#if NET8_0_OR_GREATER
                if (byHandler != null)
                {
                    if (!byHandler.TryGetValue(code[pc], out opi)) throw new Failure($"word {pc} is not a handler");
                }
                else
#endif
                {
                    if (code[pc] >= (ulong)RegOpTable.Count) throw new Failure($"word {pc} is not an op");
                    opi = (int)code[pc];
                }
                var op = (RegOp)opi;
                string shape = RegOpTable.Shape[opi];
                ulong w1 = code[pc + 1];
                ulong imm = code[pc + 2];
                int a = (ushort)w1;

                // Reads are checked against the state before the instruction writes.
                for (int k = 0; k < 4; k++)
                {
                    char c = shape[k];
                    if (c == 'n') Expect(s, (ushort)(w1 >> (16 * k)), Numeric, op, pc);
                    else if (c == 'r') Expect(s, (ushort)(w1 >> (16 * k)), Reference, op, pc);
                }
                for (int k = 0; k < 4; k++)
                {
                    char c = shape[k];
                    if (c == 'N') Write(s, (ushort)(w1 >> (16 * k)), Numeric, op, pc);
                    else if (c == 'R') Write(s, (ushort)(w1 >> (16 * k)), Reference, op, pc);
                }

                switch (op)
                {
                    case RegOp.GlobalGet:
                    case RegOp.GlobalSet:
                    case RegOp.GlobalGetRef:
                    case RegOp.GlobalSetRef:
                    {
                        if (imm >= (ulong)rf.Globals.Length) throw new Failure($"{op} at {pc}: no such global");
                        bool isRef = rf.Globals[(int)imm].Type.ContentType.IsRefType();
                        if (isRef != (op == RegOp.GlobalGetRef || op == RegOp.GlobalSetRef))
                            throw new Failure($"{op} at {pc}: global {imm} is of the other class");
                        break;
                    }
                }

                switch (shape[4])
                {
                    case '.':
                        Flow(states, work, pc + 3, s);
                        break;
                    case 'b':
                        Flow(states, work, pc + (int)(long)imm, s);
                        Flow(states, work, pc + 3, s);
                        break;
                    case 'h':
                        Flow(states, work, pc + (int)(imm >> 32), s);
                        Flow(states, work, pc + 3, s);
                        break;
                    case 'j':
                        Flow(states, work, pc + (int)(long)imm, s);
                        break;
                    case 't':
                        break;
                    default:
                        Special(rf, op, pc, w1, imm, s, states, work, types, results);
                        break;
                }
            }
        }

        private static void Special(RegFunction rf, RegOp op, int pc, ulong w1, ulong imm, byte[] s,
                                    Dictionary<int, byte[]> states, Stack<int> work,
                                    TypesSpace types, ValType[] results)
        {
            var code = rf.Words;
            int a = (ushort)w1;
            int b = (ushort)(w1 >> 16);
            switch (op)
            {
                case RegOp.BrTable:
                {
                    Expect(s, a, Numeric, op, pc);
                    long n = (long)imm;
                    if (pc + 3 + n >= code.Length) throw new Failure($"br_table at {pc} runs past the code");
                    for (long k = 0; k <= n; k++)
                        Flow(states, work, pc + (int)(long)code[pc + 3 + (int)k], s);
                    return;
                }

                case RegOp.Ret0:
                    // Results, if any, are already in the frame's first slots.
                    for (int i = 0; i < results.Length; i++)
                        Expect(s, i, Class(results[i]), op, pc);
                    return;

                case RegOp.Ret1:
                    Expect(s, a, Numeric, op, pc);
                    NumericResults(results, 1, op, pc);
                    return;

                case RegOp.RetK:
                    NumericResults(results, 1, op, pc);
                    return;

                case RegOp.RetN:
                    NumericResults(results, (int)imm, op, pc);
                    for (int i = 0; i < (int)imm; i++)
                        Expect(s, a + i, Numeric, op, pc);
                    return;

                case RegOp.Call:
                {
                    if (imm >= (ulong)rf.Mod.Targets.Length) throw new Failure($"call at {pc}: no such function");
                    AfterCall(rf.Mod.Targets[(int)imm].Type, a, s, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;
                }

                case RegOp.CallIndirect:
                {
                    Expect(s, b, Numeric, op, pc);
                    var ft = types[(TypeIdx)(uint)imm].Expansion as FunctionType
                             ?? throw new Failure($"call_indirect at {pc}: not a function type");
                    AfterCall(ft, a, s, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;
                }

                case RegOp.ClearRefs:
                {
                    // Only the reference file is cleared: a numeric slot keeps its value.
                    long end = a + (long)imm;
                    if (end > s.Length) throw new Failure($"clear at {pc} runs past the frame");
                    for (int i = a; i < end; i++)
                        if (s[i] == Reference) s[i] = Undefined;
                    Flow(states, work, pc + 3, s);
                    return;
                }

                case RegOp.StructNew:
                {
                    var st = types[(TypeIdx)(uint)imm].Expansion as StructType
                             ?? throw new Failure($"struct.new at {pc}: not a struct type");
                    for (int i = 0; i < st.FieldTypes.Length; i++)
                        Expect(s, b + i, Class(st.FieldTypes[i].UnpackType()), op, pc);
                    Write(s, a, Reference, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;
                }

                case RegOp.ArrayNew:
                {
                    var at = types[(TypeIdx)(uint)imm].Expansion as ArrayType
                             ?? throw new Failure($"array.new at {pc}: not an array type");
                    Expect(s, b, Class(at.ElementType.UnpackType()), op, pc);
                    Expect(s, b + 1, Numeric, op, pc);
                    Write(s, a, Reference, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;
                }

                case RegOp.ArrayInitData:
                    Expect(s, a, Reference, op, pc);
                    Expect(s, a + 1, Numeric, op, pc);
                    Expect(s, a + 2, Numeric, op, pc);
                    Expect(s, a + 3, Numeric, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;

                case RegOp.ArrayCopy:
                    Expect(s, a, Reference, op, pc);
                    Expect(s, a + 1, Numeric, op, pc);
                    Expect(s, a + 2, Reference, op, pc);
                    Expect(s, a + 3, Numeric, op, pc);
                    Expect(s, a + 4, Numeric, op, pc);
                    Flow(states, work, pc + 3, s);
                    return;

                default:
                    throw new Failure($"{op} at {pc} has no description");
            }
        }

        private static void NumericResults(ValType[] results, int n, RegOp op, int pc)
        {
            if (results.Length != n) throw new Failure($"{op} at {pc} returns {n} values of {results.Length}");
            foreach (var t in results)
                if (t.IsRefType()) throw new Failure($"{op} at {pc} returns a reference as a number");
        }

        /// <summary>
        /// A call reads its arguments from <paramref name="first"/> on, hands the
        /// callee every slot from there up, and leaves the results where the
        /// arguments were.
        /// </summary>
        private static void AfterCall(FunctionType ft, int first, byte[] s, RegOp op, int pc)
        {
            var ps = ft.ParameterTypes.Types;
            var rs = ft.ResultType.Types;
            for (int i = 0; i < ps.Length; i++)
                Expect(s, first + i, Class(ps[i]), op, pc);
            for (int i = first; i < s.Length; i++)
                s[i] = Undefined;
            for (int i = 0; i < rs.Length; i++)
                Write(s, first + i, Class(rs[i]), op, pc);
        }

        private static void Expect(byte[] s, int slot, byte cls, RegOp op, int pc)
        {
            if ((uint)slot >= (uint)s.Length) throw new Failure($"{op} at {pc} reads slot {slot}, outside the frame");
            if (s[slot] != cls)
                throw new Failure($"{op} at {pc} reads slot {slot} as {Name(cls)}, but it is {Name(s[slot])}");
        }

        private static void Write(byte[] s, int slot, byte cls, RegOp op, int pc)
        {
            if ((uint)slot >= (uint)s.Length) throw new Failure($"{op} at {pc} writes slot {slot}, outside the frame");
            s[slot] = cls;
        }

        private static string Name(byte cls) => cls switch
        {
            Numeric => "a number",
            Reference => "a reference",
            Mixed => "a number on one path and a reference or nothing on another",
            _ => "undefined",
        };

        /// <summary>Merges <paramref name="s"/> into the state at <paramref name="target"/>.</summary>
        private static void Flow(Dictionary<int, byte[]> states, Stack<int> work, int target, byte[] s)
        {
            if (!states.TryGetValue(target, out var have))
            {
                states[target] = (byte[])s.Clone();
                work.Push(target);
                return;
            }
            bool changed = false;
            for (int i = 0; i < have.Length; i++)
            {
                if (have[i] != s[i] && have[i] != Mixed)
                {
                    have[i] = Mixed;
                    changed = true;
                }
            }
            if (changed) work.Push(target);
        }
    }
}

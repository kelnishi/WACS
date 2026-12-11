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
using System.Linq;
using Wacs.Core.Instructions;
using Wacs.Core.Instructions.Numeric;
using Wacs.Core.OpCodes;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Compilation.RegVm
{
    /// <summary>
    /// Lowers a function's linked stack code to register code in one forward pass.
    ///
    /// <para>The pass keeps an abstract operand stack whose entries are a local (an
    /// alias, produced by <c>local.get</c>), a constant, or a temporary slot. Most
    /// stack traffic never reaches the output: <c>local.get</c> and <c>t.const</c>
    /// only push an abstract entry, an operator reads its operands wherever they
    /// already live, a constant operand becomes the instruction's immediate, an
    /// operator followed by <c>local.set</c> writes the local directly, and a
    /// comparison followed by <c>br_if</c> or <c>if</c> becomes one compare-and-branch.</para>
    ///
    /// <para>The stack entry at depth <c>p</c> owns the slot <c>locals + p</c>, so
    /// values that cross a control-flow join always sit in the slot their depth
    /// dictates and joins need no moves on the fall-through path. For the same reason
    /// a call's arguments, once materialized, are contiguous: the callee's frame
    /// starts at the first argument and its results land where the caller's stack
    /// expects them.</para>
    ///
    /// <para>A function is compiled only when every instruction is in the register
    /// interpreter's set and every value it handles is numeric. Anything else returns
    /// null and the function runs on the switch runtime.</para>
    /// </summary>
    internal sealed class RegCompiler
    {
        private const byte T = 0, L = 1, K = 2;

        private enum FrameKind : byte { Func, Block, Loop, If }

        private struct Patch
        {
            public int Word;    // the code word that holds the delta
            public int Base;    // instruction start the delta is relative to
            public bool High;   // delta lives in the high half (register-immediate branches)
            public bool Valid;
        }

        private sealed class Control
        {
            public BlockTarget? Target;
            public FrameKind Kind;
            public int Height;      // stack height below the block's parameters
            public int Params;
            public int Results;
            public int Start;       // loop: code position of the loop head
            public Patch ElsePatch;
            public bool HasElse;
            public List<Patch>? Patches;

            /// <summary>Values a branch to this label carries.</summary>
            public int BranchArity => Kind == FrameKind.Loop ? Params : Results;
        }

        private readonly RegModule _mod;
        private readonly bool _threaded;
        private readonly int _nloc;
        private readonly int _results;

        private readonly List<ulong> _code = new List<ulong>(256);
        private readonly List<Control> _ctl = new List<Control>(8);

        private byte[] _kind = new byte[16];
        private ulong[] _val = new ulong[16];
        private int[] _prod = new int[16];
        private int _h;
        private int _maxH;

        // Start of the most recent instruction, or -1 when a label sits between it and
        // the next one. Destination and compare-branch fusion rewrite only that one.
        private int _last = -1;

        // Shape of the last instruction when it is a fusable integer comparison.
        private int _cmpAt = -1;
        private byte _cmpOp;        // wasm opcode
        private byte _cmpForm;      // 0 rr, 1 ri, 2 ir, 3 eqz
        private int _cmpB, _cmpC;
        private ulong _cmpImm;

        private bool _failed;

        private RegCompiler(RegModule mod, int nloc, int results, bool threaded)
        {
            _mod = mod;
            _nloc = nloc;
            _results = results;
            _threaded = threaded;
        }

        // ------------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------------

        public static RegFunction? TryCompile(FunctionInstance func, RegModule mod, bool threaded)
        {
            if (!mod.MemoryEligible) return null;

            var type = func.Type;
            if (!AllNumeric(type.ParameterTypes.Types) || !AllNumeric(type.ResultType.Types)) return null;
            if (!AllNumeric(func.Locals)) return null;

            int nloc = type.ParameterTypes.Arity + func.Locals.Length;
            if (nloc >= ushort.MaxValue) return null;

            var insts = func.Body.Instructions.Flatten().ToArray();
            if (!Eligible(insts, mod)) return null;

            var c = new RegCompiler(mod, nloc, type.ResultType.Arity, threaded);
            c.Run(insts);
            if (c._failed) return null;

            int frameSize = Math.Max(nloc + c._maxH, Math.Max(c._results, 1));
            if (frameSize >= ushort.MaxValue) return null;

            return new RegFunction(mod, type, nloc, frameSize, c._code, threaded);
        }

        private static bool IsNumeric(ValType t)
            => t == ValType.I32 || t == ValType.I64 || t == ValType.F32 || t == ValType.F64;

        private static bool AllNumeric(ValType[] types)
        {
            foreach (var t in types)
                if (!IsNumeric(t)) return false;
            return true;
        }

        private static bool NumericSignature(FunctionType? ft)
            => ft != null && AllNumeric(ft.ParameterTypes.Types) && AllNumeric(ft.ResultType.Types);

        // ------------------------------------------------------------------------
        // Eligibility
        // ------------------------------------------------------------------------

        private static bool Eligible(InstructionBase[] insts, RegModule mod)
        {
            var types = mod.Instance.Types;
            foreach (var inst in insts)
            {
                var op = inst.Op.x00;
                byte b = (byte)op;
                if (b >= 0x45 && b <= 0xC4)
                {
                    if (RegOpTable.Primary[b] < 0) return false;
                    continue;
                }
                switch (op)
                {
                    case OpCode.Unreachable:
                    case OpCode.Nop:
                    case OpCode.Drop:
                    case OpCode.Return:
                        break;
                    case OpCode.Else:
                        if (!(inst is InstElse)) return false;
                        break;
                    case OpCode.End:
                        if (!(inst is InstEnd)) return false;
                        break;
                    case OpCode.Block:
                    case OpCode.Loop:
                    case OpCode.If:
                        if (!(inst is BlockTarget) || !(inst is IBlockInstruction blk)) return false;
                        if (!NumericSignature(types.ResolveBlockType(blk.BlockType))) return false;
                        break;
                    case OpCode.Br:
                        if (!(inst is InstBranch)) return false;
                        break;
                    case OpCode.BrIf:
                        if (!(inst is InstBranchIf)) return false;
                        break;
                    case OpCode.BrTable:
                        if (!(inst is InstBranchTable)) return false;
                        break;
                    case OpCode.Select:
                    case OpCode.SelectT:
                        if (!(inst is InstSelect sel) || !AllNumeric(sel.Types)) return false;
                        break;
                    case OpCode.LocalGet:
                        if (!(inst is InstLocalGet)) return false;
                        break;
                    case OpCode.LocalSet:
                        if (!(inst is InstLocalSet)) return false;
                        break;
                    case OpCode.LocalTee:
                        if (!(inst is InstLocalTee)) return false;
                        break;
                    case OpCode.GlobalGet:
                    {
                        if (!(inst is InstGlobalGet g) || !NumericGlobal(mod, g.GetIndex())) return false;
                        break;
                    }
                    case OpCode.GlobalSet:
                    {
                        if (!(inst is InstGlobalSet g) || !NumericGlobal(mod, g.GetIndex())) return false;
                        break;
                    }
                    case OpCode.Call:
                    {
                        if (!(inst is InstCall call)) return false;
                        uint idx = call.X.Value;
                        if (idx >= (uint)mod.Targets.Length) return false;
                        if (!NumericSignature(mod.Targets[idx].Type)) return false;
                        break;
                    }
                    case OpCode.CallIndirect:
                    {
                        if (!(inst is InstCallIndirect ci)) return false;
                        if ((uint)ci.TableIndex >= (uint)mod.Tables.Length) return false;
                        if (!NumericSignature(types[(TypeIdx)ci.TypeIndex].Expansion as FunctionType)) return false;
                        break;
                    }
                    case OpCode.I32Const:
                        if (!(inst is InstI32Const)) return false;
                        break;
                    case OpCode.I64Const:
                        if (!(inst is InstI64Const)) return false;
                        break;
                    case OpCode.F32Const:
                        if (!(inst is InstF32Const)) return false;
                        break;
                    case OpCode.F64Const:
                        if (!(inst is InstF64Const)) return false;
                        break;
                    case OpCode.MemorySize:
                        if (!(inst is InstMemorySize ms) || ms.MemIndex != 0 || mod.Memory == null) return false;
                        break;
                    case OpCode.MemoryGrow:
                        if (!(inst is InstMemoryGrow mg) || mg.MemIndex != 0 || mod.Memory == null) return false;
                        break;
                    case OpCode.FC:
                    {
                        var ext = inst.Op.xFC;
                        if ((uint)ext < (uint)RegOpTable.Ext.Length)
                        {
                            if (RegOpTable.Ext[(int)ext] < 0) return false;
                        }
                        else if (ext == ExtCode.MemoryCopy)
                        {
                            if (!(inst is InstMemoryCopy mc) || mc.DstMemIndex != 0 || mc.SrcMemIndex != 0 || mod.Memory == null)
                                return false;
                        }
                        else if (ext == ExtCode.MemoryFill)
                        {
                            if (!(inst is InstMemoryFill mf) || mf.MemoryIndex != 0 || mod.Memory == null)
                                return false;
                        }
                        else return false;
                        break;
                    }
                    default:
                        if (b >= 0x28 && b <= 0x35)
                        {
                            if (!(inst is InstMemoryLoad ld) || ld.MemIndex != 0 || mod.Memory == null) return false;
                            if (ld.MemOffset < 0 || ld.MemOffset > uint.MaxValue) return false;
                            break;
                        }
                        if (b >= 0x36 && b <= 0x3E)
                        {
                            if (!(inst is InstMemoryStore st) || st.MemIndex != 0 || mod.Memory == null) return false;
                            if (st.MemOffset < 0 || st.MemOffset > uint.MaxValue) return false;
                            break;
                        }
                        return false;
                }
            }
            return true;
        }

        private static bool NumericGlobal(RegModule mod, int idx)
        {
            if ((uint)idx >= (uint)mod.Globals.Length) return false;
            var g = mod.Globals[idx];
            return IsNumeric(g.Type.ContentType) && !g.IsThreadLocal;
        }

        // ------------------------------------------------------------------------
        // Emission
        // ------------------------------------------------------------------------

        private int Emit(RegOp op, int a = 0, int b = 0, int c = 0, int d = 0, ulong imm = 0)
        {
            int at = _code.Count;
#if NET8_0_OR_GREATER
            _code.Add(_threaded ? (ulong)RegDispatcher.Handlers[(int)op] : (ulong)op);
#else
            _code.Add((ulong)op);
#endif
            _code.Add((ulong)(ushort)a | (ulong)(ushort)b << 16 | (ulong)(ushort)c << 32 | (ulong)(ushort)d << 48);
            _code.Add(imm);
            _last = at;
            return at;
        }

        private void Resolve(Patch p, int target)
        {
            long delta = target - p.Base;
            if (p.High)
                _code[p.Word] = (_code[p.Word] & 0xFFFF_FFFFUL) | ((ulong)(uint)(int)delta << 32);
            else
                _code[p.Word] = (ulong)delta;
        }

        /// <summary>Points a branch at a label: now for a loop head, at <c>end</c> otherwise.</summary>
        private void BranchTo(Control f, Patch p)
        {
            if (f.Kind == FrameKind.Loop) Resolve(p, f.Start);
            else (f.Patches ??= new List<Patch>()).Add(p);
        }

        /// <summary>A label lands at the current position: nothing before it may be rewritten.</summary>
        private void Label()
        {
            _last = -1;
            _cmpAt = -1;
        }

        // ------------------------------------------------------------------------
        // Abstract stack
        // ------------------------------------------------------------------------

        private int Slot(int p) => _nloc + p;

        private void Grow()
        {
            int n = _kind.Length * 2;
            Array.Resize(ref _kind, n);
            Array.Resize(ref _val, n);
            Array.Resize(ref _prod, n);
        }

        private int Push(byte kind, ulong val)
        {
            if (_h == _kind.Length) Grow();
            _kind[_h] = kind;
            _val[_h] = val;
            _prod[_h] = -1;
            _h++;
            if (_h > _maxH) _maxH = _h;
            return _h - 1;
        }

        /// <summary>Pushes a temporary and returns its slot.</summary>
        private int PushT() => Slot(Push(T, 0));

        /// <summary>
        /// Register that holds entry <paramref name="p"/>. A constant is loaded into
        /// the entry's own slot first.
        /// </summary>
        private int Reg(int p)
        {
            switch (_kind[p])
            {
                case T: return Slot(p);
                case L: return (int)_val[p];
                default:
                    Emit(RegOp.Const, Slot(p), imm: _val[p]);
                    _kind[p] = T;
                    _prod[p] = -1;
                    return Slot(p);
            }
        }

        /// <summary>Moves entry <paramref name="p"/> into its own slot if it is not there.</summary>
        private void Materialize(int p)
        {
            if (_kind[p] == L) Emit(RegOp.Mov, Slot(p), (int)_val[p]);
            else if (_kind[p] == K) Emit(RegOp.Const, Slot(p), imm: _val[p]);
            else return;
            _kind[p] = T;
            _prod[p] = -1;
        }

        /// <summary>
        /// Writes entry <paramref name="p"/> to slot <paramref name="dst"/> without
        /// changing the abstract stack. Used on paths that leave the current block.
        /// </summary>
        private void CopyOut(int p, int dst)
        {
            switch (_kind[p])
            {
                case T: if (Slot(p) != dst) Emit(RegOp.Mov, dst, Slot(p)); break;
                case L: Emit(RegOp.Mov, dst, (int)_val[p]); break;
                default: Emit(RegOp.Const, dst, imm: _val[p]); break;
            }
        }

        /// <summary>
        /// Entry to a block, loop or if. Local aliases anywhere below
        /// <paramref name="height"/> are copied to their slots, because a
        /// <c>local.set</c> on one path through the construct would otherwise leave
        /// the paths disagreeing about where the value lives. Constants among the
        /// block's parameters are loaded too: branches write those slots.
        /// </summary>
        private void EnterBlock(int height, int nparams)
        {
            for (int p = 0; p < height; p++)
                if (_kind[p] == L || (_kind[p] == K && p >= height - nparams))
                    Materialize(p);
        }

        /// <summary>The top <paramref name="n"/> entries, each moved into its own slot.</summary>
        private void MaterializeTop(int n)
        {
            for (int p = _h - n; p < _h; p++)
                Materialize(p);
        }

        private void ResetStack(int height)
        {
            while (_kind.Length < height) Grow();
            for (int p = 0; p < height; p++)
            {
                if (p >= _h) { _kind[p] = T; _prod[p] = -1; }
            }
            _h = height;
            if (_h > _maxH) _maxH = _h;
        }

        // ------------------------------------------------------------------------
        // Branches
        // ------------------------------------------------------------------------

        private Control? Find(BlockTarget? target)
        {
            if (target == null) { _failed = true; return null; }
            if (target is InstExpressionProxy) return _ctl[0];
            for (int i = _ctl.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_ctl[i].Target, target)) return _ctl[i];
            _failed = true;
            return null;
        }

        /// <summary>True when a branch to <paramref name="f"/> has values to put in place.</summary>
        private bool NeedsMoves(Control f, int height)
        {
            int n = f.BranchArity;
            int src = height - n;
            for (int i = 0; i < n; i++)
                if (_kind[src + i] != T || src != f.Height) return true;
            return false;
        }

        /// <summary>Copies the branch operands (the top of the stack) into the label's slots.</summary>
        private void MovesTo(Control f)
        {
            int n = f.BranchArity;
            int src = _h - n;
            // Ascending order is safe: a destination slot is never above its source,
            // so no later source is overwritten.
            for (int i = 0; i < n; i++)
                CopyOut(src + i, Slot(f.Height + i));
        }

        private void EmitReturn()
        {
            int r = _results;
            if (r == 0)
            {
                Emit(RegOp.Ret0);
            }
            else if (r == 1)
            {
                int p = _h - 1;
                if (_kind[p] == K) Emit(RegOp.RetK, imm: _val[p]);
                else Emit(RegOp.Ret1, _kind[p] == L ? (int)_val[p] : Slot(p));
            }
            else
            {
                int first = _h - r;
                for (int p = first; p < _h; p++)
                    CopyOut(p, Slot(p));
                Emit(RegOp.RetN, Slot(first), imm: (ulong)r);
            }
        }

        private static readonly byte[] InvertCmp = { 1, 0, 8, 9, 6, 7, 4, 5, 2, 3 };
        private static readonly byte[] SwapCmp = { 0, 1, 4, 5, 2, 3, 8, 9, 6, 7 };

        /// <summary>
        /// Emits a conditional branch on entry <paramref name="condPos"/>, taken when
        /// the condition is non-zero (<paramref name="whenTrue"/>) or zero. When the
        /// condition was produced by the preceding integer comparison, that
        /// instruction is replaced by a compare-and-branch.
        /// </summary>
        private Patch CondBranch(int condPos, bool whenTrue)
        {
            if (_kind[condPos] == T && _last >= 0 && _prod[condPos] == _last && _cmpAt == _last)
            {
                bool wide = _cmpOp >= 0x50;
                if (_cmpForm == 3)
                {
                    // eqz: the branch condition is "operand == 0".
                    bool onZero = whenTrue;
                    RegOp op = wide
                        ? (onZero ? RegOp.BrI64Z : RegOp.BrI64Nz)
                        : (onZero ? RegOp.BrZ : RegOp.BrNz);
                    _code.RemoveRange(_last, 3);
                    int at = Emit(op, _cmpB);
                    return new Patch { Word = at + 2, Base = at, Valid = true };
                }

                int cmp = _cmpOp - (wide ? 0x51 : 0x46);
                if (_cmpForm == 2) cmp = SwapCmp[cmp];
                if (!whenTrue) cmp = InvertCmp[cmp];
                RegOp rr = wide ? RegOp.BrI64Eq_rr : RegOp.BrI32Eq_rr;

                if (_cmpForm == 0)
                {
                    _code.RemoveRange(_last, 3);
                    int at = Emit((RegOp)((int)rr + cmp * 2), _cmpB, _cmpC);
                    return new Patch { Word = at + 2, Base = at, Valid = true };
                }

                // Immediate forms keep the comparand in the low half of the immediate;
                // a 64-bit comparand must survive sign extension from 32 bits.
                if (!wide || (long)(int)_cmpImm == (long)_cmpImm)
                {
                    _code.RemoveRange(_last, 3);
                    int at = Emit((RegOp)((int)rr + cmp * 2 + 1), _cmpB, imm: (uint)_cmpImm);
                    return new Patch { Word = at + 2, Base = at, High = true, Valid = true };
                }
            }

            int reg = Reg(condPos);
            int br = Emit(whenTrue ? RegOp.BrNz : RegOp.BrZ, reg);
            return new Patch { Word = br + 2, Base = br, Valid = true };
        }

        // ------------------------------------------------------------------------
        // The pass
        // ------------------------------------------------------------------------

        private void Run(InstructionBase[] insts)
        {
            var types = _mod.Instance.Types;
            _ctl.Add(new Control { Kind = FrameKind.Func, Height = 0, Params = 0, Results = _results });

            bool dead = false;
            int skip = 0;
            bool done = false;

            for (int i = 0; i < insts.Length && !done && !_failed; i++)
            {
                var inst = insts[i];
                if (dead)
                {
                    // Unreachable code is not emitted. Track nesting so the end (or
                    // else) that closes the dead region is the one that revives it.
                    if (inst is IBlockInstruction) { skip++; continue; }
                    if (inst is InstEnd)
                    {
                        if (skip > 0) { skip--; continue; }
                    }
                    else if (!(inst is InstElse && skip == 0))
                    {
                        continue;
                    }
                }

                var op = inst.Op.x00;
                byte b = (byte)op;

                if (b >= 0x45 && b <= 0xC4)
                {
                    Numeric(b, (RegOp)RegOpTable.Primary[b], RegOpTable.PrimaryArity[b]);
                    continue;
                }

                switch (op)
                {
                    case OpCode.Nop:
                        break;

                    case OpCode.Unreachable:
                        Emit(RegOp.Unreachable);
                        dead = true;
                        break;

                    case OpCode.Block:
                    case OpCode.Loop:
                    {
                        var ft = types.ResolveBlockType(((IBlockInstruction)inst).BlockType)!;
                        int np = ft.ParameterTypes.Arity;
                        EnterBlock(_h, np);
                        var f = new Control
                        {
                            Target = (BlockTarget)inst,
                            Kind = op == OpCode.Loop ? FrameKind.Loop : FrameKind.Block,
                            Height = _h - np,
                            Params = np,
                            Results = ft.ResultType.Arity,
                            Start = _code.Count,
                        };
                        _ctl.Add(f);
                        if (f.Kind == FrameKind.Loop) Label();
                        break;
                    }

                    case OpCode.If:
                    {
                        var ft = types.ResolveBlockType(((IBlockInstruction)inst).BlockType)!;
                        int np = ft.ParameterTypes.Arity;
                        int cond = _h - 1;
                        EnterBlock(cond, np);
                        var patch = CondBranch(cond, whenTrue: false);
                        _h--;
                        _ctl.Add(new Control
                        {
                            Target = (BlockTarget)inst,
                            Kind = FrameKind.If,
                            Height = _h - np,
                            Params = np,
                            Results = ft.ResultType.Arity,
                            ElsePatch = patch,
                        });
                        break;
                    }

                    case OpCode.Else:
                    {
                        var f = _ctl[_ctl.Count - 1];
                        if (f.Kind != FrameKind.If) { _failed = true; break; }
                        if (!dead)
                        {
                            MaterializeTop(f.Results);
                            int at = Emit(RegOp.Br);
                            BranchTo(f, new Patch { Word = at + 2, Base = at, Valid = true });
                        }
                        Resolve(f.ElsePatch, _code.Count);
                        f.ElsePatch = default;
                        f.HasElse = true;
                        _h = Math.Min(_h, f.Height);
                        ResetStack(f.Height + f.Params);
                        dead = false;
                        Label();
                        break;
                    }

                    case OpCode.End:
                    {
                        var f = _ctl[_ctl.Count - 1];
                        _ctl.RemoveAt(_ctl.Count - 1);
                        if (f.Kind == FrameKind.Func)
                        {
                            if (!dead) EmitReturn();
                            done = true;
                            break;
                        }
                        if (!dead)
                        {
                            if (_h != f.Height + f.Results) { _failed = true; break; }
                            MaterializeTop(f.Results);
                        }
                        int here = _code.Count;
                        if (f.Kind == FrameKind.If && !f.HasElse)
                            Resolve(f.ElsePatch, here);
                        if (f.Patches != null)
                            foreach (var p in f.Patches)
                                Resolve(p, here);
                        _h = Math.Min(_h, f.Height);
                        ResetStack(f.Height + f.Results);
                        dead = false;
                        Label();
                        break;
                    }

                    case OpCode.Br:
                    {
                        var f = Find(((InstBranch)inst).LinkedLabel);
                        if (f == null) break;
                        Jump(f);
                        dead = true;
                        break;
                    }

                    case OpCode.BrIf:
                    {
                        var f = Find(((InstBranchIf)inst).LinkedLabel);
                        if (f == null) break;
                        int cond = _h - 1;
                        if (f.Kind == FrameKind.Func || NeedsMoves(f, cond))
                        {
                            // Skip the exit sequence when the condition is zero.
                            var over = CondBranch(cond, whenTrue: false);
                            _h--;
                            Jump(f);
                            Resolve(over, _code.Count);
                            Label();
                        }
                        else
                        {
                            var p = CondBranch(cond, whenTrue: true);
                            _h--;
                            BranchTo(f, p);
                        }
                        break;
                    }

                    case OpCode.BrTable:
                    {
                        var bt = (InstBranchTable)inst;
                        int n = bt.LinkedLabels.Length;
                        int idx = Reg(_h - 1);
                        _h--;
                        int at = Emit(RegOp.BrTable, idx, imm: (ulong)n);
                        for (int k = 0; k <= n; k++) _code.Add(0);

                        List<(int word, Control f)>? stubs = null;
                        for (int k = 0; k <= n; k++)
                        {
                            var f = Find(k < n ? bt.LinkedLabels[k] : bt.LinkedLabeln);
                            if (f == null) break;
                            int word = at + 3 + k;
                            if (f.Kind != FrameKind.Func && !NeedsMoves(f, _h))
                                BranchTo(f, new Patch { Word = word, Base = at, Valid = true });
                            else
                                (stubs ??= new List<(int, Control)>()).Add((word, f));
                        }
                        if (stubs != null && !_failed)
                        {
                            // Labels that need values moved (or are the function's own
                            // label) get one exit sequence each, shared by their entries.
                            var made = new Dictionary<Control, int>();
                            foreach (var (word, f) in stubs)
                            {
                                if (!made.TryGetValue(f, out int stub))
                                {
                                    stub = _code.Count;
                                    made[f] = stub;
                                    Jump(f);
                                }
                                _code[word] = (ulong)(long)(stub - at);
                            }
                        }
                        dead = true;
                        Label();
                        break;
                    }

                    case OpCode.Return:
                        EmitReturn();
                        dead = true;
                        break;

                    case OpCode.Drop:
                        _h--;
                        break;

                    case OpCode.Select:
                    case OpCode.SelectT:
                    {
                        int rc = Reg(_h - 1);
                        int r2 = Reg(_h - 2);
                        int r1 = Reg(_h - 3);
                        _h -= 3;
                        int dst = PushT();
                        _prod[_h - 1] = Emit(RegOp.Select, dst, r1, r2, rc);
                        break;
                    }

                    case OpCode.LocalGet:
                        Push(L, (ulong)((InstLocalGet)inst).GetIndex());
                        break;

                    case OpCode.LocalSet:
                        SetLocal(((InstLocalSet)inst).GetIndex(), tee: false);
                        break;

                    case OpCode.LocalTee:
                        SetLocal(((InstLocalTee)inst).GetIndex(), tee: true);
                        break;

                    case OpCode.GlobalGet:
                    {
                        int dst = PushT();
                        _prod[_h - 1] = Emit(RegOp.GlobalGet, dst, imm: (ulong)((InstGlobalGet)inst).GetIndex());
                        break;
                    }

                    case OpCode.GlobalSet:
                    {
                        int r = Reg(_h - 1);
                        _h--;
                        Emit(RegOp.GlobalSet, r, imm: (ulong)((InstGlobalSet)inst).GetIndex());
                        break;
                    }

                    case OpCode.Call:
                    {
                        uint idx = ((InstCall)inst).X.Value;
                        var ft = _mod.Targets[idx].Type;
                        int argBase = PrepareArgs(ft);
                        Emit(RegOp.Call, Slot(argBase), imm: idx);
                        FinishCall(ft, argBase);
                        break;
                    }

                    case OpCode.CallIndirect:
                    {
                        var ci = (InstCallIndirect)inst;
                        var ft = (FunctionType)types[(TypeIdx)ci.TypeIndex].Expansion;
                        int sel = Reg(_h - 1);
                        _h--;
                        int argBase = PrepareArgs(ft);
                        Emit(RegOp.CallIndirect, Slot(argBase), sel,
                             imm: (ulong)(uint)ci.TypeIndex | (ulong)(uint)ci.TableIndex << 32);
                        FinishCall(ft, argBase);
                        break;
                    }

                    case OpCode.I32Const:
                        Push(K, (ulong)(uint)((InstI32Const)inst).Value);
                        break;
                    case OpCode.I64Const:
                        Push(K, (ulong)((InstI64Const)inst).Value);
                        break;
                    case OpCode.F32Const:
                        Push(K, (ulong)(uint)BitConverter.SingleToInt32Bits(((InstF32Const)inst).Value));
                        break;
                    case OpCode.F64Const:
                        Push(K, (ulong)BitConverter.DoubleToInt64Bits(((InstF64Const)inst).Value));
                        break;

                    case OpCode.MemorySize:
                    {
                        int dst = PushT();
                        _prod[_h - 1] = Emit(RegOp.MemorySize, dst);
                        break;
                    }

                    case OpCode.MemoryGrow:
                    {
                        int r = Reg(_h - 1);
                        _h--;
                        int dst = PushT();
                        _prod[_h - 1] = Emit(RegOp.MemoryGrow, dst, r);
                        break;
                    }

                    case OpCode.FC:
                    {
                        var ext = inst.Op.xFC;
                        if ((uint)ext < (uint)RegOpTable.Ext.Length)
                        {
                            Numeric(0, (RegOp)RegOpTable.Ext[(int)ext], 1);
                        }
                        else
                        {
                            int n = Reg(_h - 1);
                            int s = Reg(_h - 2);
                            int d = Reg(_h - 3);
                            _h -= 3;
                            Emit(ext == ExtCode.MemoryCopy ? RegOp.MemoryCopy : RegOp.MemoryFill, d, s, n);
                        }
                        break;
                    }

                    default:
                        if (b >= 0x28 && b <= 0x35)
                        {
                            int addr = Reg(_h - 1);
                            _h--;
                            int dst = PushT();
                            _prod[_h - 1] = Emit(LoadOp(op), dst, addr, imm: (ulong)((InstMemoryLoad)inst).MemOffset);
                        }
                        else if (b >= 0x36 && b <= 0x3E)
                        {
                            Store(op, (ulong)((InstMemoryStore)inst).MemOffset);
                        }
                        else
                        {
                            _failed = true;
                        }
                        break;
                }
            }

            if (!done && !_failed)
            {
                // A body with no closing end instruction in the linked stream.
                if (!dead) EmitReturn();
            }
        }

        /// <summary>Leaves for label <paramref name="f"/>: values into place, then the jump.</summary>
        private void Jump(Control f)
        {
            if (f.Kind == FrameKind.Func)
            {
                EmitReturn();
                return;
            }
            MovesTo(f);
            int at = Emit(RegOp.Br);
            BranchTo(f, new Patch { Word = at + 2, Base = at, Valid = true });
        }

        private void SetLocal(int x, bool tee)
        {
            int top = _h - 1;

            // An alias of this local deeper in the stack still means the old value.
            bool aliased = false;
            for (int p = 0; p < top; p++)
            {
                if (_kind[p] == L && (int)_val[p] == x)
                {
                    aliased = true;
                    break;
                }
            }

            // Retarget the producer only when nothing has to be saved first: the saves
            // would be emitted after it and read the new value.
            bool fuse = !aliased && _kind[top] == T && _last >= 0 && _prod[top] == _last;
            if (aliased)
            {
                int saved = _last;
                for (int p = 0; p < top; p++)
                    if (_kind[p] == L && (int)_val[p] == x)
                        Materialize(p);
                _ = saved;
            }

            switch (_kind[top])
            {
                case T:
                    if (fuse)
                    {
                        _code[_last + 1] = (_code[_last + 1] & ~0xFFFFUL) | (ushort)x;
                        _cmpAt = -1;
                    }
                    else
                    {
                        Emit(RegOp.Mov, x, Slot(top));
                    }
                    break;
                case L:
                    if ((int)_val[top] != x) Emit(RegOp.Mov, x, (int)_val[top]);
                    break;
                default:
                    Emit(RegOp.Const, x, imm: _val[top]);
                    break;
            }

            _h--;
            if (tee) Push(L, (ulong)x);
        }

        /// <summary>Puts the call's arguments in their slots and returns the first one's depth.</summary>
        private int PrepareArgs(FunctionType ft)
        {
            int n = ft.ParameterTypes.Arity;
            MaterializeTop(n);
            return _h - n;
        }

        private void FinishCall(FunctionType ft, int argBase)
        {
            _h = argBase;
            int r = ft.ResultType.Arity;
            for (int k = 0; k < r; k++) Push(T, 0);
            // The callee's frame overlays the argument slots even when it returns nothing.
            if (argBase + 1 > _maxH) _maxH = argBase + 1;
        }

        private static bool Commutative(byte op)
        {
            switch (op)
            {
                case 0x46: case 0x47:                               // i32.eq, i32.ne
                case 0x51: case 0x52:                               // i64.eq, i64.ne
                case 0x6A: case 0x6C: case 0x71: case 0x72: case 0x73:  // i32 add mul and or xor
                case 0x7C: case 0x7E: case 0x83: case 0x84: case 0x85:  // i64 add mul and or xor
                    return true;
                default:
                    return false;
            }
        }

        private void Numeric(byte wasmOp, RegOp rop, int arity)
        {
            if (arity == 1)
            {
                int r = Reg(_h - 1);
                _h--;
                int dst = PushT();
                int at = Emit(rop, dst, r);
                _prod[_h - 1] = at;
                if (wasmOp == 0x45 || wasmOp == 0x50)
                {
                    _cmpAt = at; _cmpOp = wasmOp; _cmpForm = 3; _cmpB = r;
                }
                return;
            }

            int lp = _h - 2, rp = _h - 1;
            bool cmp = wasmOp >= 0x46 && wasmOp <= 0x5A && wasmOp != 0x50;
            int instr;
            if (_kind[rp] == K)
            {
                int l = Reg(lp);
                ulong imm = _val[rp];
                instr = Emit(rop + 1, Slot(lp), l, imm: imm);
                if (cmp) { _cmpAt = instr; _cmpOp = wasmOp; _cmpForm = 1; _cmpB = l; _cmpImm = imm; }
            }
            else if (_kind[lp] == K)
            {
                ulong imm = _val[lp];
                int r = Reg(rp);
                bool comm = Commutative(wasmOp);
                instr = Emit(comm ? rop + 1 : rop + 2, Slot(lp), r, imm: imm);
                if (cmp) { _cmpAt = instr; _cmpOp = wasmOp; _cmpForm = comm ? (byte)1 : (byte)2; _cmpB = r; _cmpImm = imm; }
            }
            else
            {
                int l = Reg(lp);
                int r = Reg(rp);
                instr = Emit(rop, Slot(lp), l, r);
                if (cmp) { _cmpAt = instr; _cmpOp = wasmOp; _cmpForm = 0; _cmpB = l; _cmpC = r; }
            }
            _h -= 2;
            Push(T, 0);
            _prod[_h - 1] = instr;
        }

        private static RegOp LoadOp(OpCode op)
        {
            switch (op)
            {
                case OpCode.I32Load:
                case OpCode.F32Load:
                case OpCode.I64Load32U: return RegOp.Load32;
                case OpCode.I64Load:
                case OpCode.F64Load: return RegOp.Load64;
                case OpCode.I32Load8U:
                case OpCode.I64Load8U: return RegOp.Load8U;
                case OpCode.I32Load16U:
                case OpCode.I64Load16U: return RegOp.Load16U;
                case OpCode.I32Load8S: return RegOp.Load8S32;
                case OpCode.I32Load16S: return RegOp.Load16S32;
                case OpCode.I64Load8S: return RegOp.Load8S64;
                case OpCode.I64Load16S: return RegOp.Load16S64;
                default: return RegOp.Load32S64;    // i64.load32_s
            }
        }

        private void Store(OpCode op, ulong offset)
        {
            RegOp rop;
            switch (op)
            {
                case OpCode.I32Store8:
                case OpCode.I64Store8: rop = RegOp.Store8; break;
                case OpCode.I32Store16:
                case OpCode.I64Store16: rop = RegOp.Store16; break;
                case OpCode.I32Store:
                case OpCode.F32Store:
                case OpCode.I64Store32: rop = RegOp.Store32; break;
                default: rop = RegOp.Store64; break;
            }

            int vp = _h - 1, ap = _h - 2;
            bool immediate = _kind[vp] == K &&
                             (rop != RegOp.Store64 || (long)(int)_val[vp] == (long)_val[vp]);
            if (immediate)
            {
                ulong k = _val[vp];
                int addr = Reg(ap);
                Emit(rop + 4, addr, imm: offset | (ulong)(uint)k << 32);
            }
            else
            {
                int addr = Reg(ap);
                int v = Reg(vp);
                Emit(rop, addr, v, imm: offset);
            }
            _h -= 2;
        }
    }
}

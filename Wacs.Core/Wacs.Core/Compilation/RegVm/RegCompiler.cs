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
using Wacs.Core.Instructions.GC;
using Wacs.Core.Instructions.Reference;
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
            public ValType[] ParamTypes = Array.Empty<ValType>();
            public ValType[] ResultTypes = Array.Empty<ValType>();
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
        // True when the entry is a reference: it lives in the reference file.
        private bool[] _ref = new bool[16];

        // Class of each parameter and local, and the range of slots that ever hold
        // a reference. A return clears that range so a dead frame keeps nothing alive.
        private bool[] _refLocal = Array.Empty<bool>();
        private ValType[] _resultTypes = Array.Empty<ValType>();
        private bool _refResults;
        private int _refLo = int.MaxValue, _refHi = -1;
        private List<int>? _clears;
        private bool _anyRef;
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
            if (!AllSlotTypes(type.ParameterTypes.Types) || !AllSlotTypes(type.ResultType.Types)) return null;
            if (!AllSlotTypes(func.Locals)) return null;

            int nloc = type.ParameterTypes.Arity + func.Locals.Length;
            if (nloc >= ushort.MaxValue) return null;

            var insts = func.Body.Instructions.Flatten().ToArray();
            if (!Eligible(insts, mod)) return null;

            var c = new RegCompiler(mod, nloc, type.ResultType.Arity, threaded);
            c._resultTypes = type.ResultType.Types;
            c._refLocal = new bool[nloc];
            int np = type.ParameterTypes.Arity;
            for (int i = 0; i < nloc; i++)
            {
                var t = i < np ? type.ParameterTypes.Types[i] : func.Locals[i - np];
                if (t.IsRefType()) { c._refLocal[i] = true; c.NoteRef(i); }
            }
            foreach (var t in c._resultTypes)
                if (t.IsRefType()) c._refResults = true;
            c._anyRef = c._refResults || c._refHi >= 0 || UsesRefs(insts, mod);
            if (c._anyRef) c.Emit(RegOp.EnterRefs);
            // A reference local starts as the null of its type.
            for (int i = np; i < nloc; i++)
                if (c._refLocal[i]) c.Emit(RegOp.RefNull, i, imm: (ulong)(uint)func.Locals[i - np]);
            c.Label();

            c.Run(insts);
            if (c._failed) return null;

            int frameSize = Math.Max(nloc + c._maxH, Math.Max(c._results, 1));
            if (frameSize >= ushort.MaxValue) return null;
            c.PatchClears();

            var rf = new RegFunction(mod, type, nloc, frameSize, c._code, threaded, c._anyRef);
            if (!RegVerifier.Verify(rf, func.Locals)) return null;
            return rf;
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
            => ft != null && AllSlotTypes(ft.ParameterTypes.Types) && AllSlotTypes(ft.ResultType.Types);

        /// <summary>A type a register can hold: numeric, or a reference.</summary>
        private static bool SlotType(ValType t) => IsNumeric(t) || t.IsRefType();

        private static bool AllSlotTypes(ValType[] types)
        {
            foreach (var t in types)
                if (!SlotType(t)) return false;
            return true;
        }

        private void NoteRef(int slot)
        {
            if (slot < _refLo) _refLo = slot;
            if (slot > _refHi) _refHi = slot;
        }

        /// <summary>Clears the frame's reference slots ahead of a return.</summary>
        private void EmitClear()
        {
            if (!_anyRef) return;
            (_clears ??= new List<int>()).Add(Emit(RegOp.ClearRefs));
        }

        // The range is known only once the whole body is compiled.
        private void PatchClears()
        {
            if (_clears == null) return;
            int lo = _refResults ? Math.Max(_refLo, _results) : _refLo;
            int n = _refHi < 0 ? 0 : Math.Max(_refHi - lo + 1, 0);
            if (n == 0) lo = 0;
            foreach (int at in _clears)
            {
                _code[at + 1] = (ulong)(ushort)lo;
                _code[at + 2] = (ulong)n;
            }
        }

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
                        if (!(inst is InstSelect sel) || !AllSlotTypes(sel.Types)) return false;
                        break;
                    case OpCode.RefNull:
                        if (!(inst is InstRefNull)) return false;
                        break;
                    case OpCode.RefIsNull:
                        break;
                    case OpCode.FB:
                        if (!GcEligible(inst, mod)) return false;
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
                        if ((uint)ci.TableIndex >= (uint)mod.TableCount) return false;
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
            return SlotType(g.Type.ContentType) && !g.IsThreadLocal;
        }

        /// <summary>
        /// True when the body can put a reference in a slot. Decided before the pass,
        /// because a return compiled early has to clear slots a later instruction uses.
        /// </summary>
        private static bool UsesRefs(InstructionBase[] insts, RegModule mod)
        {
            var types = mod.Instance.Types;
            foreach (var inst in insts)
            {
                switch (inst.Op.x00)
                {
                    case OpCode.FB:
                    case OpCode.RefNull:
                    case OpCode.RefIsNull:
                        return true;
                    case OpCode.GlobalGet:
                        if (mod.Globals[((InstGlobalGet)inst).GetIndex()].Type.ContentType.IsRefType()) return true;
                        break;
                    case OpCode.Call:
                        if (HasRef(mod.Targets[((InstCall)inst).X.Value].Type)) return true;
                        break;
                    case OpCode.CallIndirect:
                        if (HasRef(types[(TypeIdx)((InstCallIndirect)inst).TypeIndex].Expansion as FunctionType)) return true;
                        break;
                    case OpCode.Block:
                    case OpCode.Loop:
                    case OpCode.If:
                        if (HasRef(types.ResolveBlockType(((IBlockInstruction)inst).BlockType))) return true;
                        break;
                    case OpCode.Select:
                    case OpCode.SelectT:
                        foreach (var t in ((InstSelect)inst).Types)
                            if (t.IsRefType()) return true;
                        break;
                }
            }
            return false;
        }

        private static bool HasRef(FunctionType? ft)
        {
            if (ft == null) return false;
            foreach (var t in ft.ParameterTypes.Types) if (t.IsRefType()) return true;
            foreach (var t in ft.ResultType.Types) if (t.IsRefType()) return true;
            return false;
        }

        private static bool GcEligible(InstructionBase inst, RegModule mod)
        {
            var types = mod.Instance.Types;
            switch (inst.Op.xFB)
            {
                case GcCode.StructNew:
                    return inst is InstStructNew sn && StructOk(types, sn.X);
                case GcCode.StructNewDefault:
                    return inst is InstStructNewDefault sd && StructOk(types, sd.X);
                case GcCode.StructGet:
                case GcCode.StructGetS:
                case GcCode.StructGetU:
                    return inst is InstStructGet sg && StructOk(types, sg.X);
                case GcCode.StructSet:
                    return inst is InstStructSet ss && StructOk(types, ss.X);
                case GcCode.ArrayNew:
                    return inst is InstArrayNew an && ArrayOk(types, an.X);
                case GcCode.ArrayNewDefault:
                    return inst is InstArrayNewDefault ad && ArrayOk(types, ad.X);
                case GcCode.ArrayNewData:
                    return inst is InstArrayNewData nd && ArrayOk(types, nd.X);
                case GcCode.ArrayGet:
                case GcCode.ArrayGetS:
                case GcCode.ArrayGetU:
                    return inst is InstArrayGet ag && ArrayOk(types, ag.X);
                case GcCode.ArraySet:
                    return inst is InstArraySet aset && ArrayOk(types, aset.X);
                case GcCode.ArrayLen:
                    return inst is InstArrayLen;
                case GcCode.ArrayCopy:
                    return inst is InstArrayCopy;
                case GcCode.ArrayInitData:
                    return inst is InstArrayInitData id && ArrayOk(types, id.X);
                default:
                    return false;
            }
        }

        private static bool StructOk(TypesSpace types, TypeIdx x)
        {
            if (!(types[x].Expansion is StructType st)) return false;
            foreach (var f in st.FieldTypes)
                if (!SlotType(f.UnpackType())) return false;
            return true;
        }

        private static bool ArrayOk(TypesSpace types, TypeIdx x)
            => types[x].Expansion is ArrayType at && SlotType(at.ElementType.UnpackType());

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
            Array.Resize(ref _ref, n);
        }

        private int Push(byte kind, ulong val, bool isRef = false)
        {
            if (_h == _kind.Length) Grow();
            _kind[_h] = kind;
            _val[_h] = val;
            _prod[_h] = -1;
            _ref[_h] = isRef;
            if (isRef && kind == T) NoteRef(Slot(_h));
            _h++;
            if (_h > _maxH) _maxH = _h;
            return _h - 1;
        }

        /// <summary>Pushes a temporary and returns its slot.</summary>
        private int PushT() => Slot(Push(T, 0));

        /// <summary>Pushes a reference temporary and returns its slot.</summary>
        private int PushR() => Slot(Push(T, 0, isRef: true));

        private void PushLocal(int x) => Push(L, (ulong)x, _refLocal[x]);

        /// <summary>Records the classes of the entries a label leaves on the stack.</summary>
        private void SetClasses(int at, ValType[] types)
        {
            for (int i = 0; i < types.Length; i++)
            {
                _ref[at + i] = types[i].IsRefType();
                if (_ref[at + i]) NoteRef(Slot(at + i));
            }
        }

        private void Move(int dst, int src, bool isRef)
        {
            if (isRef) { NoteRef(dst); Emit(RegOp.MovRef, dst, src); }
            else Emit(RegOp.Mov, dst, src);
        }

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
            if (_kind[p] == L) Move(Slot(p), (int)_val[p], _ref[p]);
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
                case T: if (Slot(p) != dst) Move(dst, Slot(p), _ref[p]); break;
                case L: Move(dst, (int)_val[p], _ref[p]); break;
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
            if (_refResults)
            {
                // Results of either class go down to the frame's first slots in
                // their own file; the return itself then carries nothing.
                int first0 = _h - r;
                for (int p = first0; p < _h; p++)
                    CopyOut(p, Slot(p));
                for (int k = 0; k < r; k++)
                    if (Slot(first0 + k) != k) Move(k, Slot(first0 + k), _resultTypes[k].IsRefType());
                EmitClear();
                Emit(RegOp.Ret0);
                return;
            }
            EmitClear();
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
                            ParamTypes = ft.ParameterTypes.Types,
                            ResultTypes = ft.ResultType.Types,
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
                            ParamTypes = ft.ParameterTypes.Types,
                            ResultTypes = ft.ResultType.Types,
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
                        SetClasses(f.Height, f.ParamTypes);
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
                        SetClasses(f.Height, f.ResultTypes);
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
                        bool isRef = _ref[_h - 2];
                        int rc = Reg(_h - 1);
                        int r2 = Reg(_h - 2);
                        int r1 = Reg(_h - 3);
                        _h -= 3;
                        int dst = isRef ? PushR() : PushT();
                        _prod[_h - 1] = Emit(isRef ? RegOp.SelectRef : RegOp.Select, dst, r1, r2, rc);
                        break;
                    }

                    case OpCode.LocalGet:
                        PushLocal(((InstLocalGet)inst).GetIndex());
                        break;

                    case OpCode.LocalSet:
                        SetLocal(((InstLocalSet)inst).GetIndex(), tee: false);
                        break;

                    case OpCode.LocalTee:
                        SetLocal(((InstLocalTee)inst).GetIndex(), tee: true);
                        break;

                    case OpCode.GlobalGet:
                    {
                        int gi = ((InstGlobalGet)inst).GetIndex();
                        bool isRef = _mod.Globals[gi].Type.ContentType.IsRefType();
                        int dst = isRef ? PushR() : PushT();
                        _prod[_h - 1] = Emit(isRef ? RegOp.GlobalGetRef : RegOp.GlobalGet, dst, imm: (ulong)gi);
                        break;
                    }

                    case OpCode.GlobalSet:
                    {
                        bool isRef = _ref[_h - 1];
                        int r = Reg(_h - 1);
                        _h--;
                        Emit(isRef ? RegOp.GlobalSetRef : RegOp.GlobalSet, r, imm: (ulong)((InstGlobalSet)inst).GetIndex());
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

                    case OpCode.RefNull:
                    {
                        int dst = PushR();
                        _prod[_h - 1] = Emit(RegOp.RefNull, dst, imm: (ulong)(uint)((InstRefNull)inst).Type);
                        break;
                    }

                    case OpCode.RefIsNull:
                    {
                        int r = Reg(_h - 1);
                        _h--;
                        int dst = PushT();
                        _prod[_h - 1] = Emit(RegOp.RefIsNull, dst, r);
                        break;
                    }

                    case OpCode.FB:
                        Gc(inst);
                        break;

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
                        Move(x, Slot(top), _refLocal[x]);
                    }
                    break;
                case L:
                    if ((int)_val[top] != x) Move(x, (int)_val[top], _refLocal[x]);
                    break;
                default:
                    Emit(RegOp.Const, x, imm: _val[top]);
                    break;
            }

            _h--;
            if (tee) PushLocal(x);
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
            for (int k = 0; k < r; k++) Push(T, 0, ft.ResultType.Types[k].IsRefType());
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

        // ------------------------------------------------------------------------
        // GC
        // ------------------------------------------------------------------------

        /// <summary>Offset of a field or element read from its 64-bit form: 0..6.</summary>
        private int GetForm(FieldType ft, PackedExt sx)
        {
            var st = ft.StorageType;
            if (st == ValType.I8) return sx == PackedExt.Signed ? 2 : 4;
            if (st == ValType.I16) return sx == PackedExt.Signed ? 3 : 5;
            var t = ft.UnpackType();
            if (t.IsRefType()) return 6;
            if (t == ValType.I64 || t == ValType.F64) return 0;
            if (t == ValType.I32 || t == ValType.F32) return 1;
            _failed = true;
            return 0;
        }

        /// <summary>Offset of a field or element write from its 64-bit form: 0..2.</summary>
        private int SetForm(FieldType ft)
        {
            var t = ft.UnpackType();
            if (t.IsRefType()) return 2;
            if (t == ValType.I64 || t == ValType.F64) return 0;
            if (t == ValType.I32 || t == ValType.F32) return 1;
            _failed = true;
            return 0;
        }

        private void Gc(InstructionBase inst)
        {
            var types = _mod.Instance.Types;
            switch (inst.Op.xFB)
            {
                case GcCode.StructNew:
                {
                    var x = ((InstStructNew)inst).X;
                    int n = ((StructType)types[x].Expansion).FieldTypes.Length;
                    MaterializeTop(n);
                    int first = _h - n;
                    _h = first;
                    int dst = PushR();
                    // The fields are read before the result is written to the first one's slot.
                    Emit(RegOp.StructNew, dst, Slot(first), imm: (ulong)(uint)x.Value);
                    break;
                }
                case GcCode.StructNewDefault:
                {
                    int dst = PushR();
                    _prod[_h - 1] = Emit(RegOp.StructNewDefault, dst, imm: (ulong)(uint)((InstStructNewDefault)inst).X.Value);
                    break;
                }
                case GcCode.StructGet:
                case GcCode.StructGetS:
                case GcCode.StructGetU:
                {
                    var sg = (InstStructGet)inst;
                    var ft = ((StructType)types[sg.X].Expansion).FieldTypes[sg.FieldIndex];
                    int form = GetForm(ft, sg.SignExtension);
                    int r = Reg(_h - 1);
                    _h--;
                    int dst = form == 6 ? PushR() : PushT();
                    _prod[_h - 1] = Emit((RegOp)((int)RegOp.StructGet64 + form), dst, r, imm: (ulong)(uint)sg.FieldIndex);
                    break;
                }
                case GcCode.StructSet:
                {
                    var ss = (InstStructSet)inst;
                    var ft = ((StructType)types[ss.X].Expansion).FieldTypes[(int)ss.Y.Value];
                    int form = SetForm(ft);
                    int v = Reg(_h - 1);
                    int r = Reg(_h - 2);
                    _h -= 2;
                    Emit((RegOp)((int)RegOp.StructSet64 + form), r, v, imm: (ulong)(uint)ss.Y.Value);
                    break;
                }
                case GcCode.ArrayNew:
                {
                    var x = ((InstArrayNew)inst).X;
                    MaterializeTop(2);
                    int first = _h - 2;
                    _h = first;
                    int dst = PushR();
                    Emit(RegOp.ArrayNew, dst, Slot(first), imm: (ulong)(uint)x.Value);
                    break;
                }
                case GcCode.ArrayNewDefault:
                {
                    int n = Reg(_h - 1);
                    _h--;
                    int dst = PushR();
                    _prod[_h - 1] = Emit(RegOp.ArrayNewDefault, dst, n, imm: (ulong)(uint)((InstArrayNewDefault)inst).X.Value);
                    break;
                }
                case GcCode.ArrayNewData:
                {
                    var nd = (InstArrayNewData)inst;
                    int n = Reg(_h - 1);
                    int s = Reg(_h - 2);
                    _h -= 2;
                    int dst = PushR();
                    _prod[_h - 1] = Emit(RegOp.ArrayNewData, dst, s, n,
                        imm: (ulong)(uint)nd.X.Value | (ulong)(uint)nd.Y.Value << 32);
                    break;
                }
                case GcCode.ArrayGet:
                case GcCode.ArrayGetS:
                case GcCode.ArrayGetU:
                {
                    var ag = (InstArrayGet)inst;
                    var ft = ((ArrayType)types[ag.X].Expansion).ElementType;
                    int form = GetForm(ft, ag.SignExtension);
                    int i = Reg(_h - 1);
                    int r = Reg(_h - 2);
                    _h -= 2;
                    int dst = form == 6 ? PushR() : PushT();
                    _prod[_h - 1] = Emit((RegOp)((int)RegOp.ArrayGet64 + form), dst, r, i);
                    break;
                }
                case GcCode.ArraySet:
                {
                    var ft = ((ArrayType)types[((InstArraySet)inst).X].Expansion).ElementType;
                    int form = SetForm(ft);
                    int v = Reg(_h - 1);
                    int i = Reg(_h - 2);
                    int r = Reg(_h - 3);
                    _h -= 3;
                    Emit((RegOp)((int)RegOp.ArraySet64 + form), r, i, v);
                    break;
                }
                case GcCode.ArrayLen:
                {
                    int r = Reg(_h - 1);
                    _h--;
                    int dst = PushT();
                    _prod[_h - 1] = Emit(RegOp.ArrayLen, dst, r);
                    break;
                }
                case GcCode.ArrayCopy:
                {
                    // dst, d, src, s, n
                    MaterializeTop(5);
                    _h -= 5;
                    Emit(RegOp.ArrayCopy, Slot(_h));
                    break;
                }
                case GcCode.ArrayInitData:
                {
                    // array, d, s, n
                    var id = (InstArrayInitData)inst;
                    MaterializeTop(4);
                    _h -= 4;
                    Emit(RegOp.ArrayInitData, Slot(_h), imm: (ulong)(uint)id.X.Value | (ulong)(uint)id.Y.Value << 32);
                    break;
                }
                default:
                    _failed = true;
                    break;
            }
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

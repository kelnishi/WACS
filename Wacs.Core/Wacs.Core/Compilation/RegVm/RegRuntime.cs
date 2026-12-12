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
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Compilation.RegVm
{
    /// <summary>
    /// A caller's state, saved while its callee runs.
    /// </summary>
    internal unsafe struct RegFrame
    {
        public RegFunction Fn;
        public ulong* Pc;
        public ulong* Fp;
    }

    /// <summary>
    /// What a module's register code needs at run time, resolved once: call targets by
    /// function index, globals by global index, memory 0 and the tables.
    /// </summary>
    internal sealed class RegModule
    {
        public readonly ModuleInstance Instance;

        /// <summary>Every function of the module's index space, imports included.</summary>
        public readonly IFunctionInstance[] Targets;

        /// <summary>
        /// Register code per function index. An entry stays null until the first call
        /// resolves it, and for good when the target runs elsewhere (a host function or
        /// a function left to the switch runtime).
        /// </summary>
        public readonly RegFunction?[] Funcs;

        public readonly GlobalInstance[] Globals;

        /// <summary>
        /// Number of tables. Table instances are looked up in the store on each
        /// indirect call instead of being cached here: the store replaces a table's
        /// instance when a write inside an instantiation transaction commits.
        /// </summary>
        public readonly int TableCount;
        public readonly MemoryInstance? Memory;

        /// <summary>
        /// False when memory 0 is shared or 64-bit addressed. The register interpreter
        /// caches memory 0's base and length across instructions and computes 32-bit
        /// effective addresses, so such a module runs on the switch runtime.
        /// </summary>
        public readonly bool MemoryEligible;

        /// <summary>
        /// Stands in as <c>ExecContext.Frame</c> while register code calls out, so a
        /// host function or a switch-runtime callee resolves the calling module.
        /// </summary>
        public readonly Frame BridgeFrame;

        public RegModule(Store store, ModuleInstance instance)
        {
            Instance = instance;

            var targets = new List<IFunctionInstance>();
            foreach (var addr in instance.FuncAddrs)
                targets.Add(store[addr]);
            Targets = targets.ToArray();
            Funcs = new RegFunction?[Targets.Length];

            Globals = new GlobalInstance[instance.GlobalAddrs.Count];
            for (int i = 0; i < Globals.Length; i++)
                Globals[i] = store[instance.GlobalAddrs[(GlobalIdx)i]];

            TableCount = instance.TableAddrs.Count;

            MemoryEligible = true;
            if (instance.MemAddrs.Count > 0)
            {
                Memory = store[instance.MemAddrs[(MemIdx)0]];
                var limits = Memory.Type.Limits;
                MemoryEligible = !limits.Shared && limits.AddressType == AddrType.I32;
            }

            BridgeFrame = new Frame { Module = instance };
        }
    }

    /// <summary>
    /// A function compiled to register code.
    ///
    /// <para>Code is a pinned array of 64-bit words, three per instruction: the opcode
    /// (or, in threaded code, the handler's entry point), four 16-bit register operands,
    /// and a 64-bit immediate. A <c>br_table</c> is followed by one extra word per
    /// label. Registers index the frame: parameters and locals first, operand slots
    /// after them.</para>
    /// </summary>
    internal sealed unsafe class RegFunction
    {
        public ulong* Code;
        public readonly int CodeWords;

        public readonly int ParamCount;
        /// <summary>Parameters plus declared locals.</summary>
        public readonly int LocalCount;
        /// <summary>Locals plus the deepest operand stack, in slots.</summary>
        public readonly int FrameSize;

        public readonly ValType[] ParamTypes;
        public readonly ValType[] ResultTypes;

        public readonly RegModule Mod;
        public readonly RegFunction?[] Funcs;
        public readonly GlobalInstance[] Globals;
        public readonly MemoryInstance? Memory;

        /// <summary>True when the first word of each instruction is a handler address.</summary>
        public readonly bool Threaded;

        /// <summary>True when the code reads or writes the reference file.</summary>
        public readonly bool UsesRefs;

        private readonly ulong[] _code;
#if !NET8_0_OR_GREATER
        private GCHandle _pin;
#endif

        public RegFunction(RegModule mod, FunctionType type, int localCount, int frameSize,
                           List<ulong> code, bool threaded, bool usesRefs = false)
        {
            UsesRefs = usesRefs;
            Mod = mod;
            Funcs = mod.Funcs;
            Globals = mod.Globals;
            Memory = mod.Memory;
            ParamTypes = type.ParameterTypes.Types;
            ResultTypes = type.ResultType.Types;
            ParamCount = ParamTypes.Length;
            LocalCount = localCount;
            FrameSize = frameSize;
            Threaded = threaded;
            CodeWords = code.Count;

#if NET8_0_OR_GREATER
            _code = GC.AllocateUninitializedArray<ulong>(code.Count, pinned: true);
            code.CopyTo(_code);
            Code = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_code));
#else
            _code = code.ToArray();
            _pin = GCHandle.Alloc(_code, GCHandleType.Pinned);
            Code = (ulong*)_pin.AddrOfPinnedObject();
#endif
        }

#if !NET8_0_OR_GREATER
        ~RegFunction()
        {
            if (_pin.IsAllocated) _pin.Free();
        }
#endif

        /// <summary>The code words, for tests and disassembly.</summary>
        public ReadOnlySpan<ulong> Words => _code;
    }

    /// <summary>
    /// Per-<see cref="ExecContext"/> state of the register interpreter: the register
    /// file every frame is carved from, and the stack of suspended callers.
    /// </summary>
    internal sealed unsafe class RegThread
    {
        public readonly ExecContext Ctx;
        public readonly RegFrame[] Frames;
        public int Sp;

        public readonly ulong* RegBase;
        public readonly ulong* RegEnd;
        /// <summary>First free slot. Kept current only around calls out of register code.</summary>
        public ulong* Top;

        public readonly bool Threaded;

        public void EnsureRefs()
        {
            Refs ??= new Value[(int)(RegEnd - RegBase)];
        }

        // Threaded dispatch keeps what the switch loop holds in locals here, because a
        // handler's only state is its four arguments.
        public int BaseSp;
        public RegFunction Fn = null!;
        public MemoryInstance? CurMem;
        public ulong MemLen;

        /// <summary>
        /// The reference file: one <see cref="Value"/> per register slot, at the same
        /// index. A reference lives here and never in the unmanaged file, which the
        /// collector does not scan. Allocated when the store's first function that uses
        /// references is compiled.
        /// </summary>
        public Value[]? Refs;

        /// <summary>
        /// Upper bound, as an index into <see cref="Refs"/>, of the slots that can hold
        /// a reference. Each function that uses references raises it on entry, so an
        /// unwinding trap knows how far to clear.
        /// </summary>
        public int RefHigh;

        public RegThread(ExecContext ctx)
        {
            Ctx = ctx;
            var attrs = ctx.Attributes;
            Frames = new RegFrame[Math.Max(attrs.MaxCallStack, 1)];
            int slots = Math.Max(attrs.RegisterFileSlots, 1024);
            RegBase = (ulong*)Marshal.AllocHGlobal((IntPtr)((long)slots * sizeof(ulong)));
            RegEnd = RegBase + slots;
            Top = RegBase;
            Threaded = RegRuntime.UseThreaded(attrs);
            var store = ctx.Store;
            lock (store.RegThreads)
            {
                store.RegThreads.Add(new WeakReference<RegThread>(this));
                if (store.RegRefCode) EnsureRefs();
            }
        }

        ~RegThread()
        {
            Marshal.FreeHGlobal((IntPtr)RegBase);
        }
    }

    /// <summary>
    /// Entry, exit and out-of-line paths of the register interpreter.
    /// </summary>
    internal static unsafe class RegRuntime
    {
        public static bool UseThreaded(RuntimeAttributes attrs)
        {
#if NET8_0_OR_GREATER
            return attrs.RegisterDispatch == RegisterDispatch.TailThreaded;
#else
            return false;
#endif
        }

        /// <summary>Slot <paramref name="r"/> of the frame at <paramref name="fp"/> in the reference file.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref Value Ref(RegThread th, ulong* fp, int r)
        {
#if NET8_0_OR_GREATER
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(th.Refs!), (nint)(fp - th.RegBase) + r);
#else
            return ref th.Refs![(int)(fp - th.RegBase) + r];
#endif
        }

        // ---- compilation ---------------------------------------------------------

        /// <summary>
        /// Returns the function's register code, compiling it on first use. Null when
        /// the function runs on the switch runtime.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static RegFunction? EnsureCompiled(ExecContext ctx, FunctionInstance func)
        {
            if (func.RegCompileState == 0)
                Compile(ctx, func);
            return func.RegCompiled;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Compile(ExecContext ctx, FunctionInstance func)
        {
            var mod = func.Module.RegModule ??= new RegModule(ctx.Store, func.Module);
            var compiled = RegCompiler.TryCompile(func, mod, UseThreaded(ctx.Attributes));
            if (compiled != null && compiled.UsesRefs)
                EnableRefs(ctx.Store);
            func.RegCompiled = compiled;
            func.RegCompileState = compiled != null ? (byte)1 : (byte)2;
            if (compiled != null)
            {
                // Record it under the module's own index so direct calls skip the
                // resolve path.
                int idx = (int)func.Index.Value;
                if ((uint)idx < (uint)mod.Funcs.Length && ReferenceEquals(mod.Targets[idx], func))
                    mod.Funcs[idx] = compiled;
            }
        }

        /// <summary>
        /// Gives every thread over the store a reference file, before the first function
        /// that needs one is published. Another thread can reach that function through a
        /// direct call, which checks nothing.
        /// </summary>
        private static void EnableRefs(Store store)
        {
            if (store.RegRefCode) return;
            lock (store.RegThreads)
            {
                store.RegRefCode = true;
                foreach (var weak in store.RegThreads)
                    if (weak.TryGetTarget(out var th)) th.EnsureRefs();
            }
        }

        // ---- entry ---------------------------------------------------------------

        /// <summary>
        /// Runs a register-compiled function whose arguments are on the operand stack,
        /// leaving its results there. Re-entrant: a nested entry takes its frame from
        /// above the frames already live in the register file.
        /// </summary>
        public static void Invoke(ExecContext ctx, RegFunction rf)
        {
            var th = ctx._regThread ??= new RegThread(ctx);

            ulong* fp = th.Top;
            if (fp + rf.FrameSize > th.RegEnd || th.Sp >= th.Frames.Length)
                ThrowExhausted();
            EnsureNativeStack();

            var opStack = ctx.OpStack;
            var ptypes = rf.ParamTypes;
            for (int i = ptypes.Length - 1; i >= 0; i--)
            {
                var v = opStack.PopAny();
                if (ptypes[i].IsRefType()) Ref(th, fp, i) = v;
                else fp[i] = Is64(ptypes[i]) ? v.Data.UInt64 : v.Data.UInt32;
            }
            for (int i = rf.ParamCount; i < rf.LocalCount; i++)
                fp[i] = 0;

            ulong* savedTop = th.Top;
            int savedSp = th.Sp;
            int savedBase = th.BaseSp;
            var savedFn = th.Fn;
            var savedMem = th.CurMem;
            ulong savedLen = th.MemLen;
            th.Top = fp + rf.FrameSize;
            th.BaseSp = savedSp;
            bool returned = false;
            try
            {
#if NET8_0_OR_GREATER
                if (rf.Threaded)
                    RegDispatcher.RunTail(th, rf, fp);
                else
#endif
                    RegDispatcher.RunSwitch(th, rf, fp);
                returned = true;
            }
            finally
            {
                // A frame clears its reference slots when it returns. Frames a trap
                // unwinds did not, so clear everything from this entry's frame up.
                int lo = (int)(fp - th.RegBase);
                if (th.RefHigh > lo)
                {
                    if (!returned) Array.Clear(th.Refs!, lo, th.RefHigh - lo);
                    th.RefHigh = lo;
                }
                th.Top = savedTop;
                th.Sp = savedSp;
                th.BaseSp = savedBase;
                th.Fn = savedFn;
                th.CurMem = savedMem;
                th.MemLen = savedLen;
            }

            var rtypes = rf.ResultTypes;
            for (int i = 0; i < rtypes.Length; i++)
            {
                if (rtypes[i].IsRefType())
                {
                    ref Value slot = ref Ref(th, fp, i);
                    opStack.PushValue(slot);
                    slot = default;
                }
                else Push(opStack, rtypes[i], fp[i]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Is64(ValType t) => t == ValType.I64 || t == ValType.F64;

        private static void Push(OpStack opStack, ValType type, ulong raw)
        {
            switch (type)
            {
                case ValType.I32: opStack.PushU32((uint)raw); break;
                case ValType.I64: opStack.PushU64(raw); break;
                case ValType.F32: opStack.PushF32(BitConverter.Int32BitsToSingle((int)raw)); break;
                case ValType.F64: opStack.PushF64(BitConverter.Int64BitsToDouble((long)raw)); break;
                default: throw new InvalidOperationException($"Register interpreter: unexpected type {type}");
            }
        }

        // ---- calls out of register code --------------------------------------------

        /// <summary>
        /// Slow path of a direct call whose target has no register code recorded.
        /// Returns the target's register code when it has some (recording it for the
        /// next call); otherwise performs the call through the operand stack and
        /// returns null.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static RegFunction? ResolveOrBridge(RegThread th, RegFunction fn, int funcIdx, ulong* args)
        {
            var mod = fn.Mod;
            var target = mod.Targets[funcIdx];
            if (target is FunctionInstance wasm)
            {
                var rf = EnsureCompiled(th.Ctx, wasm);
                if (rf != null)
                {
                    mod.Funcs[funcIdx] = rf;
                    return rf;
                }
            }
            Bridge(th, fn, target, args);
            return null;
        }

        /// <summary>
        /// Resolves a <c>call_indirect</c>: bounds, null and signature checks, then
        /// either the target's register code or a bridged call (null).
        /// <paramref name="imm"/> packs the type index (low half) and table index.
        /// </summary>
        public static RegFunction? ResolveIndirectOrBridge(RegThread th, RegFunction fn, ulong imm, uint idx, ulong* args)
        {
            var mod = fn.Mod;
            var types = mod.Instance.Types;
            var tab = th.Ctx.Store[mod.Instance.TableAddrs[(TableIdx)(uint)(imm >> 32)]];
            if (idx >= (uint)tab.Elements.Count)
                throw new TrapException($"call_indirect: undefined element ({idx} >= {tab.Elements.Count})");

            var reference = tab.Elements[(int)idx];
            if (reference.IsNullRef)
                throw new TrapException("call_indirect: null reference");

            var ftExpect = types[(TypeIdx)(uint)imm];
            var funcInst = th.Ctx.Store[reference.GetFuncAddr(types)];

            if (funcInst is FunctionInstance wasm)
            {
                if (!wasm.DefType.Matches(ftExpect, types))
                    throw new TrapException("call_indirect: indirect call type mismatch");
                if (!wasm.Type.Matches(ftExpect.Unroll.Body, types))
                    throw new TrapException("call_indirect: indirect call type mismatch");
                var rf = EnsureCompiled(th.Ctx, wasm);
                if (rf != null) return rf;
            }
            else if (!funcInst.Type.Matches(ftExpect.Unroll.Body, types))
            {
                throw new TrapException("call_indirect: indirect call type mismatch");
            }

            Bridge(th, fn, funcInst, args);
            return null;
        }

        /// <summary>
        /// Calls a host function or a switch-runtime function from register code.
        /// Arguments move from the register file to the operand stack and results move
        /// back into the same slots.
        /// </summary>
        private static void Bridge(RegThread th, RegFunction fn, IFunctionInstance target, ulong* args)
        {
            EnsureNativeStack();

            var ctx = th.Ctx;
            var opStack = ctx.OpStack;
            var type = target.Type;
            var ptypes = type.ParameterTypes.Types;
            for (int i = 0; i < ptypes.Length; i++)
            {
                if (ptypes[i].IsRefType())
                {
                    ref Value slot = ref Ref(th, args, i);
                    opStack.PushValue(slot);
                    slot = default;
                }
                else Push(opStack, ptypes[i], args[i]);
            }

            var savedFrame = ctx.Frame;
            ctx.Frame = fn.Mod.BridgeFrame;
            try
            {
                if (target is FunctionInstance wasm)
                    ControlHandlers.InvokeWasm(ctx, wasm);
                else
                    target.Invoke(ctx);
            }
            finally
            {
                ctx.Frame = savedFrame;
            }

            var rtypes = type.ResultType.Types;
            for (int i = rtypes.Length - 1; i >= 0; i--)
            {
                var v = opStack.PopAny();
                if (rtypes[i].IsRefType()) Ref(th, args, i) = v;
                else args[i] = Is64(rtypes[i]) ? v.Data.UInt64 : v.Data.UInt32;
            }
        }

        /// <summary>
        /// Register code calling switch code calling register code nests native frames.
        /// Turn a native stack about to run out into the interpreter's own exhaustion
        /// error while there is still room to raise it.
        /// </summary>
        private static void EnsureNativeStack()
        {
            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
            }
            catch (InsufficientExecutionStackException)
            {
                ThrowExhausted();
            }
        }

        // ---- memory --------------------------------------------------------------

        /// <summary>Base of the memory's bytes. Not dereferenced when the length is zero.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte MemRef(MemoryInstance? mem)
        {
            if (mem == null)
                return ref Unsafe.AsRef<byte>(null);
            if (mem.StorageMode == MemoryStorageMode.NativePointer)
                return ref Unsafe.AsRef<byte>(mem.NativeBase);
            return ref MemoryMarshal.GetReference(mem.Data.AsSpan());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong MemLen(MemoryInstance? mem) => mem == null ? 0UL : (ulong)mem.ByteLength;

        public static ulong MemoryGrow(MemoryInstance mem, uint pages)
        {
            long oldSize = mem.Size;
            return mem.Grow((int)pages) ? (ulong)(uint)oldSize : 0xFFFF_FFFFUL;
        }

        public static void MemoryCopy(MemoryInstance mem, uint d, uint s, uint n)
        {
            long len = (long)mem.ByteLength;
            if ((long)s + n > len || (long)d + n > len)
                throw new TrapException("memory.copy: out of bounds memory access");
            if (n == 0) return;
            mem.AsSpan((int)s, (int)n).CopyTo(mem.AsSpan((int)d, (int)n));
        }

        public static void MemoryFill(MemoryInstance mem, uint d, uint val, uint n)
        {
            if ((long)d + n > (long)mem.ByteLength)
                throw new TrapException("memory.fill: out of bounds memory access");
            if (n == 0) return;
            mem.AsSpan((int)d, (int)n).Fill((byte)val);
        }

        // ---- errors --------------------------------------------------------------

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowOutOfBounds(ulong ea, int width, ulong size)
            => throw new TrapException($"out of bounds memory access (ea={ea}, width={width}, size={size})");

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void ThrowExhausted()
            => throw new WasmRuntimeException("Runtime call stack exhausted");
    }
}

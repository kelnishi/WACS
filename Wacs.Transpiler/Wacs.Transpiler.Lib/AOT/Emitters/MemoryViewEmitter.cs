// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using WasmOpCode = Wacs.Core.OpCodes.OpCode;

namespace Wacs.Transpiler.AOT.Emitters
{
    internal sealed class MemoryViewEmitter
    {
        private static readonly MethodInfo Capture = typeof(MemoryViewHelpers).GetMethod(nameof(MemoryViewHelpers.Capture))!;
        private static readonly MethodInfo Verify = typeof(MemoryViewHelpers).GetMethod(nameof(MemoryViewHelpers.Verify))!;
        private static readonly MethodInfo Address = typeof(MemoryViewHelpers).GetMethod(nameof(MemoryViewHelpers.Address))!;
        private static readonly MethodInfo KeepAlive = typeof(GC).GetMethod(nameof(GC.KeepAlive))!;
        private readonly ILGenerator _il;
        private readonly MemoryViewPlan _plan;
        private readonly bool _verify;
        private readonly LocalBuilder _base, _length, _owner;

        internal MemoryViewEmitter(ILGenerator il, MemoryViewPlan plan, bool verify)
        {
            _il = il;
            _plan = plan;
            _verify = verify;
            _base = il.DeclareLocal(typeof(byte).MakeByRefType());
            _length = il.DeclareLocal(typeof(nuint));
            _owner = il.DeclareLocal(typeof(MemoryInstance));
        }

        internal static bool IsScalarAccess(InstructionBase inst) => inst switch
        {
            InstMemoryLoad load => load.MemIndex == 0 && (ulong)load.MemOffset <= uint.MaxValue
                && (byte)inst.Op.x00 >= 0x28 && (byte)inst.Op.x00 <= 0x35,
            InstMemoryStore store => store.MemIndex == 0 && (ulong)store.MemOffset <= uint.MaxValue
                && (byte)inst.Op.x00 >= 0x36 && (byte)inst.Op.x00 <= 0x3e,
            _ => false
        };

        internal bool TryEmit(InstructionBase inst)
        {
            if (!IsScalarAccess(inst)) return false;
            if (_plan.NeedsCapture(inst))
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloca, _owner);
                _il.Emit(OpCodes.Ldloca, _length);
                _il.Emit(OpCodes.Call, Capture);
                _il.Emit(OpCodes.Stloc, _base);
            }

            var op = inst.Op.x00;
            if (inst is InstMemoryLoad load)
            {
                EmitAddress(load.MemOffset, load.LoadWidth);
                var read = op switch
                {
                    WasmOpCode.I32Load8S or WasmOpCode.I64Load8S => OpCodes.Ldind_I1,
                    WasmOpCode.I32Load8U or WasmOpCode.I64Load8U => OpCodes.Ldind_U1,
                    WasmOpCode.I32Load16S or WasmOpCode.I64Load16S => OpCodes.Ldind_I2,
                    WasmOpCode.I32Load16U or WasmOpCode.I64Load16U => OpCodes.Ldind_U2,
                    WasmOpCode.I32Load or WasmOpCode.I64Load32S => OpCodes.Ldind_I4,
                    WasmOpCode.I64Load32U => OpCodes.Ldind_U4,
                    WasmOpCode.I64Load => OpCodes.Ldind_I8,
                    WasmOpCode.F32Load => OpCodes.Ldind_R4,
                    WasmOpCode.F64Load => OpCodes.Ldind_R8,
                    _ => throw new TranspilerException($"Unexpected scalar load {op}")
                };
                EmitUnaligned(read, load.LoadWidth);
                if (op is WasmOpCode.I64Load8S or WasmOpCode.I64Load16S or WasmOpCode.I64Load32S)
                    _il.Emit(OpCodes.Conv_I8);
                if (op is WasmOpCode.I64Load8U or WasmOpCode.I64Load16U or WasmOpCode.I64Load32U)
                    _il.Emit(OpCodes.Conv_U8);
            }
            else
            {
                var store = (InstMemoryStore)inst;
                var type = op switch
                {
                    WasmOpCode.F32Store => typeof(float),
                    WasmOpCode.F64Store => typeof(double),
                    WasmOpCode.I64Store or WasmOpCode.I64Store8 or WasmOpCode.I64Store16 or WasmOpCode.I64Store32 => typeof(long),
                    _ => typeof(int)
                };
                var value = _il.DeclareLocal(type);
                _il.Emit(OpCodes.Stloc, value);
                EmitAddress(store.MemOffset, store.StoreWidth);
                _il.Emit(OpCodes.Ldloc, value);
                if (type == typeof(long) && store.StoreWidth < 8) _il.Emit(OpCodes.Conv_I4);
                var write = op switch
                {
                    WasmOpCode.F32Store => OpCodes.Stind_R4,
                    WasmOpCode.F64Store => OpCodes.Stind_R8,
                    WasmOpCode.I64Store => OpCodes.Stind_I8,
                    WasmOpCode.I32Store8 or WasmOpCode.I64Store8 => OpCodes.Stind_I1,
                    WasmOpCode.I32Store16 or WasmOpCode.I64Store16 => OpCodes.Stind_I2,
                    _ => OpCodes.Stind_I4
                };
                EmitUnaligned(write, store.StoreWidth);
            }
            // An interior managed ref roots its array. A native byref does not
            // root its finalizable owner. KeepAlive is a JIT/NativeAOT intrinsic.
            _il.Emit(OpCodes.Ldloc, _owner);
            _il.Emit(OpCodes.Call, KeepAlive);
            return true;
        }

        private void EmitAddress(long offset, int width)
        {
            // The wasm32 address is already on the evaluation stack.
            if (_verify)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, _owner);
                _il.Emit(OpCodes.Ldloc, _base);
                _il.Emit(OpCodes.Ldloc, _length);
                _il.Emit(OpCodes.Call, Verify);
            }

            _il.Emit(OpCodes.Ldloc, _base);
            _il.Emit(OpCodes.Ldloc, _length);
            _il.Emit(OpCodes.Ldc_I4, unchecked((int)offset));
            _il.Emit(OpCodes.Ldc_I4, width);
            _il.Emit(OpCodes.Call, Address);
        }

        private void EmitUnaligned(OpCode op, int width)
        {
            if (width > 1) _il.Emit(OpCodes.Unaligned, (byte)1);
            _il.Emit(op);
        }
    }

    /// <summary>Runtime entry points used by emitted scalar memory accesses.</summary>
    public static class MemoryViewHelpers
    {
        /// <summary>Capture one backing and its length. Reacquire after a possible growth or rebind.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe ref byte Capture(ThinContext ctx, out MemoryInstance owner, out nuint length)
        {
            owner = ctx.Memories[0];
            if (owner.StorageMode == MemoryStorageMode.NativePointer)
            {
                length = owner.NativeSize;
                return ref Unsafe.AsRef<byte>(owner.NativeBase);
            }
            byte[] data = owner.Data;
            length = (nuint)data.Length;
            return ref MemoryMarshal.GetArrayDataReference(data);
        }

        /// <summary>Test-only check emitted before a cached access. Never dereferences the cached base.</summary>
        public static void Verify(ThinContext ctx, MemoryInstance owner, ref byte start, nuint length)
        {
            ref byte current = ref Capture(ctx, out var currentOwner, out var currentLength);
            if (!ReferenceEquals(owner, currentOwner) || !Unsafe.AreSame(ref start, ref current) || length != currentLength)
                throw new StaleMemoryViewException();
        }

        /// <summary>Check the entire scalar access before returning an interior reference.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref byte Address(int address, ref byte start, nuint length, uint offset, int width)
        {
            ulong index = (ulong)(uint)address + offset;
            if (index + (uint)(width - 1) >= (ulong)length)
                ThrowOutOfBounds();
            return ref Unsafe.Add(ref start, (nuint)index);
        }

        // Let the JIT recognize that this call never returns when it considers inlining.
        private static void ThrowOutOfBounds() => throw new TrapException("out of bounds memory access");
    }

    internal sealed class StaleMemoryViewException : InvalidOperationException
    {
        internal StaleMemoryViewException() : base("Cached linear-memory view no longer matches memory 0.") { }
    }
}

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
using System.Runtime.CompilerServices;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.GC;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Compilation.RegVm
{
    /// <summary>
    /// Bodies of the register interpreter's reference and GC ops. A reference is a
    /// <see cref="Value"/> in the thread's reference file; a numeric field or element
    /// is read from and written to the <see cref="Value"/> the object stores, so its
    /// type tag is the one the object was created with.
    /// </summary>
    internal static unsafe class RegGc
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Value Null(ValType type) => new Value(type);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Value Num(ValType type, ulong raw)
        {
            Value v = default;
            v.Type = type;
            v.Data.UInt64 = type == ValType.I64 || type == ValType.F64 ? raw : (uint)raw;
            v.Data.Set = true;
            return v;
        }

        /// <summary>Field <paramref name="i"/> of the struct <paramref name="r"/> refers to.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref Value Field(ref Value r, int i)
        {
            if (r.GcRef is StoreStruct s)
                return ref s.Fields[i];
            return ref ThrowNull("null structure reference");
        }

        /// <summary>Element <paramref name="i"/> of the array <paramref name="r"/> refers to.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ref Value Elem(ref Value r, uint i)
        {
            if (r.GcRef is StoreArray a)
            {
                var d = a.Elements;
                if (i < (uint)d.Length)
                    return ref d[i];
                return ref ThrowNull("out of bounds array access");
            }
            return ref ThrowNull("null array reference");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Len(ref Value r)
        {
            if (r.GcRef is StoreArray a)
                return a.Length;
            ThrowNull("null array reference");
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ref Value ThrowNull(string message) => throw new TrapException(message);

        /// <summary>Records that the frame at <paramref name="fp"/> can hold references.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Enter(RegThread th, RegFunction fn, ulong* fp)
        {
            int end = (int)(fp - th.RegBase) + fn.FrameSize;
            if (end > th.RefHigh) th.RefHigh = end;
        }

        public static void Clear(RegThread th, ulong* fp, int lo, int n)
        {
            if (n > 0)
                new Span<Value>(th.Refs, (int)(fp - th.RegBase) + lo, n).Clear();
        }

        private static StoreArray Array(ref Value r)
        {
            if (r.GcRef is StoreArray a) return a;
            throw new TrapException("null array reference");
        }

        public static void StructNew(RegThread th, RegFunction fn, ulong* fp, ulong w1, ulong imm)
        {
            var st = (StructType)fn.Mod.Instance.Types[(TypeIdx)(uint)imm].Expansion;
            var fts = st.FieldTypes;
            int first = (ushort)(w1 >> 16);
            var data = new Value[fts.Length];
            for (int i = 0; i < data.Length; i++)
            {
                var t = fts[i].UnpackType();
                data[i] = t.IsRefType() ? RegRuntime.Ref(th, fp, first + i) : Num(t, fp[first + i]);
            }
            var s = new StoreStruct(th.Ctx.Store.AddStruct(), st, data);
            RegRuntime.Ref(th, fp, (ushort)w1) = new Value(ValType.Ref | (ValType)(uint)imm, s);
        }

        public static Value StructNewDefault(RegThread th, RegFunction fn, ulong imm)
        {
            var st = (StructType)fn.Mod.Instance.Types[(TypeIdx)(uint)imm].Expansion;
            return new Value(ValType.Ref | (ValType)(uint)imm, new StoreStruct(th.Ctx.Store.AddStruct(), st));
        }

        public static void ArrayNew(RegThread th, RegFunction fn, ulong* fp, ulong w1, ulong imm)
        {
            var at = (ArrayType)fn.Mod.Instance.Types[(TypeIdx)(uint)imm].Expansion;
            int first = (ushort)(w1 >> 16);
            var t = at.ElementType.UnpackType();
            Value val = t.IsRefType() ? RegRuntime.Ref(th, fp, first) : Num(t, fp[first]);
            var a = new StoreArray(th.Ctx.Store.AddArray(), at, val, (int)fp[first + 1]);
            RegRuntime.Ref(th, fp, (ushort)w1) = new Value(ValType.Ref | (ValType)(uint)imm, a);
        }

        public static Value ArrayNewDefault(RegThread th, RegFunction fn, ulong imm, int n)
        {
            var at = (ArrayType)fn.Mod.Instance.Types[(TypeIdx)(uint)imm].Expansion;
            return new Value(ValType.Ref | (ValType)(uint)imm, new StoreArray(th.Ctx.Store.AddArray(), at, n));
        }

        public static Value ArrayNewData(RegThread th, RegFunction fn, ulong imm, uint s, uint n)
        {
            var inst = fn.Mod.Instance;
            var at = (ArrayType)inst.Types[(TypeIdx)(uint)imm].Expansion;
            var data = th.Ctx.Store[inst.DataAddrs[(DataIdx)(uint)(imm >> 32)]].Data;
            int z = at.ElementType.BitWidth().ByteSize();
            long end = (long)s + (long)n * z;
            if (end > data.Length)
                throw new TrapException("array.new_data: out of bounds memory access");
            var a = new StoreArray(th.Ctx.Store.AddArray(), at, data.AsSpan()[(int)s..(int)end], (int)n, z);
            return new Value(ValType.Ref | (ValType)(uint)imm, a);
        }

        // Operands at first..first+3: array, d, s, n.
        public static void ArrayInitData(RegThread th, RegFunction fn, ulong* fp, int first, ulong imm)
        {
            var inst = fn.Mod.Instance;
            var a = Array(ref RegRuntime.Ref(th, fp, first));
            var at = (ArrayType)inst.Types[(TypeIdx)(uint)imm].Expansion;
            var data = th.Ctx.Store[inst.DataAddrs[(DataIdx)(uint)(imm >> 32)]].Data;
            int z = at.ElementType.BitWidth().ByteSize();
            long d = (uint)fp[first + 1], s = (uint)fp[first + 2], n = (uint)fp[first + 3];
            if (d + n > a.Length)
                throw new TrapException("array.init_data: data length exceeds array bounds");
            long end = s + n * z;
            if (end > data.Length)
                throw new TrapException("array.init_data: array size exceeds data length");
            if (n == 0) return;
            a.Init((int)d, data.AsSpan()[(int)s..(int)end], (int)n, z);
        }

        // Operands at first..first+4: destination, d, source, s, n.
        public static void ArrayCopy(RegThread th, ulong* fp, int first)
        {
            var dst = Array(ref RegRuntime.Ref(th, fp, first));
            var src = Array(ref RegRuntime.Ref(th, fp, first + 2));
            long d = (uint)fp[first + 1], s = (uint)fp[first + 3], n = (uint)fp[first + 4];
            if (d + n > dst.Length)
                throw new TrapException("array.copy: destination overflow");
            if (s + n > src.Length)
                throw new TrapException("array.copy: source overflow");
            if (n == 0) return;
            src.Copy((int)s, dst, (int)d, (int)n);
        }
    }
}

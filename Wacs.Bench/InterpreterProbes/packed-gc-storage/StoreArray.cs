// Copyright 2024 Kelvin Nishikawa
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
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// A WebAssembly GC array. Scalar elements are stored at their own width in a
    /// CLR array of that type, which the collector does not scan; reference
    /// elements are stored as <see cref="Value"/>, which carries the reference and
    /// its type. The element kind is fixed when the array is created, and every
    /// conversion between a stored element and a <see cref="Value"/> is in this class.
    /// </summary>
    public class StoreArray : IGcRef
    {
        private enum Kind : byte { I8, I16, I32, I64, F32, F64, V128, Ref }

        // byte[], short[], int[], long[], float[], double[], V128[] or Value[], by _kind.
        private readonly Array _data;
        private readonly Kind _kind;

        private StoreArray(ArrayIdx storeIndex, ArrayType def, int n, bool nullRefs)
        {
            ArrayIndex = storeIndex;
            _kind = def.ElementType.StorageType switch
            {
                ValType.I8 => Kind.I8,
                ValType.I16 => Kind.I16,
                ValType.I32 => Kind.I32,
                ValType.I64 => Kind.I64,
                ValType.F32 => Kind.F32,
                ValType.F64 => Kind.F64,
                ValType.V128 => Kind.V128,
                _ => Kind.Ref,
            };
            switch (_kind)
            {
                case Kind.I8: _data = new byte[n]; break;
                case Kind.I16: _data = new short[n]; break;
                case Kind.I32: _data = new int[n]; break;
                case Kind.I64: _data = new long[n]; break;
                case Kind.F32: _data = new float[n]; break;
                case Kind.F64: _data = new double[n]; break;
                case Kind.V128: _data = new V128[n]; break;
                default:
                    var refs = new Value[n];
                    if (nullRefs)
                        Array.Fill(refs, new Value(def.ElementType.StorageType));
                    _data = refs;
                    break;
            }
        }

        //Fill values
        public StoreArray(ArrayIdx storeIndex, ArrayType def, Value elementVals, int n)
            : this(storeIndex, def, n, nullRefs: false) => Fill(elementVals, 0, n);

        //Default values
        public StoreArray(ArrayIdx storeIndex, ArrayType def, int n)
            : this(storeIndex, def, n, nullRefs: true) { }

        //Fixed values
        public StoreArray(ArrayIdx storeIndex, ArrayType def, ref Stack<Value> values)
            : this(storeIndex, def, values.Count, nullRefs: false)
        {
            int i = 0;
            foreach (var value in values)
                this[i++] = value;
        }

        //Data values
        public StoreArray(ArrayIdx storeIndex, ArrayType def, ReadOnlySpan<byte> data, int n, int stride)
            : this(storeIndex, def, n, nullRefs: false) => Init(0, data, n, stride);

        //Element values
        public StoreArray(ArrayIdx storeIndex, ArrayType def, List<Value> values)
            : this(storeIndex, def, values.Count, nullRefs: false) => Init(0, values, values.Count);

        public ArrayIdx ArrayIndex { get; }

        public int Length => _data.Length;

        public RefIdx StoreIndex => ArrayIndex;

        // _kind names the element type of _data, so the cast needs no check.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private T[] As<T>() => Unsafe.As<T[]>(_data);

        /// <summary>
        /// An element as a <see cref="Value"/>. Packed elements are sign-extended.
        /// </summary>
        public Value this[int index]
        {
            // References and i32 are the common element types, so they are tested first.
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _kind == Kind.Ref ? As<Value>()[index]
                : _kind == Kind.I32 ? new Value(As<int>()[index])
                : GetScalar(index);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                if (_kind == Kind.Ref) As<Value>()[index] = value;
                else if (_kind == Kind.I32) As<int>()[index] = value.Data.Int32;
                else SetScalar(index, value);
            }
        }

        private Value GetScalar(int index) => _kind switch
        {
            Kind.I8 => new Value((int)(sbyte)As<byte>()[index]),
            Kind.I16 => new Value((int)As<short>()[index]),
            Kind.I32 => new Value(As<int>()[index]),
            Kind.I64 => new Value(As<long>()[index]),
            Kind.F32 => new Value(As<float>()[index]),
            Kind.F64 => new Value(As<double>()[index]),
            _ => new Value(As<V128>()[index]),
        };

        private void SetScalar(int index, Value value)
        {
            switch (_kind)
            {
                case Kind.I8: As<byte>()[index] = (byte)value.Data.Int32; break;
                case Kind.I16: As<short>()[index] = (short)value.Data.Int32; break;
                case Kind.I32: As<int>()[index] = value.Data.Int32; break;
                case Kind.I64: As<long>()[index] = value.Data.Int64; break;
                case Kind.F32: As<float>()[index] = value.Data.Float32; break;
                case Kind.F64: As<double>()[index] = value.Data.Float64; break;
                default: As<V128>()[index] = (V128)value; break;
            }
        }

        /// <summary>
        /// An i8, i16 or i32 element as an i32, extended as array.get_s and array.get_u name.
        /// </summary>
        public int GetInt32(int index, PackedExt sx) => _kind switch
        {
            Kind.I8 => sx == PackedExt.Unsigned ? As<byte>()[index] : (sbyte)As<byte>()[index],
            Kind.I16 => sx == PackedExt.Unsigned ? (ushort)As<short>()[index] : As<short>()[index],
            _ => As<int>()[index],
        };

        public void Fill(Value val, int offset, int count)
        {
            switch (_kind)
            {
                case Kind.I8: As<byte>().AsSpan(offset, count).Fill((byte)val.Data.Int32); break;
                case Kind.I16: As<short>().AsSpan(offset, count).Fill((short)val.Data.Int32); break;
                case Kind.I32: As<int>().AsSpan(offset, count).Fill(val.Data.Int32); break;
                case Kind.I64: As<long>().AsSpan(offset, count).Fill(val.Data.Int64); break;
                case Kind.F32: As<float>().AsSpan(offset, count).Fill(val.Data.Float32); break;
                case Kind.F64: As<double>().AsSpan(offset, count).Fill(val.Data.Float64); break;
                case Kind.V128: As<V128>().AsSpan(offset, count).Fill((V128)val); break;
                default: As<Value>().AsSpan(offset, count).Fill(val); break;
            }
        }

        //Copy this array to a destination array of the same element type
        public void Copy(int srcOffset, StoreArray dst, int dstOffset, int count) =>
            Array.Copy(_data, srcOffset, dst._data, dstOffset, count);

        //Scalar elements from the bytes of a data segment, which are little-endian
        public void Init(int offset, ReadOnlySpan<byte> data, int n, int stride)
        {
            var dest = _kind switch
            {
                Kind.I8 => As<byte>().AsSpan(offset, n),
                Kind.I16 => MemoryMarshal.AsBytes(As<short>().AsSpan(offset, n)),
                Kind.I32 => MemoryMarshal.AsBytes(As<int>().AsSpan(offset, n)),
                Kind.I64 => MemoryMarshal.AsBytes(As<long>().AsSpan(offset, n)),
                Kind.F32 => MemoryMarshal.AsBytes(As<float>().AsSpan(offset, n)),
                Kind.F64 => MemoryMarshal.AsBytes(As<double>().AsSpan(offset, n)),
                Kind.V128 => MemoryMarshal.AsBytes(As<V128>().AsSpan(offset, n)),
                _ => throw new InvalidOperationException("A reference array has no data-segment form."),
            };
            data.Slice(0, n * stride).CopyTo(dest);
        }

        public void Init(int offset, List<Value> elems, int n) =>
            elems.CopyTo(0, As<Value>(), offset, n);

        /// <summary>
        /// The UTF-16 code units of elements [start, start + length) as a string.
        /// </summary>
        public string ToUtf16String(int start, int length)
        {
            if (_kind == Kind.I16)
                return new string(MemoryMarshal.Cast<short, char>(As<short>().AsSpan(start, length)));
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = (char)this[start + i].Data.Int32;
            return new string(chars);
        }

        /// <summary>
        /// Writes the UTF-16 code units of a string to the elements from start.
        /// </summary>
        public void SetUtf16(int start, string s)
        {
            if (_kind == Kind.I16)
            {
                s.AsSpan().CopyTo(MemoryMarshal.Cast<short, char>(As<short>().AsSpan(start, s.Length)));
                return;
            }
            for (int i = 0; i < s.Length; i++)
                this[start + i] = new Value((int)s[i]);
        }
    }
}

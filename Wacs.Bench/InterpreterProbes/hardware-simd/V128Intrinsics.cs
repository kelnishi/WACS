// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Wacs.Core.Runtime;

namespace Wacs.Core.Instructions.Numeric
{
    /// <summary>
    /// Views of a <see cref="V128"/> as a hardware vector, and the vector
    /// operations that take more than one call to express.
    /// </summary>
    internal static class V128Intrinsics
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<T> As<T>(V128 v) where T : struct => Unsafe.As<V128, Vector128<T>>(ref v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V128 From<T>(Vector128<T> v) where T : struct => Unsafe.As<Vector128<T>, V128>(ref v);

        // i8x16.narrow_i16x8_u: each signed 16-bit lane saturated to [0, 255].
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V128 NarrowUnsigned(V128 low, V128 high)
        {
            var max = Vector128.Create((short)255);
            var a = Vector128.Min(Vector128.Max(As<short>(low), Vector128<short>.Zero), max);
            var b = Vector128.Min(Vector128.Max(As<short>(high), Vector128<short>.Zero), max);
            return From(Vector128.Narrow(a.AsUInt16(), b.AsUInt16()));
        }
    }
}
#endif

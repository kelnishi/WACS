// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Buffers;
using System.Text;
using Wacs.Core.Runtime;
using Xunit;

namespace Wacs.Compilation.Test
{
    /// <summary>
    /// A tail call on the switch runtime replaces the current frame in place. Each
    /// frame's locals array is rented from <see cref="ArrayPool{T}"/>, so the replaced
    /// frame's array has to go back exactly once and the callee's has to go back when
    /// the callee leaves, whether by returning or by unwinding.
    /// </summary>
    public class SwitchTailCallTests
    {
        // Large enough that one array per call that never returns to the pool shows up
        // plainly in the allocation count: 2,000 locals is a 2,048-element rental. The
        // validator allows a function 2,048 locals.
        private const int LocalCount = 2000;
        private const int Calls = 200;

        private static string Module()
        {
            var locals = new StringBuilder("(local");
            for (int i = 0; i < LocalCount; i++) locals.Append(" i64");
            locals.Append(')');

            return $@"(module
  (tag $e)
  (func $leaf (param i32) (result i32) {locals}
    local.get 0 i32.const 1 i32.add)
  (func $thrower (param i32) (result i32) {locals}
    throw $e)
  (func $mid (param i32) (result i32) {locals}
    local.get 0 return_call $leaf)
  (func $mid_throw (param i32) (result i32) {locals}
    local.get 0 return_call $thrower)
  (func (export ""returns"") (param i32) (result i32)
    local.get 0 call $mid)
  (func (export ""unwinds"") (param i32) (result i32)
    (block $h
      (try_table (catch_all $h)
        (return (call $mid_throw (local.get 0)))))
    i32.const -1))";
        }

        private static void AssertPoolIsSound(string export, int arg, int expected)
        {
            var env = new DiffEnv(EngineMode.Switch);
            env.Load("m", Module());

            // Fill the pool's slots for this size before measuring.
            for (int i = 0; i < 8; i++)
                Assert.Equal(expected, (int)env.Invoke("m", export, arg)[0]);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
                Assert.Equal(expected, (int)env.Invoke("m", export, arg)[0]);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            // One leaked rental per call is about 64 KiB, 12 MiB over the loop.
            Assert.True(allocated < 2 * 1024 * 1024,
                $"{export}: {allocated:N0} bytes allocated over {Calls} calls; a locals array is not going back to the pool");

            // An array returned twice is handed out twice.
            var a = ArrayPool<Value>.Shared.Rent(LocalCount);
            var b = ArrayPool<Value>.Shared.Rent(LocalCount);
            var c = ArrayPool<Value>.Shared.Rent(LocalCount);
            try
            {
                Assert.NotSame(a, b);
                Assert.NotSame(a, c);
                Assert.NotSame(b, c);
            }
            finally
            {
                ArrayPool<Value>.Shared.Return(a, clearArray: true);
                ArrayPool<Value>.Shared.Return(b, clearArray: true);
                ArrayPool<Value>.Shared.Return(c, clearArray: true);
            }
        }

        [Fact]
        public void Tail_call_below_entry_depth_returns_each_locals_array_once()
            => AssertPoolIsSound("returns", 41, 42);

        [Fact]
        public void Tail_call_below_entry_depth_returns_each_locals_array_once_when_unwinding()
            => AssertPoolIsSound("unwinds", 41, -1);
    }
}

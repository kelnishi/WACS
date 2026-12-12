// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Reflection;
using Wacs.Core.Runtime;
using Xunit;

namespace Wacs.Compilation.Test
{
    /// <summary>
    /// Reference-typed code in the register interpreter. The value cases are built so
    /// that a reference read from the wrong slot, or from a slot a frame should have
    /// cleared, changes the result.
    /// </summary>
    public class RegGcTests
    {
        private const string EdgeWat = @"(module
  (type $s (struct (field $v (mut i32)) (field $next (mut (ref null $s)))))
  (type $p (struct (field $a (mut i8)) (field $b (mut i16)) (field $c (mut i64)) (field $d (mut f64))))
  (type $ai8 (array (mut i8)))
  (type $ai64 (array (mut i64)))
  (type $af32 (array (mut f32)))
  (type $ar (array (mut (ref null $s))))
  (type $pick (func (param (ref null $s)) (param (ref null $s)) (result (ref null $s))))
  (type $mv (func (param i32) (result i32 (ref null $s) i64)))

  (data $bytes ""\01\02\03\04\05\06\07\08\f0\ff"")
  (global $g (mut (ref null $s)) (ref.null $s))
  (global $h (mut (ref null $s)) (ref.null $s))
  (table $t 2 funcref)
  (elem (i32.const 0) $first $second)

  (func $mk (param $v i32) (result (ref null $s))
    (struct.new $s (local.get $v) (ref.null $s)))

  (func $first (type $pick) (local.get 0))
  (func $second (type $pick) (local.get 1))

  ;; A reference chosen by if/else, then read.
  (func (export ""join_if"") (result i32)
    (local $i i32) (local $acc i32)
    (loop $l
      (local.set $acc (i32.add (local.get $acc)
        (struct.get $s $v
          (if (result (ref null $s)) (i32.and (local.get $i) (i32.const 1))
            (then (call $mk (i32.mul (local.get $i) (i32.const 3))))
            (else (call $mk (i32.add (local.get $i) (i32.const 7))))))))
      (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 100))))
    (local.get $acc))

  ;; A reference carried out of nested blocks by br_table.
  (func $sel3 (param $k i32) (result (ref null $s))
    (block $out (result (ref null $s))
      (block $b2 (result (ref null $s))
        (block $b1 (result (ref null $s))
          (call $mk (i32.add (local.get $k) (i32.const 100)))
          (br_table $b1 $b2 $out (local.get $k)))
        (drop)
        (br $out (call $mk (i32.const 11))))
      (drop)
      (call $mk (i32.const 22))))
  (func (export ""join_br_table"") (result i32)
    (i32.add (i32.add
      (struct.get $s $v (call $sel3 (i32.const 0)))
      (i32.mul (struct.get $s $v (call $sel3 (i32.const 1))) (i32.const 100)))
      (i32.mul (struct.get $s $v (call $sel3 (i32.const 5))) (i32.const 10000))))

  (func (export ""select_ref"") (result i32)
    (local $a (ref null $s)) (local $b (ref null $s))
    (local.set $a (call $mk (i32.const 5)))
    (local.set $b (call $mk (i32.const 9)))
    (i32.add
      (struct.get $s $v (select (result (ref null $s)) (local.get $a) (local.get $b) (i32.const 1)))
      (i32.mul (i32.const 10)
        (struct.get $s $v (select (result (ref null $s)) (local.get $a) (local.get $b) (i32.const 0))))))

  ;; Results of both classes in one return.
  (func $three (type $mv)
    (i32.add (local.get 0) (i32.const 1))
    (call $mk (i32.mul (local.get 0) (i32.const 2)))
    (i64.const 0x100000003))
  (func (export ""multi_value"") (result i32)
    (local $r (ref null $s)) (local $w i64) (local $n i32)
    (call $three (i32.const 20))
    (local.set $w) (local.set $r) (local.set $n)
    (i32.add (i32.add (local.get $n) (struct.get $s $v (local.get $r)))
             (i32.wrap_i64 (i64.add (local.get $w) (i64.shr_u (local.get $w) (i64.const 32))))))

  ;; local.get of a reference is an alias until the local is overwritten.
  (func (export ""alias"") (result i32)
    (local $a (ref null $s))
    (local.set $a (call $mk (i32.const 3)))
    (local.get $a)
    (local.set $a (call $mk (i32.const 40)))
    (struct.get $s $v)
    (i32.add (struct.get $s $v (local.get $a))))

  (func (export ""tee"") (result i32)
    (local $a (ref null $s)) (local $b (ref null $s))
    (struct.set $s $next (local.tee $a (call $mk (i32.const 1))) (local.tee $b (call $mk (i32.const 2))))
    (i32.add (struct.get $s $v (struct.get $s $next (local.get $a)))
             (i32.mul (i32.const 10) (struct.get $s $v (local.get $b)))))

  (func (export ""globals"") (result i32)
    (local $t (ref null $s))
    (global.set $g (call $mk (i32.const 6)))
    (global.set $h (call $mk (i32.const 70)))
    (local.set $t (global.get $g))
    (global.set $g (global.get $h))
    (global.set $h (local.get $t))
    (i32.sub (struct.get $s $v (global.get $g)) (struct.get $s $v (global.get $h))))

  ;; A list built and walked through reference fields.
  (func (export ""list"") (result i32)
    (local $head (ref null $s)) (local $n (ref null $s)) (local $i i32) (local $sum i32)
    (loop $l
      (local.set $n (call $mk (local.get $i)))
      (struct.set $s $next (local.get $n) (local.get $head))
      (local.set $head (local.get $n))
      (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (i32.const 1000))))
    (block $done
      (loop $w
        (br_if $done (ref.is_null (local.get $head)))
        (local.set $sum (i32.add (local.get $sum) (struct.get $s $v (local.get $head))))
        (local.set $head (struct.get $s $next (local.get $head)))
        (br $w)))
    (local.get $sum))

  ;; Packed and wide fields: each write wraps, each read extends as asked.
  (func (export ""packed"") (result i32)
    (local $x (ref null $p))
    (local.set $x (struct.new $p (i32.const 0x1ff) (i32.const 0x18000) (i64.const -5) (f64.const 2.5)))
    (struct.set $p $a (local.get $x) (i32.const 0x2f0))
    (i32.add (i32.add (i32.add
      (struct.get_s $p $a (local.get $x))
      (i32.mul (struct.get_u $p $a (local.get $x)) (i32.const 3)))
      (i32.add (struct.get_s $p $b (local.get $x)) (struct.get_u $p $b (local.get $x))))
      (i32.add (i32.wrap_i64 (struct.get $p $c (local.get $x)))
               (i32.trunc_f64_s (f64.mul (struct.get $p $d (local.get $x)) (f64.const 4))))))

  (func (export ""defaults"") (result i32)
    (local $x (ref null $p)) (local $y (ref null $s))
    (local.set $x (struct.new_default $p))
    (local.set $y (struct.new_default $s))
    (i32.add (i32.add (struct.get_u $p $a (local.get $x)) (i32.wrap_i64 (struct.get $p $c (local.get $x))))
             (i32.add (struct.get $s $v (local.get $y)) (ref.is_null (struct.get $s $next (local.get $y))))))

  (func (export ""arrays"") (result i32)
    (local $a (ref null $ai64)) (local $f (ref null $af32)) (local $r (ref null $ar)) (local $i i32) (local $acc i32)
    (local.set $a (array.new $ai64 (i64.const 0x7fffffff00000001) (i32.const 8)))
    (local.set $f (array.new_default $af32 (i32.const 4)))
    (local.set $r (array.new $ar (call $mk (i32.const 4)) (i32.const 5)))
    (array.set $ai64 (local.get $a) (i32.const 3) (i64.const -2))
    (array.set $af32 (local.get $f) (i32.const 1) (f32.const 1.5))
    (array.set $ar (local.get $r) (i32.const 2) (call $mk (i32.const 50)))
    (loop $l
      (local.set $acc (i32.add (local.get $acc) (struct.get $s $v (array.get $ar (local.get $r) (local.get $i)))))
      (br_if $l (i32.lt_u (local.tee $i (i32.add (local.get $i) (i32.const 1))) (array.len (local.get $r)))))
    (i32.add (i32.add (local.get $acc)
      (i32.wrap_i64 (i64.add (array.get $ai64 (local.get $a) (i32.const 3))
                             (i64.shr_u (array.get $ai64 (local.get $a) (i32.const 0)) (i64.const 32)))))
      (i32.trunc_f32_s (f32.mul (array.get $af32 (local.get $f) (i32.const 1)) (f32.const 8)))))

  (func (export ""array_data"") (result i32)
    (local $a (ref null $ai8)) (local $b (ref null $ai8))
    (local.set $a (array.new_data $ai8 $bytes (i32.const 2) (i32.const 8)))
    (local.set $b (array.new_default $ai8 (i32.const 12)))
    (array.init_data $ai8 $bytes (local.get $b) (i32.const 1) (i32.const 0) (i32.const 10))
    (array.copy $ai8 $ai8 (local.get $b) (i32.const 3) (local.get $b) (i32.const 1) (i32.const 6))
    (array.copy $ai8 $ai8 (local.get $b) (i32.const 0) (local.get $a) (i32.const 6) (i32.const 2))
    (i32.add (i32.add
      (i32.mul (array.get_s $ai8 (local.get $a) (i32.const 6)) (i32.const 7))
      (array.get_u $ai8 (local.get $a) (i32.const 7)))
      (i32.add (i32.add (array.get_u $ai8 (local.get $b) (i32.const 0)) (array.get_u $ai8 (local.get $b) (i32.const 4)))
               (i32.mul (array.get_u $ai8 (local.get $b) (i32.const 8)) (i32.const 1000)))))

  ;; $swrt uses ref.eq and array.fill, which the register compiler does not cover, so
  ;; it runs on the switch runtime and references cross between the two both ways.
  (func $swrt (param $a (ref null $s)) (param $b (ref null $s)) (param $r (ref null $ar)) (result (ref null $s))
    (array.fill $ar (local.get $r) (i32.const 0) (local.get $b) (i32.const 2))
    (if (result (ref null $s)) (ref.eq (local.get $a) (local.get $b))
      (then (call $mk (i32.const -1)))
      (else (call $first (array.get $ar (local.get $r) (i32.const 1)) (local.get $a)))))
  (func (export ""bridge"") (result i32)
    (local $a (ref null $s)) (local $b (ref null $s)) (local $r (ref null $ar))
    (local.set $a (call $mk (i32.const 8)))
    (local.set $b (call $mk (i32.const 900)))
    (local.set $r (array.new_default $ar (i32.const 3)))
    (i32.add (i32.add
      (struct.get $s $v (call $swrt (local.get $a) (local.get $b) (local.get $r)))
      (struct.get $s $v (call $swrt (local.get $a) (local.get $a) (local.get $r))))
      (i32.add (struct.get $s $v (array.get $ar (local.get $r) (i32.const 0)))
               (ref.is_null (array.get $ar (local.get $r) (i32.const 2))))))

  (func (export ""indirect"") (result i32)
    (local $a (ref null $s)) (local $b (ref null $s))
    (local.set $a (call $mk (i32.const 2)))
    (local.set $b (call $mk (i32.const 30)))
    (i32.add
      (struct.get $s $v (call_indirect $t (type $pick) (local.get $a) (local.get $b) (i32.const 0)))
      (struct.get $s $v (call_indirect $t (type $pick) (local.get $a) (local.get $b) (i32.const 1)))))

  ;; A return compiled before the function's first reference temporary.
  (func $early (param $n i32) (result i32)
    (local $i i32)
    (loop $l
      (if (i32.ge_u (local.get $i) (local.get $n)) (then (return (local.get $i))))
      (drop (call $mk (local.get $i)))
      (local.set $i (i32.add (local.get $i) (i32.const 1)))
      (br $l))
    (unreachable))
  (func (export ""early_return"") (result i32) (call $early (i32.const 17)))

  (func $depth (param $n i32) (param $r (ref null $s)) (result i32)
    (if (result i32) (i32.eqz (local.get $n))
      (then (struct.get $s $v (local.get $r)))
      (else (i32.add (struct.get $s $v (local.get $r))
                     (call $depth (i32.sub (local.get $n) (i32.const 1)) (call $mk (local.get $n)))))))
  (func (export ""recursion"") (result i32) (call $depth (i32.const 2000) (call $mk (i32.const 1))))

  (func (export ""trap_null_struct"") (result i32)
    (local $a (ref null $s))
    (struct.get $s $v (local.get $a)))
  (func (export ""trap_null_array"") (result i32)
    (local $a (ref null $ai8))
    (array.len (local.get $a)))
  (func (export ""trap_bounds"") (result i32)
    (array.get_u $ai8 (array.new_default $ai8 (i32.const 4)) (i32.const 4)))
  (func (export ""trap_bounds_set"") (result i32)
    (array.set $ai8 (array.new_default $ai8 (i32.const 4)) (i32.const -1) (i32.const 1))
    (i32.const 0))
  (func (export ""trap_copy"") (result i32)
    (local $a (ref null $ai8))
    (local.set $a (array.new_default $ai8 (i32.const 4)))
    (array.copy $ai8 $ai8 (local.get $a) (i32.const 2) (local.get $a) (i32.const 0) (i32.const 3))
    (i32.const 0))
)";

        private static readonly string[] ValueCases =
        {
            "join_if", "join_br_table", "select_ref", "multi_value", "alias", "tee", "globals", "list",
            "packed", "defaults", "arrays", "array_data", "bridge", "indirect", "early_return", "recursion",
        };

        private static readonly string[] TrapCases =
        {
            "trap_null_struct", "trap_null_array", "trap_bounds", "trap_bounds_set", "trap_copy",
        };

        [Fact]
        public void Reference_code_agrees_with_the_switch_runtime()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("m", EdgeWat);
                foreach (var f in ValueCases) env.Call("m", f);
                foreach (var f in TrapCases) env.Call("m", f);
                // Again after the traps: an unwound frame must leave nothing behind.
                foreach (var f in ValueCases) env.Call("m", f);
            });
            for (int i = 0; i < ValueCases.Length; i++)
            {
                Assert.DoesNotContain("EXC", log[i]);
                Assert.Equal(log[i], log[ValueCases.Length + TrapCases.Length + i]);
            }
            for (int i = 0; i < TrapCases.Length; i++)
                Assert.Contains("TrapException", log[ValueCases.Length + i]);
        }

        [Fact]
        public void Reference_code_is_register_compiled()
        {
            RegDiff.RunEach(env =>
            {
                env.Load("m", EdgeWat);
                foreach (var f in ValueCases) env.Call("m", f);
                foreach (var f in ValueCases) env.ExpectReg("m", f, true);
            });
        }

        private const string UnwindWat = @"(module
  (type $s (struct (field $v (mut i32)) (field $next (mut (ref null $s)))))
  (func $mk (param i32) (result (ref null $s))
    (struct.new $s (local.get 0) (ref.null $s)))
  ;; Holds a reference in every frame, then reads through null at the bottom.
  (func $down (param $n i32) (param $keep (ref null $s)) (result i32)
    (local $mine (ref null $s))
    (local.set $mine (call $mk (local.get $n)))
    (if (result i32) (i32.eqz (local.get $n))
      (then (struct.get $s $v (ref.null $s)))
      (else (i32.add (struct.get $s $v (local.get $mine))
                     (call $down (i32.sub (local.get $n) (i32.const 1)) (local.get $mine))))))
  (func (export ""trap_deep"") (result i32)
    (call $down (i32.const 300) (call $mk (i32.const 1))))
  (func (export ""ok"") (result i32)
    (struct.get $s $v (call $mk (i32.const 9)))))";

        [Fact]
        public void A_trap_clears_the_reference_slots_of_the_frames_it_unwinds()
        {
            RegDiff.RunEach(env =>
            {
                if (!env.IsReg) return;
                env.Load("m", UnwindWat);
                Assert.Contains("TrapException", env.Call("m", "trap_deep"));

                var ctx = (ExecContext)typeof(WasmRuntime)
                    .GetField("Context", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(env.Runtime)!;
                var th = ctx._regThread!;
                Assert.Equal(0, th.RefHigh);
                Assert.NotNull(th.Refs);
                foreach (var v in th.Refs!)
                    Assert.Null(v.GcRef);

                Assert.Equal("[i32:9]", env.Call("m", "ok").Replace(" ", ""));
            });
        }

        [Fact]
        public void A_thread_made_before_any_reference_code_gets_a_reference_file()
        {
            RegDiff.RunEach(env =>
            {
                if (!env.IsReg) return;
                // The numeric module runs first, so the thread exists without a reference file.
                env.Load("n", @"(module (func (export ""one"") (result i32) i32.const 1))");
                env.Call("n", "one");
                env.Load("m", UnwindWat);
                Assert.DoesNotContain("EXC", env.Call("m", "ok"));
                env.ExpectReg("m", "ok", true);
            });
        }
    }
}

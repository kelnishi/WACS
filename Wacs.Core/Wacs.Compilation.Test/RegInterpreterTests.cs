// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Xunit;

namespace Wacs.Compilation.Test
{
    /// <summary>
    /// Differential tests of the register interpreter. Each case runs one module and
    /// export on the switch runtime and on the register interpreter in both dispatch
    /// modes, and requires the three to agree on results or on the failure class.
    /// Cases about register code also assert that the function was (or was not)
    /// register-compiled, so a silent fallback to the switch runtime cannot pass.
    /// </summary>
    public class RegInterpreterTests
    {
        private static object[] A(params object[] a) => a;

        // ================================================================
        // 1. Compiler fusions
        // ================================================================

        private static readonly string[] AliasTypes = { "i32", "i64", "f32", "f64" };

        private static object Lit(string type, int v)
        {
            switch (type)
            {
                case "i32": return v;
                case "i64": return (long)v;
                case "f32": return (float)v;
                default: return (double)v;
            }
        }

        private static string AliasModule(string t) => $@"(module
  (func (export ""set_{t}"") (param {t}) (result {t} {t})
    local.get 0
    {t}.const 7
    local.set 0
    local.get 0)
  (func (export ""tee_{t}"") (param {t}) (result {t} {t} {t})
    local.get 0
    local.get 0 {t}.const 1 {t}.add local.tee 0
    local.get 0)
  (func (export ""swap_{t}"") (param {t} {t}) (result {t} {t})
    local.get 0 local.get 1 local.set 0 local.set 1
    local.get 0 local.get 1)
  (func (export ""blk_{t}"") (param {t}) (result {t} {t})
    local.get 0
    block {t}.const 99 local.set 0 end
    local.get 0)
  (func (export ""brval_{t}"") (param {t}) (result {t} {t})
    block (result {t})
      local.get 0
      {t}.const 5 local.set 0
      br 0
    end
    local.get 0)
  (func (export ""ife_{t}"") (param {t} i32) (result {t} {t})
    local.get 0
    local.get 1
    if
      {t}.const 100 local.set 0
    else
      {t}.const 200 local.tee 0 drop
    end
    local.get 0)
  (func (export ""lp_{t}"") (param {t}) (result {t} {t})
    (local $i i32)
    local.get 0
    loop
      local.get 0 {t}.const 10 {t}.add local.set 0
      local.get $i i32.const 1 i32.add local.tee $i
      i32.const 3 i32.lt_s
      br_if 0
    end
    local.get 0))";

        [Fact]
        public void Alias_old_local_value_survives_set_tee_and_swap()
        {
            var log = RegDiff.Run(env =>
            {
                foreach (var t in AliasTypes)
                {
                    env.Load("m" + t, AliasModule(t));
                    foreach (var f in new[] { "set", "tee", "swap", "blk", "brval", "ife", "lp" })
                        env.ExpectReg("m" + t, f + "_" + t, true);
                    env.Call("m" + t, "set_" + t, Lit(t, 3));
                    env.Call("m" + t, "tee_" + t, Lit(t, 3));
                    env.Call("m" + t, "swap_" + t, Lit(t, 3), Lit(t, 4));
                    env.Call("m" + t, "blk_" + t, Lit(t, 3));
                    env.Call("m" + t, "brval_" + t, Lit(t, 3));
                    env.Call("m" + t, "ife_" + t, Lit(t, 3), 1);
                    env.Call("m" + t, "ife_" + t, Lit(t, 3), 0);
                    env.Call("m" + t, "lp_" + t, Lit(t, 3));
                }
            });
            Assert.Equal("set_i32(3) = [i32:3 i32:7]", log[0]);
            Assert.Equal("tee_i32(3) = [i32:3 i32:4 i32:4]", log[1]);
            Assert.Equal("swap_i32(3,4) = [i32:4 i32:3]", log[2]);
            Assert.Equal("blk_i32(3) = [i32:3 i32:99]", log[3]);
            Assert.Equal("brval_i32(3) = [i32:3 i32:5]", log[4]);
            Assert.Equal("ife_i32(3,1) = [i32:3 i32:100]", log[5]);
            Assert.Equal("ife_i32(3,0) = [i32:3 i32:200]", log[6]);
            Assert.Equal("lp_i32(3) = [i32:3 i32:33]", log[7]);
            Assert.Equal("swap_i64(3,4) = [i64:4 i64:3]", log[8 + 2]);
        }

        [Fact]
        public void Alias_rotating_locals_in_a_loop_compute_fibonacci()
        {
            const string wat = @"(module
  (func (export ""fibloop"") (param $n i32) (result i32)
    (local $a i32) (local $b i32) (local $i i32)
    i32.const 1 local.set $b
    block
      loop
        local.get $i local.get $n i32.ge_s br_if 1
        local.get $b
        local.get $a local.get $b i32.add
        local.set $b
        local.set $a
        local.get $i i32.const 1 i32.add local.set $i
        br 0
      end
    end
    local.get $a))";
            var log = RegDiff.Calls(wat, true, "fibloop", A(0), A(1), A(2), A(10), A(30));
            Assert.Equal("fibloop(10) = [i32:55]", log[3]);
            Assert.Equal("fibloop(30) = [i32:832040]", log[4]);
        }

        [Fact]
        public void Alias_global_old_value_survives_global_set()
        {
            const string wat = @"(module
  (global $g (mut i32) (i32.const 10))
  (func $bump (global.set $g (i32.add (global.get $g) (i32.const 1))))
  (func (export ""f"") (result i32 i32 i32)
    global.get $g
    i32.const 5 global.set $g
    global.get $g
    call $bump
    global.get $g))";
            var log = RegDiff.Calls(wat, true, "f", A());
            Assert.Equal("f() = [i32:10 i32:5 i32:6]", log[0]);
        }

        [Fact]
        public void Dest_fusion_of_op_then_local_set_keeps_operands_correct()
        {
            const string wat = @"(module
  (memory 1)
  (global $g (mut i32) (i32.const 40))
  (func $id (param i32) (result i32) local.get 0)
  (func (export ""dst"") (param i32 i32) (result i32 i32 i32 i32)
    (local $c i32) (local $d i32)
    local.get 0 local.get 1 i32.add local.set $c
    local.get $c local.get 0 i32.mul local.set $d
    local.get 0 local.get 1 i32.sub local.set 0
    local.get 1 local.get 1 i32.mul local.set 1
    local.get 0 local.get 1 local.get $c local.get $d)
  (func (export ""dst2"") (param i32) (result i32 i32 i32 i32 i64 i32)
    (local $a i32) (local $b i32) (local $c i32) (local $d i32) (local $w i64) (local $e i32)
    i32.const 0 local.get 0 i32.store
    i32.const 0 i32.load local.set $a
    global.get $g local.set $b
    local.get $a local.get $b local.get $a i32.const 0 i32.gt_s select local.set $c
    local.get $a call $id local.set $d
    local.get $a i64.extend_i32_s local.set $w
    local.get $a i32.eqz local.set $e
    local.get $a local.get $b local.get $c local.get $d local.get $w local.get $e)
  (func (export ""teedst"") (param i32 i32) (result i32 i32)
    (local $c i32)
    local.get 0 local.get 1 i32.add local.tee $c
    local.get $c i32.mul
    local.get $c)
  (func (export ""self"") (param i32) (result i32)
    local.get 0 local.get 0 i32.mul local.set 0
    local.get 0 local.get 0 i32.add local.set 0
    local.get 0))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "dst", "dst2", "teedst", "self" }) env.ExpectReg("m", f, true);
                env.Call("m", "dst", 3, 4);
                env.Call("m", "dst", -7, 100);
                env.Call("m", "dst2", 5);
                env.Call("m", "dst2", -3);
                env.Call("m", "dst2", 0);
                env.Call("m", "teedst", 3, 4);
                env.Call("m", "self", 6);
            });
            Assert.Equal("dst(3,4) = [i32:-1 i32:16 i32:7 i32:21]", log[0]);
            Assert.Equal("dst2(5) = [i32:5 i32:40 i32:5 i32:5 i64:5 i32:0]", log[2]);
            Assert.Equal("dst2(-3) = [i32:-3 i32:40 i32:40 i32:-3 i64:-3 i32:0]", log[3]);
            Assert.Equal("dst2(0) = [i32:0 i32:40 i32:40 i32:0 i64:0 i32:1]", log[4]);
            Assert.Equal("teedst(3,4) = [i32:49 i32:7]", log[5]);
            Assert.Equal("self(6) = [i32:72]", log[6]);
        }

        // ---- constant operands on either side of non-commutative ops ----

        private sealed class K
        {
            public readonly string Wat;
            public readonly object Val;
            public K(string wat, object val) { Wat = wat; Val = val; }
        }

        private static readonly K[] KI32 =
        {
            new K("0", 0), new K("1", 1), new K("-1", -1), new K("5", 5), new K("32", 32), new K("33", 33),
            new K("-2147483648", int.MinValue), new K("2147483647", int.MaxValue),
        };

        private static readonly K[] KI64 =
        {
            new K("0", 0L), new K("1", 1L), new K("-1", -1L), new K("5", 5L), new K("64", 64L), new K("65", 65L),
            new K("4294967296", 4294967296L), new K("4294967295", 4294967295L), new K("2147483648", 2147483648L),
            new K("-2147483649", -2147483649L), new K("-9223372036854775808", long.MinValue),
            new K("9223372036854775807", long.MaxValue),
        };

        private static readonly K[] KF32 =
        {
            new K("0", 0f), new K("-0", -0f), new K("1.5", 1.5f), new K("-2.5", -2.5f), new K("inf", float.PositiveInfinity),
            new K("-inf", float.NegativeInfinity), new K("nan", BitConverter.Int32BitsToSingle(0x7fc00000)), new K("3.4e38", 3.4e38f),
        };

        private static readonly K[] KF64 =
        {
            new K("0", 0.0), new K("-0", -0.0), new K("1.5", 1.5), new K("-2.5", -2.5), new K("inf", double.PositiveInfinity),
            new K("-inf", double.NegativeInfinity), new K("nan", BitConverter.Int64BitsToDouble(0x7ff8000000000000)), new K("1e300", 1e300),
        };

        private static K[] KsOf(string t) => t == "i32" ? KI32 : t == "i64" ? KI64 : t == "f32" ? KF32 : KF64;

        private static readonly string[] IntArith =
            { "add", "sub", "mul", "div_s", "div_u", "rem_s", "rem_u", "and", "or", "xor", "shl", "shr_s", "shr_u", "rotl", "rotr" };
        private static readonly string[] IntCmp =
            { "eq", "ne", "lt_s", "lt_u", "gt_s", "gt_u", "le_s", "le_u", "ge_s", "ge_u" };
        private static readonly string[] FloatArith = { "add", "sub", "mul", "div", "min", "max", "copysign" };
        private static readonly string[] FloatCmp = { "eq", "ne", "lt", "gt", "le", "ge" };

        private static bool IsCmp(string op)
            => Array.IndexOf(IntCmp, op) >= 0 || Array.IndexOf(FloatCmp, op) >= 0;

        private static string ConstOpModule(string t, string[] ops)
        {
            var sb = new StringBuilder("(module\n");
            var ks = KsOf(t);
            foreach (var op in ops)
            {
                string r = IsCmp(op) ? "i32" : t;
                sb.Append($"(func (export \"lr_{op}\") (param {t} {t}) (result {r}) local.get 0 local.get 1 {t}.{op})\n");
                for (int k = 0; k < ks.Length; k++)
                {
                    sb.Append($"(func (export \"cl_{op}_{k}\") (param {t}) (result {r}) {t}.const {ks[k].Wat} local.get 0 {t}.{op})\n");
                    sb.Append($"(func (export \"cr_{op}_{k}\") (param {t}) (result {r}) local.get 0 {t}.const {ks[k].Wat} {t}.{op})\n");
                    var k2 = ks[(k + 3) % ks.Length];
                    sb.Append($"(func (export \"cc_{op}_{k}\") (result {r}) {t}.const {ks[k].Wat} {t}.const {k2.Wat} {t}.{op})\n");
                }
            }
            return sb.Append(")").ToString();
        }

        private static object[] XsOf(string t) => KsOf(t).Select(k => k.Val).ToArray();

        private static void ConstOperandCase(DiffEnv env, string t, string[] ops)
        {
            env.Load("m", ConstOpModule(t, ops));
            var ks = KsOf(t);
            var xs = XsOf(t);
            foreach (var op in ops)
            {
                env.ExpectReg("m", "lr_" + op, true);
                for (int k = 0; k < ks.Length; k++)
                {
                    env.ExpectReg("m", $"cl_{op}_{k}", true);
                    env.ExpectReg("m", $"cr_{op}_{k}", true);
                    env.ExpectReg("m", $"cc_{op}_{k}", true);
                    foreach (var x in xs)
                    {
                        string viaLocalsL = env.Call("m", "lr_" + op, ks[k].Val, x);
                        string constL = env.Call("m", $"cl_{op}_{k}", x);
                        Assert.True(viaLocalsL == constL, $"{env.Mode} {t}.{op} const-left {ks[k].Wat} with {x}: locals gave {viaLocalsL}, const gave {constL}");
                        string viaLocalsR = env.Call("m", "lr_" + op, x, ks[k].Val);
                        string constR = env.Call("m", $"cr_{op}_{k}", x);
                        Assert.True(viaLocalsR == constR, $"{env.Mode} {t}.{op} const-right {ks[k].Wat} with {x}: locals gave {viaLocalsR}, const gave {constR}");
                    }
                    var k2 = ks[(k + 3) % ks.Length];
                    string both = env.Call("m", $"cc_{op}_{k}");
                    string viaLocalsC = env.Call("m", "lr_" + op, ks[k].Val, k2.Val);
                    Assert.True(both == viaLocalsC, $"{env.Mode} {t}.{op} const-const {ks[k].Wat},{k2.Wat}: locals gave {viaLocalsC}, const gave {both}");
                }
            }
        }

        [Fact]
        public void Const_operands_i32_arithmetic_and_shifts_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "i32", IntArith));

        [Fact]
        public void Const_operands_i32_comparisons_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "i32", IntCmp));

        [Fact]
        public void Const_operands_i64_arithmetic_and_shifts_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "i64", IntArith));

        [Fact]
        public void Const_operands_i64_comparisons_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "i64", IntCmp));

        [Fact]
        public void Const_operands_f32_arithmetic_and_comparisons_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "f32", FloatArith.Concat(FloatCmp).ToArray()));

        [Fact]
        public void Const_operands_f64_arithmetic_and_comparisons_both_sides()
            => RegDiff.Run(env => ConstOperandCase(env, "f64", FloatArith.Concat(FloatCmp).ToArray()));

        // ---- compare fused with br_if / if ----

        private static string CmpBranchModule(string t, string[] ops)
        {
            var sb = new StringBuilder("(module\n");
            var ks = KsOf(t);
            foreach (var op in ops)
            {
                sb.Append($"(func (export \"bb_{op}\") (param {t} {t}) (result i32) block local.get 0 local.get 1 {t}.{op} br_if 0 i32.const 10 return end i32.const 20)\n");
                sb.Append($"(func (export \"ib_{op}\") (param {t} {t}) (result i32) local.get 0 local.get 1 {t}.{op} if (result i32) i32.const 20 else i32.const 10 end)\n");
                for (int k = 0; k < ks.Length; k++)
                {
                    sb.Append($"(func (export \"bcr_{op}_{k}\") (param {t}) (result i32) block local.get 0 {t}.const {ks[k].Wat} {t}.{op} br_if 0 i32.const 10 return end i32.const 20)\n");
                    sb.Append($"(func (export \"bcl_{op}_{k}\") (param {t}) (result i32) block {t}.const {ks[k].Wat} local.get 0 {t}.{op} br_if 0 i32.const 10 return end i32.const 20)\n");
                    sb.Append($"(func (export \"icr_{op}_{k}\") (param {t}) (result i32) local.get 0 {t}.const {ks[k].Wat} {t}.{op} if (result i32) i32.const 20 else i32.const 10 end)\n");
                    sb.Append($"(func (export \"icl_{op}_{k}\") (param {t}) (result i32) {t}.const {ks[k].Wat} local.get 0 {t}.{op} if (result i32) i32.const 20 else i32.const 10 end)\n");
                    var k2 = ks[(k + 3) % ks.Length];
                    sb.Append($"(func (export \"icc_{op}_{k}\") (result i32) {t}.const {ks[k].Wat} {t}.const {k2.Wat} {t}.{op} if (result i32) i32.const 20 else i32.const 10 end)\n");
                    sb.Append($"(func (export \"bcc_{op}_{k}\") (result i32) block {t}.const {ks[k].Wat} {t}.const {k2.Wat} {t}.{op} br_if 0 i32.const 10 return end i32.const 20)\n");
                }
            }
            if (t == "i32" || t == "i64")
            {
                sb.Append($"(func (export \"eb\") (param {t}) (result i32) block local.get 0 {t}.eqz br_if 0 i32.const 10 return end i32.const 20)\n");
                sb.Append($"(func (export \"ei\") (param {t}) (result i32) local.get 0 {t}.eqz if (result i32) i32.const 20 else i32.const 10 end)\n");
                for (int k = 0; k < ks.Length; k++)
                {
                    sb.Append($"(func (export \"ecb_{k}\") (result i32) block {t}.const {ks[k].Wat} {t}.eqz br_if 0 i32.const 10 return end i32.const 20)\n");
                    sb.Append($"(func (export \"eci_{k}\") (result i32) {t}.const {ks[k].Wat} {t}.eqz if (result i32) i32.const 20 else i32.const 10 end)\n");
                }
            }
            return sb.Append(")").ToString();
        }

        private static bool EvalCmp(string op, string t, object a, object b)
        {
            if (t == "i32")
            {
                int x = (int)a, y = (int)b;
                switch (op)
                {
                    case "eq": return x == y;
                    case "ne": return x != y;
                    case "lt_s": return x < y;
                    case "lt_u": return (uint)x < (uint)y;
                    case "gt_s": return x > y;
                    case "gt_u": return (uint)x > (uint)y;
                    case "le_s": return x <= y;
                    case "le_u": return (uint)x <= (uint)y;
                    case "ge_s": return x >= y;
                    default: return (uint)x >= (uint)y;
                }
            }
            else
            {
                long x = (long)a, y = (long)b;
                switch (op)
                {
                    case "eq": return x == y;
                    case "ne": return x != y;
                    case "lt_s": return x < y;
                    case "lt_u": return (ulong)x < (ulong)y;
                    case "gt_s": return x > y;
                    case "gt_u": return (ulong)x > (ulong)y;
                    case "le_s": return x <= y;
                    case "le_u": return (ulong)x <= (ulong)y;
                    case "ge_s": return x >= y;
                    default: return (ulong)x >= (ulong)y;
                }
            }
        }

        private static string Res(int v) => $"[i32:{v}]";

        private static void CmpBranchCase(DiffEnv env, string t)
        {
            env.Load("m", CmpBranchModule(t, IntCmp));
            var ks = KsOf(t);
            var xs = XsOf(t);
            foreach (var op in IntCmp)
            {
                env.ExpectReg("m", "bb_" + op, true);
                env.ExpectReg("m", "ib_" + op, true);
                for (int k = 0; k < ks.Length; k++)
                {
                    foreach (var f in new[] { "bcr", "bcl", "icr", "icl", "icc", "bcc" })
                        env.ExpectReg("m", $"{f}_{op}_{k}", true);
                    var k2 = ks[(k + 3) % ks.Length];
                    foreach (var x in xs)
                    {
                        // Operand order as the generated code places them.
                        string r = env.Call("m", $"bcr_{op}_{k}", x);
                        Assert.Equal(Res(EvalCmp(op, t, x, ks[k].Val) ? 20 : 10), r);
                        r = env.Call("m", $"icr_{op}_{k}", x);
                        Assert.Equal(Res(EvalCmp(op, t, x, ks[k].Val) ? 20 : 10), r);
                        r = env.Call("m", $"bcl_{op}_{k}", x);
                        Assert.Equal(Res(EvalCmp(op, t, ks[k].Val, x) ? 20 : 10), r);
                        r = env.Call("m", $"icl_{op}_{k}", x);
                        Assert.Equal(Res(EvalCmp(op, t, ks[k].Val, x) ? 20 : 10), r);
                        r = env.Call("m", "bb_" + op, x, ks[k].Val);
                        Assert.Equal(Res(EvalCmp(op, t, x, ks[k].Val) ? 20 : 10), r);
                        r = env.Call("m", "ib_" + op, ks[k].Val, x);
                        Assert.Equal(Res(EvalCmp(op, t, ks[k].Val, x) ? 20 : 10), r);
                    }
                    Assert.Equal(Res(EvalCmp(op, t, ks[k].Val, k2.Val) ? 20 : 10), env.Call("m", $"icc_{op}_{k}"));
                    Assert.Equal(Res(EvalCmp(op, t, ks[k].Val, k2.Val) ? 20 : 10), env.Call("m", $"bcc_{op}_{k}"));
                }
            }
            env.ExpectReg("m", "eb", true);
            env.ExpectReg("m", "ei", true);
            foreach (var x in xs)
            {
                bool z = Convert.ToInt64(x) == 0;
                Assert.Equal(Res(z ? 20 : 10), env.Call("m", "eb", x));
                Assert.Equal(Res(z ? 20 : 10), env.Call("m", "ei", x));
            }
            for (int k = 0; k < ks.Length; k++)
            {
                env.ExpectReg("m", $"ecb_{k}", true);
                env.ExpectReg("m", $"eci_{k}", true);
                bool z = Convert.ToInt64(ks[k].Val) == 0;
                Assert.Equal(Res(z ? 20 : 10), env.Call("m", $"ecb_{k}"));
                Assert.Equal(Res(z ? 20 : 10), env.Call("m", $"eci_{k}"));
            }
        }

        [Fact]
        public void Compare_fused_with_br_if_and_if_i32()
            => RegDiff.Run(env => CmpBranchCase(env, "i32"));

        [Fact]
        public void Compare_fused_with_br_if_and_if_i64_including_constants_beyond_32_bits()
            => RegDiff.Run(env => CmpBranchCase(env, "i64"));

        [Fact]
        public void Compare_fused_float_compares_with_br_if_and_if()
        {
            RegDiff.Run(env =>
            {
                foreach (var t in new[] { "f32", "f64" })
                {
                    env.Load(t, CmpBranchModule(t, FloatCmp));
                    var ks = KsOf(t);
                    foreach (var op in FloatCmp)
                    {
                        for (int k = 0; k < ks.Length; k++)
                        {
                            foreach (var f in new[] { "bcr", "bcl", "icr", "icl" })
                                env.ExpectReg(t, $"{f}_{op}_{k}", true);
                            foreach (var x in ks)
                            {
                                Assert.Equal(env.Call(t, "bb_" + op, ks[k].Val, x.Val), env.Call(t, $"bcl_{op}_{k}", x.Val));
                                Assert.Equal(env.Call(t, "ib_" + op, ks[k].Val, x.Val), env.Call(t, $"icl_{op}_{k}", x.Val));
                                Assert.Equal(env.Call(t, "bb_" + op, x.Val, ks[k].Val), env.Call(t, $"bcr_{op}_{k}", x.Val));
                                Assert.Equal(env.Call(t, "ib_" + op, x.Val, ks[k].Val), env.Call(t, $"icr_{op}_{k}", x.Val));
                            }
                        }
                    }
                }
            });
        }

        [Fact]
        public void Compare_fused_with_loop_back_edge_over_a_64_bit_counter()
        {
            const string wat = @"(module
  (func (export ""up64"") (result i32)
    (local $i i64) (local $n i32)
    i64.const 4294967293 local.set $i
    loop
      local.get $n i32.const 1 i32.add local.set $n
      local.get $i i64.const 1 i64.add local.set $i
      local.get $i i64.const 4294967300 i64.lt_u
      br_if 0
    end
    local.get $n)
  (func (export ""down"") (param i32) (result i32)
    (local $n i32)
    block
      loop
        local.get 0 i32.eqz br_if 1
        local.get 0 i32.const 1 i32.sub local.set 0
        local.get $n i32.const 2 i32.add local.set $n
        br 0
      end
    end
    local.get $n)
  (func (export ""cnt"") (param i32) (result i32)
    (local $n i32)
    loop
      local.get $n i32.const 1 i32.add local.set $n
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    local.get $n))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "up64", "down", "cnt" }) env.ExpectReg("m", f, true);
                env.Call("m", "up64");
                env.Call("m", "down", 0);
                env.Call("m", "down", 9);
                env.Call("m", "cnt", 4);
            });
            Assert.Equal("up64() = [i32:7]", log[0]);
            Assert.Equal("down(9) = [i32:18]", log[2]);
            Assert.Equal("cnt(4) = [i32:4]", log[3]);
        }

        // ================================================================
        // 2. Control flow
        // ================================================================

        [Fact]
        public void Branch_blocks_with_multi_value_params_and_results()
        {
            const string wat = @"(module
  (func (export ""add2"") (param i32 i32) (result i32)
    local.get 0 local.get 1
    block (param i32 i32) (result i32)
      i32.add
    end)
  (func (export ""swapblk"") (param i32 i32) (result i32 i32)
    (local $t i32)
    local.get 0 local.get 1
    block (param i32 i32) (result i32 i32)
      local.set $t
      local.set 0
      local.get $t
      local.get 0
      br 0
    end)
  (func (export ""brif_vals"") (param i32 i32) (result i32 i32)
    block (result i32 i32)
      i32.const 11 i32.const 22
      local.get 0
      br_if 0
      drop drop
      i32.const 33 i32.const 44
    end)
  (func (export ""brif_val"") (param i32) (result i32)
    block (result i32)
      i32.const 11
      local.get 0
      br_if 0
      drop
      i32.const 22
    end)
  (func (export ""fact"") (param $n i32) (result i32)
    (local $acc i32)
    i32.const 1
    local.get $n
    loop (param i32 i32) (result i32)
      local.set $n
      local.set $acc
      local.get $n i32.eqz
      if
        local.get $acc
        return
      end
      local.get $acc local.get $n i32.mul
      local.get $n i32.const 1 i32.sub
      br 0
    end)
  (func (export ""loopbrif"") (param $n i32) (result i32 i32)
    i32.const 0
    local.get $n
    loop (param i32 i32) (result i32 i32)
      local.set $n
      i32.const 1 i32.add
      local.get $n i32.const 1 i32.sub
      local.tee $n
      local.get $n
      br_if 0
    end
    ))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "add2", "swapblk", "brif_vals", "brif_val", "fact" }) env.ExpectReg("m", f, true);
                env.Call("m", "add2", 3, 4);
                env.Call("m", "swapblk", 3, 4);
                env.Call("m", "brif_vals", 1, 0);
                env.Call("m", "brif_vals", 0, 0);
                env.Call("m", "brif_val", 1);
                env.Call("m", "brif_val", 0);
                env.Call("m", "fact", 0);
                env.Call("m", "fact", 5);
                env.Call("m", "fact", 10);
            });
            Assert.Equal("add2(3,4) = [i32:7]", log[0]);
            Assert.Equal("swapblk(3,4) = [i32:4 i32:3]", log[1]);
            Assert.Equal("brif_vals(1,0) = [i32:11 i32:22]", log[2]);
            Assert.Equal("brif_vals(0,0) = [i32:33 i32:44]", log[3]);
            Assert.Equal("brif_val(1) = [i32:11]", log[4]);
            Assert.Equal("brif_val(0) = [i32:22]", log[5]);
            Assert.Equal("fact(5) = [i32:120]", log[7]);
            Assert.Equal("fact(10) = [i32:3628800]", log[8]);
        }

        [Fact]
        public void Br_table_with_function_label_and_labels_at_different_depths()
        {
            const string wat = @"(module
  (func (export ""bt"") (param i32) (result i32)
    block (result i32)
      block (result i32)
        block (result i32)
          i32.const 100
          local.get 0
          br_table 0 1 2 3
        end
        i32.const 1 i32.add
      end
      i32.const 10 i32.add
    end
    i32.const 1000 i32.add)
  (func (export ""bt_extra"") (param i32) (result i32)
    i32.const 7
    block (result i32)
      i32.const 8
      block (result i32)
        i32.const 9
        local.get 0
        br_table 0 1 1
      end
      i32.add
    end
    i32.add)
  (func (export ""bt_only_default"") (param i32) (result i32)
    block (result i32)
      i32.const 5
      local.get 0
      br_table 0
    end
    i32.const 1 i32.add)
  (func (export ""bt_loop"") (param $n i32) (result i32)
    (local $i i32) (local $s i32)
    block
      loop
        local.get $s local.get $i i32.add local.set $s
        local.get $i i32.const 1 i32.add local.set $i
        local.get $n local.get $i i32.sub
        br_table 1 0
      end
    end
    local.get $s)
  (func (export ""bt_no_value"") (param i32) (result i32)
    block
      block
        block
          local.get 0
          br_table 0 1 2
        end
        i32.const 1 return
      end
      i32.const 2 return
    end
    i32.const 3)
  (func (export ""bt_func_label_void"") (param i32) (result i32)
    i32.const 77
    local.get 0
    br_table 0 0)
  )";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "bt", "bt_extra", "bt_only_default", "bt_loop", "bt_no_value", "bt_func_label_void" })
                    env.ExpectReg("m", f, true);
                foreach (var i in new[] { 0, 1, 2, 3, 4, -1, int.MaxValue }) env.Call("m", "bt", i);
                foreach (var i in new[] { 0, 1, 2, -1 }) env.Call("m", "bt_extra", i);
                foreach (var i in new[] { 0, 9 }) env.Call("m", "bt_only_default", i);
                foreach (var i in new[] { 1, 5, 10 }) env.Call("m", "bt_loop", i);
                foreach (var i in new[] { 0, 1, 2, 3, 99 }) env.Call("m", "bt_no_value", i);
                foreach (var i in new[] { 0, 1 }) env.Call("m", "bt_func_label_void", i);
            });
            Assert.Equal("bt(0) = [i32:1111]", log[0]);
            Assert.Equal("bt(1) = [i32:1110]", log[1]);
            Assert.Equal("bt(2) = [i32:1100]", log[2]);
            Assert.Equal("bt(3) = [i32:100]", log[3]);
            Assert.Equal("bt(-1) = [i32:100]", log[5]);
            Assert.Equal("bt_extra(0) = [i32:24]", log[7]);
            Assert.Equal("bt_extra(1) = [i32:16]", log[8]);
            Assert.Equal("bt_loop(10) = [i32:45]", log[15]);
            Assert.Equal("bt_no_value(0) = [i32:1]", log[16]);
            Assert.Equal("bt_no_value(1) = [i32:2]", log[17]);
            Assert.Equal("bt_no_value(2) = [i32:3]", log[18]);
            Assert.Equal("bt_func_label_void(0) = [i32:77]", log[21]);
        }

        [Fact]
        public void Branch_out_of_nested_blocks_discards_extra_values()
        {
            const string wat = @"(module
  (func (export ""nest"") (param i32) (result i32)
    i32.const 1
    block (result i32)
      i32.const 2
      block (result i32)
        i32.const 3
        block (result i32)
          i32.const 4
          i32.const 5
          local.get 0
          br_if 2
          drop drop
          i32.const 6
        end
        i32.add
      end
      i32.add
    end
    i32.add)
  (func (export ""nest_loop"") (param i32) (result i32)
    i32.const 1000
    block (result i32)
      i32.const 1 i32.const 2 i32.const 3
      loop
        local.get 0
        i32.eqz
        if
          i32.const 55
          br 2
        end
        local.get 0 i32.const 1 i32.sub local.set 0
        br 0
      end
      i32.add i32.add
    end
    i32.add)
  (func (export ""nest_br"") (result i32)
    block (result i32)
      i32.const 1
      block
        i32.const 2
        i32.const 3
        br 1
      end
    end))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "nest", "nest_loop", "nest_br" }) env.ExpectReg("m", f, true);
                env.Call("m", "nest", 1);
                env.Call("m", "nest", 0);
                env.Call("m", "nest_loop", 0);
                env.Call("m", "nest_loop", 3);
                env.Call("m", "nest_br");
            });
            Assert.Equal("nest(1) = [i32:6]", log[0]);
            Assert.Equal("nest(0) = [i32:12]", log[1]);
            Assert.Equal("nest_loop(3) = [i32:1055]", log[3]);
            Assert.Equal("nest_br() = [i32:3]", log[4]);
        }

        [Fact]
        public void Unreachable_code_after_br_return_and_unreachable_still_compiles()
        {
            const string wat = @"(module
  (func (export ""dead_br"") (result i32)
    block (result i32)
      i32.const 1
      br 0
      i32.const 5
      if (result i32)
        block (result i32) i32.const 2 br 0 end
      else
        loop (result i32) i32.const 3 end
      end
      i32.const 4 i32.add
      br_table 0 0
    end)
  (func (export ""dead_ret"") (param i32) (result i32)
    local.get 0
    if
      i32.const 42
      return
      block loop i32.const 1 br_if 1 end end
      block (result i32) i32.const 9 br 0 end drop
    end
    i32.const 7)
  (func (export ""dead_unr"") (param i32) (result i32)
    local.get 0
    if (result i32)
      i32.const 5
    else
      unreachable
      block (result i32) i32.const 1 end
      drop
      i32.const 99
    end)
  (func (export ""dead_after_loop_br"") (param i32) (result i32)
    block (result i32)
      loop (result i32)
        i32.const 6
        local.get 0
        br_if 1
        drop
        i32.const 8
        br 1
        local.get 0
        local.set 0
      end
    end)
  (func (export ""dead_nested_deep"") (result i32)
    i32.const 3
    return
    block
      block
        block
          i32.const 1
          if
            i32.const 2 drop
          else
            nop
          end
        end
        loop br 0 end
      end
    end
    i32.const 0)
  (func (export ""dead_call"") (result i32)
    call $callee
    unreachable
    call $callee
    drop
    i32.const 1)
  (func $callee (result i32) i32.const 5)
  )";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "dead_br", "dead_ret", "dead_unr", "dead_after_loop_br", "dead_nested_deep" })
                    env.ExpectReg("m", f, true);
                env.Call("m", "dead_br");
                env.Call("m", "dead_ret", 1);
                env.Call("m", "dead_ret", 0);
                env.Call("m", "dead_unr", 1);
                env.Call("m", "dead_unr", 0);
                env.Call("m", "dead_after_loop_br", 0);
                env.Call("m", "dead_after_loop_br", 1);
                env.Call("m", "dead_nested_deep");
                env.Call("m", "dead_call");
            });
            Assert.Equal("dead_br() = [i32:1]", log[0]);
            Assert.Equal("dead_ret(1) = [i32:42]", log[1]);
            Assert.Equal("dead_ret(0) = [i32:7]", log[2]);
            Assert.Equal("dead_unr(1) = [i32:5]", log[3]);
            Assert.StartsWith("dead_unr(0) = EXC TrapException", log[4]);
            Assert.Equal("dead_after_loop_br(0) = [i32:8]", log[5]);
            Assert.Equal("dead_after_loop_br(1) = [i32:6]", log[6]);
            Assert.Equal("dead_nested_deep() = [i32:3]", log[7]);
            Assert.StartsWith("dead_call() = EXC TrapException", log[8]);
        }

        [Fact]
        public void If_without_else_passes_params_through_when_the_condition_is_false()
        {
            const string wat = @"(module
  (func (export ""one"") (param i32 i32) (result i32)
    local.get 1
    local.get 0
    if (param i32) (result i32)
      i32.const 100 i32.add
    end)
  (func (export ""two"") (param i32 i32 i32) (result i32 i32)
    local.get 1
    local.get 2
    local.get 0
    if (param i32 i32) (result i32 i32)
      i32.const 1 i32.add
    end)
  (func (export ""void"") (param i32 i32) (result i32)
    (local $x i32)
    local.get 1 local.set $x
    local.get 0
    if
      i32.const 500 local.set $x
    end
    local.get $x)
  (func (export ""nested"") (param i32 i32) (result i32)
    local.get 0
    if (result i32)
      local.get 1
      if (result i32) i32.const 1 else i32.const 2 end
    else
      local.get 1
      if (result i32) i32.const 3 else i32.const 4 end
    end))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "one", "two", "void", "nested" }) env.ExpectReg("m", f, true);
                env.Call("m", "one", 1, 5);
                env.Call("m", "one", 0, 5);
                env.Call("m", "two", 1, 5, 6);
                env.Call("m", "two", 0, 5, 6);
                env.Call("m", "void", 1, 9);
                env.Call("m", "void", 0, 9);
                for (int a = 0; a < 2; a++)
                    for (int b = 0; b < 2; b++)
                        env.Call("m", "nested", a, b);
            });
            Assert.Equal("one(1,5) = [i32:105]", log[0]);
            Assert.Equal("one(0,5) = [i32:5]", log[1]);
            Assert.Equal("two(1,5,6) = [i32:5 i32:7]", log[2]);
            Assert.Equal("two(0,5,6) = [i32:5 i32:6]", log[3]);
            Assert.Equal("void(1,9) = [i32:500]", log[4]);
            Assert.Equal("void(0,9) = [i32:9]", log[5]);
        }

        // ================================================================
        // 3. Calls
        // ================================================================

        [Fact]
        public void Calls_multi_value_results_including_swapped_params()
        {
            const string wat = @"(module
  (func $swap (param i32 i32) (result i32 i32) local.get 1 local.get 0)
  (func $mix (param i64 f64 i32) (result i32 f64 i64) local.get 2 local.get 1 local.get 0)
  (func $three (result i32 i32 i32) i32.const 1 i32.const 2 i32.const 3)
  (func $pass (param i32 i32 i32) (result i32 i32 i32) local.get 0 local.get 1 local.get 2)
  (func (export ""swap1"") (param i32 i32) (result i32 i32) local.get 0 local.get 1 call $swap)
  (func (export ""swap2"") (param i32 i32) (result i32 i32) local.get 0 local.get 1 call $swap call $swap)
  (func (export ""swap_direct"") (param i32 i32) (result i32 i32) local.get 1 local.get 0)
  (func (export ""mix"") (param i64 f64 i32) (result i32 f64 i64) local.get 0 local.get 1 local.get 2 call $mix)
  (func (export ""sum3"") (result i32) call $three i32.add i32.add)
  (func (export ""to_locals"") (result i32)
    (local $a i32) (local $b i32) (local $c i32)
    call $three local.set $c local.set $b local.set $a
    local.get $a i32.const 100 i32.mul
    local.get $b i32.const 10 i32.mul i32.add
    local.get $c i32.add)
  (func (export ""rotate"") (param i32 i32 i32) (result i32 i32 i32)
    local.get 1 local.get 2 local.get 0 call $pass)
  (func (export ""chain"") (param i32 i32) (result i32 i32 i32)
    local.get 0 local.get 1 call $swap
    local.get 0 local.get 1 call $swap
    i32.add)
  )";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "swap1", "swap2", "swap_direct", "mix", "sum3", "to_locals", "rotate", "chain" })
                    env.ExpectReg("m", f, true);
                env.Call("m", "swap1", 1, 2);
                env.Call("m", "swap2", 1, 2);
                env.Call("m", "swap_direct", 1, 2);
                env.Call("m", "mix", 5000000000L, 2.5, 3);
                env.Call("m", "sum3");
                env.Call("m", "to_locals");
                env.Call("m", "rotate", 1, 2, 3);
                env.Call("m", "chain", 1, 2);
            });
            Assert.Equal("swap1(1,2) = [i32:2 i32:1]", log[0]);
            Assert.Equal("swap2(1,2) = [i32:1 i32:2]", log[1]);
            Assert.Equal("swap_direct(1,2) = [i32:2 i32:1]", log[2]);
            Assert.Equal("mix(5000000000,2.5,3) = [i32:3 f64:0x4004000000000000 i64:5000000000]", log[3]);
            Assert.Equal("sum3() = [i32:6]", log[4]);
            Assert.Equal("to_locals() = [i32:123]", log[5]);
            Assert.Equal("rotate(1,2,3) = [i32:2 i32:3 i32:1]", log[6]);
            Assert.Equal("chain(1,2) = [i32:2 i32:1 i32:3]", log[7]);
        }

        [Fact]
        public void Calls_recursion_fib_ackermann_and_mutual()
        {
            const string wat = @"(module
  (func $fib (export ""fib"") (param i32) (result i32)
    local.get 0 i32.const 2 i32.lt_s
    if (result i32)
      local.get 0
    else
      local.get 0 i32.const 1 i32.sub call $fib
      local.get 0 i32.const 2 i32.sub call $fib
      i32.add
    end)
  (func $ack (export ""ack"") (param i32 i32) (result i32)
    local.get 0 i32.eqz
    if (result i32)
      local.get 1 i32.const 1 i32.add
    else
      local.get 1 i32.eqz
      if (result i32)
        local.get 0 i32.const 1 i32.sub i32.const 1 call $ack
      else
        local.get 0 i32.const 1 i32.sub
        local.get 0 local.get 1 i32.const 1 i32.sub call $ack
        call $ack
      end
    end)
  (func $even (export ""even"") (param i32) (result i32)
    local.get 0 i32.eqz
    if (result i32) i32.const 1 else local.get 0 i32.const 1 i32.sub call $odd end)
  (func $odd (export ""odd"") (param i32) (result i32)
    local.get 0 i32.eqz
    if (result i32) i32.const 0 else local.get 0 i32.const 1 i32.sub call $even end)
  (func $fact64 (export ""fact64"") (param i64) (result i64)
    local.get 0 i64.eqz
    if (result i64) i64.const 1
    else local.get 0 local.get 0 i64.const 1 i64.sub call $fact64 i64.mul end))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "fib", "ack", "even", "odd", "fact64" }) env.ExpectReg("m", f, true);
                foreach (var n in new[] { 0, 1, 2, 10, 20 }) env.Call("m", "fib", n);
                env.Call("m", "ack", 2, 3);
                env.Call("m", "ack", 3, 3);
                env.Call("m", "ack", 3, 5);
                env.Call("m", "even", 100);
                env.Call("m", "odd", 101);
                env.Call("m", "even", 7);
                env.Call("m", "fact64", 20L);
                env.Call("m", "fact64", 21L);
            });
            Assert.Equal("fib(10) = [i32:55]", log[3]);
            Assert.Equal("fib(20) = [i32:6765]", log[4]);
            Assert.Equal("ack(2,3) = [i32:9]", log[5]);
            Assert.Equal("ack(3,3) = [i32:61]", log[6]);
            Assert.Equal("ack(3,5) = [i32:253]", log[7]);
            Assert.Equal("even(100) = [i32:1]", log[8]);
            Assert.Equal("fact64(20) = [i64:2432902008176640000]", log[11]);
        }

        [Fact]
        public void Calls_zero_args_and_void_callees()
        {
            const string wat = @"(module
  (global $g (mut i32) (i32.const 0))
  (func $k (result i32) i32.const 42)
  (func $tick (global.set $g (i32.add (global.get $g) (i32.const 1))))
  (func $nothing)
  (func (export ""zero"") (result i32) call $k)
  (func (export ""twice"") (result i32) call $k call $k i32.add)
  (func (export ""voids"") (result i32)
    call $nothing call $tick call $nothing call $tick call $tick
    global.get $g)
  (func (export ""in_loop"") (param i32) (result i32)
    loop
      call $tick
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    global.get $g)
  (func (export ""k_then_op"") (param i32) (result i32)
    call $k local.get 0 i32.sub
    call $k i32.sub))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "zero", "twice", "voids", "in_loop", "k_then_op" }) env.ExpectReg("m", f, true);
                env.Call("m", "zero");
                env.Call("m", "twice");
                env.Call("m", "voids");
                env.Call("m", "in_loop", 5);
                env.Call("m", "k_then_op", 2);
            });
            Assert.Equal("zero() = [i32:42]", log[0]);
            Assert.Equal("twice() = [i32:84]", log[1]);
            Assert.Equal("voids() = [i32:3]", log[2]);
            Assert.Equal("in_loop(5) = [i32:8]", log[3]);
            Assert.Equal("k_then_op(2) = [i32:-2]", log[4]);
        }

        [Fact]
        public void Call_indirect_hit_out_of_bounds_null_and_signature_mismatch()
        {
            const string wat = @"(module
  (type $ii (func (param i32) (result i32)))
  (type $ll (func (param i64) (result i64)))
  (type $v (func (result i32)))
  (table 6 funcref)
  (elem (i32.const 0) $inc $dbl $lng $zero)
  (func $inc (type $ii) local.get 0 i32.const 1 i32.add)
  (func $dbl (type $ii) local.get 0 i32.const 2 i32.mul)
  (func $lng (type $ll) local.get 0)
  (func $zero (type $v) i32.const 0)
  (func (export ""ci"") (param i32 i32) (result i32)
    local.get 1 local.get 0 call_indirect (type $ii))
  (func (export ""ci_const"") (param i32) (result i32)
    local.get 0 i32.const 1 call_indirect (type $ii))
  (func (export ""ci_v"") (param i32) (result i32)
    local.get 0 call_indirect (type $v))
  (func (export ""ci_ll"") (param i32) (result i64)
    i64.const 5 local.get 0 call_indirect (type $ll)))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "ci", "ci_const", "ci_v", "ci_ll" }) env.ExpectReg("m", f, true);
                env.Call("m", "ci", 0, 5);
                env.Call("m", "ci", 1, 5);
                env.Call("m", "ci", 2, 5);
                env.Call("m", "ci", 3, 5);
                env.Call("m", "ci", 4, 5);
                env.Call("m", "ci", 6, 5);
                env.Call("m", "ci", -1, 5);
                env.Call("m", "ci_const", 9);
                env.Call("m", "ci_v", 3);
                env.Call("m", "ci_v", 0);
                env.Call("m", "ci_ll", 2);
                env.Call("m", "ci_ll", 1);
                // The runtime stays usable after a trap.
                env.Call("m", "ci", 0, 1);
            });
            Assert.Equal("ci(0,5) = [i32:6]", log[0]);
            Assert.Equal("ci(1,5) = [i32:10]", log[1]);
            Assert.StartsWith("ci(2,5) = EXC TrapException", log[2]);
            Assert.StartsWith("ci(3,5) = EXC TrapException", log[3]);
            Assert.StartsWith("ci(4,5) = EXC TrapException", log[4]);
            Assert.StartsWith("ci(6,5) = EXC TrapException", log[5]);
            Assert.StartsWith("ci(-1,5) = EXC TrapException", log[6]);
            Assert.Equal("ci_const(9) = [i32:18]", log[7]);
            Assert.Equal("ci_v(3) = [i32:0]", log[8]);
            Assert.Equal("ci_ll(2) = [i64:5]", log[10]);
            Assert.StartsWith("ci_ll(1) = EXC TrapException", log[11]);
            Assert.Equal("ci(0,1) = [i32:2]", log[12]);
        }

        [Fact]
        public void Deep_recursion_ends_in_call_stack_exhaustion_on_every_engine()
        {
            const string wat = @"(module
  (func $r (export ""r""))
  (func $inf (export ""inf"") (call $inf))
  (func $inf2 (export ""inf2"") (param i32) (result i32)
    local.get 0 i32.const 1 i32.add call $inf2)
  (func $inf3 (export ""inf3"") (param i32 i64 f64) (result i64)
    local.get 0 local.get 1 local.get 2 call $inf3 local.get 1 i64.add)
  (func $fib (export ""fib"") (param i32) (result i32)
    local.get 0 i32.const 2 i32.lt_s
    if (result i32) local.get 0
    else local.get 0 i32.const 1 i32.sub call $fib local.get 0 i32.const 2 i32.sub call $fib i32.add end)
  (func $down (export ""down"") (param i32) (result i32)
    local.get 0 i32.eqz
    if (result i32) i32.const 0 else local.get 0 i32.const 1 i32.sub call $down i32.const 1 i32.add end))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "inf", "inf2", "inf3", "down" }) env.ExpectReg("m", f, true);
                env.Call("m", "inf");
                env.Call("m", "inf2", 0);
                env.Call("m", "inf3", 0, 1L, 1.5);
                // The runtime recovers and runs ordinary calls afterwards.
                env.Call("m", "fib", 15);
                env.Call("m", "down", 500);
                env.Call("m", "inf");
                env.Call("m", "fib", 10);
            });
            Assert.Contains("EXC WasmRuntimeException: stack exhausted", log[0]);
            Assert.Contains("stack exhausted", log[1]);
            Assert.Contains("stack exhausted", log[2]);
            Assert.Equal("fib(15) = [i32:610]", log[3]);
            Assert.Equal("down(500) = [i32:500]", log[4]);
            Assert.Contains("stack exhausted", log[5]);
            Assert.Equal("fib(10) = [i32:55]", log[6]);
        }

        // ================================================================
        // 4. Mixed execution
        // ================================================================

        // Functions using reference types stay on the switch runtime.
        private const string MixedWat = @"(module
  (func $sw_leaf (export ""sw_leaf"") (param i32) (result i32)
    local.get 0 ref.null eq ref.null eq ref.eq i32.add)
  (func $sw_pair (param i64 f32 f64) (result f64 i32 f32 i64)
    local.get 2 ref.null eq ref.null eq ref.eq local.get 1 local.get 0)
  (func $reg_leaf (param i32) (result i32) local.get 0 i32.const 3 i32.mul)
  (func $sw_even (export ""sw_even"") (param i32) (result i32)
    ref.null eq ref.null eq ref.eq drop
    local.get 0 i32.eqz
    if (result i32) i32.const 1 else local.get 0 i32.const 1 i32.sub call $reg_odd end)
  (func $reg_odd (export ""reg_odd"") (param i32) (result i32)
    local.get 0 i32.eqz
    if (result i32) i32.const 0 else local.get 0 i32.const 1 i32.sub call $sw_even end)
  (func (export ""sw"") (param i32) (result i32) local.get 0 call $sw_leaf)
  (func (export ""reg_calls_sw"") (param i32) (result i32)
    local.get 0 call $sw_leaf i32.const 2 i32.mul)
  (func (export ""sw_calls_reg"") (param i32) (result i32)
    ref.null eq ref.null eq ref.eq drop
    local.get 0 call $reg_leaf i32.const 1 i32.add)
  (func (export ""reg_live"") (param i32 i32) (result i32)
    (local $t i32)
    local.get 0 i32.const 7 i32.mul local.set $t
    local.get 0 i32.const 100 i32.mul
    local.get 1 call $sw_leaf
    local.get 0 call $sw_leaf
    i32.add i32.add
    local.get $t i32.add
    local.get 1 i32.add)
  (func (export ""reg_pair"") (param i64 f32 f64) (result f64 i32 f32 i64)
    local.get 0 local.get 1 local.get 2 call $sw_pair)
  (func $sw_div (param i32) (result i32)
    ref.null eq ref.null eq ref.eq drop local.get 0 i32.const 0 i32.div_s)
  (func (export ""reg_calls_trapping_sw"") (param i32) (result i32)
    local.get 0 call $sw_div i32.const 1 i32.add)
  (func (export ""sw_calls_reg_loop"") (param i32) (result i32)
    (local $s i32)
    ref.null eq ref.null eq ref.eq drop
    loop
      local.get $s local.get 0 call $reg_leaf i32.add local.set $s
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    local.get $s))";

        [Fact]
        public void Mixed_register_and_switch_functions_call_each_other()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("m", MixedWat);
                foreach (var f in new[] { "sw", "reg_odd", "reg_calls_sw", "reg_live", "reg_pair", "reg_calls_trapping_sw" })
                    env.ExpectReg("m", f, true);
                foreach (var f in new[] { "sw_leaf", "sw_even", "sw_calls_reg", "sw_calls_reg_loop" })
                    env.ExpectReg("m", f, false);
                env.Call("m", "sw", 5);
                env.Call("m", "reg_calls_sw", 5);
                env.Call("m", "sw_calls_reg", 5);
                env.Call("m", "sw_even", 50);
                env.Call("m", "sw_even", 51);
                env.Call("m", "reg_odd", 51);
                env.Call("m", "reg_odd", 200);
                env.Call("m", "reg_live", 3, 4);
                env.Call("m", "reg_pair", 5000000000L, 1.5f, 2.5);
                env.Call("m", "reg_calls_trapping_sw", 9);
                env.Call("m", "sw_calls_reg_loop", 4);
            });
            Assert.Equal("sw(5) = [i32:6]", log[0]);
            Assert.Equal("reg_calls_sw(5) = [i32:12]", log[1]);
            Assert.Equal("sw_calls_reg(5) = [i32:16]", log[2]);
            Assert.Equal("sw_even(50) = [i32:1]", log[3]);
            Assert.Equal("sw_even(51) = [i32:0]", log[4]);
            Assert.Equal("reg_odd(51) = [i32:1]", log[5]);
            Assert.Equal("reg_live(3,4) = [i32:334]", log[7]);
            Assert.Equal("reg_pair(5000000000,1.5,2.5) = [f64:0x4004000000000000 i32:1 f32:0x3fc00000 i64:5000000000]", log[8]);
            Assert.StartsWith("reg_calls_trapping_sw(9) = EXC TrapException", log[9]);
            Assert.Equal("sw_calls_reg_loop(4) = [i32:30]", log[10]);
        }

        private const string ExceptionWat = @"(module
  (tag $e (param i32))
  (func $thrower (param i32) (result i32)
    local.get 0 i32.const 1 i32.and
    if local.get 0 throw $e end
    local.get 0 i32.const 3 i32.mul)
  (func $mid (param i32) (result i32)
    local.get 0 i32.const 1 i32.add
    call $thrower
    i32.const 5 i32.add)
  (func $mid2 (param i32) (result i32)
    local.get 0 call $mid i32.const 1 i32.add)
  (func (export ""mid2"") (param i32) (result i32) local.get 0 call $mid2)
  (func (export ""top"") (param i32) (result i32)
    block $h (result i32)
      try_table (result i32) (catch $e $h)
        local.get 0 call $mid2
      end
      return
    end
    i32.const 1000 i32.add)
  (func (export ""catch_all"") (param i32) (result i32)
    block $h
      try_table (catch_all $h)
        local.get 0 call $mid2 drop
      end
      i32.const -1 return
    end
    i32.const -2)
  (func (export ""rethrower"") (param i32) (result i32)
    block $outer (result i32)
      try_table (result i32) (catch $e $outer)
        block $inner (result i32 exnref)
          try_table (result i32) (catch_ref $e $inner)
            local.get 0 call $mid2
          end
          return
        end
        throw_ref
      end
      return
    end
    i32.const 5000 i32.add))";

        [Fact]
        public void Exception_from_switch_callee_propagates_through_register_frames_to_a_switch_catch()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("m", ExceptionWat);
                env.ExpectReg("m", "mid2", true);
                env.ExpectReg("m", "top", false);
                env.ExpectReg("m", "catch_all", false);
                foreach (var x in new[] { 0, 1, 2, 3, 100, 101 }) env.Call("m", "top", x);
                foreach (var x in new[] { 0, 1 }) env.Call("m", "catch_all", x);
                foreach (var x in new[] { 0, 1 }) env.Call("m", "mid2", x);
                foreach (var x in new[] { 0, 1 }) env.Call("m", "rethrower", x);
                env.Call("m", "top", 2);
            });
            // x even: mid passes x+1 (odd), the thrower throws x+1, top adds 1000.
            Assert.Equal("top(0) = [i32:1001]", log[0]);
            Assert.Equal("top(2) = [i32:1003]", log[2]);
            // x odd: no throw, ((x+1)*3 + 5) + 1.
            Assert.Equal("top(1) = [i32:12]", log[1]);
            Assert.Equal("top(3) = [i32:18]", log[3]);
            Assert.Equal("catch_all(0) = [i32:-2]", log[6]);
            Assert.Equal("catch_all(1) = [i32:-1]", log[7]);
            Assert.StartsWith("mid2(0) = EXC UnhandledWasmException", log[8]);
            Assert.Equal("mid2(1) = [i32:12]", log[9]);
            Assert.Equal("top(2) = [i32:1003]", log[12]);
        }

        public delegate int HostTwo(int a, out int b);

        private const string HostWat = @"(module
  (import ""env"" ""h1"" (func $h1 (param i32) (result i32)))
  (import ""env"" ""h2"" (func $h2 (param i32 i64 f64) (result f64)))
  (import ""env"" ""sink"" (func $sink (param i32)))
  (import ""env"" ""two"" (func $two (param i32) (result i32 i32)))
  (import ""env"" ""boom"" (func $boom (param i32) (result i32)))
  (func (export ""call_h1"") (param i32) (result i32) local.get 0 call $h1 i32.const 10 i32.add)
  (func (export ""call_h2"") (param i32 i64 f64) (result f64)
    local.get 0 local.get 1 local.get 2 call $h2 f64.const 0.5 f64.add)
  (func (export ""loop_sink"") (param i32) (result i32)
    (local $i i32)
    loop
      local.get $i call $sink
      local.get $i i32.const 1 i32.add local.tee $i
      local.get 0 i32.lt_s
      br_if 0
    end
    local.get $i)
  (func (export ""call_two"") (param i32) (result i32 i32) local.get 0 call $two)
  (func (export ""live"") (param i32 i32) (result i32)
    local.get 0 i32.const 100 i32.mul
    local.get 1 call $h1
    i32.add
    local.get 0 i32.add
    local.get 1 i32.add)
  (func (export ""nested_args"") (param i32) (result i32)
    local.get 0 call $h1 call $h1 call $h1)
  (func (export ""call_boom"") (param i32) (result i32)
    local.get 0 i32.const 1 i32.add call $boom i32.const 1 i32.add))";

        [Fact]
        public void Host_functions_are_called_from_register_code()
        {
            var log = RegDiff.Run(env =>
            {
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "h1"), x => { env.Note($"h1({x})"); return x * 2 + 1; });
                env.Runtime.BindHostFunction<Func<int, long, double, double>>(("env", "h2"),
                    (a, b, c) => { env.Note($"h2({a},{b},{c})"); return a + b + c; });
                env.Runtime.BindHostFunction<Action<int>>(("env", "sink"), x => env.Note($"sink({x})"));
                env.Runtime.BindHostFunction<HostTwo>(("env", "two"), (int a, out int b) => { b = a + 100; return a * 2; });
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "boom"),
                    x => x > 5 ? throw new TrapException("host trap") : x);
                env.Load("m", HostWat);
                foreach (var f in new[] { "call_h1", "call_h2", "loop_sink", "call_two", "live", "nested_args", "call_boom" })
                    env.ExpectReg("m", f, true);
                env.Call("m", "call_h1", 4);
                env.Call("m", "call_h2", 1, 5000000000L, 0.25);
                env.Call("m", "loop_sink", 3);
                env.Call("m", "call_two", 7);
                env.Call("m", "live", 3, 4);
                env.Call("m", "nested_args", 1);
                env.Call("m", "call_boom", 1);
                env.Call("m", "call_boom", 9);
                env.Call("m", "call_h1", 4);
            });
            Assert.Contains("h1(4)", log);
            Assert.Contains("call_h1(4) = [i32:19]", log);
            Assert.Contains($"call_h2(1,5000000000,0.25) = [f64:0x{BitConverter.DoubleToInt64Bits(1 + 5000000000.0 + 0.25 + 0.5):x16}]", log);
            Assert.Contains("live(3,4) = [i32:316]", log);
            Assert.Contains("nested_args(1) = [i32:15]", log);
            Assert.Contains("call_boom(1) = [i32:3]", log);
            Assert.Contains(log, l => l.StartsWith("call_boom(9) = EXC TrapException: host trap"));
            Assert.Equal(1, log.Count(l => l == "sink(0)") );
        }

        private const string CallbackWat = @"(module
  (import ""env"" ""grow"" (func $grow (param i32) (result i32)))
  (import ""env"" ""cb"" (func $cb (param i32) (result i32)))
  (import ""env"" ""cb2"" (func $cb2 (param i32) (result i32)))
  (import ""env"" ""cb3"" (func $cb3 (param i32) (result i32)))
  (memory (export ""mem"") 1 4)
  (func (export ""g"") (param i32) (result i32)
    i32.const 0 i32.const 1 i32.store
    local.get 0 call $grow drop
    i32.const 65536 i32.const 77 i32.store
    memory.size
    i32.const 65536 i32.load i32.add
    i32.const 0 i32.load i32.add)
  (func (export ""g_loop"") (param i32) (result i32)
    (local $i i32) (local $sum i32)
    loop
      i32.const 1 call $grow drop
      local.get $i i32.const 1 i32.add local.tee $i
      i32.const 65536 i32.mul
      local.get $i i32.store
      local.get $sum local.get $i i32.add local.set $sum
      local.get $i local.get 0 i32.lt_s
      br_if 0
    end
    local.get $sum
    i32.const 196608 i32.load i32.add
    memory.size i32.add)
  (func (export ""dec"") (param i32) (result i32)
    local.get 0 i32.eqz
    if (result i32) i32.const 0
    else local.get 0 i32.const 1 i32.sub call $cb i32.const 1 i32.add end)
  (func (export ""mul3"") (param i32) (result i32) local.get 0 i32.const 3 i32.mul)
  (func (export ""div0"") (param i32) (result i32) local.get 0 i32.const 0 i32.div_s)
  (func (export ""cb_live"") (param i32) (result i32)
    (local $t i32)
    local.get 0 i32.const 7 i32.mul local.set $t
    local.get 0 i32.const 1000 i32.add
    local.get 0 call $cb2
    i32.add
    local.get $t i32.add)
  (func (export ""cb_trap"") (param i32) (result i32)
    local.get 0 call $cb3 i32.const 1 i32.add))";

        [Fact]
        public void Host_function_grows_memory_and_calls_back_into_exports()
        {
            var log = RegDiff.Run(env =>
            {
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "grow"), n =>
                {
                    var mem = env.Memory("m", "mem");
                    long before = mem.Size;
                    bool ok = mem.Grow(n);
                    env.Note($"grow({n}) {before}->{mem.Size} {ok}");
                    return ok ? 1 : 0;
                });
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb"), x => env.Invoke("m", "dec", x)[0].Data.Int32);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb2"), x => env.Invoke("m", "mul3", x)[0].Data.Int32);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb3"), x => env.Invoke("m", "div0", x)[0].Data.Int32);
                env.Load("m", CallbackWat);
                foreach (var f in new[] { "g", "g_loop", "dec", "mul3", "cb_live", "cb_trap" }) env.ExpectReg("m", f, true);
                env.Call("m", "dec", 10);
                env.Call("m", "cb_trap", 5);
                env.Call("m", "mul3", 4);
                env.Call("m", "g", 1);
                env.Note(env.MemHash("m", "mem"));
                env.Call("m", "g", 1);
                env.Call("m", "g", 0);
                env.Call("m", "g", 9);
                env.Note(env.MemHash("m", "mem"));
            });
            Assert.Contains("dec(10) = [i32:10]", log);
            Assert.Contains(log, l => l.StartsWith("cb_trap(5) = EXC TrapException"));
            Assert.Contains("g(1) = [i32:80]", log);
        }

        [Fact]
        public void Host_callback_with_operands_live_in_the_caller()
        {
            // cb_live(5) = (5 + 1000) + mul3(5) + 5 * 7, with the first term and the
            // product held in the caller across the host call. The switch runtime is
            // not compared: it drops the caller's operand stack when a host function
            // re-enters it.
            var logs = RegDiff.RunEach(env =>
            {
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "grow"), n => 0);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb"), x => env.Invoke("m", "dec", x)[0].Data.Int32);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb2"), x => env.Invoke("m", "mul3", x)[0].Data.Int32);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb3"), x => x);
                env.Load("m", CallbackWat);
                env.ExpectReg("m", "cb_live", true);
                env.Call("m", "cb_live", 5);
                env.Call("m", "cb_live", 0);
            });
            for (int m = 1; m < 3; m++)
            {
                Assert.Equal("cb_live(5) = [i32:1055]", logs[m][0]);
                Assert.Equal("cb_live(0) = [i32:1000]", logs[m][1]);
            }
        }

        [Fact]
        public void Host_growth_inside_a_loop_is_visible_to_the_register_code_that_follows()
        {
            RegDiff.Run(env =>
            {
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "grow"), n =>
                {
                    var mem = env.Memory("m", "mem");
                    return mem.Grow(n) ? 1 : 0;
                });
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb"), x => x);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb2"), x => x);
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "cb3"), x => x);
                env.Load("m", CallbackWat);
                env.ExpectReg("m", "g_loop", true);
                // Three grows reach the 4 page maximum; the fourth grow fails and the store traps.
                env.Call("m", "g_loop", 3);
                env.Note(env.MemHash("m", "mem"));
                env.Call("m", "g_loop", 1);
            });
        }

        private const string ModuleAWat = @"(module
  (memory (export ""mem"") 1 4)
  (func (export ""grow"") (param i32) (result i32) local.get 0 memory.grow)
  (func (export ""peek"") (param i32) (result i32) local.get 0 i32.load)
  (func (export ""poke"") (param i32 i32) local.get 0 local.get 1 i32.store)
  (func (export ""size"") (result i32) memory.size)
  (func (export ""triple"") (param i32) (result i32) local.get 0 i32.const 3 i32.mul)
  (func (export ""swfunc"") (param i32) (result i32) local.get 0 ref.null eq ref.null eq ref.eq i32.add))";

        private const string ModuleBWat = @"(module
  (import ""A"" ""mem"" (memory 1 4))
  (import ""A"" ""grow"" (func $g (param i32) (result i32)))
  (import ""A"" ""peek"" (func $peek (param i32) (result i32)))
  (import ""A"" ""triple"" (func $triple (param i32) (result i32)))
  (import ""A"" ""swfunc"" (func $sw (param i32) (result i32)))
  (func (export ""go"") (result i32 i32 i32)
    i32.const 0 i32.const 5 i32.store
    i32.const 1 call $g
    i32.const 65540 i32.const 9 i32.store
    i32.const 65540 i32.load
    memory.size)
  (func (export ""peek_a"") (param i32) (result i32) local.get 0 call $peek)
  (func (export ""read"") (param i32) (result i32) local.get 0 i32.load)
  (func (export ""write"") (param i32 i32) local.get 0 local.get 1 i32.store)
  (func (export ""grow_loop"") (param i32) (result i32)
    (local $i i32)
    loop
      i32.const 1 call $g drop
      local.get $i i32.const 1 i32.add local.tee $i
      i32.const 65536 i32.mul
      local.get $i i32.store
      local.get $i local.get 0 i32.lt_s
      br_if 0
    end
    memory.size)
  (func (export ""triples"") (param i32) (result i32)
    (local $s i32)
    loop
      local.get $s local.get 0 call $triple i32.add local.set $s
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    local.get $s)
  (func (export ""via_sw"") (param i32) (result i32)
    local.get 0 call $sw i32.const 10 i32.mul))";

        [Fact]
        public void Two_modules_share_memory_and_growth_in_the_callee_is_seen_by_the_caller()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("A", ModuleAWat);
                env.Load("B", ModuleBWat);
                env.ExpectReg("A", "grow", true);
                env.ExpectReg("A", "triple", true);
                env.ExpectReg("A", "swfunc", false);
                foreach (var f in new[] { "go", "peek_a", "grow_loop", "triples", "via_sw" }) env.ExpectReg("B", f, true);
                env.Call("B", "go");
                env.Note(env.MemHash("A", "mem"));
                env.Call("A", "peek", 65540);
                env.Call("B", "peek_a", 65540);
                env.Call("A", "poke", 65544, 123);
                env.Call("B", "read", 65544);
                env.Call("B", "write", 65548, 321);
                env.Call("A", "peek", 65548);
                env.Call("B", "triples", 4);
                env.Call("B", "via_sw", 4);
                env.Call("B", "go");
                env.Call("B", "go");
                env.Call("B", "read", 4 * 65536);
                env.Call("B", "grow_loop", 1);
                env.Call("A", "size");
                env.Note(env.MemHash("A", "mem"));
            });
            Assert.Equal("go() = [i32:1 i32:9 i32:2]", log[0]);
            Assert.Equal("peek(65540) = [i32:9]", log[2]);
            Assert.Equal("peek_a(65540) = [i32:9]", log[3]);
            Assert.Equal("read(65544) = [i32:123]", log[5]);
            Assert.Equal("peek(65548) = [i32:321]", log[7]);
            Assert.Equal("triples(4) = [i32:30]", log[8]);
            Assert.Equal("via_sw(4) = [i32:50]", log[9]);
        }

        // ================================================================
        // 5. Memory
        // ================================================================

        private sealed class MemOp
        {
            public readonly string Op, Type;
            public readonly int Width;
            public MemOp(string op, string type, int width) { Op = op; Type = type; Width = width; }
            public string Id => Op.Replace('.', '_');
        }

        private static readonly MemOp[] LoadOps =
        {
            new MemOp("i32.load", "i32", 4), new MemOp("i32.load8_s", "i32", 1), new MemOp("i32.load8_u", "i32", 1),
            new MemOp("i32.load16_s", "i32", 2), new MemOp("i32.load16_u", "i32", 2),
            new MemOp("i64.load", "i64", 8), new MemOp("i64.load8_s", "i64", 1), new MemOp("i64.load8_u", "i64", 1),
            new MemOp("i64.load16_s", "i64", 2), new MemOp("i64.load16_u", "i64", 2),
            new MemOp("i64.load32_s", "i64", 4), new MemOp("i64.load32_u", "i64", 4),
            new MemOp("f32.load", "f32", 4), new MemOp("f64.load", "f64", 8),
        };

        private static readonly MemOp[] StoreOps =
        {
            new MemOp("i32.store", "i32", 4), new MemOp("i32.store8", "i32", 1), new MemOp("i32.store16", "i32", 2),
            new MemOp("i64.store", "i64", 8), new MemOp("i64.store8", "i64", 1), new MemOp("i64.store16", "i64", 2),
            new MemOp("i64.store32", "i64", 4), new MemOp("f32.store", "f32", 4), new MemOp("f64.store", "f64", 8),
        };

        // The last eight bytes of the page hold 88 99 aa bb cc dd ee ff.
        private const ulong TailWord = 0xffeeddccbbaa9988UL;

        private static string MemEdgeModule()
        {
            var sb = new StringBuilder(@"(module
  (memory (export ""mem"") 1)
  (data (i32.const 65528) ""\88\99\aa\bb\cc\dd\ee\ff"")
  (func (export ""reset"") i32.const 65528 i64.const 0xffeeddccbbaa9988 i64.store)
  (func (export ""tail"") (result i64) i32.const 65528 i64.load)
");
            foreach (var l in LoadOps)
            {
                int w = l.Width, last = 65536 - w;
                sb.Append($"(func (export \"ld_{l.Id}\") (param i32) (result {l.Type}) local.get 0 {l.Op})\n");
                sb.Append($"(func (export \"ldo_{l.Id}\") (param i32) (result {l.Type}) local.get 0 {l.Op} offset={last})\n");
                sb.Append($"(func (export \"ldo2_{l.Id}\") (param i32) (result {l.Type}) local.get 0 {l.Op} offset={last + 1})\n");
                sb.Append($"(func (export \"ldbig_{l.Id}\") (param i32) (result {l.Type}) local.get 0 {l.Op} offset=4294967295)\n");
                sb.Append($"(func (export \"ldc_{l.Id}\") (result {l.Type}) i32.const {last} {l.Op})\n");
                sb.Append($"(func (export \"ldx_{l.Id}\") (result {l.Type}) i32.const {last + 1} {l.Op})\n");
                sb.Append($"(func (export \"ldd_{l.Id}\") (param i32) (result {l.Type}) (local $r {l.Type}) local.get 0 {l.Op} local.set $r local.get $r)\n");
            }
            foreach (var st in StoreOps)
            {
                int w = st.Width, last = 65536 - w;
                string t = st.Type;
                string cv = t == "i32" ? "0x7a8b9cad" : t == "i64" ? "0x1122334455667788" : t == "f32" ? "-1.5" : "2.5";
                sb.Append($"(func (export \"st_{st.Id}\") (param i32 {t}) local.get 0 local.get 1 {st.Op})\n");
                sb.Append($"(func (export \"sto_{st.Id}\") (param i32 {t}) local.get 0 local.get 1 {st.Op} offset={last})\n");
                sb.Append($"(func (export \"stbig_{st.Id}\") (param i32 {t}) local.get 0 local.get 1 {st.Op} offset=4294967295)\n");
                sb.Append($"(func (export \"stc_{st.Id}\") (param i32) local.get 0 {t}.const {cv} {st.Op})\n");
                sb.Append($"(func (export \"sta_{st.Id}\") (param {t}) i32.const {last} local.get 0 {st.Op})\n");
                sb.Append($"(func (export \"stx_{st.Id}\") (param {t}) i32.const {last + 1} local.get 0 {st.Op})\n");
                sb.Append($"(func (export \"stac_{st.Id}\") i32.const {last} {t}.const {cv} {st.Op})\n");
                sb.Append($"(func (export \"stacx_{st.Id}\") i32.const {last + 1} {t}.const {cv} {st.Op})\n");
            }
            return sb.Append(")").ToString();
        }

        private static object StoreArg(string t)
            => t == "i32" ? (object)0x7a8b9cad : t == "i64" ? 0x1122334455667788L : t == "f32" ? (object)(-1.5f) : 2.5;

        private static ulong StoreBits(string t)
            => t == "i32" ? 0x7a8b9cadUL : t == "i64" ? 0x1122334455667788UL
             : t == "f32" ? (uint)BitConverter.SingleToInt32Bits(-1.5f) : (ulong)BitConverter.DoubleToInt64Bits(2.5);

        private static long TailAfterStoreAtEnd(MemOp st)
        {
            int w = st.Width;
            ulong mask = w == 8 ? ulong.MaxValue : (1UL << (8 * w)) - 1;
            ulong low = StoreBits(st.Type) & mask;
            ulong word = w == 8 ? low : (TailWord & ~(mask << (64 - 8 * w))) | (low << (64 - 8 * w));
            return (long)word;
        }

        [Fact]
        public void Memory_loads_at_the_last_valid_address_and_one_past()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("m", MemEdgeModule());
                foreach (var l in LoadOps)
                {
                    int w = l.Width, last = 65536 - w;
                    foreach (var f in new[] { "ld", "ldo", "ldo2", "ldbig", "ldc", "ldx", "ldd" })
                        env.ExpectReg("m", $"{f}_{l.Id}", true);
                    foreach (var a in new[] { 0, 1, last, last + 1, 65535, 65536, -1, int.MinValue, int.MaxValue })
                    {
                        env.Call("m", "ld_" + l.Id, a);
                        env.Call("m", "ldd_" + l.Id, a);
                    }
                    foreach (var a in new[] { 0, 1, 2, -1, -2 })
                    {
                        env.Call("m", "ldo_" + l.Id, a);
                        env.Call("m", "ldo2_" + l.Id, a);
                        env.Call("m", "ldbig_" + l.Id, a);
                    }
                    env.Call("m", "ldc_" + l.Id);
                    env.Call("m", "ldx_" + l.Id);
                }
            });
            Assert.Contains("ld_i32_load(65532) = [i32:-1122868]", log);
            Assert.Contains("ld_i32_load8_s(65535) = [i32:-1]", log);
            Assert.Contains("ld_i32_load8_u(65535) = [i32:255]", log);
            Assert.Contains("ld_i32_load16_s(65534) = [i32:-18]", log);
            Assert.Contains("ld_i32_load16_u(65534) = [i32:65518]", log);
            Assert.Contains("ld_i64_load(65528) = [i64:-4822678189205112]", log);
            Assert.Contains("ld_i64_load32_s(65532) = [i64:-1122868]", log);
            Assert.Contains("ld_i64_load32_u(65532) = [i64:4293844428]", log);
            Assert.Contains("ld_i64_load16_u(65534) = [i64:65518]", log);
            Assert.Contains("ldc_i64_load8_s() = [i64:-1]", log);
            Assert.Contains("ld_i32_load(65533) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("ld_i32_load8_u(65536) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("ld_i32_load(-1) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("ldo_i32_load(1) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("ldo_i32_load(-1) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("ldx_f64_load() = EXC TrapException: out-of-bounds memory access", log);
            Assert.Equal(0, log.Count(l => l.StartsWith("ldbig_") && !l.Contains("EXC")));
            Assert.Equal(0, log.Count(l => l.StartsWith("ldo2_") && l.EndsWith("]") && !l.StartsWith("ldo2_x") && !l.Contains("(0)") && !l.Contains("-")));
        }

        [Fact]
        public void Memory_stores_at_the_last_valid_address_and_one_past()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("m", MemEdgeModule());
                foreach (var st in StoreOps)
                {
                    int w = st.Width, last = 65536 - w;
                    var v = StoreArg(st.Type);
                    foreach (var f in new[] { "st", "sto", "stbig", "stc", "sta", "stx", "stac", "stacx" })
                        env.ExpectReg("m", $"{f}_{st.Id}", true);
                    foreach (var a in new[] { last, last + 1, 65535, 65536, -1, int.MaxValue })
                    {
                        env.Call("m", "reset");
                        env.Call("m", "st_" + st.Id, a, v);
                        env.Call("m", "tail");
                        env.Note(env.MemHash("m", "mem"));
                        env.Call("m", "reset");
                        env.Call("m", "stc_" + st.Id, a);
                        env.Call("m", "tail");
                    }
                    foreach (var a in new[] { 0, 1, -1 })
                    {
                        env.Call("m", "reset");
                        env.Call("m", "sto_" + st.Id, a, v);
                        env.Call("m", "tail");
                        env.Call("m", "stbig_" + st.Id, a, v);
                    }
                    env.Call("m", "reset");
                    env.Call("m", "sta_" + st.Id, v);
                    env.Call("m", "tail");
                    env.Call("m", "reset");
                    env.Call("m", "stx_" + st.Id, v);
                    env.Call("m", "tail");
                    env.Call("m", "reset");
                    env.Call("m", "stac_" + st.Id);
                    env.Call("m", "tail");
                    env.Call("m", "reset");
                    env.Call("m", "stacx_" + st.Id);
                    env.Call("m", "tail");
                    env.Note(env.MemHash("m", "mem"));
                }
            });
            // Every in-bounds store at the last valid address leaves exactly its own width of bytes changed.
            foreach (var st in StoreOps)
            {
                string expect = $"tail() = [i64:{TailAfterStoreAtEnd(st)}]";
                int i = log.IndexOf($"st_{st.Id}({65536 - st.Width},{FormatArg(StoreArg(st.Type))}) = []");
                Assert.True(i >= 0, $"missing in-bounds store line for {st.Op}");
                Assert.Equal(expect, log[i + 1]);
                int c = log.IndexOf($"stac_{st.Id}() = []");
                Assert.True(c >= 0);
                Assert.Equal(expect, log[c + 1]);
                // A trapping store writes nothing.
                int x = log.IndexOf($"stacx_{st.Id}() = EXC TrapException: out-of-bounds memory access");
                Assert.True(x >= 0, $"missing trapping store line for {st.Op}");
                Assert.Equal($"tail() = [i64:{unchecked((long)TailWord)}]", log[x + 1]);
            }
        }

        private static string FormatArg(object o) => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture)!;

        [Fact]
        public void Memory_size_grow_copy_and_fill_including_traps()
        {
            const string wat = @"(module
  (memory (export ""mem"") 1 3)
  (data (i32.const 0) ""\01\02\03\04\05\06\07\08\09\0a\0b\0c\0d\0e\0f\10"")
  (func (export ""size"") (result i32) memory.size)
  (func (export ""grow"") (param i32) (result i32) local.get 0 memory.grow)
  (func (export ""grow_then_store"") (param i32 i32) (result i32)
    local.get 0 memory.grow drop
    local.get 1 i32.const 123 i32.store
    local.get 1 i32.load)
  (func (export ""copy"") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.copy)
  (func (export ""copy_c"") (param i32) i32.const 100 local.get 0 i32.const 16 memory.copy)
  (func (export ""copy_cc"") i32.const 4 i32.const 0 i32.const 12 memory.copy)
  (func (export ""fill"") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.fill)
  (func (export ""fill_c"") (param i32) local.get 0 i32.const 0x1ff i32.const 8 memory.fill)
  (func (export ""fill_n"") (param i32) i32.const 64 i32.const 7 local.get 0 memory.fill)
  (func (export ""peek"") (param i32) (result i32) local.get 0 i32.load8_u)
  (func (export ""poke"") (param i32 i32) local.get 0 local.get 1 i32.store8))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "size", "grow", "grow_then_store", "copy", "copy_c", "copy_cc", "fill", "fill_c", "fill_n" })
                    env.ExpectReg("m", f, true);
                void Mem() => env.Note(env.MemHash("m", "mem"));
                env.Call("m", "copy", 100, 0, 16); Mem();
                env.Call("m", "copy", 2, 0, 8); Mem();
                env.Call("m", "copy", 0, 2, 8); Mem();
                env.Call("m", "copy_cc"); Mem();
                env.Call("m", "copy_c", 4); Mem();
                env.Call("m", "copy", 65536, 0, 0); Mem();
                env.Call("m", "copy", 0, 65536, 0); Mem();
                env.Call("m", "copy", 65537, 0, 0); Mem();
                env.Call("m", "copy", 0, 65537, 0); Mem();
                env.Call("m", "copy", 65535, 0, 2); Mem();
                env.Call("m", "copy", 0, 65535, 2); Mem();
                env.Call("m", "copy", 0, 0, -1); Mem();
                env.Call("m", "copy", 65528, 0, 8); Mem();
                env.Call("m", "fill", 0, 0x1ff, 4); Mem();
                env.Call("m", "fill", 65532, 1, 4); Mem();
                env.Call("m", "fill", 65533, 2, 4); Mem();
                env.Call("m", "fill", 65536, 3, 0); Mem();
                env.Call("m", "fill", 65537, 3, 0); Mem();
                env.Call("m", "fill", 0, 9, -1); Mem();
                env.Call("m", "fill_c", 20); Mem();
                env.Call("m", "fill_c", 65530); Mem();
                env.Call("m", "fill_n", 5); Mem();
                env.Call("m", "fill_n", 65500); Mem();
                env.Call("m", "peek", 20);
                env.Call("m", "peek", 27);
                env.Call("m", "peek", 28);
                env.Call("m", "size");
                env.Call("m", "grow", 1);
                env.Call("m", "size");
                env.Call("m", "peek", 65537);
                env.Call("m", "grow_then_store", 0, 131080);
                env.Call("m", "grow_then_store", 1, 131080);
                env.Call("m", "size");
                env.Call("m", "grow", 1);
                env.Call("m", "grow", 0);
                env.Call("m", "grow", 65536);
                env.Call("m", "size");
                env.Call("m", "fill", 196600, 5, 8); Mem();
                env.Call("m", "fill", 196600, 5, 9); Mem();
                env.Call("m", "copy", 196600, 0, 8); Mem();
                env.Call("m", "copy", 0, 196601, 8); Mem();
            });
            Assert.Equal("copy(100,0,16) = []", log[0]);
            Assert.Contains("copy(65535,0,2) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("copy(0,0,-1) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("copy(65537,0,0) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("fill(65536,3,0) = []", log);
            Assert.Contains("fill(65537,3,0) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("peek(20) = [i32:255]", log);
            Assert.Contains("grow(1) = [i32:1]", log);
            Assert.Contains("grow_then_store(0,131080) = EXC TrapException: out-of-bounds memory access", log);
            Assert.Contains("grow_then_store(1,131080) = [i32:123]", log);
            Assert.Contains("grow(1) = [i32:-1]", log);
            Assert.Contains("grow(0) = [i32:3]", log);
            Assert.Contains("fill(196600,5,8) = []", log);
            Assert.Contains("fill(196600,5,9) = EXC TrapException: out-of-bounds memory access", log);
        }

        [Fact]
        public void Memory_grow_by_a_delta_above_the_signed_range_fails_and_keeps_the_size()
        {
            const string wat = @"(module
  (memory (export ""mem"") 1 3)
  (func (export ""grow"") (param i32) (result i32) local.get 0 memory.grow)
  (func (export ""size"") (result i32) memory.size))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                env.ExpectReg("m", "grow", true);
                env.Call("m", "grow", -1);
                env.Call("m", "size");
                env.Call("m", "grow", int.MinValue);
                env.Call("m", "size");
                env.Call("m", "grow", 1);
                env.Call("m", "size");
            });
            Assert.Equal("grow(-1) = [i32:-1]", log[0]);
            Assert.Equal("size() = [i32:1]", log[1]);
            Assert.Equal("grow(-2147483648) = [i32:-1]", log[2]);
            Assert.Equal("size() = [i32:1]", log[3]);
            Assert.Equal("grow(1) = [i32:1]", log[4]);
            Assert.Equal("size() = [i32:2]", log[5]);
        }

        [Fact]
        public void Memory_copy_with_overlapping_ranges_moves_like_memmove()
        {
            const string wat = @"(module
  (memory (export ""mem"") 1)
  (data (i32.const 0) ""\01\02\03\04\05\06\07\08"")
  (func (export ""copy"") (param i32 i32 i32) local.get 0 local.get 1 local.get 2 memory.copy)
  (func (export ""word"") (param i32) (result i64) local.get 0 i64.load))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                env.ExpectReg("m", "copy", true);
                env.Call("m", "copy", 2, 0, 6);
                env.Call("m", "word", 0);
                env.Call("m", "copy", 0, 2, 6);
                env.Call("m", "word", 0);
            });
            Assert.Equal("word(0) = [i64:" + (long)0x0605040302010201UL + "]", log[1]);
        }

        [Fact]
        public void Module_without_memory_runs_arithmetic_and_calls()
        {
            const string wat = @"(module
  (func $inc (param i32) (result i32) local.get 0 i32.const 1 i32.add)
  (func (export ""f"") (param i32) (result i32) local.get 0 call $inc call $inc)
  (func (export ""loop"") (param i32) (result i32)
    (local $s i32)
    loop
      local.get $s local.get 0 i32.add local.set $s
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    local.get $s))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                env.ExpectReg("m", "f", true);
                env.ExpectReg("m", "loop", true);
                env.Call("m", "f", 5);
                env.Call("m", "loop", 10);
            });
            Assert.Equal("f(5) = [i32:7]", log[0]);
            Assert.Equal("loop(10) = [i32:55]", log[1]);
        }

        // ================================================================
        // 6. Numerics through register code
        // ================================================================

        [Fact]
        public void Numerics_division_and_remainder_traps_and_edges()
        {
            var sb = new StringBuilder("(module\n");
            foreach (var t in new[] { "i32", "i64" })
                foreach (var op in new[] { "div_s", "div_u", "rem_s", "rem_u" })
                {
                    sb.Append($"(func (export \"{t}_{op}\") (param {t} {t}) (result {t}) local.get 0 local.get 1 {t}.{op})\n");
                    sb.Append($"(func (export \"{t}_{op}_z\") (param {t}) (result {t}) local.get 0 {t}.const 0 {t}.{op})\n");
                    sb.Append($"(func (export \"{t}_{op}_m1\") (param {t}) (result {t}) local.get 0 {t}.const -1 {t}.{op})\n");
                    sb.Append($"(func (export \"{t}_{op}_l\") (param {t}) (result {t}) {t}.const 7 local.get 0 {t}.{op})\n");
                }
            sb.Append(")");
            var log = RegDiff.Run(env =>
            {
                env.Load("m", sb.ToString());
                foreach (var op in new[] { "div_s", "div_u", "rem_s", "rem_u" })
                {
                    env.ExpectReg("m", "i32_" + op, true);
                    env.ExpectReg("m", "i64_" + op + "_z", true);
                    foreach (var (a, b) in new[] { (7, 0), (int.MinValue, -1), (int.MinValue, 1), (-7, 2), (7, -2), (-1, 2), (int.MinValue, int.MinValue) })
                        env.Call("m", "i32_" + op, a, b);
                    foreach (var (a, b) in new[] { (7L, 0L), (long.MinValue, -1L), (long.MinValue, 1L), (-7L, 2L), (7L, -2L), (-1L, 2L), (long.MinValue, long.MinValue) })
                        env.Call("m", "i64_" + op, a, b);
                    foreach (var x in new[] { 0, 1, -1, int.MinValue })
                    {
                        env.Call("m", "i32_" + op + "_z", x);
                        env.Call("m", "i32_" + op + "_m1", x);
                        env.Call("m", "i32_" + op + "_l", x);
                    }
                    foreach (var x in new[] { 0L, 1L, -1L, long.MinValue })
                    {
                        env.Call("m", "i64_" + op + "_z", x);
                        env.Call("m", "i64_" + op + "_m1", x);
                        env.Call("m", "i64_" + op + "_l", x);
                    }
                }
            });
            Assert.Contains("i32_div_s(7,0) = EXC TrapException: integer divide by zero", log);
            Assert.Contains("i32_div_s(-2147483648,-1) = EXC TrapException: integer overflow", log);
            Assert.Contains("i32_div_s(-7,2) = [i32:-3]", log);
            Assert.Contains("i32_div_u(-1,2) = [i32:2147483647]", log);
            Assert.Contains("i32_rem_s(-2147483648,-1) = [i32:0]", log);
            Assert.Contains("i32_rem_s(-7,2) = [i32:-1]", log);
            Assert.Contains("i32_rem_u(7,0) = EXC TrapException: integer divide by zero", log);
            Assert.Contains("i64_div_s(-9223372036854775808,-1) = EXC TrapException: integer overflow", log);
            Assert.Contains("i64_rem_s(-9223372036854775808,-1) = [i64:0]", log);
            Assert.Contains("i64_div_u(-1,2) = [i64:9223372036854775807]", log);
            Assert.Contains("i64_div_s_z(1) = EXC TrapException: integer divide by zero", log);
            Assert.Contains("i64_rem_u_m1(-1) = [i64:0]", log);
            Assert.Contains("i32_div_s_m1(-2147483648) = EXC TrapException: integer overflow", log);
            Assert.Contains("i32_rem_s_m1(-2147483648) = [i32:0]", log);
        }

        [Fact]
        public void Numerics_shifts_and_rotates_use_the_count_modulo_the_width()
        {
            var log = RegDiff.Run(env =>
            {
                var sb = new StringBuilder("(module\n");
                foreach (var t in new[] { "i32", "i64" })
                    foreach (var op in new[] { "shl", "shr_s", "shr_u", "rotl", "rotr" })
                    {
                        sb.Append($"(func (export \"{t}_{op}\") (param {t} {t}) (result {t}) local.get 0 local.get 1 {t}.{op})\n");
                        sb.Append($"(func (export \"{t}_{op}_k\") (param {t}) (result {t}) local.get 0 {t}.const 33 {t}.{op})\n");
                        sb.Append($"(func (export \"{t}_{op}_kk\") (param {t}) (result {t}) {t}.const -8 local.get 0 {t}.{op})\n");
                    }
                env.Load("m", sb.Append(")").ToString());
                foreach (var op in new[] { "shl", "shr_s", "shr_u", "rotl", "rotr" })
                {
                    env.ExpectReg("m", "i32_" + op + "_k", true);
                    env.ExpectReg("m", "i64_" + op + "_kk", true);
                    foreach (var c in new[] { 0, 1, 31, 32, 33, 63, 64, 65, -1, int.MinValue })
                    {
                        env.Call("m", "i32_" + op, unchecked((int)0x80000001), c);
                        env.Call("m", "i32_" + op + "_kk", c);
                        env.Call("m", "i64_" + op, unchecked((long)0x8000000000000001UL), (long)c);
                        env.Call("m", "i64_" + op + "_kk", (long)c);
                    }
                    env.Call("m", "i32_" + op + "_k", unchecked((int)0x80000001));
                    env.Call("m", "i64_" + op + "_k", unchecked((long)0x8000000000000001UL));
                }
            });
            Assert.Contains("i32_shl(-2147483647,32) = [i32:-2147483647]", log);
            Assert.Contains("i32_shl(-2147483647,33) = [i32:2]", log);
            Assert.Contains("i32_shr_s(-2147483647,33) = [i32:-1073741824]", log);
            Assert.Contains("i32_shr_u(-2147483647,33) = [i32:1073741824]", log);
            Assert.Contains("i32_rotl(-2147483647,33) = [i32:3]", log);
            Assert.Contains("i32_rotr(-2147483647,33) = [i32:-1073741824]", log);
            Assert.Contains("i64_shl(-9223372036854775807,64) = [i64:-9223372036854775807]", log);
            Assert.Contains("i64_rotl(-9223372036854775807,65) = [i64:3]", log);
            Assert.Contains("i32_shr_s_kk(32) = [i32:-8]", log);
            Assert.Contains("i32_shl_kk(33) = [i32:-16]", log);
        }

        /// <summary>
        /// Calls a binary float export. The bits of the result are compared across engines
        /// unless both operands are NaN and the operation is arithmetic, where they are open.
        /// </summary>
        private static void BinaryFloat(DiffEnv env, string t, string op, object x, object y)
        {
            bool bothNaN = IsNaN(x) && IsNaN(y);
            if (bothNaN && op != "copysign") env.CallNanOpen(t, "b_" + op, x, y);
            else env.Call(t, "b_" + op, x, y);
        }

        private static bool IsNaN(object o) => o is float f ? float.IsNaN(f) : o is double d && double.IsNaN(d);

        private static readonly string[] FloatUnary = { "abs", "neg", "ceil", "floor", "trunc", "nearest", "sqrt" };

        private static object[] FloatValues(string t, bool payloadNans = false)
        {
            if (payloadNans)
                return t == "f32"
                    ? new object[] { 1.5f, -0f, BitConverter.Int32BitsToSingle(0x7fa00000), BitConverter.Int32BitsToSingle(0x7fc12345), BitConverter.Int32BitsToSingle(unchecked((int)0xffa54321)) }
                    : new object[] { 1.5, -0.0, BitConverter.Int64BitsToDouble(0x7ff4000000000000), BitConverter.Int64BitsToDouble(0x7ff8000000012345), BitConverter.Int64BitsToDouble(unchecked((long)0xfff4abcd00000000UL)) };
            if (t == "f32")
                return new object[]
                {
                    0f, -0f, 0.5f, -0.5f, 1.5f, -1.5f, 2.5f, -2.5f, 8388609f, 1e30f, -1e30f, 3.4e38f, 1.17549435e-38f, 1e-45f,
                    float.PositiveInfinity, float.NegativeInfinity,
                    BitConverter.Int32BitsToSingle(0x7fc00000), BitConverter.Int32BitsToSingle(unchecked((int)0xffc00000)),
                };
            return new object[]
            {
                0.0, -0.0, 0.5, -0.5, 1.5, -1.5, 2.5, -2.5, 4503599627370497.0, 1e300, -1e300, 1.7e308, 2.2250738585072014e-308, 5e-324,
                double.PositiveInfinity, double.NegativeInfinity,
                BitConverter.Int64BitsToDouble(0x7ff8000000000000), BitConverter.Int64BitsToDouble(unchecked((long)0xfff8000000000000UL)),
            };
        }

        [Fact]
        public void Numerics_float_nan_payloads_pass_through_unary_and_binary_ops_alike()
        {
            RegDiff.Run(env =>
            {
                foreach (var t in new[] { "f32", "f64" })
                {
                    var sb = new StringBuilder("(module\n");
                    foreach (var op in FloatUnary)
                        sb.Append($"(func (export \"u_{op}\") (param {t}) (result {t}) local.get 0 {t}.{op})\n");
                    foreach (var op in new[] { "add", "sub", "mul", "div", "min", "max", "copysign" })
                        sb.Append($"(func (export \"b_{op}\") (param {t} {t}) (result {t}) local.get 0 local.get 1 {t}.{op})\n");
                    sb.Append($"(func (export \"cvt\") (param {(t == "f32" ? "f32" : "f64")}) (result {(t == "f32" ? "f64" : "f32")}) local.get 0 {(t == "f32" ? "f64.promote_f32" : "f32.demote_f64")})\n");
                    env.Load(t, sb.Append(")").ToString());
                    var vs = FloatValues(t, true);
                    foreach (var op in FloatUnary)
                        foreach (var v in vs) env.Call(t, "u_" + op, v);
                    foreach (var op in new[] { "add", "sub", "mul", "div", "min", "max", "copysign" })
                        foreach (var x in vs)
                            foreach (var y in vs)
                                BinaryFloat(env, t, op, x, y);
                    foreach (var v in vs) env.Call(t, "cvt", v);
                }
            });
        }

        [Fact]
        public void Numerics_float_unary_min_max_and_copysign_with_nan_and_signed_zero()
        {
            var log = RegDiff.Run(env =>
            {
                foreach (var t in new[] { "f32", "f64" })
                {
                    var sb = new StringBuilder("(module\n");
                    foreach (var op in FloatUnary)
                    {
                        sb.Append($"(func (export \"u_{op}\") (param {t}) (result {t}) local.get 0 {t}.{op})\n");
                        sb.Append($"(func (export \"ud_{op}\") (param {t}) (result {t}) (local $r {t}) local.get 0 {t}.{op} local.set $r local.get $r)\n");
                    }
                    foreach (var op in new[] { "min", "max", "copysign" })
                        sb.Append($"(func (export \"b_{op}\") (param {t} {t}) (result {t}) local.get 0 {t}.{op} )\n".Replace("local.get 0 ", "local.get 0 local.get 1 "));
                    env.Load(t, sb.Append(")").ToString());
                    var vs = FloatValues(t);
                    foreach (var op in FloatUnary)
                    {
                        env.ExpectReg(t, "u_" + op, true);
                        env.ExpectReg(t, "ud_" + op, true);
                        foreach (var v in vs)
                        {
                            string a = env.Call(t, "u_" + op, v);
                            string b = env.Call(t, "ud_" + op, v);
                            Assert.Equal(a, b);
                        }
                    }
                    foreach (var op in new[] { "min", "max", "copysign" })
                    {
                        env.ExpectReg(t, "b_" + op, true);
                        foreach (var x in vs)
                            foreach (var y in vs)
                                BinaryFloat(env, t, op, x, y);
                    }
                }
            });
            Assert.Contains("u_nearest(0.5) = [f32:0x00000000]", log);
            Assert.Contains("u_nearest(1.5) = [f32:0x40000000]", log);
            Assert.Contains("u_nearest(2.5) = [f32:0x40000000]", log);
            Assert.Contains("u_nearest(-0.5) = [f32:0x80000000]", log);
            Assert.Contains("u_ceil(-0.5) = [f32:0x80000000]", log);
            Assert.Contains("u_trunc(-1.5) = [f32:0xbf800000]", log);
            Assert.Contains("b_min(0,-0) = [f32:0x80000000]", log);
            Assert.Contains("b_min(-0,0) = [f32:0x80000000]", log);
            Assert.Contains("b_max(0,-0) = [f32:0x00000000]", log);
            Assert.Contains("b_max(-0,0) = [f32:0x00000000]", log);
            Assert.Contains("b_min(1.5,-Infinity) = [f32:0xff800000]", log);
            Assert.Contains("b_copysign(1.5,-0) = [f32:0xbfc00000]", log);
            Assert.Contains("u_nearest(2.5) = [f64:0x4000000000000000]", log);
            Assert.Contains("u_nearest(-0.5) = [f64:0x8000000000000000]", log);
            Assert.Contains("b_min(0,-0) = [f64:0x8000000000000000]", log);
            Assert.Contains("b_max(-0,0) = [f64:0x0000000000000000]", log);
            // A NaN operand gives a NaN result for min and max.
            Assert.Contains(log, l => l.StartsWith("b_min(NaN,1.5) = [f32:0x7fc") || l.StartsWith("b_min(NaN,1.5) = [f32:0xffc"));
            Assert.Contains(log, l => l.StartsWith("b_max(1.5,NaN) = [f64:0x7ff8") || l.StartsWith("b_max(1.5,NaN) = [f64:0xfff8"));
        }

        [Fact]
        public void Numerics_i64_trunc_of_an_out_of_range_f32_traps_with_integer_overflow()
        {
            const string wat = @"(module
  (func (export ""s"") (param f32) (result i64) local.get 0 i64.trunc_f32_s)
  (func (export ""u"") (param f32) (result i64) local.get 0 i64.trunc_f32_u)
  (func (export ""sd"") (param f64) (result i64) local.get 0 i64.trunc_f64_s)
  (func (export ""ud"") (param f64) (result i64) local.get 0 i64.trunc_f64_u))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                foreach (var f in new[] { "s", "u", "sd", "ud" }) env.ExpectReg("m", f, true);
                foreach (var v in new[] { 9.223372E18f, 1.8446743E19f, 1.8446744E19f, 3e38f })
                {
                    env.Call("m", "s", v);
                    env.Call("m", "u", v);
                }
                foreach (var v in new[] { 9223372036854775808.0, 18446744073709551616.0, 1e300 })
                {
                    env.Call("m", "sd", v);
                    env.Call("m", "ud", v);
                }
            });
            // 2^63 and above cannot be represented by the signed result; 2^64 and above by the unsigned one.
            Assert.All(log.Where(l => l.StartsWith("s(") || l.StartsWith("sd(")),
                l => Assert.EndsWith("= EXC TrapException: integer overflow", l));
            Assert.Equal($"u({FormatArg(9.223372E18f)}) = [i64:-9223372036854775808]", log[1]);
            Assert.EndsWith("= EXC TrapException: integer overflow", log[7]);
        }

        private static string FloatLit(object v)
        {
            if (v is float f)
            {
                if (float.IsNaN(f)) return "nan";
                if (float.IsPositiveInfinity(f)) return "inf";
                if (float.IsNegativeInfinity(f)) return "-inf";
                if (f == 0f && float.IsNegative(f)) return "-0";
                return f.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            }
            var d = (double)v;
            if (double.IsNaN(d)) return "nan";
            if (double.IsPositiveInfinity(d)) return "inf";
            if (double.IsNegativeInfinity(d)) return "-inf";
            if (d == 0.0 && double.IsNegative(d)) return "-0";
            return d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Literal(string t, object v)
            => t == "f32" || t == "f64" ? FloatLit(v) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;

        private static object[] ConversionValues(string t)
        {
            switch (t)
            {
                case "i32":
                    return new object[] { 0, 1, -1, 127, 128, 255, 256, 32767, 32768, 65535, 65536, int.MinValue, int.MaxValue, 0x12345678 };
                case "i64":
                    return new object[]
                    {
                        0L, 1L, -1L, 127L, 128L, 255L, 32767L, 32768L, 65535L, 0x7fffffffL, 0x80000000L, 0xffffffffL, 0x100000000L,
                        long.MinValue, long.MaxValue, -0x80000001L, 0x1122334455667788L, 9007199254740993L,
                    };
                case "f32":
                    return new object[]
                    {
                        0f, -0f, 0.5f, -0.5f, 1.5f, -1.5f, 0.99999994f, -0.99999994f, 2147483520f, 2147483648f, -2147483648f,
                        -2147483904f, 4294967040f, 4294967296f, 9223371487098961920f, 9223372036854775808f, -9223372036854775808f,
                        18446742974197923840f, 18446744073709551616f, BitConverter.Int32BitsToSingle(0x7fc00000), float.PositiveInfinity, float.NegativeInfinity, 3e38f,
                    };
                default:
                    return new object[]
                    {
                        0.0, -0.0, 0.5, -0.5, 1.5, -1.5, 0.9999999999999999, -0.9999999999999999, 2147483647.0, 2147483647.9,
                        2147483648.0, -2147483648.0, -2147483648.9, -2147483649.0, 4294967295.0, 4294967295.9, 4294967296.0, -1.0,
                        9223372036854774784.0, 9223372036854775808.0, -9223372036854775808.0, -9223372036854777856.0,
                        18446744073709549568.0, 18446744073709551616.0, BitConverter.Int64BitsToDouble(0x7ff8000000000000), double.PositiveInfinity, double.NegativeInfinity, 1e300,
                    };
            }
        }

        private static readonly (string Dst, string Op, string Src)[] Conversions =
        {
            ("i32", "wrap_i64", "i64"),
            ("i32", "trunc_f32_s", "f32"), ("i32", "trunc_f32_u", "f32"), ("i32", "trunc_f64_s", "f64"), ("i32", "trunc_f64_u", "f64"),
            ("i32", "trunc_sat_f32_s", "f32"), ("i32", "trunc_sat_f32_u", "f32"), ("i32", "trunc_sat_f64_s", "f64"), ("i32", "trunc_sat_f64_u", "f64"),
            ("i64", "extend_i32_s", "i32"), ("i64", "extend_i32_u", "i32"),
            ("i64", "trunc_f32_s", "f32"), ("i64", "trunc_f32_u", "f32"), ("i64", "trunc_f64_s", "f64"), ("i64", "trunc_f64_u", "f64"),
            ("i64", "trunc_sat_f32_s", "f32"), ("i64", "trunc_sat_f32_u", "f32"), ("i64", "trunc_sat_f64_s", "f64"), ("i64", "trunc_sat_f64_u", "f64"),
            ("f32", "convert_i32_s", "i32"), ("f32", "convert_i32_u", "i32"), ("f32", "convert_i64_s", "i64"), ("f32", "convert_i64_u", "i64"),
            ("f32", "demote_f64", "f64"),
            ("f64", "convert_i32_s", "i32"), ("f64", "convert_i32_u", "i32"), ("f64", "convert_i64_s", "i64"), ("f64", "convert_i64_u", "i64"),
            ("f64", "promote_f32", "f32"),
            ("i32", "reinterpret_f32", "f32"), ("i64", "reinterpret_f64", "f64"), ("f32", "reinterpret_i32", "i32"), ("f64", "reinterpret_i64", "i64"),
            ("i32", "extend8_s", "i32"), ("i32", "extend16_s", "i32"),
            ("i64", "extend8_s", "i64"), ("i64", "extend16_s", "i64"), ("i64", "extend32_s", "i64"),
        };

        [Fact]
        public void Numerics_conversions_truncations_and_sign_extension()
        {
            var log = RegDiff.Run(env =>
            {
                var sb = new StringBuilder("(module\n");
                foreach (var (dst, op, src) in Conversions)
                {
                    string id = $"{dst}_{op}_{src}";
                    sb.Append($"(func (export \"cv_{id}\") (param {src}) (result {dst}) local.get 0 {dst}.{op})\n");
                    sb.Append($"(func (export \"cd_{id}\") (param {src}) (result {dst}) (local $r {dst}) local.get 0 {dst}.{op} local.set $r local.get $r)\n");
                    var vals = ConversionValues(src);
                    for (int i = 0; i < vals.Length; i++)
                        sb.Append($"(func (export \"cc_{id}_{i}\") (result {dst}) {src}.const {Literal(src, vals[i])} {dst}.{op})\n");
                }
                env.Load("m", sb.Append(")").ToString());
                foreach (var (dst, op, src) in Conversions)
                {
                    string id = $"{dst}_{op}_{src}";
                    env.ExpectReg("m", "cv_" + id, true);
                    env.ExpectReg("m", "cd_" + id, true);
                    var vals = ConversionValues(src);
                    for (int i = 0; i < vals.Length; i++)
                    {
                        env.ExpectReg("m", $"cc_{id}_{i}", true);
                        string viaLocal = env.Call("m", "cv_" + id, vals[i]);
                        string viaDest = env.Call("m", "cd_" + id, vals[i]);
                        string viaConst = env.Call("m", $"cc_{id}_{i}");
                        Assert.True(viaLocal == viaDest, $"{env.Mode} {dst}.{op} {vals[i]}: local {viaLocal}, dest-fused {viaDest}");
                        Assert.True(viaLocal == viaConst, $"{env.Mode} {dst}.{op} {Literal(src, vals[i])}: local {viaLocal}, const {viaConst}");
                    }
                }
            });
            Assert.Contains("cv_i32_trunc_sat_f32_s_f32(NaN) = [i32:0]", log);
            Assert.Contains("cv_i32_trunc_sat_f32_s_f32(Infinity) = [i32:2147483647]", log);
            Assert.Contains("cv_i32_trunc_sat_f32_s_f32(-Infinity) = [i32:-2147483648]", log);
            Assert.Contains("cv_i32_trunc_sat_f64_u_f64(-1) = [i32:0]", log);
            Assert.Contains("cv_i32_trunc_sat_f64_u_f64(4294967296) = [i32:-1]", log);
            Assert.Contains("cv_i32_trunc_f32_s_f32(NaN) = EXC TrapException: invalid conversion to integer", log);
            Assert.Contains($"cv_i32_trunc_f32_s_f32({FormatArg(2147483648f)}) = EXC TrapException: integer overflow", log);
            Assert.Contains("cv_i32_trunc_f64_u_f64(-1) = EXC TrapException: integer overflow", log);
            Assert.Contains("cv_i32_trunc_f64_u_f64(-0.9999999999999999) = [i32:0]", log);
            Assert.Contains($"cv_i64_trunc_sat_f64_s_f64({FormatArg(9223372036854775808.0)}) = [i64:9223372036854775807]", log);
            Assert.Contains("cv_i64_trunc_sat_f64_u_f64(1E+300) = [i64:-1]", log);
            Assert.Contains($"cv_i64_trunc_f64_s_f64({FormatArg(-9223372036854775808.0)}) = [i64:-9223372036854775808]", log);
            Assert.Contains("cv_i32_extend8_s_i32(128) = [i32:-128]", log);
            Assert.Contains("cv_i32_extend16_s_i32(32768) = [i32:-32768]", log);
            Assert.Contains("cv_i32_extend16_s_i32(65535) = [i32:-1]", log);
            Assert.Contains("cv_i64_extend8_s_i64(255) = [i64:-1]", log);
            Assert.Contains("cv_i64_extend32_s_i64(2147483648) = [i64:-2147483648]", log);
            Assert.Contains("cv_i32_wrap_i64_i64(4294967296) = [i32:0]", log);
            Assert.Contains("cv_i64_extend_i32_u_i32(-1) = [i64:4294967295]", log);
            Assert.Contains("cv_f32_convert_i64_u_i64(-1) = [f32:0x5f800000]", log);
        }

        // ================================================================
        // 7. Globals
        // ================================================================

        private const string GlobalsAWat = @"(module
  (global $gi (export ""gi"") (mut i32) (i32.const 10))
  (global $gl (export ""gl"") (mut i64) (i64.const 5000000000))
  (global $gf (export ""gf"") (mut f32) (f32.const 1.5))
  (global $gd (export ""gd"") (mut f64) (f64.const 2.25))
  (global $k (export ""k"") i32 (i32.const 99))
  (func (export ""geti"") (result i32) global.get $gi)
  (func (export ""getl"") (result i64) global.get $gl)
  (func (export ""getf"") (result f32) global.get $gf)
  (func (export ""getd"") (result f64) global.get $gd)
  (func (export ""seti"") (param i32) local.get 0 global.set $gi)
  (func (export ""setl"") (param i64) local.get 0 global.set $gl)
  (func (export ""setf"") (param f32) local.get 0 global.set $gf)
  (func (export ""setd"") (param f64) local.get 0 global.set $gd)
  (func (export ""accum"") (param i32) (result i32 i64 f32 f64)
    (local $i i32)
    loop
      global.get $gi i32.const 3 i32.add global.set $gi
      global.get $gl i64.const 4294967296 i64.add global.set $gl
      global.get $gf f32.const 0.5 f32.add global.set $gf
      global.get $gd f64.const 2 f64.mul global.set $gd
      local.get $i i32.const 1 i32.add local.tee $i
      local.get 0 i32.lt_s
      br_if 0
    end
    global.get $gi global.get $gl global.get $gf global.get $gd)
  (func (export ""old_then_new"") (result i32 i64 f32 f64 i32 i64 f32 f64)
    global.get $gi global.get $gl global.get $gf global.get $gd
    i32.const -1 global.set $gi
    i64.const -2 global.set $gl
    f32.const -3 global.set $gf
    f64.const -4 global.set $gd
    global.get $gi global.get $gl global.get $gf global.get $gd))";

        private const string GlobalsBWat = @"(module
  (import ""A"" ""gi"" (global $gi (mut i32)))
  (import ""A"" ""gl"" (global $gl (mut i64)))
  (import ""A"" ""gf"" (global $gf (mut f32)))
  (import ""A"" ""gd"" (global $gd (mut f64)))
  (import ""A"" ""k"" (global $k i32))
  (import ""A"" ""seti"" (func $seti (param i32)))
  (global $own (mut i32) (i32.const 1))
  (func (export ""bump"") (param i32 i64 f32 f64)
    global.get $gi local.get 0 i32.add global.set $gi
    global.get $gl local.get 1 i64.add global.set $gl
    global.get $gf local.get 2 f32.add global.set $gf
    global.get $gd local.get 3 f64.add global.set $gd)
  (func (export ""read"") (result i32 i64 f32 f64 i32)
    global.get $gi global.get $gl global.get $gf global.get $gd global.get $k)
  (func (export ""old_then_a_sets"") (result i32 i32)
    global.get $gi
    i32.const 77 call $seti
    global.get $gi)
  (func (export ""own"") (result i32 i32 i32)
    global.get $own
    global.get $own i32.const 2 i32.mul global.set $own
    global.get $own
    global.get $own i32.const 3 i32.add global.set $own
    global.get $own)
  (func (export ""k_math"") (param i32) (result i32) global.get $k local.get 0 i32.sub))";

        [Fact]
        public void Globals_mutable_of_every_type_and_imported_globals_shared_between_modules()
        {
            var log = RegDiff.Run(env =>
            {
                env.Load("A", GlobalsAWat);
                env.Load("B", GlobalsBWat);
                foreach (var f in new[] { "geti", "getl", "getf", "getd", "seti", "setl", "setf", "setd", "accum", "old_then_new" })
                    env.ExpectReg("A", f, true);
                foreach (var f in new[] { "bump", "read", "old_then_a_sets", "own", "k_math" })
                    env.ExpectReg("B", f, true);
                env.Call("B", "read");
                env.Call("A", "accum", 3);
                env.Call("B", "read");
                env.Call("B", "bump", 100, 1L, 0.25f, -1.0);
                env.Call("A", "geti");
                env.Call("A", "getl");
                env.Call("A", "getf");
                env.Call("A", "getd");
                env.Call("A", "seti", -5);
                env.Call("A", "setl", long.MinValue);
                env.Call("A", "setf", float.NegativeInfinity);
                env.Call("A", "setd", -0.0);
                env.Call("B", "read");
                env.Call("A", "old_then_new");
                env.Call("B", "old_then_a_sets");
                env.Call("B", "own");
                env.Call("B", "k_math", 9);
            });
            Assert.Equal("read() = [i32:10 i64:5000000000 f32:0x3fc00000 f64:0x4002000000000000 i32:99]", log[0]);
            // accum(3): +9, +3 * 2^32, +1.5, times 8 (f32 3.0, f64 18.0).
            Assert.Equal("accum(3) = [i32:19 i64:17884901888 f32:0x40400000 f64:0x4032000000000000]", log[1]);
            Assert.Equal("read() = [i32:19 i64:17884901888 f32:0x40400000 f64:0x4032000000000000 i32:99]", log[2]);
            Assert.Equal("geti() = [i32:119]", log[4]);
            Assert.Equal("getl() = [i64:17884901889]", log[5]);
            Assert.Equal("read() = [i32:-5 i64:-9223372036854775808 f32:0xff800000 f64:0x8000000000000000 i32:99]", log[12]);
            Assert.Equal("old_then_new() = [i32:-5 i64:-9223372036854775808 f32:0xff800000 f64:0x8000000000000000 i32:-1 i64:-2 f32:0xc0400000 f64:0xc010000000000000]", log[13]);
            Assert.Equal("old_then_a_sets() = [i32:-1 i32:77]", log[14]);
            Assert.Equal("own() = [i32:1 i32:2 i32:5]", log[15]);
            Assert.Equal("k_math(9) = [i32:90]", log[16]);
        }

        [Fact]
        public void Globals_changed_by_a_callee_are_seen_by_the_caller_after_the_call()
        {
            const string wat = @"(module
  (global $g (mut i32) (i32.const 1))
  (global $h (mut i64) (i64.const 100))
  (func $change (global.set $g (i32.mul (global.get $g) (i32.const 10)))
                (global.set $h (i64.add (global.get $h) (i64.const 1))))
  (func $sw_change (result i32) ref.null eq ref.null eq ref.eq drop
    global.get $g i32.const 7 i32.add global.set $g global.get $g)
  (func (export ""f"") (result i32 i32 i64 i32 i64)
    global.get $g
    call $change
    global.get $g global.get $h
    call $change
    global.get $g global.get $h)
  (func (export ""via_switch"") (result i32 i32 i32)
    global.get $g
    call $sw_change
    global.get $g)
  (func (export ""in_loop"") (param i32) (result i32)
    loop
      call $change
      local.get 0 i32.const 1 i32.sub local.tee 0
      br_if 0
    end
    global.get $g))";
            var log = RegDiff.Run(env =>
            {
                env.Load("m", wat);
                env.ExpectReg("m", "f", true);
                env.ExpectReg("m", "via_switch", true);
                env.ExpectReg("m", "in_loop", true);
                env.Call("m", "f");
                env.Call("m", "via_switch");
                env.Call("m", "in_loop", 3);
            });
            Assert.Equal("f() = [i32:1 i32:10 i64:101 i32:100 i64:102]", log[0]);
            Assert.Equal("via_switch() = [i32:100 i32:107 i32:107]", log[1]);
            Assert.Equal("in_loop(3) = [i32:107000]", log[2]);
        }

        [Fact]
        public void Call_indirect_reaches_host_functions_switch_functions_and_register_functions()
        {
            const string wat = @"(module
  (type $ii (func (param i32) (result i32)))
  (import ""env"" ""h"" (func $h (type $ii)))
  (table 4 funcref)
  (elem (i32.const 0) $h $sw $reg $sw_pair_wrapper)
  (func $sw (type $ii) local.get 0 ref.null eq ref.null eq ref.eq i32.add)
  (func $reg (type $ii) local.get 0 i32.const 5 i32.mul)
  (func $sw_pair_wrapper (type $ii) local.get 0 call $reg call $sw)
  (func (export ""ci"") (param i32 i32) (result i32)
    local.get 1 local.get 0 call_indirect (type $ii))
  (func (export ""ci_sum"") (param i32) (result i32)
    (local $i i32) (local $s i32)
    loop
      local.get $i local.get 0 call_indirect (type $ii)
      local.get $s i32.add local.set $s
      local.get $i i32.const 1 i32.add local.tee $i
      i32.const 4 i32.lt_s
      br_if 0
    end
    local.get $s))";
            var log = RegDiff.Run(env =>
            {
                env.Runtime.BindHostFunction<Func<int, int>>(("env", "h"), x => { env.Note($"h({x})"); return x - 1; });
                env.Load("m", wat);
                env.ExpectReg("m", "ci", true);
                env.ExpectReg("m", "ci_sum", true);
                for (int i = 0; i < 5; i++) env.Call("m", "ci", i, 10);
                env.Call("m", "ci_sum", 7);
            });
            Assert.Equal("ci(0,10) = [i32:9]", log[1]);
            Assert.Equal("ci(1,10) = [i32:11]", log[2]);
            Assert.Equal("ci(2,10) = [i32:50]", log[3]);
            Assert.Equal("ci(3,10) = [i32:51]", log[4]);
            Assert.Contains(log, l => l.StartsWith("ci(4,10) = EXC TrapException"));
        }
    }
}

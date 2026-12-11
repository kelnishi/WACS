// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System;
using System.Linq;
using System.Reflection;
using Wacs.Core.Runtime;
using Wacs.Core.Text;
using Wacs.Transpiler.AOT;
using Xunit;

namespace Wacs.Transpiler.Test
{
    public class StackGuardTests
    {
        private const string Leaf = "(func $leaf (param i32) (result i32) local.get 0 i32.const 1 i32.add)";
        private const string Caller = "(func (param i32) (result i32) local.get 0 call $leaf)";

        private static TranspilationResult Compile(string wat, bool elide = true)
        {
            var runtime = new WasmRuntime();
            var module = runtime.InstantiateModule(TextModuleParser.ParseWat(wat));
            var options = new TranspilerOptions { Emission = EmissionTarget.Standard, ElideLeafStackGuards = elide };
            var result = new ModuleTranspiler("Guards", options).Transpile(module, runtime);
            Assert.Equal(0, result.FallbackCount);
            return result;
        }

        // Scans for a `call` whose token resolves to the guard's throw helper.
        private static bool IsGuarded(MethodInfo method)
        {
            var il = method.GetMethodBody()!.GetILAsByteArray()!;
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] != 0x28) continue;
                try
                {
                    var target = method.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1));
                    if (target?.DeclaringType == typeof(StackGuard)) return true;
                }
                catch (ArgumentException) { }
            }
            return false;
        }

        [Fact]
        public void LeafIsUnguardedAndItsCallerIsGuarded()
        {
            var result = Compile($"(module {Leaf} {Caller})");
            Assert.False(IsGuarded(result.Methods[0]));
            Assert.True(IsGuarded(result.Methods[1]));
        }

        [Fact]
        public void EveryFunctionIsGuardedWhenElisionIsOff()
        {
            var result = Compile($"(module {Leaf} {Caller})", elide: false);
            Assert.True(result.Methods.All(IsGuarded));
        }

        [Theory]
        [InlineData("(memory 1) (func (result i32) i32.const 0 i32.load)", false)]
        [InlineData("(global (mut i32) (i32.const 0)) (func (result i32) global.get 0)", false)]
        [InlineData("(func (result i32) (block (result i32) (loop (result i32) i32.const 1)))", false)]
        [InlineData("(memory 1) (func (result i32) i32.const 1 memory.grow)", true)]
        [InlineData("(table 1 funcref) (type $t (func)) (func i32.const 0 call_indirect (type $t))", true)]
        [InlineData("(func $f (block (call $f)))", true)]
        [InlineData("(func (result i32) i32.const 0 ref.null func ref.is_null i32.add)", true)]
        public void OnlyPureComputationIsUnguarded(string body, bool guarded)
        {
            var result = Compile($"(module {body})");
            Assert.Equal(guarded, IsGuarded(result.Methods[0]));
        }

        [Theory]
        [InlineData(63, false)]
        [InlineData(64, true)]
        public void LargeFramesKeepTheGuard(int locals, bool guarded)
        {
            var decl = string.Concat(Enumerable.Repeat(" (local i64)", locals));
            var result = Compile($"(module (func (param i32) (result i32){decl} local.get 0))");
            Assert.Equal(guarded, IsGuarded(result.Methods[0]));
        }
    }
}

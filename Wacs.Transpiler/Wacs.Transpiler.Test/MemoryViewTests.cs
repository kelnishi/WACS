// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Text;
using Wacs.Core.Types;
using Wacs.Transpiler.AOT;
using Wacs.Transpiler.AOT.Emitters;
using Xunit;

namespace Wacs.Transpiler.Test
{
    public class MemoryViewTests
    {
        private static TranspilationResult Compile(string wat, MemoryViewMode? mode = MemoryViewMode.Cached,
            Action<WasmRuntime>? configure = null, bool verify = false, IMemoryViewStrategy? strategy = null)
        {
            var runtime = new WasmRuntime();
            runtime.BindHostFunction<Action>(("host", "change"), () => { });
            configure?.Invoke(runtime);
            var module = runtime.InstantiateModule(TextModuleParser.ParseWat(wat));
            var options = new TranspilerOptions
            {
                Emission = EmissionTarget.Standard, VerifyMemoryViews = verify, MemoryViewStrategy = strategy,
            };
            if (mode.HasValue)
                options.MemoryViews = mode.Value;
            var result = new ModuleTranspiler("Views", options).Transpile(module, runtime);
            Assert.Equal(0, result.FallbackCount);
            return result;
        }

        private static bool UsesView(MethodInfo method) => method.GetMethodBody()!.LocalVariables
            .Any(local => local.LocalType == typeof(byte).MakeByRefType());

        private static bool ReferencesHelper(TranspilationResult result, string helper)
        {
            var path = Path.GetTempFileName();
            try
            {
                result.SaveAssembly(path);
                using var pe = new PEReader(File.OpenRead(path));
                var md = pe.GetMetadataReader();
                return md.MemberReferences.Select(md.GetMemberReference).Any(m =>
                    md.StringComparer.Equals(m.Name, helper) &&
                    m.Parent.Kind == HandleKind.TypeReference &&
                    md.StringComparer.Equals(md.GetTypeReference((TypeReferenceHandle)m.Parent).Name, nameof(MemoryViewHelpers)));
            }
            finally { File.Delete(path); }
        }

        private const string StoreThenLoad = @"(module (memory 1) (func (result i32)
            i32.const 8 i32.const 513 i32.store16 offset=2
            i32.const 8 i32.load16_u offset=2))";

        [Theory]
        [InlineData(MemoryStorageMode.ManagedArray)]
        [InlineData(MemoryStorageMode.NativePointer)]
        public void CustomStrategyLowersEachCachedAccess(MemoryStorageMode mode)
        {
            var strategy = new RecordingMemoryViewStrategy();
            var result = Compile(StoreThenLoad, strategy: strategy);
            Assert.Equal(new[] { (2u, 2, true), (2u, 2, false) }, strategy.Accesses);
            using var mem = new MemoryInstance(new MemoryType(1, 1), mode);
            Assert.Equal(513, result.Methods[0].CreateDelegate<Func<ThinContext, int>>()(new ThinContext(new[] { mem })));
        }

        [Theory]
        [InlineData(MemoryStorageMode.ManagedArray)]
        [InlineData(MemoryStorageMode.NativePointer)]
        public void UncheckedStrategyReplacesTheBoundsCheck(MemoryStorageMode mode)
        {
            var result = Compile(@"(module (memory 1) (func (param i32) (result i64)
                local.get 0 i64.const 0x0102030405060708 i64.store offset=3
                local.get 0 f64.const 2.5 f64.store offset=40
                local.get 0 i64.load offset=3
                local.get 0 f64.load offset=40 i64.trunc_f64_s i64.add))", strategy: new UncheckedMemoryViewStrategy());
            Assert.True(UsesView(result.Methods[0]));
            Assert.False(ReferencesHelper(result, nameof(MemoryViewHelpers.Address)));
            using var mem = new MemoryInstance(new MemoryType(1, 1), mode);
            var run = result.Methods[0].CreateDelegate<Func<ThinContext, int, long>>();
            Assert.Equal(0x0102030405060708L + 2, run(new ThinContext(new[] { mem }), 100));
            Assert.Equal(8, mem.AsSpan(103, 1)[0]);
        }

        [Fact]
        public void DefaultStrategyCallsTheCheckedHelper()
        {
            var result = Compile(StoreThenLoad);
            Assert.True(ReferencesHelper(result, nameof(MemoryViewHelpers.Address)));
        }

        [Fact]
        public void ShouldEmitSelectsFunctions()
        {
            const string single = @"(module (memory 1) (func (result i32) i32.const 4 i32.load))";
            Assert.False(UsesView(Compile(single).Methods[0]));
            var widened = Compile(single, strategy: new RecordingMemoryViewStrategy((accesses, _) => accesses > 0));
            Assert.True(UsesView(widened.Methods[0]));
            using var mem = new MemoryInstance(new MemoryType(1, 1));
            mem.AsSpan(4, 1)[0] = 9;
            Assert.Equal(9, widened.Methods[0].CreateDelegate<Func<ThinContext, int>>()(new ThinContext(new[] { mem })));

            var declined = new RecordingMemoryViewStrategy((_, _) => false);
            Assert.False(UsesView(Compile(StoreThenLoad, strategy: declined).Methods[0]));
            Assert.Empty(declined.Accesses);
            Assert.Equal(0, declined.Annotations);
        }

        [Fact]
        public void StrategyAnnotatesAnAssemblyThatUsesIt()
        {
            var strategy = new RecordingMemoryViewStrategy();
            var result = Compile(@"(module (memory 1)
                (func (result i32) i32.const 4 i32.load)
                (func (result i32) i32.const 0 i32.load drop i32.const 4 i32.load))", strategy: strategy);
            Assert.Equal(1, strategy.Annotations);
            Assert.Contains(result.Assembly.GetCustomAttributes<AssemblyMetadataAttribute>(),
                a => a.Key == RecordingMemoryViewStrategy.MetadataKey && a.Value == "recording");
            Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Info
                && d.Message.StartsWith("MemoryViewStrategy lowered scalar accesses in 1 of 2 "));
        }

        [Fact]
        public void ModuleWithoutMemoryDoesNotReportTheStrategy()
        {
            var result = Compile("(module (func (result i32) i32.const 1))", strategy: new RecordingMemoryViewStrategy());
            Assert.DoesNotContain(result.Diagnostics, d => d.Message.StartsWith("MemoryViewStrategy"));
        }

        [Theory]
        [InlineData("(memory 1)", MemoryViewMode.Off, "is not Cached")]
        [InlineData("(memory 1) (memory 1)", MemoryViewMode.Cached, "exactly one defined")]
        [InlineData("(memory 1 2 shared)", MemoryViewMode.Cached, "exactly one defined")]
        public void IgnoredStrategyIsReported(string memory, MemoryViewMode mode, string reason)
        {
            var strategy = new RecordingMemoryViewStrategy();
            var result = Compile($"(module {memory} (func (result i32) i32.const 0 i32.load drop i32.const 4 i32.load))",
                mode, strategy: strategy);
            Assert.False(UsesView(result.Methods[0]));
            Assert.Empty(strategy.Accesses);
            Assert.Equal(0, strategy.Annotations);
            Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning
                && d.Message.StartsWith("MemoryViewStrategy is ignored") && d.Message.Contains(reason));
        }

        [Theory]
        [InlineData(MemoryStorageMode.ManagedArray)]
        [InlineData(MemoryStorageMode.NativePointer)]
        public void NestedCallGrowsAndReacquiresAtFirstUse(MemoryStorageMode mode)
        {
            var result = Compile(@"(module (memory 1 4)
                (func $grow i32.const 1 memory.grow drop)
                (func $middle call $grow)
                (func (result i32)
                    i32.const 0 i32.load drop i32.const 4 i32.load drop
                    call $middle
                    i32.const 65537 i32.const 1234 i32.store
                    i32.const 65537 i32.load))");
            var method = result.Methods[2];
            Assert.True(UsesView(method));
            using var mem = new MemoryInstance(new MemoryType(1, 4), mode);
            Assert.Equal(1234, method.CreateDelegate<Func<ThinContext, int>>()(new ThinContext(new[] { mem })));
            Assert.Equal(2, mem.Size);
        }

        [Theory]
        [InlineData(MemoryStorageMode.ManagedArray, false)]
        [InlineData(MemoryStorageMode.ManagedArray, true)]
        [InlineData(MemoryStorageMode.NativePointer, false)]
        [InlineData(MemoryStorageMode.NativePointer, true)]
        public void ReentrantHostCanGrowAndRebindAcrossLoopBackedge(MemoryStorageMode mode, bool verify)
        {
            var result = Compile(@"(module (import ""host"" ""change"" (func $change)) (memory 1 4)
                (func $grow i32.const 1 memory.grow drop)
                (func $middle call $change)
                (func (result i32) (local $i i32) (local $value i32)
                    i32.const 0 i32.load drop
                    (loop $again
                        i32.const 0 i32.load local.set $value
                        i32.const 4 i32.load drop
                        local.get $i i32.eqz
                        (if (then call $middle))
                        local.get $i i32.const 1 i32.add local.tee $i i32.const 2 i32.lt_u br_if $again)
                    local.get $value))", verify: verify);
            using var original = new MemoryInstance(new MemoryType(1, 4), mode);
            using var replacement = new MemoryInstance(new MemoryType(1, 4), mode);
            replacement.AsSpan(0, 1)[0] = 77;
            var grow = result.Methods[0].CreateDelegate<Action<ThinContext>>();
            var test = result.Methods[2].CreateDelegate<Func<ThinContext, int>>();
            Assert.True(UsesView(test.Method));
            var ctx = new ThinContext(new[] { original }, importDelegates: new Delegate[1]);
            ctx.ImportDelegates[0] = (Action)(() => { grow(ctx); ctx.Memories[0] = replacement; });
            Assert.Equal(77, test(ctx));
            Assert.Equal(2, original.Size);
        }

        [Theory]
        [InlineData(MemoryViewMode.Off, true)]
        [InlineData(MemoryViewMode.Cached, false)]
        [InlineData(MemoryViewMode.Cached, true)]
        public void OnlyVerifiedCachedModulesReferenceTheVerifier(MemoryViewMode mode, bool verify)
        {
            var result = Compile(@"(module (memory 1) (func (result i32)
                i32.const 0 i32.const 7 i32.store i32.const 0 i32.load))", mode, verify: verify);
            var path = Path.GetTempFileName();
            try
            {
                result.SaveAssembly(path);
                using var pe = new PEReader(File.OpenRead(path));
                var md = pe.GetMetadataReader();
                bool referencesVerifier = md.MemberReferences.Select(md.GetMemberReference).Any(m =>
                    md.StringComparer.Equals(m.Name, nameof(MemoryViewHelpers.Verify)) &&
                    m.Parent.Kind == HandleKind.TypeReference &&
                    md.StringComparer.Equals(md.GetTypeReference((TypeReferenceHandle)m.Parent).Name, nameof(MemoryViewHelpers)));
                Assert.Equal(mode == MemoryViewMode.Cached && verify, referencesVerifier);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void VerifierRejectsAStaleOwnerBaseOrLengthIndependently()
        {
            using var memory = new MemoryInstance(new MemoryType(1, 1));
            using var other = new MemoryInstance(new MemoryType(1, 1));
            var ctx = new ThinContext(new[] { memory });
            ref byte start = ref MemoryViewHelpers.Capture(ctx, out var owner, out var length);
            MemoryViewHelpers.Verify(ctx, owner, ref start, length);

            Assert.Throws<StaleMemoryViewException>(() => MemoryViewHelpers.Verify(ctx, other, ref memory.Data[0], length));
            Assert.Throws<StaleMemoryViewException>(() => MemoryViewHelpers.Verify(ctx, owner, ref other.Data[0], length));
            Assert.Throws<StaleMemoryViewException>(() => MemoryViewHelpers.Verify(ctx, owner, ref memory.Data[0], length - 1));
        }

        [Fact]
        public void PureMutualRecursionPreservesTheView()
        {
            var result = Compile(@"(module (memory 1)
                (func $left (param i32) local.get 0 (if (then i32.const 1 call $right)))
                (func $right (param i32) local.get 0 (if (then i32.const 0 call $left)))
                (func (result i32) i32.const 4 i32.const 17 i32.store
                    i32.const 1 call $left i32.const 4 i32.load))");
            // With two accesses the plan is only used when the call between
            // them is known to preserve the view.
            Assert.True(UsesView(result.Methods[2]));
            using var mem = new MemoryInstance(new MemoryType(1, 1));
            Assert.Equal(17, result.Methods[2].CreateDelegate<Func<ThinContext, int>>()(new ThinContext(new[] { mem })));
        }

        [Fact]
        public void NativeViewAddressesUpperHalfOfWasm32()
        {
            if (IntPtr.Size < 8) return;
            var result = Compile(@"(module (memory 1)
                (func (param i32) (result i32) local.get 0 i32.const 123 i32.store offset=7
                    local.get 0 i32.load offset=7))");
            using var mem = new MemoryInstance(new MemoryType(33000, 33000), MemoryStorageMode.NativePointer);
            Assert.True(UsesView(result.Methods[0]));
            Assert.Equal(123, result.Methods[0].CreateDelegate<Func<ThinContext, int, int>>()(
                new ThinContext(new[] { mem }), int.MinValue));
            Assert.Equal(123, mem.AsSpan((nuint)0x80000007u, 1)[0]);
        }

        [Fact]
        public void IndirectCallMayGrow()
        {
            var result = Compile(@"(module (type $sig (func)) (memory 1 2)
                (table 1 funcref) (elem (i32.const 0) $grow)
                (func $grow (type $sig) i32.const 1 memory.grow drop)
                (func (export ""test"") (result i32)
                    i32.const 0 i32.load drop i32.const 4 i32.load drop
                    i32.const 0 call_indirect (type $sig)
                    i32.const 65536 i32.const 66 i32.store8 i32.const 65536 i32.load8_u))");
            Assert.True(UsesView(result.Methods[1]));
            var wrapper = new TranspiledModuleWrapper(result);
            wrapper.Instantiate();
            Assert.Equal(66, wrapper.InvokeExport("test", Array.Empty<Value>())[0].Data.Int32);
        }

        [Theory]
        [InlineData(MemoryStorageMode.ManagedArray, MemoryViewMode.Off)]
        [InlineData(MemoryStorageMode.ManagedArray, MemoryViewMode.Cached)]
        [InlineData(MemoryStorageMode.NativePointer, MemoryViewMode.Off)]
        [InlineData(MemoryStorageMode.NativePointer, MemoryViewMode.Cached)]
        public void ScalarAccessChecksTheFullWidthBeforeReadingOrWriting(MemoryStorageMode mode, MemoryViewMode views)
        {
            var result = Compile(@"(module (memory 1 1)
                (func (param i32 i64)
                    i32.const 0 i32.load drop
                    local.get 0 local.get 1 i64.store offset=1)
                (func (param i32) (result i64)
                    i32.const 0 i32.load drop
                    local.get 0 i64.load offset=1))", views);
            using var mem = new MemoryInstance(new MemoryType(1, 1), mode);
            var ctx = new ThinContext(new[] { mem });
            var store = result.Methods[0].CreateDelegate<Action<ThinContext, int, long>>();
            var load = result.Methods[1].CreateDelegate<Func<ThinContext, int, long>>();
            Assert.Equal(views == MemoryViewMode.Cached, UsesView(store.Method));
            Assert.Equal(views == MemoryViewMode.Cached, UsesView(load.Method));

            // The instructions add a static offset of one to the supplied address.
            int lastValidBase = (int)mem.ByteLength - sizeof(long) - 1;
            const long sentinel = 0x0102030405060708L;
            store(ctx, lastValidBase, sentinel);
            Assert.Equal(sentinel, load(ctx, lastValidBase));
            Assert.Equal(new byte[] { 8, 7, 6, 5, 4, 3, 2, 1 },
                mem.AsSpan(lastValidBase + 1, sizeof(long)).ToArray());

            Assert.Throws<TrapException>(() => load(ctx, lastValidBase + 1));
            Assert.Throws<TrapException>(() => store(ctx, lastValidBase + 1, -1));
            Assert.Throws<TrapException>(() => load(ctx, -1));
            Assert.Throws<TrapException>(() => store(ctx, -1, -1));
            Assert.Equal(sentinel, load(ctx, lastValidBase));
        }

        [Fact]
        public void ExceptionExitAfterGrowReacquiresAtTheOuterLabel()
        {
            var result = Compile(@"(module (memory 1 2) (tag $e)
                (func $grow i32.const 1 memory.grow drop throw $e)
                (func (export ""test"") (result i32)
                    i32.const 0 i32.load drop i32.const 4 i32.load drop
                    (block $caught (try_table (catch $e $caught) (call $grow)))
                    i32.const 65536 i32.const 81 i32.store8 i32.const 65536 i32.load8_u))");
            Assert.True(UsesView(result.Methods[1]));
            var wrapper = new TranspiledModuleWrapper(result);
            wrapper.Instantiate();
            Assert.Equal(81, wrapper.InvokeExport("test", Array.Empty<Value>())[0].Data.Int32);
        }

        [Fact]
        public void ImportedMemoryUsesNormalHelpers()
        {
            var result = Compile(@"(module (import ""host"" ""mem"" (memory 1))
                (func i32.const 0 i32.load drop i32.const 4 i32.load drop))",
                configure: r => r.BindHostMemory(("host", "mem"), new MemoryType(1, 2)));
            Assert.False(UsesView(result.Methods[0]));
        }

        [Fact]
        public void UntakenBranchDoesNotAcquireMemory()
        {
            var result = Compile(@"(module (memory 1) (func (param i32) (result i32)
                local.get 0 (if (result i32) (then i32.const 0 i32.load drop i32.const 4 i32.load)
                    (else i32.const 42))))");
            Assert.True(UsesView(result.Methods[0]));
            Assert.Equal(42, result.Methods[0].CreateDelegate<Func<ThinContext, int, int>>()(new ThinContext(), 0));
        }

        [Theory]
        [InlineData("(memory 1 2 shared)", MemoryViewMode.Cached)]
        [InlineData("(memory 1) (memory 1)", MemoryViewMode.Cached)]
        [InlineData("(memory 1)", MemoryViewMode.Off)]
        public void SharedMultiMemoryAndOffUseNormalHelpers(string memory, MemoryViewMode? mode)
        {
            var result = Compile($"(module {memory} (func (result i32) i32.const 0 i32.load drop i32.const 4 i32.load))", mode);
            Assert.False(UsesView(result.Methods[0]));
        }

        [Fact]
        public void DefaultOptionsUseViews()
        {
            var result = Compile("(module (memory 1) (func (result i32) i32.const 0 i32.load drop i32.const 4 i32.load))", mode: null);
            Assert.True(UsesView(result.Methods[0]));
        }

        [Theory]
        [InlineData("i32.store", "i32.load", "i32.wrap_i64", "i64.extend_i32_u", 0xfedcba98L)]
        [InlineData("i64.store", "i64.load", "", "", -19088744L)]
        [InlineData("i32.store8", "i32.load8_s", "i32.wrap_i64", "i64.extend_i32_s", -104L)]
        [InlineData("i64.store8", "i32.load8_u", "", "i64.extend_i32_u", 152L)]
        [InlineData("i32.store16", "i32.load16_s", "i32.wrap_i64", "i64.extend_i32_s", -17768L)]
        [InlineData("i64.store16", "i32.load16_u", "", "i64.extend_i32_u", 47768L)]
        [InlineData("i64.store8", "i64.load8_s", "", "", -104L)]
        [InlineData("i64.store8", "i64.load8_u", "", "", 152L)]
        [InlineData("i64.store16", "i64.load16_s", "", "", -17768L)]
        [InlineData("i64.store16", "i64.load16_u", "", "", 47768L)]
        [InlineData("i64.store32", "i64.load32_s", "", "", -19088744L)]
        [InlineData("i64.store32", "i64.load32_u", "", "", 0xfedcba98L)]
        [InlineData("f32.store", "f32.load", "i32.wrap_i64 f32.reinterpret_i32", "i32.reinterpret_f32 i64.extend_i32_u", 0xfedcba98L)]
        [InlineData("f64.store", "f64.load", "f64.reinterpret_i64", "i64.reinterpret_f64", -19088744L)]
        public void ScalarOpcodesPreserveBitsAtUnalignedAddresses(string store, string load, string from, string to, long expected)
        {
            var result = Compile($@"(module (memory 1) (func (param i64) (result i64)
                i32.const 2 local.get 0 {from} {store} offset=1
                i32.const 3 {load} {to}))");
            var run = result.Methods[0].CreateDelegate<Func<ThinContext, long, long>>();
            Assert.True(UsesView(run.Method));
            foreach (var mode in new[] { MemoryStorageMode.ManagedArray, MemoryStorageMode.NativePointer })
            {
                using var mem = new MemoryInstance(new MemoryType(1, 1), mode);
                Assert.Equal(expected, run(new ThinContext(new[] { mem }), -19088744L));
            }
        }
    }
}

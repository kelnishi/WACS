// Copyright 2025 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Text;
using Wacs.Core.Types.Defs;
using Wacs.Transpiler.AOT;
using Xunit;

namespace Wacs.Transpiler.Test
{
    // These tests deliberately reset process-wide registries to separate producer
    // and consumer state. Other test classes may be transpiling at the same time.
    [CollectionDefinition(nameof(CrossProcessLoadTests), DisableParallelization = true)]
    public class CrossProcessLoadCollection { }

    /// <summary>
    /// Round-trip self-contained modules through a separate AssemblyLoadContext.
    /// Resetting the registries models independent producer and consumer processes.
    /// Standard reconstructs its template from the codec blob and AotLinked
    /// uses the initialization instructions in its generated constructor.
    /// </summary>
    [Collection(nameof(CrossProcessLoadTests))]
    public class CrossProcessLoadTests : IDisposable
    {
        private readonly string _tempDir;

        public CrossProcessLoadTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wacs-xp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
        }

        // =================================================================
        // Fixtures — hand-encoded minimal wasm modules.
        // Keeping them inline (no file dependency) makes the tests portable
        // and self-describing. The byte sequences follow the WebAssembly
        // binary format (§5 of the core spec).
        // =================================================================

        /// <summary>
        /// A no-import module with one export "add" taking (i32, i32) → i32.
        /// No memory, no data segments, no globals — smallest path that
        /// exercises the codec round-trip end to end.
        /// </summary>
        private static byte[] BuildAddWasm()
        {
            // (module
            //   (type (func (param i32 i32) (result i32)))
            //   (func (type 0) local.get 0 local.get 1 i32.add)
            //   (export "add" (func 0)))
            return new byte[]
            {
                // Magic + version
                0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
                // Type section: 1 type, (i32 i32) -> i32
                0x01, 0x07, 0x01, 0x60, 0x02, 0x7F, 0x7F, 0x01, 0x7F,
                // Function section: 1 function, type 0
                0x03, 0x02, 0x01, 0x00,
                // Export section: 1 export "add" func 0
                0x07, 0x07, 0x01, 0x03, 0x61, 0x64, 0x64, 0x00, 0x00,
                // Code section: 1 function body
                // body: no locals, local.get 0, local.get 1, i32.add, end
                0x0A, 0x09, 0x01, 0x07, 0x00, 0x20, 0x00, 0x20, 0x01, 0x6A, 0x0B,
            };
        }

        /// <summary>
        /// A module with a memory + data segment — exercises the
        /// cross-process data-segment remap path specifically.
        /// Export "read" returns the byte at offset 0 as an i32.
        /// </summary>
        private static byte[] BuildMemoryWasm(byte initialByte = 0x2A)
        {
            // (module
            //   (memory 1)
            //   (data (i32.const 0) "\2A")
            //   (func (result i32) i32.const 0 i32.load8_u)
            //   (export "read" (func 0)))
            return new byte[]
            {
                0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
                // Type section: () -> i32
                0x01, 0x05, 0x01, 0x60, 0x00, 0x01, 0x7F,
                // Function section: 1 function
                0x03, 0x02, 0x01, 0x00,
                // Memory section: 1 memory, min=1
                0x05, 0x03, 0x01, 0x00, 0x01,
                // Export section: "read" func 0
                0x07, 0x08, 0x01, 0x04, 0x72, 0x65, 0x61, 0x64, 0x00, 0x00,
                // Code section: 1 body
                //   no locals, i32.const 0, i32.load8_u align=0 offset=0, end
                0x0A, 0x09, 0x01, 0x07, 0x00, 0x41, 0x00, 0x2D, 0x00, 0x00, 0x0B,
                // Data section: 1 segment, memory 0, (i32.const 0), 1 byte 0x2A
                0x0B, 0x07, 0x01, 0x00, 0x41, 0x00, 0x0B, 0x01, initialByte,
            };
        }

        // =================================================================
        // Tests
        // =================================================================

        [Fact]
        public void AddModule_CrossProcess_RoundTrip()
        {
            var dllPath = Path.Combine(_tempDir, "add.dll");
            TranspileAndSave(BuildAddWasm(), dllPath, @namespace: "Wacs.Xp.AddTest");

            // Simulate a fresh process: wipe the registries the in-process
            // fast path reads from. After this the loaded assembly must
            // rebuild everything from its embedded codec bytes.
            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();

            var asm = LoadIsolated(dllPath);
            var moduleType = asm.GetType("Wacs.Xp.AddTest.WasmModule.Module", throwOnError: true)!;
            var instance = Activator.CreateInstance(moduleType)!;
            var addMethod = moduleType.GetMethod("add")!;

            int result = (int)addMethod.Invoke(instance, new object[] { 7, 35 })!;
            Assert.Equal(42, result);
        }

        [Fact]
        public void MemoryModule_CrossProcess_DataSegmentRemap()
        {
            var dllPath = Path.Combine(_tempDir, "memory.dll");
            TranspileAndSave(BuildMemoryWasm(), dllPath, @namespace: "Wacs.Xp.MemTest");

            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();

            var asm = LoadIsolated(dllPath);
            var moduleType = asm.GetType("Wacs.Xp.MemTest.WasmModule.Module", throwOnError: true)!;
            var instance = Activator.CreateInstance(moduleType)!;
            var readMethod = moduleType.GetMethod("read")!;

            int b = (int)readMethod.Invoke(instance, Array.Empty<object>())!;
            Assert.Equal(0x2A, b);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IndependentlySavedModulesUseTheirOwnInitializationData(bool reverse)
        {
            var firstPath = Path.Combine(_tempDir, "first.dll");
            var secondPath = Path.Combine(_tempDir, "second.dll");
            ResetTranspilerRegistries();
            TranspileAndSave(BuildMemoryWasm(42), firstPath, "Wacs.Xp.First");
            // Model separate producer processes that both assign module ID zero.
            ResetTranspilerRegistries();
            TranspileAndSave(BuildMemoryWasm(77), secondPath, "Wacs.Xp.Second");
            ResetTranspilerRegistries();

            var first = LoadIsolated(firstPath).GetType("Wacs.Xp.First.WasmModule.Module", true)!;
            var second = LoadIsolated(secondPath).GetType("Wacs.Xp.Second.WasmModule.Module", true)!;
            if (reverse)
            {
                Assert.Equal(77, InvokeRead(second));
                Assert.Equal(42, InvokeRead(first));
            }
            else
            {
                Assert.Equal(42, InvokeRead(first));
                Assert.Equal(77, InvokeRead(second));
            }
        }

        [Fact]
        public void ParallelSavedModuleConstructorsPreserveActiveData()
        {
            var path = Path.Combine(_tempDir, "parallel.dll");
            TranspileAndSave(BuildMemoryWasm(), path, "Wacs.Xp.Parallel");
            ResetTranspilerRegistries();

            var module = LoadIsolated(path).GetType("Wacs.Xp.Parallel.WasmModule.Module", true)!;
            Parallel.For(0, 1024, new ParallelOptions { MaxDegreeOfParallelism = 8 },
                _ => Assert.Equal(42, InvokeRead(module)));
        }

        [Theory]
        [InlineData(EmissionTarget.Standard)]
        [InlineData(EmissionTarget.AotLinked)]
        public void SavedModuleDropsOnlyItsOwnPassiveSegments(EmissionTarget emission)
        {
            var path = Path.Combine(_tempDir, "passive.dll");
            var wasm = TextModuleParser.ParseWat(@"(module
              (memory 1)
              (table 1 funcref)
              (data $payload ""A"")
              (func $answer (result i32) i32.const 73)
              (elem $entry func $answer)
              (func (export ""read"") (result i32)
                i32.const 0 i32.const 0 i32.const 1 memory.init $payload
                i32.const 0 i32.load8_u)
              (func (export ""from_table"") (result i32)
                i32.const 0 i32.const 0 i32.const 1 table.init $entry
                i32.const 0 call_indirect (result i32))
              (func (export ""drop_segments"")
                data.drop $payload
                elem.drop $entry)
              (func (export ""initialize_empty"")
                i32.const 0 i32.const 0 i32.const 0 memory.init $payload
                i32.const 0 i32.const 0 i32.const 0 table.init $entry))");
            TranspileAndSaveModule(wasm, path, "Wacs.Xp.Passive", emission);
            ResetTranspilerRegistries();

            var type = LoadIsolated(path).GetType("Wacs.Xp.Passive.WasmModule.Module", true)!;
            var first = Activator.CreateInstance(type)!;
            var second = Activator.CreateInstance(type)!;
            var read = type.GetMethod("read")!;
            var fromTable = type.GetMethod("from_table")!;
            Assert.Equal(65, (int)read.Invoke(first, null)!);
            Assert.Equal(73, (int)fromTable.Invoke(first, null)!);

            type.GetMethod("drop_segments")!.Invoke(first, null);
            type.GetMethod("initialize_empty")!.Invoke(first, null);
            Assert.IsType<TrapException>(Assert.Throws<TargetInvocationException>(() => read.Invoke(first, null)).InnerException);
            Assert.IsType<TrapException>(Assert.Throws<TargetInvocationException>(() => fromTable.Invoke(first, null)).InnerException);
            Assert.Equal(65, (int)read.Invoke(second, null)!);
            Assert.Equal(73, (int)fromTable.Invoke(second, null)!);

            var third = Activator.CreateInstance(type)!;
            Assert.Equal(65, (int)read.Invoke(third, null)!);
            Assert.Equal(73, (int)fromTable.Invoke(third, null)!);
        }

        private static int InvokeRead(Type module)
            => (int)module.GetMethod("read")!.Invoke(Activator.CreateInstance(module), null)!;

        [Fact]
        public void PassiveI31IsRejectedByExplicitAotLinkedAndRoundTripsWithAuto()
        {
            var wasm = TextModuleParser.ParseWat(@"(module (table 1 i31ref)
              (elem $e i31ref (ref.i31 (i32.const 7)))
              (func (export ""read"") (result i32)
                (table.init $e (i32.const 0) (i32.const 0) (i32.const 1))
                (i31.get_s (table.get 0 (i32.const 0)))))");
            var error = Assert.Throws<InvalidOperationException>(() =>
                TranspileModule(wasm, "Wacs.Xp.I31Explicit", EmissionTarget.AotLinked));
            Assert.Contains("passive element segment 0", error.Message);

            var path = Path.Combine(_tempDir, "i31.dll");
            TranspileAndSaveModule(wasm, path, "Wacs.Xp.I31Auto", EmissionTarget.Auto);
            Assert.Equal(7, InvokeRead(LoadIsolated(path).GetType("Wacs.Xp.I31Auto.WasmModule.Module", true)!));
        }

        [Theory]
        [InlineData("(array.new $a (i32.const 9) (i32.const 4))", 4)]
        [InlineData("(array.new_default $a (i32.const 3))", 3)]
        [InlineData("(array.new_fixed $a 2 (i32.const 4) (i32.const 5))", 2)]
        public void PassiveArrayCanRunInProcessButCannotBeSavedAsNull(string initializer, int length)
        {
            var wasm = TextModuleParser.ParseWat($@"(module (type $a (array i32)) (table 1 (ref null $a))
              (elem $e (ref null $a) {initializer})
              (func (export ""read"") (result i32)
                (table.init $e (i32.const 0) (i32.const 0) (i32.const 1))
                (array.len (table.get 0 (i32.const 0)))))");
            var result = TranspileModule(wasm, "Wacs.Xp.ArrayInit", EmissionTarget.Standard);
            var path = Path.Combine(_tempDir, "array.dll");
            var error = Assert.Throws<NotSupportedException>(() => result.SaveAssembly(path));
            Assert.Contains("passive element segment 0", error.Message);
            Assert.Contains("array.new", error.Message);
            Assert.False(File.Exists(path));
            Assert.Equal(length, InvokeRead(result.ModuleClass!));
            Assert.Throws<NotSupportedException>(() => result.SaveAssembly(path));
        }

        [Theory]
        [InlineData(EmissionTarget.Standard)]
        [InlineData(EmissionTarget.AotLinked)]
        public void SavedArrayNewDataUsesGcTypeFromEachLoadedAssembly(EmissionTarget emission)
        {
            var wasm = TextModuleParser.ParseWat(@"(module (type $a (array i32)) (data $d ""\2a\00\00\00"")
              (func (export ""read"") (result i32)
                (array.get $a (array.new_data $a $d (i32.const 0) (i32.const 1)) (i32.const 0))))");
            var path = Path.Combine(_tempDir, "newdata.dll");
            TranspileAndSaveModule(wasm, path, "Wacs.Xp.NewData", emission);

            void CheckLoadedModule()
            {
                var assembly = LoadIsolated(path);
                var type = assembly.GetType("Wacs.Xp.NewData.WasmModule.Module", true)!;
                var instance = Activator.CreateInstance(type)!;
                Assert.Equal(42, (int)type.GetMethod("read")!.Invoke(instance, null)!);
                var ctx = (ThinContext)type.GetField("_ctx", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance)!;
                Assert.Same(assembly.GetType("Wacs.Xp.NewData.WasmModule.WasmArray_0", true),
                    GcTypeRegistry.Get(ctx.InitDataId, 0));
            }

            CheckLoadedModule();
            ResetTranspilerRegistries();
            GcTypeRegistry.Reset();
            CheckLoadedModule();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ResetBeforeBakeKeepsTheOriginalTemplate(bool reuseId)
        {
            ResetTranspilerRegistries();
            using var a = new MemoryStream(BuildMemoryWasm(42));
            var first = TranspileModule(BinaryModuleParser.ParseWasm(a), "Wacs.Xp.BeforeReset", EmissionTarget.Standard);
            ResetTranspilerRegistries();

            if (reuseId)
            {
                using var b = new MemoryStream(BuildMemoryWasm(77));
                var second = TranspileModule(BinaryModuleParser.ParseWasm(b), "Wacs.Xp.AfterReset", EmissionTarget.Standard);
                Assert.Equal(first.InitDataId, second.InitDataId);
                Assert.Equal(77, InvokeRead(second.ModuleClass!));
                Assert.Equal(42, InvokeRead(first.ModuleClass!));
                Assert.NotEqual(first.InitDataId, second.InitDataId);
                Assert.Equal(77, InvokeRead(second.ModuleClass!));
            }
            else
                Assert.Equal(42, InvokeRead(first.ModuleClass!));
        }

        [Fact]
        public void BakingAPassiveArrayAfterResetDoesNotOverwriteTheReusedSegment()
        {
            TranspilationResult Build(string ns, int length) => TranspileModule(TextModuleParser.ParseWat($@"(module
              (type $a (array i32)) (table 1 (ref null $a))
              (elem $e (ref null $a) (array.new_default $a (i32.const {length})))
              (func (export ""read"") (result i32)
                (table.init $e (i32.const 0) (i32.const 0) (i32.const 1))
                (array.len (table.get 0 (i32.const 0)))))"), ns, EmissionTarget.Standard);

            ResetTranspilerRegistries();
            var first = Build("Wacs.Xp.OldArray", 2);
            ResetTranspilerRegistries();
            var second = Build("Wacs.Xp.NewArray", 5);
            Assert.Equal(5, InvokeRead(second.ModuleClass!));
            var current = ModuleInit.GetElemSegment(0);
            Assert.NotNull(current);
            Assert.Equal(2, InvokeRead(first.ModuleClass!));
            Assert.Same(current, ModuleInit.GetElemSegment(0));
            Assert.Equal(5, InvokeRead(second.ModuleClass!));
        }

        [Fact]
        public void SavedModuleRegistersGcTypesBeforeInitializingGlobals()
        {
            var wasm = TextModuleParser.ParseWat(@"(module (type $a (array i32))
              (global $g (ref $a) (array.new $a (i32.const 37) (i32.const 1)))
              (func (export ""read"") (result i32) (array.get $a (global.get $g) (i32.const 0))))");
            var path = Path.Combine(_tempDir, "gcglobal.dll");
            TranspileAndSaveModule(wasm, path, "Wacs.Xp.GcGlobal", EmissionTarget.Standard);
            ResetTranspilerRegistries();
            GcTypeRegistry.Reset();
            var type = LoadIsolated(path).GetType("Wacs.Xp.GcGlobal.WasmModule.Module", true)!;
            Assert.Equal(37, InvokeRead(type));
        }

        [Theory]
        [InlineData(EmissionTarget.Standard)]
        [InlineData(EmissionTarget.AotLinked)]
        [InlineData(EmissionTarget.Auto)]
        public void PassiveNullRetainsItsOwnHeapType(EmissionTarget emission)
        {
            var wasm = TextModuleParser.ParseWat(@"(module (table 2 externref)
              (elem $e externref (ref.null extern) (ref.null noextern))
              (func (export ""init"")
                (table.init $e (i32.const 0) (i32.const 0) (i32.const 2))))");
            var path = Path.Combine(_tempDir, "nulls.dll");
            TranspileAndSaveModule(wasm, path, "Wacs.Xp.Nulls", emission);
            var type = LoadIsolated(path).GetType("Wacs.Xp.Nulls.WasmModule.Module", true)!;
            var instance = Activator.CreateInstance(type)!;
            type.GetMethod("init")!.Invoke(instance, null);
            var ctx = (ThinContext)type.GetField("_ctx", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance)!;
            Assert.Equal(ValType.ExternRef, ctx.Tables[0].Elements[0].Type);
            Assert.Equal(ValType.NoExtern, ctx.Tables[0].Elements[1].Type);
            Assert.True(ctx.Tables[0].Elements[0].IsNullRef);
            Assert.True(ctx.Tables[0].Elements[1].IsNullRef);
        }

        private static void ResetTranspilerRegistries()
        {
            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();
        }

        [Fact]
        public void MemoryModule_SameProcessTranspileReload_Works()
        {
            // Round-trip twice: first transpile + save + wipe + reload,
            // then wipe again + reload once more. Exercises repeated
            // cross-process loads of the same .dll in the same process.
            var dllPath = Path.Combine(_tempDir, "memory-repeat.dll");
            TranspileAndSave(BuildMemoryWasm(), dllPath, @namespace: "Wacs.Xp.RepeatTest");

            for (int round = 0; round < 2; round++)
            {
                InitRegistry.Reset();
                ModuleInit.Reset();
                MultiReturnMethodRegistry.Reset();

                var asm = LoadIsolated(dllPath, contextName: "repeat-" + round);
                var moduleType = asm.GetType("Wacs.Xp.RepeatTest.WasmModule.Module", throwOnError: true)!;
                var instance = Activator.CreateInstance(moduleType)!;
                int b = (int)moduleType.GetMethod("read")!.Invoke(instance, Array.Empty<object>())!;
                Assert.Equal(0x2A, b);
            }
        }

        [Fact]
        public void AotLinkedMemoryModule_CrossProcess_RoundTrip()
        {
            // Same shape as MemoryModule_CrossProcess_DataSegmentRemap
            // (memory + 1-byte active data segment) but transpiled under
            // explicit AotLinked emission. Verifies the AotLinked path
            // round-trips cross-process: bytes ride RVA-mapped on
            // __WACSAotData.Segment_N (no codec stack) and the
            // AotLinked ctor copies them via RuntimeHelpers.CreateSpan
            // → BulkHelpers.CopySegmentToMemory into the freshly-
            // allocated linear memory.
            var dllPath = Path.Combine(_tempDir, "memory-aot.dll");
            TranspileAndSaveWithEmission(BuildMemoryWasm(), dllPath,
                @namespace: "Wacs.Xp.AotMem",
                emission: EmissionTarget.AotLinked);

            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();

            var asm = LoadIsolated(dllPath);
            var moduleType = asm.GetType("Wacs.Xp.AotMem.WasmModule.Module", throwOnError: true)!;
            var instance = Activator.CreateInstance(moduleType)!;
            var readMethod = moduleType.GetMethod("read")!;

            int b = (int)readMethod.Invoke(instance, Array.Empty<object>())!;
            Assert.Equal(0x2A, b);

            // Trim-evidence: AotLinked's saved .dll has no codec stack.
            var bytes = File.ReadAllBytes(dllPath);
            var asUtf8 = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("__WACSInit", asUtf8);
            Assert.DoesNotContain("InitializeFromEmbedded", asUtf8);
        }

        // SKIP REASON — known limitation of CoreLibAssemblyRefRewriter
        // (Wacs.Transpiler.Lib/AOT/CoreLibAssemblyRefRewriter.cs).
        //
        // The rewriter swaps the saved .dll's corelib AssemblyRef from
        // `System.Private.CoreLib` (PAB's default stamp) to
        // `System.Runtime` so consumer csprojs can compile against the
        // .dll. AotLinked emission inlines IL that touches
        // `Wacs.Core.Runtime.Types.TableInstance.Elements`, which is a
        // `List<Value>` field — a generic instantiation crossing the
        // renamed corelib boundary. When the rewritten .dll is loaded
        // into an isolated AssemblyLoadContext (this test's setup),
        // runtime FieldRef binding fails to unify the ALC's renamed-
        // corelib `[System.Runtime]List<Value>` with the host's
        // already-loaded `[System.Private.CoreLib]List<Value>` type
        // instance, throwing MissingFieldException. The byte-array
        // path (`MemoryInstance.Data`, exercised by the sibling
        // `AotLinkedMemoryModule_CrossProcess_RoundTrip` test) doesn't
        // hit this because SZARRAY signatures aren't generic
        // instantiations.
        //
        // The actual `wacs aot --wasi` smoke test path (Standard
        // emission, not AotLinked, no isolated ALC) is unaffected and
        // works correctly. This test will pass again when either:
        //   (a) PAB upstream emits `System.Runtime` natively (see
        //       dotnet/runtime#103357), or
        //   (b) the transpiler IL-emit pipeline is migrated to
        //       MetadataLoadContext-bound corelib types throughout.
        [Fact(Skip = "Generic FieldRef across rewritten corelib AssemblyRef fails ALC unification; see comment.")]
        public void AotLinkedCallIndirectModule_CrossProcess_RoundTrip()
        {
            // (module
            //   (type $ft (func (result i32)))
            //   (table 1 funcref)
            //   (elem (i32.const 0) $forty_two)
            //   (func $forty_two (result i32) i32.const 42)
            //   (func (export "trampoline") (result i32)
            //     i32.const 0 call_indirect (type $ft)))
            //
            // Same shape as AotLinkedSupportsCallIndirectViaElementSegment
            // but cross-process — proves AotLinked correctly populates the
            // funcref table from the active element segment when the
            // assembly is loaded fresh and InitRegistry / ModuleInit are
            // empty.
            var dllPath = Path.Combine(_tempDir, "callind-aot.dll");
            TranspileAndSaveWithEmission(BuildCallIndirectWasm(), dllPath,
                @namespace: "Wacs.Xp.AotCallInd",
                emission: EmissionTarget.AotLinked);

            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();

            var asm = LoadIsolated(dllPath);
            var moduleType = asm.GetType("Wacs.Xp.AotCallInd.WasmModule.Module", throwOnError: true)!;
            var instance = Activator.CreateInstance(moduleType)!;
            var trampolineMethod = moduleType.GetMethod("trampoline")!;

            int n = (int)trampolineMethod.Invoke(instance, Array.Empty<object>())!;
            Assert.Equal(42, n);
        }

        // (module
        //   (type $ft (func (result i32)))
        //   (table 1 funcref)
        //   (elem (i32.const 0) $forty_two)
        //   (func $forty_two (result i32) i32.const 42)
        //   (func (export "trampoline") (result i32)
        //     i32.const 0 call_indirect (type $ft)))
        // Mirrors AotLinkedEmissionTests.BuildCallIndirectWasm.
        private static byte[] BuildCallIndirectWasm() => new byte[]
        {
            0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
            0x01, 0x05, 0x01, 0x60, 0x00, 0x01, 0x7F,
            0x03, 0x03, 0x02, 0x00, 0x00,
            0x04, 0x04, 0x01, 0x70, 0x00, 0x01,
            0x07, 0x0E, 0x01, 0x0A, 0x74, 0x72, 0x61, 0x6D, 0x70, 0x6F, 0x6C, 0x69, 0x6E, 0x65, 0x00, 0x01,
            0x09, 0x07, 0x01, 0x00, 0x41, 0x00, 0x0B, 0x01, 0x00,
            0x0A, 0x0E, 0x02,
              0x04, 0x00, 0x41, 0x2A, 0x0B,
              0x07, 0x00, 0x41, 0x00, 0x11, 0x00, 0x00, 0x0B,
        };

        [Fact]
        public void CodecDecode_RebuildsActiveDataSegments_WithFreshIds()
        {
            // White-box: transpile + save + wipe. Then feed the generated
            // assembly's embedded bytes through the codec directly and
            // InitializeFromData to verify the data-segment remap logic
            // works without the IL's Ldsfld indirection.
            var dllPath = Path.Combine(_tempDir, "codec-direct.dll");
            TranspileAndSave(BuildMemoryWasm(), dllPath, @namespace: "Wacs.Xp.DirectTest");

            InitRegistry.Reset();
            ModuleInit.Reset();
            MultiReturnMethodRegistry.Reset();

            var asm = LoadIsolated(dllPath);
            var initType = asm.GetType("Wacs.Xp.DirectTest.WasmModule.__WACSInit", throwOnError: true)!;
            var dataField = initType.GetField("Data", BindingFlags.Public | BindingFlags.Static)!;
            // Data is RVA-mapped (DefineInitializedData), not a byte[].
            // The field's runtime type is a private fixed-size struct with
            // HasFieldRVA; reach the bytes via RuntimeHelpers.CreateSpan.
            var embeddedSpan = System.Runtime.CompilerServices.RuntimeHelpers
                .CreateSpan<byte>(dataField.FieldHandle);
            var embedded = embeddedSpan.ToArray();
            Assert.NotEmpty(embedded);

            var decoded = InitDataCodec.Decode(embedded);
            Assert.Single(decoded.Memories);
            Assert.Equal(1L, decoded.Memories[0].min);
            Assert.Single(decoded.ActiveDataSegments);
            Assert.Single(decoded.SavedDataSegments);

            // Every ActiveDataSegments entry's segId must resolve in
            // SavedDataSegments — if the codec round-trip mismatched the
            // IDs, cross-process memory init would break silently.
            foreach (var (_, _, segId) in decoded.ActiveDataSegments)
                Assert.True(decoded.SavedDataSegments.ContainsKey(segId),
                    $"ActiveDataSegments references segId={segId} but SavedDataSegments lacks it");
        }

        // =================================================================
        // Helpers
        // =================================================================

        /// <summary>
        /// Parse, transpile, and persist a wasm byte sequence to a .dll on
        /// disk. Mirrors what a consumer would do with
        /// <c>ModuleTranspiler.Transpile + result.SaveAssembly</c>.
        /// </summary>
        private static void TranspileAndSave(byte[] wasmBytes, string dllPath, string @namespace)
            => TranspileAndSaveWithEmission(wasmBytes, dllPath, @namespace,
                EmissionTarget.Standard);

        private static void TranspileAndSaveWithEmission(byte[] wasmBytes,
            string dllPath, string @namespace, EmissionTarget emission)
        {
            using var ms = new MemoryStream(wasmBytes);
            TranspileAndSaveModule(BinaryModuleParser.ParseWasm(ms), dllPath, @namespace, emission);
        }

        private static void TranspileAndSaveModule(Wacs.Core.Module module,
            string dllPath, string @namespace, EmissionTarget emission)
        {
            TranspileModule(module, @namespace, emission).SaveAssembly(dllPath);
            Assert.True(File.Exists(dllPath), $"Expected {dllPath} after SaveAssembly");
        }

        private static TranspilationResult TranspileModule(Wacs.Core.Module module, string @namespace, EmissionTarget emission)
        {
            var runtime = new WasmRuntime();
            var moduleInst = runtime.InstantiateModule(module);

            // Pin emission explicitly — most tests exercise Standard's
            // codec-decode rebuild path; the AotLinked round-trip test
            // overrides via this overload.
            var transpiler = new ModuleTranspiler(@namespace,
                new TranspilerOptions { Emission = emission });
            return transpiler.Transpile(moduleInst, runtime, "WasmModule");
        }

        /// <summary>
        /// Load the assembly into a fresh, collectible
        /// <see cref="AssemblyLoadContext"/>. Ensures the test exercises
        /// real Assembly.LoadFrom-ish semantics, not just a cached hit on
        /// the default context.
        /// </summary>
        private static Assembly LoadIsolated(string path, string? contextName = null)
        {
            var ctx = new AssemblyLoadContext(contextName ?? "wacs-xp-" + Guid.NewGuid().ToString("N").Substring(0, 6),
                                               isCollectible: true);
            // Read into a byte[] first so the file is releasable immediately.
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return ctx.LoadFromStream(ms);
        }
    }
}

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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Wacs.Transpiler.AOT.Emitters;
using WasmModule = Wacs.Core.Module;

namespace Wacs.Transpiler.AOT
{
    /// <summary>
    /// Describes the module's initialization requirements, computed at transpile time.
    /// Consumed by the Module constructor at runtime.
    /// </summary>
    public class ModuleInitData
    {
        /// <summary>Memory declarations: (minPages, maxPages) per memory. maxPages=null if not declared.</summary>
        public (long min, long? max)[] Memories { get; set; } = Array.Empty<(long, long?)>();

        /// <summary>Table declarations: (minSize, maxSize, elementType, initExpr) per table.</summary>
        public (long min, long max, ValType elemType, Expression? initExpr)[] Tables { get; set; }
            = Array.Empty<(long, long, ValType, Expression?)>();

        /// <summary>Global declarations: (type, mutability, initial value) per global.</summary>
        public (ValType type, Mutability mut, Value init)[] Globals { get; set; }
            = Array.Empty<(ValType, Mutability, Value)>();

        /// <summary>Structural hash per function index, for function type identity checks.</summary>
        public int[]? FuncTypeHashes { get; set; }

        /// <summary>
        /// Per-function ordered list of structural hashes: the function's own
        /// declared type hash, then every transitive supertype hash. Populated
        /// only when the module uses declared subtyping (sub &lt;super&gt; ...);
        /// consumers fall back to <see cref="FuncTypeHashes"/> for the direct
        /// match when this is null. Used by <c>ref.test</c> / <c>ref.cast</c>
        /// on funcref to decide subtype relationships without the interpreter
        /// TypesSpace at runtime (doc 1 §11.8).
        /// </summary>
        public int[][]? FuncTypeSuperHashes { get; set; }

        /// <summary>
        /// Structural hash per module-declared type, indexed by type index.
        /// Used by <c>ref.test</c> / <c>ref.cast</c> on funcref to resolve
        /// the target type's hash in standalone mode (no TypesSpace).
        /// </summary>
        public int[]? TypeHashes { get; set; }

        /// <summary>Parallel to <see cref="TypeHashes"/>: whether the declared
        /// type at this index is a function type.</summary>
        public bool[]? TypeIsFunc { get; set; }

        /// <summary>Active data segments: (memIdx, offset, segmentId) per segment.</summary>
        public (int memIdx, int offset, int segId)[] ActiveDataSegments { get; set; }
            = Array.Empty<(int, int, int)>();

        /// <summary>Active element segments: (tableIdx, offset, funcIndices) per segment.</summary>
        public (int tableIdx, int offset, int[] funcIndices)[] ActiveElementSegments { get; set; }
            = Array.Empty<(int, int, int[])>();

        /// <summary>
        /// GC-typed element values (parallel to ActiveElementSegments).
        /// For elements using ref.i31, struct.new, etc. instead of ref.func.
        /// Key: (elemSegIdx, slotIdx). Value: the Value to store in the table.
        /// </summary>
        public Dictionary<(int segIdx, int slotIdx), Value> GcElementValues { get; set; } = new();

        /// <summary>
        /// Element entries that depend on globals (global.get in initializer).
        /// (elemSegIdx, slotIdx within segment, globalIdx).
        /// After import resolution patches globals, these can be re-evaluated.
        /// </summary>
        public List<(int elemSegIdx, int slotIdx, int globalIdx)> DeferredElemGlobals { get; set; } = new();

        /// <summary>Start function index (-1 if none).</summary>
        public int StartFuncIndex { get; set; } = -1;

        /// <summary>Base ID for data segments in the global ModuleInit registry.</summary>
        public int DataSegmentBaseId { get; set; }

        /// <summary>Base ID for element segments in the global ModuleInit registry.</summary>
        public int ElemSegmentBaseId { get; set; }

        /// <summary>Module-local indices of active element segments (implicitly dropped after init).</summary>
        public int[] ActiveElemIndices { get; set; } = Array.Empty<int>();

        /// <summary>Module-local indices of active data segments (implicitly dropped after init).</summary>
        public int[] ActiveDataIndices { get; set; } = Array.Empty<int>();

        /// <summary>
        /// Globals whose initializers use global.get on imported globals.
        /// Stores the full initializer instruction list for re-evaluation after import patching.
        /// </summary>
        public List<(int globalIdx, Wacs.Core.Types.Expression initializer)> DeferredGlobalInits { get; set; } = new();

        /// <summary>
        /// Data segments whose offsets depend on globals (global.get in offset expression).
        /// (dataSegIdx in ActiveDataSegments, offset expression). Re-evaluated after import patching.
        /// </summary>
        public List<(int dataSegIdx, Wacs.Core.Types.Expression offsetExpr)> DeferredDataOffsets { get; set; } = new();

        /// <summary>
        /// Original bytes of active and passive data segments, keyed by segId.
        /// Active segments are also needed when linking shared imported memories.
        /// </summary>
        public Dictionary<int, byte[]> SavedDataSegments { get; set; } = new();

        /// <summary>Passive element templates indexed by module-local segment index.</summary>
        public Dictionary<int, Value[]> PassiveElementSegments { get; set; } = new();

        /// <summary>Number of imported functions.</summary>
        public int ImportFuncCount { get; set; }

        /// <summary>Total function count (imports + locals).</summary>
        public int TotalFuncCount { get; set; }

        /// <summary>
        /// GC global initializers that can't be evaluated at transpile time.
        /// (globalIdx, gcTypeIdx, initKind, params).
        /// InitKind: 0=array.new(fill,len), 1=array.new_default(len), 2=struct.new(fields...)
        /// </summary>
        public List<GcGlobalInit> GcGlobalInits { get; set; } = new();

        /// <summary>
        /// Number of imported tags (doc 1 §13.1, doc 2 §5). Imports come first
        /// in the tag index space; the linker fills these slots with the
        /// exporter's TagInstance so reference equality = tag equality.
        /// </summary>
        public int ImportedTagCount { get; set; }

        /// <summary>
        /// DefType for each local tag, in tag-index order (imports excluded).
        /// Used at Initialize time to construct TagInstance objects with
        /// correct type info.
        /// </summary>
        public DefType[] LocalTagTypes { get; set; } = Array.Empty<DefType>();
    }

    /// <summary>
    /// Describes a GC-typed global that requires runtime object creation.
    /// </summary>
    public class GcGlobalInit
    {
        public int GlobalIndex { get; set; }
        public int TypeIndex { get; set; }
        public int InitKind { get; set; } // 0=array.new, 1=array.new_default
        public long[] Params { get; set; } = Array.Empty<long>(); // const args

        /// <summary>
        /// Raw ValType of the array's element (as int). Non-zero when the
        /// element is a reference/V128 type whose default Value must be
        /// constructed with the correct null-ref encoding (e.g. FuncRef
        /// default is Data.Ptr = long.MinValue, not zero). 0 when the
        /// element is a scalar or we couldn't determine the type.
        /// </summary>
        public int ElementValType { get; set; }
    }

    /// <summary>
    /// Registry of ModuleInitData instances, indexed by registration ID.
    /// The Module constructor references its init data by ID.
    /// </summary>
    public static class InitRegistry
    {
        private static readonly List<ModuleInitData> _initData = new();
        private static readonly object _lock = new();
        private static readonly ConditionalWeakTable<Type, ModuleRegistration> _modules = new();

        private sealed class ModuleRegistration
        {
            internal int Id = -1;
        }

        internal static int AssociateLoadedModule(Type moduleType, ModuleInitData data, int id)
        {
            lock (_lock)
            {
                // Reset can clear the producer's slot or reuse it for another module
                // between Transpile and Bake. Only reuse it for the original template.
                if ((uint)id >= (uint)_initData.Count || !ReferenceEquals(_initData[id], data))
                {
                    id = _initData.Count;
                    _initData.Add(data);
                }
                var registration = _modules.GetValue(moduleType, static _ => new ModuleRegistration());
                Volatile.Write(ref registration.Id, id);
                return id;
            }
        }

        // Called by AotLinked IL, which has inlined initialization data.
        public static int GetModuleId(RuntimeTypeHandle moduleType)
        {
            var registration = _modules.GetValue(Type.GetTypeFromHandle(moduleType)!,
                static _ => new ModuleRegistration());
            int id = Volatile.Read(ref registration.Id);
            if (id >= 0) return id;

            lock (registration)
            {
                if (registration.Id < 0)
                    Volatile.Write(ref registration.Id, Register(new ModuleInitData()));
                return registration.Id;
            }
        }

        public static int GetEmbeddedModuleId(RuntimeTypeHandle moduleType, ReadOnlySpan<byte> bytes)
        {
            var registration = _modules.GetValue(Type.GetTypeFromHandle(moduleType)!,
                static _ => new ModuleRegistration());
            int id = Volatile.Read(ref registration.Id);
            if (id >= 0) return id;

            lock (registration)
            {
                if (registration.Id < 0)
                    Volatile.Write(ref registration.Id, Register(InitDataCodec.Decode(bytes)));
                return registration.Id;
            }
        }

        public static int Register(ModuleInitData data)
        {
            lock (_lock)
            {
                int id = _initData.Count;
                _initData.Add(data);
                return id;
            }
        }

        public static ModuleInitData Get(int id)
        {
            lock (_lock) { return _initData[id]; }
        }

        /// <summary>True iff the given ID refers to a live registration.</summary>
        public static bool Contains(int id)
        {
            lock (_lock) { return id >= 0 && id < _initData.Count; }
        }

        /// <summary>
        /// Reset the registry. Call between test runs.
        /// </summary>
        public static void Reset()
        {
            lock (_lock)
            {
                _initData.Clear();
                _modules.Clear();
            }
        }

        /// <summary>
        /// The ID of the most recently registered init data.
        /// Used by ModuleLinker to find the init data for a just-transpiled module.
        /// </summary>
        public static int LastRegisteredId
        {
            get { lock (_lock) { return _initData.Count - 1; } }
        }
    }

    /// <summary>
    /// Signature of the cached multi-return invoker. Takes ThinContext + a
    /// pre-boxed arg array (object?[] of length paramCount, each element
    /// boxed to the target's CLR type — int / long / float / double / Value
    /// / object). Returns an object?[] of length resultCount with r0 at [0]
    /// and r1..r_{N-1} from out-params at [1..].
    /// </summary>
    public delegate object?[] MultiReturnInvoker(ThinContext ctx, object?[] args);

    /// <summary>
    /// Lookup table for multi-return wasm functions. Their static
    /// methods use byref out-params and don't fit Action/Func delegates,
    /// so the FuncTable slot stays null and call_indirect / call_ref
    /// dispatch goes through a registered <see cref="MultiReturnInvoker"/>
    /// here. Keyed by (initDataId, funcIdx-in-module-index-space).
    ///
    /// <para>Every invoker is a static IL shim emitted at transpile time
    /// by <c>ModuleClassGenerator.EmitMultiReturnShimAndRegister</c>:
    /// it declares out-locals, pushes ctx + unboxed args + ldloca for
    /// each out, calls the target method directly, and repacks the
    /// return + out-params into a boxed object[]. Older revisions also
    /// built shims at runtime via Reflection.Emit (with a
    /// MethodInfo.Invoke-based fallback under PublishAot); both paths
    /// were proven dead by the instrumented test pass that landed in
    /// the same commit set, and were removed. <see cref="Get"/> now
    /// returns null if no shim was registered, and the caller (see
    /// <c>CallEmitter.InvokeIndirectMulti</c>) traps loudly so any
    /// future coverage gap surfaces.</para>
    /// </summary>
    public static class MultiReturnMethodRegistry
    {
        private static readonly Dictionary<(int initId, int funcIdx), MultiReturnInvoker>
            _invokers = new();
        private static readonly object _lock = new();

        /// <summary>
        /// Register a precompiled <see cref="MultiReturnInvoker"/> shim
        /// for a multi-return wasm function. Called from the transpiled
        /// module's ctor IL with a static method emitted at transpile
        /// time by <c>ModuleClassGenerator.EmitMultiReturnShimAndRegister</c>.
        /// Idempotent — re-registration overwrites a prior entry with
        /// an equivalent shim.
        /// </summary>
        public static void RegisterShim(int initDataId, int funcIdx, MultiReturnInvoker shim)
        {
            if (shim == null) throw new ArgumentNullException(nameof(shim));
            lock (_lock) { _invokers[(initDataId, funcIdx)] = shim; }
        }

        public static MultiReturnInvoker? Get(int initDataId, int funcIdx)
        {
            lock (_lock)
            {
                return _invokers.TryGetValue((initDataId, funcIdx), out var inv) ? inv : null;
            }
        }

        public static void Reset()
        {
            lock (_lock) { _invokers.Clear(); }
        }
    }

    /// <summary>
    /// Registry of emitted GC CLR types, keyed by (initDataId, typeIndex).
    /// Generated constructors register types from their own assembly before
    /// initializing globals or executing instructions that inspect GC fields.
    /// </summary>
    public static class GcTypeRegistry
    {
        private const DynamicallyAccessedMemberTypes GcMembers =
            DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor;

        private readonly struct RegisteredType
        {
            [DynamicallyAccessedMembers(GcMembers)]
            public readonly Type ClrType;

            public RegisteredType([DynamicallyAccessedMembers(GcMembers)] Type clrType) => ClrType = clrType;
        }

        private static readonly Dictionary<(int initId, int typeIdx), RegisteredType> _types = new();
        private static readonly object _lock = new();

        public static void Register(int initDataId, int typeIndex, [DynamicallyAccessedMembers(GcMembers)] Type clrType)
        {
            lock (_lock) { _types[(initDataId, typeIndex)] = new RegisteredType(clrType); }
        }

        [return: DynamicallyAccessedMembers(GcMembers)]
        public static Type? Get(int initDataId, int typeIndex)
        {
            lock (_lock)
            {
                return _types.TryGetValue((initDataId, typeIndex), out var t) ? t.ClrType : null;
            }
        }

        public static void Reset()
        {
            lock (_lock) { _types.Clear(); }
        }

        /// <summary>
        /// Replace each entry whose <c>initDataId</c> matches and whose
        /// stored Type lives in <paramref name="rebuiltAssembly"/>'s
        /// metadata-only assembly with the runtime-loaded equivalent
        /// resolved by FullName. Retained for callers that remap registrations
        /// manually after loading an assembly.
        /// </summary>
        public static void RemapToLoadedTypes(int initDataId, Assembly rebuiltAssembly)
        {
            lock (_lock)
            {
                foreach (var key in new List<(int initId, int typeIdx)>(_types.Keys))
                {
                    if (key.initId != initDataId) continue;
                    var stale = _types[key].ClrType;
                    if (stale.Assembly == rebuiltAssembly) continue;
                    var loaded = rebuiltAssembly.GetType(stale.FullName!);
                    if (loaded != null) _types[key] = new RegisteredType(loaded);
                }
            }
        }
    }

    /// <summary>
    /// Runtime initialization for the Module constructor.
    /// Performs the WASM 3.0 instantiation sequence (Section 4.7.2):
    ///   1. Allocate memories (sized from memory section)
    ///   2. Allocate tables (sized from table section)
    ///   3. Initialize globals (evaluate constant initializers)
    ///   4. Copy active data segments to memories
    ///   5. Copy active element segments to tables
    ///
    /// Called from the Module constructor's IL.
    /// </summary>
    public static class InitializationHelper
    {
        /// <summary>
        /// Initialize a ThinContext from ModuleInitData.
        /// Returns a fully initialized ThinContext ready for function execution.
        /// </summary>
        public static ThinContext Initialize(int initDataId)
            => InitializeCore(InitRegistry.Get(initDataId), initDataId);

        /// <summary>
        /// Unified entry for the generated Module ctor. Chooses the fast
        /// in-process path (<see cref="Initialize(int)"/>, which uses the
        /// already-populated <see cref="InitRegistry"/>) when the baked ID
        /// is live, and falls back to the codec-embedded cross-process
        /// path (<see cref="InitializeFromData(ModuleInitData, int)"/>)
        /// when the registry has been wiped — i.e. the assembly loaded
        /// in a fresh process.
        /// </summary>
        public static ThinContext InitializeFromEmbedded(byte[] embeddedBytes, int transpileTimeInitDataId)
        {
            if (InitRegistry.Contains(transpileTimeInitDataId))
                return Initialize(transpileTimeInitDataId);
            var data = InitDataCodec.Decode(embeddedBytes);
            return InitializeFromData(data, transpileTimeInitDataId);
        }

        /// <summary>
        /// RVA-mapped overload of <see cref="InitializeFromEmbedded(byte[], int)"/>.
        /// Module ctors emit
        /// <c>Ldtoken __WACSInit.Data; call RuntimeHelpers.CreateSpan&lt;byte&gt;</c>
        /// — the span points directly into the loaded PE's
        /// <c>.sdata</c>/<c>.rdata</c> section. Fast in-process path
        /// touches no bytes at all; cross-process path streams the
        /// pinned span through
        /// <see cref="InitDataCodec.Decode(ReadOnlySpan{byte})"/> with no
        /// intermediate allocation — true zero-copy from PE pages to
        /// <see cref="ModuleInitData"/>.
        /// </summary>
        public static ThinContext InitializeFromEmbedded(
            ReadOnlySpan<byte> embeddedBytes, int transpileTimeInitDataId)
        {
            if (InitRegistry.Contains(transpileTimeInitDataId))
                return Initialize(transpileTimeInitDataId);
            var data = InitDataCodec.Decode(embeddedBytes);
            return InitializeFromData(data, transpileTimeInitDataId);
        }

        /// <summary>
        /// Initialize a persisted module using the identity of its loaded CLR type.
        /// The numeric IDs assigned by different transpiler processes can overlap.
        /// </summary>
        public static ThinContext InitializeFromEmbedded(
            ReadOnlySpan<byte> embeddedBytes, RuntimeTypeHandle moduleType)
            => Initialize(InitRegistry.GetEmbeddedModuleId(moduleType, embeddedBytes));

        /// <summary>
        /// Compatibility entry point for callers supplying a transpile-time ID.
        /// New emitted IL uses the loaded module type instead.
        /// </summary>
        public static ThinContext InitializeFromData(ModuleInitData data, int transpileTimeInitDataId)
        {
            var ctx = InitializeFromData(data);
            if (transpileTimeInitDataId >= 0)
                ctx.InitDataId = transpileTimeInitDataId;
            return ctx;
        }

        public static ThinContext InitializeFromData(ModuleInitData data)
        {
            ArgumentNullException.ThrowIfNull(data);
            return InitializeCore(data, InitRegistry.Register(data));
        }

        private static ThinContext InitializeCore(ModuleInitData data, int initDataId)
        {
            // 1. Allocate memories (as MemoryInstance for shared
            // growth). The host pins AmbientRuntime.MemoryStorage
            // before construction to opt into NativePointer storage;
            // ManagedArray is the default.
            var memories = new MemoryInstance[data.Memories.Length];
            var storage = AmbientRuntime.MemoryStorage;
            for (int i = 0; i < data.Memories.Length; i++)
            {
                var (min, max) = data.Memories[i];
                var memType = new MemoryType(minimum: (uint)min,
                    maximum: max.HasValue ? (uint?)max.Value : null);
                memories[i] = new MemoryInstance(memType, storage);
            }

            // 2. Allocate tables (default values evaluated after globals in step 3b)
            var tables = new TableInstance[data.Tables.Length];
            for (int i = 0; i < data.Tables.Length; i++)
            {
                var (min, max, elemType, _) = data.Tables[i];
                var tableType = new TableType(elemType, new Limits(AddrType.I32, min, max));
                tables[i] = new TableInstance(tableType, new Value(elemType));
            }

            // 3. Initialize globals
            var globals = new GlobalInstance[data.Globals.Length];
            for (int i = 0; i < data.Globals.Length; i++)
            {
                var (type, mut, init) = data.Globals[i];
                globals[i] = new GlobalInstance(new GlobalType(type, mut), init);
            }

            // 3b. Evaluate table default values (may depend on globals)
            for (int i = 0; i < data.Tables.Length; i++)
            {
                var (_, _, _, initExpr) = data.Tables[i];
                if (initExpr == null) continue;
                var defaultVal = EvaluateTableInit(initExpr, data, globals);
                if (!defaultVal.IsNullRef)
                {
                    var table = tables[i];
                    for (int j = 0; j < table.Elements.Count; j++)
                        table.Elements[j] = defaultVal;
                }
            }

            // Copy active segments directly from the immutable module template.
            foreach (var (memIdx, offset, segId) in data.ActiveDataSegments)
            {
                if (data.SavedDataSegments.TryGetValue(segId, out var bytes))
                {
                    var memory = memories[memIdx];
                    if ((ulong)offset + (ulong)bytes.Length <= memory.ByteLength)
                        bytes.AsSpan().CopyTo(memory.AsSpan(offset, bytes.Length));
                }
            }

            // 5. Copy active element segments to tables
            int elemSegIdx = 0;
            foreach (var (tableIdx, elemOffset, funcIndices) in data.ActiveElementSegments)
            {
                var table = tables[tableIdx];
                for (int j = 0; j < funcIndices.Length; j++)
                {
                    if (elemOffset + j >= table.Elements.Count) continue;
                    if (funcIndices[j] == -2)
                    {
                        // GC-typed element: lookup precomputed Value
                        if (data.GcElementValues.TryGetValue((elemSegIdx, j), out var gcVal))
                            table.Elements[elemOffset + j] = gcVal;
                    }
                    else if (funcIndices[j] >= 0)
                    {
                        table.Elements[elemOffset + j] = new Value(
                            ValType.FuncRef, funcIndices[j]);
                    }
                }
                elemSegIdx++;
            }

            var ctx = new ThinContext(memories: memories, tables: tables, globals: globals);
            ctx.UseInstanceSegments();

            // Active and declarative segments start dropped. The live slots of a
            // passive segment belong to this context; the payload is read-only.
            foreach (var entry in data.SavedDataSegments)
            {
                int index = entry.Key - data.DataSegmentBaseId;
                if (Array.IndexOf(data.ActiveDataIndices, index) < 0)
                    ctx.SetDataSegment(index, entry.Value);
            }
            foreach (var entry in data.PassiveElementSegments)
                ctx.SetElementSegment(entry.Key, entry.Value);

            ctx.InitDataId = initDataId;
            ctx.FuncTypeHashes = data.FuncTypeHashes;
            ctx.FuncTypeSuperHashes = data.FuncTypeSuperHashes;
            ctx.TypeHashes = data.TypeHashes;
            ctx.TypeIsFunc = data.TypeIsFunc;

            // Tags (doc 2 §5). Allocate the full tag index space; imports at
            // the front (linker fills them), locals after with freshly allocated
            // TagInstance objects. DefType may be null in standalone mode —
            // identity is reference-based so the field is unused by throw/catch.
            int totalTags = data.ImportedTagCount + data.LocalTagTypes.Length;
            if (totalTags > 0)
            {
                var tags = new TagInstance[totalTags];
                for (int i = 0; i < data.LocalTagTypes.Length; i++)
                    tags[data.ImportedTagCount + i] = new TagInstance(data.LocalTagTypes[i]!);
                ctx.Tags = tags;
            }

            // 7. Initialize GC-typed globals (array.new, etc.)
            InitializeGcGlobals(ctx, data, initDataId);

            return ctx;
        }

        /// <summary>
        /// Evaluate a table default value expression.
        /// Handles ref.null, ref.func, ref.i31(const), ref.i31(global.get).
        /// </summary>
        /// <summary>
        /// Evaluate a table default expression with resolved globals (including imports).
        /// Called by the linker after import resolution to fix table defaults that
        /// reference imported globals.
        /// </summary>
        public static Value EvaluateTableDefault(
            Wacs.Core.Types.Expression initExpr, GlobalInstance[] globals)
        {
            return EvaluateTableInit(initExpr, null, globals);
        }

        private static Value EvaluateTableInit(
            Wacs.Core.Types.Expression initExpr, ModuleInitData? data, GlobalInstance[] globals)
        {
            var stack = new Stack<Value>();
            foreach (var inst in initExpr.Instructions)
            {
                if (inst is Wacs.Core.Instructions.Numeric.InstI32Const i32c)
                    { stack.Push(new Value(i32c.Value)); continue; }
                if (inst is Wacs.Core.Instructions.Reference.InstRefNull rn)
                    { stack.Push(new Value(rn.RefType)); continue; }
                if (inst is Wacs.Core.Instructions.Reference.InstRefFunc rf)
                    { stack.Push(new Value(ValType.FuncRef, (int)rf.FunctionIndex.Value)); continue; }
                if (inst is Wacs.Core.Instructions.InstGlobalGet gg)
                {
                    int idx = gg.GetIndex();
                    if (idx < globals.Length)
                        stack.Push(globals[idx].Value);
                    else
                        stack.Push(default);
                    continue;
                }
                // GC instructions
                if (inst.GetType().Namespace == "Wacs.Core.Instructions.GC")
                {
                    var gcOp = inst.Op.xFB;
                    if (gcOp == Wacs.Core.OpCodes.GcCode.RefI31 && stack.Count > 0)
                    {
                        int val = stack.Pop().Data.Int32;
                        stack.Push(GcRuntimeHelpers.RefI31Value(val));
                    }
                    continue;
                }
            }
            return stack.Count > 0 ? stack.Pop() : default;
        }

        /// <summary>
        /// Create GC objects for globals whose initializers use GC constructors
        /// (array.new, array.new_default, etc.) and store them in the globals.
        /// </summary>
        private static void InitializeGcGlobals(ThinContext ctx, ModuleInitData data, int initDataId)
        {
            foreach (var gcInit in data.GcGlobalInits)
            {
                var clrType = GcTypeRegistry.Get(initDataId, gcInit.TypeIndex);
                if (clrType == null) continue;

                object? gcObj = null;
                switch (gcInit.InitKind)
                {
                    case 0: // array.new(fill_value, length)
                    {
                        int fillValue = gcInit.Params.Length > 0 ? (int)gcInit.Params[0] : 0;
                        int length = gcInit.Params.Length > 1 ? (int)gcInit.Params[1] : 0;
                        gcObj = Activator.CreateInstance(clrType);
                        var fields = clrType.GetFields();
                        // Fields[0] = elements array, Fields[1] = length
                        var elemType = fields[0].FieldType.GetElementType()!;
                        var arr = System.Array.CreateInstance(elemType, length);
                        // Fill with initial value. Value-typed element slots
                        // require an explicit null-ref encoding when they
                        // represent a ref type (default(Value) is Undefined,
                        // not a null ref — see note in case 1).
                        if (elemType == typeof(Value))
                        {
                            var fill = gcInit.ElementValType != 0
                                ? new Value((ValType)gcInit.ElementValType, fillValue)
                                : default(Value);
                            for (int i = 0; i < length; i++) arr.SetValue(fill, i);
                        }
                        else
                        {
                            for (int i = 0; i < length; i++)
                                arr.SetValue(Convert.ChangeType(fillValue, elemType), i);
                        }
                        fields[0].SetValue(gcObj, arr);
                        fields[1].SetValue(gcObj, length);
                        break;
                    }
                    case 1: // array.new_default(length)
                    {
                        int length = gcInit.Params.Length > 0 ? (int)gcInit.Params[0] : 0;
                        gcObj = Activator.CreateInstance(clrType);
                        var fields = clrType.GetFields();
                        var elemType = fields[0].FieldType.GetElementType()!;
                        var arr = System.Array.CreateInstance(elemType, length);
                        // For Value-typed slots, fill with the reftype's null
                        // encoding (Data.Ptr = long.MinValue, Type = RefType).
                        // Otherwise call_indirect on this element later reads
                        // default(Value) whose IsRefType is false, so the
                        // IsNullRef check skips and the Data.Ptr = 0 is
                        // dispatched as funcIdx 0.
                        if (elemType == typeof(Value) && gcInit.ElementValType != 0)
                        {
                            var nullRef = new Value((ValType)gcInit.ElementValType);
                            for (int i = 0; i < length; i++) arr.SetValue(nullRef, i);
                        }
                        fields[0].SetValue(gcObj, arr);
                        fields[1].SetValue(gcObj, length);
                        break;
                    }
                    case 2: // struct.new(fields...)
                    {
                        gcObj = Activator.CreateInstance(clrType);
                        var fieldInfos = GetStructFields(clrType);
                        for (int f = 0; f < fieldInfos.Length && f < gcInit.Params.Length; f++)
                        {
                            var fi = fieldInfos[f];
                            fi.SetValue(gcObj, CoerceStructFieldValue(fi.FieldType, gcInit.Params[f]));
                        }
                        break;
                    }
                    case 3: // struct.new_default — zero/default all fields
                    {
                        gcObj = Activator.CreateInstance(clrType);
                        // Activator already zero-initialized the fields;
                        // just need to set any Value-typed ref slots to the
                        // proper null-ref encoding (Data.Ptr = long.MinValue).
                        var fieldInfos = GetStructFields(clrType);
                        foreach (var fi in fieldInfos)
                        {
                            if (fi.FieldType == typeof(Value))
                            {
                                // Without explicit per-field reftype metadata,
                                // default(Value) is the safest initial state;
                                // spec-correct null-ref tagging happens when a
                                // struct.get reads the slot anyway.
                            }
                        }
                        break;
                    }
                }

                if (gcObj != null && gcInit.GlobalIndex < ctx.Globals.Length)
                {
                    // Wrap as Value with GcRef. Use reflection to bypass
                    // immutability check on the GlobalInstance.Value setter.
                    var val = Emitters.GcRuntimeHelpers.WrapRef(gcObj);
                    var field = typeof(GlobalInstance).GetField(
                        "_value", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    field?.SetValue(ctx.Globals[gcInit.GlobalIndex], val);
                }
            }
        }

        /// <summary>
        /// Returns just the WASM struct fields (named field_0, field_1, …) from
        /// an emitted WasmStruct_N class, skipping auxiliary fields like
        /// StructuralHash / _storeIndex. Ordered by the numeric suffix so the
        /// result matches WASM declaration order regardless of the CLR's field
        /// enumeration order.
        /// </summary>
        private static System.Reflection.FieldInfo[] GetStructFields(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type clrType)
        {
            var list = new System.Collections.Generic.List<(int idx, System.Reflection.FieldInfo fi)>();
            foreach (var fi in clrType.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (fi.Name.StartsWith("field_", StringComparison.Ordinal)
                    && int.TryParse(fi.Name.Substring("field_".Length), out var n))
                    list.Add((n, fi));
            }
            list.Sort((a, b) => a.idx.CompareTo(b.idx));
            var result = new System.Reflection.FieldInfo[list.Count];
            for (int i = 0; i < list.Count; i++) result[i] = list[i].fi;
            return result;
        }

        /// <summary>
        /// Convert a constant param (stored as long) into the CLR type of a
        /// struct field. Packed WASM types (i8 / i16) map to byte / short and
        /// are truncated from the 32-bit literal. Ref types left as default
        /// when params only carry scalar constants.
        /// </summary>
        private static object? CoerceStructFieldValue(Type clrFieldType, long value)
        {
            if (clrFieldType == typeof(byte)) return (byte)(value & 0xFF);
            if (clrFieldType == typeof(short)) return (short)(value & 0xFFFF);
            if (clrFieldType == typeof(int)) return (int)value;
            if (clrFieldType == typeof(long)) return value;
            if (clrFieldType == typeof(float)) return BitConverter.Int32BitsToSingle((int)value);
            if (clrFieldType == typeof(double)) return BitConverter.Int64BitsToDouble(value);
            // Ref / V128 fields: params only carry scalar const initializers,
            // so ref-typed fields in global struct.new constants aren't
            // currently exercised. Leave the Activator-provided default.
            return null;
        }
    }
}

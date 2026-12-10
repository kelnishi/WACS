// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System.Reflection;
using System.Reflection.Emit;
using Wacs.Transpiler.AOT.Emitters;

namespace Wacs.Transpiler.AOT
{
    /// <summary>
    /// Lowers the address computation of a cached scalar linear-memory access.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transpiler consults a strategy only when
    /// <see cref="TranspilerOptions.MemoryViews"/> is <see cref="MemoryViewMode.Cached"/>
    /// and the module has exactly one defined, unshared wasm32 memory and no
    /// imported memory. Core keeps the invalidation analysis, the capture of the
    /// backing, the width-specific <c>unaligned. 1</c> load or store, and the
    /// <c>GC.KeepAlive</c> on the owning memory instance that follows each access.
    /// </para>
    /// <para>
    /// Accesses outside a strategy's reach stay on the checked per-access path:
    /// functions whose plan <see cref="ShouldEmit"/> rejects, functions that fall
    /// back to the interpreter, and every access in an ineligible module.
    /// The transpiler reports the coverage in
    /// <see cref="TranspilationResult.Diagnostics"/>.
    /// </para>
    /// <para>
    /// One strategy instance can serve several transpilations, so implementations
    /// should hold no per-module or per-function state.
    /// </para>
    /// <para>
    /// A strategy that omits the bounds check gives up WebAssembly trap semantics
    /// and is only for trusted guest code. Under
    /// <see cref="Wacs.Core.Runtime.MemoryStorageMode.ManagedArray"/> an out-of-range
    /// reference points into other objects on the CLR heap and can corrupt the GC.
    /// Under <see cref="Wacs.Core.Runtime.MemoryStorageMode.NativePointer"/> it is an
    /// access violation, which .NET does not deliver as a catchable exception, so
    /// the process ends. Guard pages therefore cannot stand in for the bounds check.
    /// </para>
    /// </remarks>
    public interface IMemoryViewStrategy
    {
        /// <summary>
        /// Emit CIL that turns the wasm32 address on the evaluation stack into a
        /// managed reference to the first byte of the access.
        /// Stack: <c>[address (i32)] → [ref byte]</c>.
        /// </summary>
        void EmitAddress(MemoryViewAccess access);

        /// <summary>
        /// Decide whether a function with <paramref name="accessCount"/> scalar
        /// accesses and <paramref name="captureCount"/> backing captures uses
        /// cached views. The default uses them only when at least one capture is
        /// reused. A function with no scalar accesses is never asked.
        /// </summary>
        bool ShouldEmit(int accessCount, int captureCount) => accessCount > captureCount;

        /// <summary>
        /// Add assembly-level metadata to a transpiled assembly in which at least
        /// one function uses this strategy. Called once per transpilation, before
        /// the assembly is baked or saved.
        /// </summary>
        /// <remarks>
        /// An attribute type defined in the strategy's own assembly becomes a
        /// reference that the saved <c>.dll</c> must resolve at load time. Use a
        /// BCL attribute such as <see cref="AssemblyMetadataAttribute"/>, or define
        /// the attribute type inside <paramref name="assembly"/>.
        /// </remarks>
        void AnnotateAssembly(AssemblyBuilder assembly) { }
    }

    /// <summary>
    /// One cached scalar access, handed to <see cref="IMemoryViewStrategy.EmitAddress"/>.
    /// Valid only for the duration of that call.
    /// </summary>
    /// <remarks>
    /// The view is exposed through load methods rather than its locals, so a
    /// strategy can read the captured backing but cannot replace it.
    /// </remarks>
    public sealed class MemoryViewAccess
    {
        private readonly LocalBuilder _base, _length, _owner;

        internal MemoryViewAccess(ILGenerator il, LocalBuilder @base, LocalBuilder length, LocalBuilder owner,
            uint offset, int width, bool isStore)
        {
            IL = il;
            _base = @base;
            _length = length;
            _owner = owner;
            Offset = offset;
            Width = width;
            IsStore = isStore;
        }

        /// <summary>The IL generator of the function being emitted.</summary>
        public ILGenerator IL { get; }

        /// <summary>The static <c>memarg</c> offset of the access.</summary>
        public uint Offset { get; }

        /// <summary>The number of bytes the access reads or writes: 1, 2, 4 or 8.</summary>
        public int Width { get; }

        /// <summary>True for a store, false for a load.</summary>
        public bool IsStore { get; }

        /// <summary>Push the function's <see cref="ThinContext"/>.</summary>
        public void EmitLoadContext() => IL.Emit(OpCodes.Ldarg_0);

        /// <summary>Push the <see cref="Wacs.Core.Runtime.Types.MemoryInstance"/> that owns the captured backing.</summary>
        public void EmitLoadOwner() => IL.Emit(OpCodes.Ldloc, _owner);

        /// <summary>Push the captured backing as <c>ref byte</c> to byte 0 of linear memory.</summary>
        public void EmitLoadBase() => IL.Emit(OpCodes.Ldloc, _base);

        /// <summary>Push the captured length in bytes as <c>nuint</c>.</summary>
        public void EmitLoadLength() => IL.Emit(OpCodes.Ldloc, _length);
    }

    /// <summary>
    /// The default strategy: checks the full byte range of each access and traps
    /// with <c>out of bounds memory access</c> before touching memory.
    /// Wrap it to add behavior around the checked lowering.
    /// </summary>
    public sealed class CheckedMemoryViewStrategy : IMemoryViewStrategy
    {
        private static readonly MethodInfo Address =
            typeof(MemoryViewHelpers).GetMethod(nameof(MemoryViewHelpers.Address))!;

        /// <summary>The shared instance.</summary>
        public static CheckedMemoryViewStrategy Instance { get; } = new();

        private CheckedMemoryViewStrategy() { }

        /// <inheritdoc />
        public void EmitAddress(MemoryViewAccess access)
        {
            access.EmitLoadBase();
            access.EmitLoadLength();
            access.IL.Emit(OpCodes.Ldc_I4, unchecked((int)access.Offset));
            access.IL.Emit(OpCodes.Ldc_I4, access.Width);
            access.IL.Emit(OpCodes.Call, Address);
        }
    }

    // Test instrumentation: compares the cached view with a fresh capture before
    // every access, then defers to the wrapped strategy.
    internal sealed class VerifyingMemoryViewStrategy : IMemoryViewStrategy
    {
        private static readonly MethodInfo Verify =
            typeof(MemoryViewHelpers).GetMethod(nameof(MemoryViewHelpers.Verify))!;
        private readonly IMemoryViewStrategy _inner;

        internal VerifyingMemoryViewStrategy(IMemoryViewStrategy inner) => _inner = inner;

        public void EmitAddress(MemoryViewAccess access)
        {
            access.EmitLoadContext();
            access.EmitLoadOwner();
            access.EmitLoadBase();
            access.EmitLoadLength();
            access.IL.Emit(OpCodes.Call, Verify);
            _inner.EmitAddress(access);
        }

        public bool ShouldEmit(int accessCount, int captureCount) => _inner.ShouldEmit(accessCount, captureCount);

        public void AnnotateAssembly(AssemblyBuilder assembly) => _inner.AnnotateAssembly(assembly);
    }
}

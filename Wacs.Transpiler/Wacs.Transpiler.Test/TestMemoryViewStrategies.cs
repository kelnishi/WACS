// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Wacs.Transpiler.AOT;

namespace Wacs.Transpiler.Test
{
    // Strategies defined outside the library, the way an embedder would write them.

    /// <summary>Delegates to the checked lowering for every function with a scalar access.</summary>
    internal sealed class PassThroughMemoryViewStrategy : IMemoryViewStrategy
    {
        public void EmitAddress(MemoryViewAccess access) => CheckedMemoryViewStrategy.Instance.EmitAddress(access);

        public bool ShouldEmit(int accessCount, int captureCount) => accessCount > 0;
    }

    /// <summary>Records each access and annotation, then lowers through the checked strategy.</summary>
    internal sealed class RecordingMemoryViewStrategy : IMemoryViewStrategy
    {
        internal const string MetadataKey = "wacs-test-memory-view";
        private readonly Func<int, int, bool>? _shouldEmit;

        internal RecordingMemoryViewStrategy(Func<int, int, bool>? shouldEmit = null) => _shouldEmit = shouldEmit;

        internal List<(uint Offset, int Width, bool IsStore)> Accesses { get; } = new();
        internal int Annotations { get; private set; }

        public void EmitAddress(MemoryViewAccess access)
        {
            Accesses.Add((access.Offset, access.Width, access.IsStore));
            CheckedMemoryViewStrategy.Instance.EmitAddress(access);
        }

        public bool ShouldEmit(int accessCount, int captureCount) =>
            _shouldEmit?.Invoke(accessCount, captureCount) ?? accessCount > captureCount;

        public void AnnotateAssembly(AssemblyBuilder assembly)
        {
            Annotations++;
            var ctor = typeof(AssemblyMetadataAttribute).GetConstructor(new[] { typeof(string), typeof(string) })!;
            assembly.SetCustomAttribute(new CustomAttributeBuilder(ctor, new object[] { MetadataKey, "recording" }));
        }
    }

    /// <summary>Adds the address and offset to the base with no bounds check. Trusted, in-bounds code only.</summary>
    internal sealed class UncheckedMemoryViewStrategy : IMemoryViewStrategy
    {
        public void EmitAddress(MemoryViewAccess access)
        {
            var il = access.IL;
            il.Emit(OpCodes.Conv_U);
            if (access.Offset != 0)
            {
                il.Emit(OpCodes.Ldc_I4, unchecked((int)access.Offset));
                il.Emit(OpCodes.Conv_U);
                il.Emit(OpCodes.Add);
            }
            access.EmitLoadBase();
            il.Emit(OpCodes.Add);
        }
    }
}

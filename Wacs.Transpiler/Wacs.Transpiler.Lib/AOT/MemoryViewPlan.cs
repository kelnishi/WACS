// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.
using System;
using System.Collections.Generic;
using Wacs.Core;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime.Types;
using Wacs.Transpiler.AOT.Emitters;
using WasmOpCode = Wacs.Core.OpCodes.OpCode;
using Wacs.Core.OpCodes;

namespace Wacs.Transpiler.AOT
{
    internal sealed class MemoryViewPlan
    {
        private readonly HashSet<InstructionBase> _captures = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<InstructionBase> _barriers = new(ReferenceEqualityComparer.Instance);
        private int _accessCount;

        private MemoryViewPlan(IMemoryViewStrategy strategy) => Strategy = strategy;

        internal IMemoryViewStrategy Strategy { get; }

        internal bool NeedsCapture(InstructionBase inst) => _captures.Contains(inst);

        // candidates counts emitted functions with at least one scalar access.
        internal static MemoryViewPlan?[] Analyze(FunctionInstance[] functions, Func<int, bool> canEmit, int importCount,
            IMemoryViewStrategy strategy, out int candidates)
        {
            // Propagate invalidation backwards from fallback, host and unknown operations.
            // A recursive cycle with no path to a barrier preserves the backing.
            var callers = new List<int>[functions.Length];
            var invalidates = new bool[functions.Length];
            var emitted = new bool[functions.Length];
            var pending = new Queue<int>();
            for (int i = 0; i < callers.Length; i++)
                callers[i] = new List<int>();

            for (int i = 0; i < functions.Length; i++)
            {
                emitted[i] = canEmit(i);
                bool barrier = !emitted[i];
                foreach (var inst in functions[i].Body.Instructions.Flatten())
                {
                    int target = DirectTarget(inst, importCount);
                    if ((uint)target < (uint)functions.Length)
                        callers[target].Add(i);
                    else if (!PreservesMemory(inst))
                        barrier = true;
                }
                if (barrier)
                {
                    invalidates[i] = true;
                    pending.Enqueue(i);
                }
            }

            while (pending.Count != 0)
            {
                foreach (int caller in callers[pending.Dequeue()])
                {
                    if (invalidates[caller]) continue;
                    invalidates[caller] = true;
                    pending.Enqueue(caller);
                }
            }

            var plans = new MemoryViewPlan?[functions.Length];
            candidates = 0;
            for (int i = 0; i < functions.Length; i++)
            {
                if (!emitted[i]) continue;
                var body = functions[i].Body.Instructions;
                var plan = new MemoryViewPlan(strategy);
                plan.MarkBarriers(body, invalidates, importCount);
                plan.PlanSequence(body, available: false);
                if (plan._accessCount == 0) continue;
                candidates++;
                if (strategy.ShouldEmit(plan._accessCount, plan._captures.Count))
                    plans[i] = plan;
            }
            return plans;
        }

        private static int DirectTarget(InstructionBase inst, int imports) => inst switch
        {
            InstCall call => (int)call.X.Value - imports,
            InstReturnCall tail => (int)tail.X.Value - imports,
            _ => -1
        };

        // This is an allowlist. An unfamiliar instruction, an indirect call or a
        // transfer to the host/interpreter must not inherit a raw memory view.
        private static bool PreservesMemory(InstructionBase inst)
        {
            var op = inst.Op.x00;
            if (inst.GetType().Namespace == "Wacs.Core.Instructions.GC") return false;
            return NumericEmitter.CanEmit(op) || VariableEmitter.CanEmit(op)
                || GlobalEmitter.CanEmit(op) || ControlEmitter.CanEmit(op)
                || (MemoryEmitter.CanEmit(op) && op != WasmOpCode.MemoryGrow)
                || (op == WasmOpCode.FC && inst.Op.xFC is ExtCode.MemoryCopy
                    or ExtCode.MemoryFill or ExtCode.MemoryInit or ExtCode.DataDrop);
        }

        private bool MarkBarriers(InstructionSequence sequence, bool[] invalidates, int imports)
        {
            bool any = false;
            foreach (var inst in sequence)
            {
                int target = DirectTarget(inst, imports);
                bool barrier = (uint)target < (uint)invalidates.Length
                    ? invalidates[target] : !PreservesMemory(inst);
                if (inst is IBlockInstruction block)
                    for (int arm = 0; arm < block.Count; arm++)
                        barrier |= MarkBarriers(block.GetBlock(arm).Instructions, invalidates, imports);
                if (!barrier) continue;
                _barriers.Add(inst);
                any = true;
            }
            return any;
        }

        private void PlanSequence(InstructionSequence sequence, bool available)
        {
            foreach (var inst in sequence)
            {
                bool barrier = _barriers.Contains(inst);
                if (inst is IBlockInstruction block)
                {
                    // A loop backedge can reach its header after a nested call.
                    // Each arm has the same entry state. At a join retain only a
                    // view that was already available on every incoming path.
                    bool enterWithView = available && !(inst is InstLoop && barrier)
                        && inst is not InstTryTable;
                    for (int arm = 0; arm < block.Count; arm++)
                        PlanSequence(block.GetBlock(arm).Instructions, enterWithView);
                }
                else if (MemoryViewEmitter.IsScalarAccess(inst))
                {
                    _accessCount++;
                    if (!available) _captures.Add(inst);
                    available = true;
                }
                if (barrier) available = false;
            }
        }
    }
}

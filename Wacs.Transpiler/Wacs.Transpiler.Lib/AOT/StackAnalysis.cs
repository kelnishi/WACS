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
using Wacs.Core.Instructions;
using Wacs.Core.Instructions.Reference;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmOpCode = Wacs.Core.OpCodes.OpCode;

namespace Wacs.Transpiler.AOT
{
    /// <summary>
    /// Per-instruction metadata computed by the pre-pass.
    /// Keyed by InstructionBase reference identity.
    /// </summary>
    public class InstructionInfo
    {
        /// <summary>CIL stack height BEFORE this instruction executes.</summary>
        public int StackHeightBefore;

        /// <summary>Whether this instruction is unreachable (after unconditional branch).</summary>
        public bool Unreachable;

        /// <summary>
        /// For branch instructions: excess values that must be discarded.
        /// excess = actualStackAfterPops - targetStackHeight - labelArity
        /// Negative or zero means no cleanup needed.
        /// </summary>
        public int Excess;

        /// <summary>
        /// For br_table: per-target excess values (when targets at different depths
        /// have different excess counts). Null when all targets have the same excess.
        /// Index 0..N-1 = table labels, index N = default label.
        /// </summary>
        public int[]? BrTableExcess;
    }

    /// <summary>
    /// Block label tracked during the pre-pass.
    /// Mirrors the interpreter's BlockTarget/Label.
    /// </summary>
    internal class AnalysisBlock
    {
        public WasmOpCode Kind;
        public int StackHeight;   // stack height at block entry
        public int LabelArity;    // results for block/if, params for loop
        public int Parameters;    // parameter count consumed from outer stack
        public int Results;       // result count produced

        public int TargetStack => StackHeight + LabelArity;
    }

    /// <summary>
    /// Pre-pass that walks the WASM instruction tree and computes per-instruction
    /// metadata (stack heights, reachability, excess counts).
    ///
    /// Mirrors the interpreter's Link phase:
    ///   - Tracks stackHeight forward through instructions
    ///   - Sets unreachable=true after br/br_table/return/unreachable
    ///   - Resets unreachable=false at End (block boundary)
    ///   - Computes excess for each branch instruction
    ///
    /// The instruction tree is already parsed — block instructions contain their
    /// children. We recurse into blocks using the same IBlockInstruction.GetBlock()
    /// interface that the emitters use.
    /// </summary>
    public class StackAnalysis
    {
        // Per-site info, in the order analysis visited the sites. Singleton
        // instructions (ALU/relop/test ops like InstI32BinOp.I32Add) are shared
        // across sites, so an instruction reference names several entries; Get
        // hands them out first-in, first-out per reference. Emission traverses
        // in the order analysis did, so the next site asked for is almost
        // always the entry at _cursor. A taken entry has its _site set to null.
        private InstructionBase?[] _site = new InstructionBase?[64];
        private InstructionInfo[] _info = new InstructionInfo[64];
        private int _count;
        private int _cursor;
        // Entries before _cursor that emission has not asked for, as a count and
        // by instruction reference in visit order. While there are none, the entry
        // at _cursor is the oldest for its reference. Emission passes entries over
        // when it defers a region, such as a cold arm it emits after the function
        // body, so the lookup by reference keeps a function with one deferred
        // region off a scan per instruction.
        private int _passedOver;
        private Dictionary<InstructionBase, Queue<int>>? _passedOverByRef;
        // Analysis-internal direct lookup for block and loop instructions,
        // which are per-site, so identity keys work.
        private readonly Dictionary<InstructionBase, InstructionInfo> _blockInfoForAnalysis = new();

        private readonly Stack<AnalysisBlock> _blockStack = new();
        private int _stackHeight;
        private bool _unreachable;
        private ModuleInstance? _moduleInst;
        private FunctionType[]? _allFunctionTypes;
        private int _importCount;

        /// <summary>
        /// Look up precomputed info for an instruction. Each call consumes
        /// one entry from a per-instance queue so singleton instructions
        /// (ALU/relop/test ops) get distinct info per emission site.
        /// </summary>
        public InstructionInfo? Get(InstructionBase inst)
        {
            int at = _cursor;
            if (_passedOver != 0
                && _passedOverByRef!.TryGetValue(inst, out var waiting) && waiting.Count != 0)
            {
                // An entry passed over earlier is older than anything at the cursor.
                int i = waiting.Dequeue();
                _passedOver--;
                _site[i] = null;
                return _info[i];
            }
            if (at < _count && ReferenceEquals(_site[at], inst))
            {
                _site[at] = null;
                _cursor = at + 1;
                return _info[at];
            }
            return TakeAhead(inst);
        }

        // The next entry for this reference after the cursor. The entries
        // between become passed over.
        private InstructionInfo? TakeAhead(InstructionBase inst)
        {
            for (int i = _cursor + 1; i < _count; i++)
            {
                if (!ReferenceEquals(_site[i], inst)) continue;

                _passedOverByRef ??= new Dictionary<InstructionBase, Queue<int>>(ReferenceEqualityComparer.Instance);
                for (int j = _cursor; j < i; j++)
                {
                    var skipped = _site[j]!;
                    if (!_passedOverByRef.TryGetValue(skipped, out var queue))
                        _passedOverByRef[skipped] = queue = new Queue<int>(1);
                    queue.Enqueue(j);
                }
                _passedOver += i - _cursor;
                _site[i] = null;
                _cursor = i + 1;
                return _info[i];
            }
            return null;
        }

        /// <summary>
        /// Run the analysis on a function body.
        /// Call once before IL emission begins.
        /// </summary>
        public void Analyze(
            FunctionType funcType,
            IEnumerable<InstructionBase> bodyInstructions,
            ModuleInstance? moduleInst = null,
            FunctionType[]? allFunctionTypes = null,
            int importCount = 0)
        {
            _moduleInst = moduleInst;
            _allFunctionTypes = allFunctionTypes;
            _importCount = importCount;
            _stackHeight = 0;
            _unreachable = false;
            _blockStack.Clear();
            Array.Clear(_site, 0, _count);
            Array.Clear(_info, 0, _count);
            _count = 0;
            _cursor = 0;
            _passedOver = 0;
            _passedOverByRef?.Clear();
            _blockInfoForAnalysis.Clear();

            // Push the implicit function-level block
            _blockStack.Push(new AnalysisBlock
            {
                Kind = WasmOpCode.Block,
                StackHeight = 0,
                LabelArity = funcType.ResultType.Arity,
                Parameters = 0,
                Results = funcType.ResultType.Arity
            });

            AnalyzeSequence(bodyInstructions);

            _blockStack.Pop();
        }

        private void AnalyzeSequence(IEnumerable<InstructionBase> instructions)
        {
            foreach (var inst in instructions)
            {
                AnalyzeInstruction(inst);
            }
        }

        private void AnalyzeInstruction(InstructionBase inst)
        {
            // Record pre-instruction state
            var info = new InstructionInfo
            {
                StackHeightBefore = _stackHeight,
                Unreachable = _unreachable,
                Excess = 0
            };
            if (_count == _site.Length)
            {
                Array.Resize(ref _site, _count * 2);
                Array.Resize(ref _info, _count * 2);
            }
            _site[_count] = inst;
            _info[_count++] = info;
            if (inst is InstBlock || inst is InstLoop)
                _blockInfoForAnalysis[inst] = info;

            // GC instructions detected by namespace
            if (inst.GetType().Namespace == "Wacs.Core.Instructions.GC")
            {
                if (!_unreachable)
                    ApplyStackDiff(inst);
                // GC branch instructions (br_on_cast) would need handling here
                // but for now we just track the stack diff
                return;
            }

            var op = inst.Op.x00;

            // Block-structured instructions: recurse into children
            if (inst is IBlockInstruction blockInst)
            {
                switch (op)
                {
                    case WasmOpCode.Block:
                        AnalyzeBlock((InstBlock)inst);
                        return;
                    case WasmOpCode.Loop:
                        AnalyzeLoop((InstLoop)inst);
                        return;
                    case WasmOpCode.If:
                        AnalyzeIf((InstIf)inst);
                        return;
                }
                // TryTable and other block instructions — just recurse
                if (blockInst.Count > 0)
                {
                    for (int b = 0; b < blockInst.Count; b++)
                    {
                        var block = blockInst.GetBlock(b);
                        AnalyzeSequence(block.Instructions);
                    }
                }
                return;
            }

            // Non-block instructions: apply stack diff.
            // Most instructions use inst.StackDiff. But call/call_indirect/call_ref
            // have StackDiff=0 in the constructor — their actual diff is computed
            // during the interpreter's Link phase from the function type.
            if (!_unreachable)
            {
                int diff = ComputeStackDiff(inst, op);
                _stackHeight += diff;
                if (_stackHeight < 0) _stackHeight = 0;
            }

            switch (op)
            {
                case WasmOpCode.Unreachable:
                    _unreachable = true;
                    break;

                case WasmOpCode.Br:
                {
                    if (!info.Unreachable)
                    {
                        var target = PeekLabel(((InstBranch)inst).Label);
                        // br.StackDiff = 0, so _stackHeight still includes carried + excess
                        info.Excess = _stackHeight - target.TargetStack;
                    }
                    _unreachable = true;
                    break;
                }

                case WasmOpCode.BrIf:
                {
                    if (!info.Unreachable)
                    {
                        var target = PeekLabel(((InstBranchIf)inst).Label);
                        // br_if.StackDiff = -1 (condition popped), already applied.
                        // _stackHeight is now the height AFTER popping condition.
                        // The carried values + excess are what remains.
                        info.Excess = _stackHeight - target.TargetStack;
                    }
                    // br_if does NOT set unreachable (condition may be false)
                    break;
                }

                case WasmOpCode.BrTable:
                {
                    if (!info.Unreachable)
                    {
                        var btInst = (InstBranchTable)inst;
                        int stackAfterIndex = _stackHeight - 1; // CIL switch pops the index

                        // Compute per-target excess (targets may have different depths)
                        int totalLabels = btInst.LabelCount + 1; // labels + default
                        var perTarget = new int[totalLabels];
                        bool allSame = true;
                        for (int j = 0; j < btInst.LabelCount; j++)
                        {
                            var t = PeekLabel(btInst.GetLabel(j));
                            perTarget[j] = stackAfterIndex - t.TargetStack;
                            if (j > 0 && perTarget[j] != perTarget[0]) allSame = false;
                        }
                        var defTarget = PeekLabel(btInst.DefaultLabel);
                        perTarget[btInst.LabelCount] = stackAfterIndex - defTarget.TargetStack;
                        if (perTarget[btInst.LabelCount] != perTarget[0]) allSame = false;

                        info.Excess = perTarget[btInst.LabelCount]; // default excess
                        if (!allSame)
                            info.BrTableExcess = perTarget;
                    }
                    _unreachable = true;
                    break;
                }

                case WasmOpCode.Return:
                {
                    if (!info.Unreachable)
                    {
                        var funcBlock = PeekBottom();
                        // return.StackDiff = 0, _stackHeight includes return values + excess
                        info.Excess = _stackHeight - funcBlock.TargetStack;
                    }
                    _unreachable = true;
                    break;
                }

                case WasmOpCode.BrOnNull:
                {
                    if (!info.Unreachable)
                    {
                        var brInst = (InstBrOnNull)inst;
                        var target = PeekLabel(brInst.Label);
                        // br_on_null.StackDiff = 0, ref is still on the stack.
                        // On the null path: ref is consumed (-1), then branch.
                        int nullPathHeight = _stackHeight - 1;
                        info.Excess = nullPathHeight - target.TargetStack;
                    }
                    // br_on_null does NOT set unreachable (non-null path continues)
                    break;
                }

                case WasmOpCode.BrOnNonNull:
                {
                    if (!info.Unreachable)
                    {
                        var brInst = (InstBrOnNonNull)inst;
                        var target = PeekLabel(brInst.Label);
                        // br_on_non_null: StackDiff=-1 already applied (fall-through consumed ref).
                        // On branch path, the ref is KEPT as carried value → height = post-diff + 1.
                        // excess = (_stackHeight + 1) - target.TargetStack.
                        int branchPathHeight = _stackHeight + 1;
                        info.Excess = branchPathHeight - target.TargetStack;
                    }
                    break;
                }

                case WasmOpCode.End:
                {
                    // Function End: reset unreachable, compute final stack
                    if (inst is InstEnd endInst && endInst.FunctionEnd)
                    {
                        _unreachable = false;
                        var funcBlock = PeekBottom();
                        _stackHeight = funcBlock.StackHeight
                            - funcBlock.Parameters
                            + funcBlock.Results;
                    }
                    break;
                }
            }
        }

        private (int paramArity, int resultArity) ResolveBlockArities(ValType blockType)
        {
            if (blockType == ValType.Empty) return (0, 0);
            if (blockType.IsDefType() && _moduleInst != null)
            {
                var funcType = _moduleInst.Types.ResolveBlockType(blockType);
                if (funcType != null)
                    return (funcType.ParameterTypes.Arity, funcType.ResultType.Arity);
            }
            return (0, 1); // simple value type
        }

        private void AnalyzeBlock(InstBlock inst)
        {
            var (paramArity, resultArity) = ResolveBlockArities(inst.BlockType);

            _blockStack.Push(new AnalysisBlock
            {
                Kind = WasmOpCode.Block,
                StackHeight = _stackHeight - paramArity,
                LabelArity = resultArity,
                Parameters = paramArity,
                Results = resultArity
            });

            var block = inst.GetBlock(0);
            AnalyzeSequence(block.Instructions);

            _blockStack.Pop();
            _unreachable = false;

            _stackHeight = ((_blockInfoForAnalysis.TryGetValue(inst, out var __bi) ? __bi.StackHeightBefore : (int?)null) ?? _stackHeight)
                - paramArity + resultArity;
        }

        private void AnalyzeLoop(InstLoop inst)
        {
            var (paramArity, resultArity) = ResolveBlockArities(inst.BlockType);

            _blockStack.Push(new AnalysisBlock
            {
                Kind = WasmOpCode.Loop,
                StackHeight = _stackHeight - paramArity,
                LabelArity = paramArity, // loop branches carry params
                Parameters = paramArity,
                Results = resultArity
            });

            var block = inst.GetBlock(0);
            AnalyzeSequence(block.Instructions);

            _blockStack.Pop();
            _unreachable = false;

            _stackHeight = ((_blockInfoForAnalysis.TryGetValue(inst, out var __bi) ? __bi.StackHeightBefore : (int?)null) ?? _stackHeight)
                - paramArity + resultArity;
        }

        private void AnalyzeIf(InstIf inst)
        {
            var (paramArity, resultArity) = ResolveBlockArities(inst.BlockType);

            // If consumes condition (-1)
            _stackHeight--;
            int entryHeight = _stackHeight;

            _blockStack.Push(new AnalysisBlock
            {
                Kind = WasmOpCode.If,
                StackHeight = entryHeight - paramArity,
                LabelArity = resultArity,
                Parameters = paramArity,
                Results = resultArity
            });

            bool hasElse = inst.Count == 2;

            // Analyze then branch
            var ifBlock = inst.GetBlock(0);
            AnalyzeSequence(ifBlock.Instructions);

            if (hasElse)
            {
                // Reset stack for else branch (same entry point as then)
                _stackHeight = entryHeight;
                _unreachable = false;

                var elseBlock = inst.GetBlock(1);
                AnalyzeSequence(elseBlock.Instructions);
            }

            _blockStack.Pop();
            _unreachable = false;

            _stackHeight = entryHeight - paramArity + resultArity;
        }

        private void ApplyStackDiff(InstructionBase inst)
        {
            _stackHeight += inst.StackDiff;
            if (_stackHeight < 0) _stackHeight = 0;
        }

        /// <summary>
        /// Compute the actual stack diff for an instruction.
        /// Most instructions use inst.StackDiff. But call/call_indirect/call_ref
        /// have constructor StackDiff=0 — their actual diff depends on the function type
        /// (computed during the interpreter's Link phase via context.DeltaStack).
        /// </summary>
        private int ComputeStackDiff(InstructionBase inst, WasmOpCode op)
        {
            switch (op)
            {
                case WasmOpCode.Call:
                {
                    // call: -paramArity + resultArity
                    var callInst = (Wacs.Core.Instructions.InstCall)inst;
                    int funcIdx = (int)callInst.X.Value;
                    var funcType = ResolveFuncType(funcIdx);
                    if (funcType != null)
                        return -funcType.ParameterTypes.Arity + funcType.ResultType.Arity;
                    return inst.StackDiff;
                }
                case WasmOpCode.CallIndirect:
                {
                    // call_indirect: -1 (index) - paramArity + resultArity
                    var ciInst = (Wacs.Core.Instructions.InstCallIndirect)inst;
                    int typeIdx = ciInst.TypeIndex;
                    var funcType = ResolveTypeIdx(typeIdx);
                    if (funcType != null)
                        return -1 - funcType.ParameterTypes.Arity + funcType.ResultType.Arity;
                    return inst.StackDiff;
                }
                case WasmOpCode.CallRef:
                {
                    // call_ref: -1 (funcref) - paramArity + resultArity
                    if (inst is InstCallRef crInst)
                    {
                        var funcType = ResolveTypeIdx(crInst.TypeIndex);
                        if (funcType != null)
                            return -1 - funcType.ParameterTypes.Arity + funcType.ResultType.Arity;
                    }
                    return inst.StackDiff;
                }
                case WasmOpCode.ReturnCall:
                {
                    // return_call: same as call but sets unreachable
                    var rcInst = (Wacs.Core.Instructions.InstReturnCall)inst;
                    int funcIdx = (int)rcInst.X.Value;
                    var funcType = ResolveFuncType(funcIdx);
                    if (funcType != null)
                        return -funcType.ParameterTypes.Arity + funcType.ResultType.Arity;
                    return inst.StackDiff;
                }
                case WasmOpCode.ReturnCallIndirect:
                {
                    var rci = (Wacs.Core.Instructions.InstReturnCallIndirect)inst;
                    int typeIdx = rci.TypeIndex;
                    var funcType = ResolveTypeIdx(typeIdx);
                    if (funcType != null)
                        return -1 - funcType.ParameterTypes.Arity + funcType.ResultType.Arity;
                    return inst.StackDiff;
                }
                default:
                    return inst.StackDiff;
            }
        }

        private FunctionType? ResolveFuncType(int funcIdx)
        {
            if (_allFunctionTypes != null && funcIdx < _allFunctionTypes.Length)
                return _allFunctionTypes[funcIdx];
            return null;
        }

        private FunctionType? ResolveTypeIdx(int typeIdx)
        {
            if (_moduleInst != null)
            {
                var typeDef = _moduleInst.Types[(Wacs.Core.Types.TypeIdx)typeIdx];
                return typeDef?.Expansion as FunctionType;
            }
            return null;
        }

        private AnalysisBlock PeekLabel(int depth)
        {
            int i = 0;
            foreach (var block in _blockStack)
            {
                if (i == depth) return block;
                i++;
            }
            throw new TranspilerException(
                $"StackAnalysis: label depth {depth} exceeds block stack size {_blockStack.Count}");
        }

        private AnalysisBlock PeekBottom()
        {
            AnalysisBlock bottom = null!;
            foreach (var block in _blockStack)
                bottom = block;
            return bottom;
        }
    }
}

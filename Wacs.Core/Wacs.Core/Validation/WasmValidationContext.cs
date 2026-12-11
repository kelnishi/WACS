// Copyright 2024 Kelvin Nishikawa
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
using System.IO;
using System.Linq;
using FluentValidation;
using Wacs.Core.Instructions;
using Wacs.Core.OpCodes;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Wacs.Core.Validation
{
    /// <summary>
    /// @Spec 3.1.1. Contexts
    /// </summary>
    public class WasmValidationContext : IWasmValidationContext
    {
        private static Stack<Value> _aside = new();
        // The path from the module to the node being validated. A frame's
        // FluentValidation context is only needed to report a failure or to run
        // a rule-based validator, so instruction and block frames are pushed
        // without one and get it on demand.
        private readonly List<PathFrame> _path = new();

        private struct PathFrame
        {
            public object Child;
            public int Index;
            public IValidationContext? Context;
        }

        /// <summary>
        /// @Spec 3.1.1. Contexts
        /// @Spec 3.4.10. Modules
        /// </summary>
        public WasmValidationContext(Module module, ValidationContext<Module> rootContext)
        {
            ValidationModule = new ModuleInstance(module);

            Stack = new(this);
            
            Funcs = new FunctionsSpace(module);
            Tables = new TablesSpace(module);
            Mems = new MemSpace(module);

            Elements = new ElementsSpace(module.Elements.ToList());
            Datas = new DataValidationSpace(module.Datas.Length);

            Globals = new GlobalValidationSpace(module);

            Tags = new TagsSpace(module);

            RootContext = rootContext;
            _path.Add(new PathFrame { Child = module, Index = -1, Context = rootContext });
        }

        private Frame ExecFrame { get; set; } = null!;
        public ResultType ReturnType { get; set; } = null!;
        private ValidationOpStack Stack { get; }

        public ValidationContext<Module> RootContext { get; }

        public ResultType Return => ControlFrame.EndTypes;
        private ModuleInstance ValidationModule { get; }
        public RuntimeAttributes Attributes { get; set; } = new();

        public FuncIdx FunctionIndex { get; set; } = FuncIdx.Default;
        public IValidationOpStack OpStack => Stack;



        public Stack<ValidationControlFrame> ControlStack { get; } = new();
        public ValidationControlFrame ControlFrame => ControlStack.Peek();
        public TypesSpace Types => ValidationModule.Types;
        public FunctionsSpace Funcs { get; }
        public TablesSpace Tables { get; }
        public MemSpace Mems { get; }
        public GlobalValidationSpace Globals { get; }

        public Memory<Value> Locals =>
            ControlStack.Count == 0
                ? ExecFrame.Locals 
                : ControlFrame.Locals;

        public ElementsSpace Elements { get; set; }
        public DataValidationSpace Datas { get; set; }

        public TagsSpace Tags { get; }

        public bool Unreachable { get; set; }

        /// <summary>
        /// @Spec A.3 Validation Algorithm
        /// </summary>
        public void SetUnreachable()
        {
            PopOperandsToHeight(ControlFrame.Height);
            ControlFrame.Unreachable = true;
        }

        public void Assert(bool factIsTrue, string formatString, params object[] args)
        {
            if (factIsTrue) return;
            throw new ValidationException(string.Format(formatString, args));
        }

        public void Assert([NotNull] object? objIsNotNull, string formatString, params object[] args)
        {
            if (objIsNotNull != null) return;
            throw new ValidationException(string.Format(formatString, args));
        }

        public void ValidateBlock(Block instructionBlock, int index = 0)
        {
            int depth = PushPath(instructionBlock, index);
            try
            {
                if (!ValidateBlockType(instructionBlock.BlockType))
                {
                    var blockContext = ContextAt<Block>(depth);
                    var blockResult = new Block.Validator().Validate(blockContext);
                    foreach (var error in blockResult.Errors)
                    {
                        RootContext.AddFailure($"Block.{error.PropertyName}", error.ErrorMessage);
                    }
                }

                int instIdx = 0;
                foreach (var inst in instructionBlock.Instructions)
                {
                    var errors = ValidateInstruction(inst, instIdx++);
                    if (errors == null) continue;
                    foreach (var error in errors)
                    {
                        RootContext.AddFailure($"Block Instruction.{error.PropertyName}", error.ErrorMessage);
                    }
                }
            }
            finally
            {
                PopPathTo(depth);
            }
        }

        /// <summary>
        /// Validates one instruction at <paramref name="index"/> of the sequence
        /// being validated. Returns null when the instruction is valid, and the
        /// failures otherwise.
        /// </summary>
        internal List<FluentValidation.Results.ValidationFailure>? ValidateInstruction(InstructionBase inst, int index)
        {
            int depth = PushPath(inst, index);
            try
            {
                inst.Validate(this);
                return null;
            }
            catch (ValidationException exc)
            {
                return ReportInstructionFailure(inst, depth, exc);
            }
            catch (NotImplementedException exc)
            {
                return ReportInstructionFailure(inst, depth, exc);
            }
            finally
            {
                PopPathTo(depth);
            }
        }

        private List<FluentValidation.Results.ValidationFailure> ReportInstructionFailure(
            InstructionBase inst, int depth, Exception exc)
        {
            var context = ContextAt<InstructionBase>(depth);
            return new InstructionFailureReporter(exc).Validate(context).Errors;
        }

        public void ValidateCatches(CatchType[] catches)
        {
            var catchValidator = new CatchType.Validator();
            foreach (var (catchType, index) in catches.Select((ct, i)=>(ct, i)))
            {
                var subContext = PushSubContext(catchType, index);
                var result = catchValidator.Validate(subContext);
                foreach (var error in result.Errors)
                {
                    RootContext.AddFailure($"Catch.{error.PropertyName}", error.ErrorMessage);
                }
                PopValidationContext();
            }
        }

        public void PushControlFrame(ByteCode opCode, FunctionType types)
        {
            var frame = new ValidationControlFrame
            {
                Opcode = opCode,
                Types = types,
                Height = OpStack.Height,
                //Local refs are only valid if initialized in the same block.
                //Copy locals state so child blocks won't propagate initialization.
                Locals = Locals.ToArray(),
            };
            
            ControlStack.Push(frame);
            
            OpStack.PushResult(types.ParameterTypes);
        }

        public ValidationControlFrame PopControlFrame()
        {
            if (ControlStack.Count == 0)
                throw new ValidationException("Validation Control Stack underflow");
            
            //Check to make sure we have the correct results, but only if we didn't jump
            OpStack.DiscardValues(ControlFrame.EndTypes);
            
            //Check the stack
            if (OpStack.Height != ControlFrame.Height)
                throw new ValidationException(
                    $"Operand stack height {OpStack.Height} differed from Control Frame height {ControlFrame.Height}");

            return ControlStack.Pop();
        }

        public bool ContainsLabel(uint label) => ControlStack.Count - 2 >= label;

        public bool ValidateBlockType(ValType type) => 
            type.Validate(Types) || type == ValType.Empty;


        public void PopOperandsToHeight(int height)
        {
            if (OpStack.Height < height)
                throw new InvalidDataException("Operand Stack underflow.");
            
            while (OpStack.Height > height)
            {
                OpStack.PopAny();
            }
        }

        public ValidationContext<T> PushSubContext<T>(T child, int index = -1)
            where T : class
            => ContextAt<T>(PushPath(child, index));

        public void PopValidationContext() => _path.RemoveAt(_path.Count - 1);

        // Returns the new frame's position, for ContextAt and PopPathTo.
        private int PushPath(object child, int index)
        {
            _path.Add(new PathFrame { Child = child, Index = index });
            return _path.Count - 1;
        }

        // Drops the frame at depth and anything a failed nested validation left above it.
        private void PopPathTo(int depth) => _path.RemoveRange(depth, _path.Count - depth);

        // The FluentValidation context for the frame at depth, typed for T.
        // Frames below it get untyped contexts; only their property chain is read.
        private ValidationContext<T> ContextAt<T>(int depth)
            where T : class
        {
            int first = depth;
            while (_path[first - 1].Context == null) first--;
            for (int i = first; i < depth; i++)
            {
                var frame = _path[i];
                frame.Context = _path[i - 1].Context!.GetSubContext(frame.Child, frame.Index);
                _path[i] = frame;
            }

            var top = _path[depth];
            if (top.Context is ValidationContext<T> existing) return existing;
            var context = _path[depth - 1].Context!.GetSubContext((T)top.Child, top.Index);
            top.Context = context;
            _path[depth] = top;
            return context;
        }

        public void SetExecFrame(FunctionType funcType, ValType[] localTypes)
        {
            ControlStack.Clear();
            var locals = CreateLocalsSpace(funcType.ParameterTypes.Types, localTypes);
            ExecFrame = new Frame
            {
                Module = ValidationModule,
                // Type = funcType,
                Locals = locals,
            };
            ReturnType = funcType.ResultType;
        }

        private static Memory<Value> CreateLocalsSpace(ValType[] parameters, ValType[] locals)
        {
            int parameterCount = parameters.Length;
            int localCount = locals.Length;
            int capacity = parameterCount + localCount;
            var data = new Value[capacity];
            for (int i = 0; i < parameterCount; i++)
            {
                data[i] = new Value(parameters[i]).MakeSet();
            }
            for (int i = parameterCount, t = 0; i < data.Length; i++, t++)
            {
                data[i] = new Value(locals[t]);
            }
            return new Memory<Value>(data);
        }

        public class InstructionValidator : AbstractValidator<InstructionBase>
        {
            public InstructionValidator()
            {
                RuleFor(inst => inst)
                    .Custom((inst, ctx) =>
                    {
                        try
                        {
                            inst.Validate(ctx.GetValidationContext());
                        }
                        catch (ValidationException exc)
                        {
                            AddInstructionFailure(inst, ctx, exc);
                        }
                        catch (NotImplementedException exc)
                        {
                            AddInstructionFailure(inst, ctx, exc);
                        }
                    });
            }
        }

        // Reports a failure that an instruction's Validate already raised, from
        // the instruction's own context so the property path matches.
        private sealed class InstructionFailureReporter : AbstractValidator<InstructionBase>
        {
            public InstructionFailureReporter(Exception failure)
            {
                RuleFor(inst => inst)
                    .Custom((inst, ctx) => AddInstructionFailure(inst, ctx, failure));
            }
        }

        private static void AddInstructionFailure(
            InstructionBase inst, ValidationContext<InstructionBase> ctx, Exception failure)
        {
            if (failure is NotImplementedException)
            {
                ctx.AddFailure($"WASM Instruction `{inst.Op.GetMnemonic()}` is not implemented.");
                return;
            }

            string message = $"{failure.Message}";
            if (!failure.Message.StartsWith("Function["))
            {
                string path = ctx.PropertyPath;
                var (line, _) = ctx.GetValidationContext().ValidationModule.Repr.CalculateLine(path);
                message = $"line {line}: {message} in Instruction {inst.Op.GetMnemonic()}";
            }
            ctx.AddFailure(message);
        }
    }
}
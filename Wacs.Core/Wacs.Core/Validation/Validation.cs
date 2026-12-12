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

using Wacs.Core.Runtime;
using Wacs.Core.Types;

namespace Wacs.Core.Validation
{
    /// <summary>
    /// @Spec 3.4. Modules
    /// </summary>
    public class ModuleValidator : AbstractValidator<Module>
    {
        public ModuleValidator() : this(null) { }

        public ModuleValidator(RuntimeAttributes? attributes)
        {
            //Set the validation context
            RuleForSelf()
                .Custom((module, ctx) =>
                {
                    var vctx = new WasmValidationContext(module, ctx);
                    if (attributes != null) vctx.Attributes = attributes;
                    ctx.RootContextData[nameof(WasmValidationContext)] = vctx;
                });

            RuleForEach("Types", module => module.Types).SetValidator(new RecursiveType.Validator());
            RuleForEach("Imports", module => module.Imports).SetValidator(new Module.Import.Validator());
            RuleFor("Imports", module => module.Imports)
                .Custom((_, ctx) => 
                    ctx.GetValidationContext().Globals.SetHighImportWatermark());
            RuleForEach("Tables", module => module.Tables).SetValidator(new TableType.Validator());
            RuleForEach("Memories", module => module.Memories).SetValidator(new MemoryType.Validator());
            RuleForEach("Globals", module => module.Globals).SetValidator(new Module.Global.Validator());
            RuleForEach("Tags", module => module.Tags).SetValidator(new TagType.Validator());
            RuleForEach("ValidationFuncs", module => module.ValidationFuncs)
                .SetValidator(new Module.Function.Validator()).OverridePropertyName("Function");
            RuleForEach("Exports", module => module.Exports).SetValidator(new Module.Export.Validator());
            RuleForEach("Elements", module => module.Elements).SetValidator(new Module.ElementSegment.Validator());
            RuleForEach("Datas", module => module.Datas).SetValidator(new Module.Data.Validator());

            RuleFor("StartIndex", module => module.StartIndex)
                .Must((_, idx, ctx) => ctx.GetValidationContext().Funcs.Contains(idx))
                .Custom((idx, ctx) =>
                {
                    var execContext = ctx.GetValidationContext();
                    var typeIndex = execContext.Funcs[idx].TypeIndex;
                    var type = execContext.Types[typeIndex].Expansion;
                    //TODO: handle any type

                    if (type is FunctionType funcType)
                    {
                        if (funcType.ParameterTypes.Arity != 0 || funcType.ResultType.Arity != 0)
                        {
                            ctx.AddFailure($"Invalid Start function with type: {type}");
                        }
                    }
                })
                .When(module => module.StartIndex.Value < module.Funcs.Count);
        }
    }
}
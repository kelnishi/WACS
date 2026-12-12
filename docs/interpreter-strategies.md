# Polymorphic and switch interpreters

WACS has three interpreter configurations besides the [register interpreter](register-interpreter.md): the
polymorphic interpreter, its super-instruction rewriter, and the source-generated switch runtime. The register
interpreter is faster than all three and is the one to use for throughput. These remain for hosts that cannot accept
`unsafe` pointer code or unmanaged memory, and the switch runtime also executes every function the register compiler
does not cover.

| Configuration | API | CLI |
|---|---|---|
| Polymorphic interpreter | the default | `wacs run` |
| Polymorphic with super-instructions | `runtime.SuperInstruction = true` | `wacs run --super` |
| Switch runtime | `runtime.UseSwitchRuntime = true` | `wacs run --switch` |
| Switch runtime with super-instructions | also `runtime.ExecContext.Attributes.UseSwitchSuperInstructions = true` | `wacs run --switch --super` |

Throughput for each is in the README's [Expected Runtime Performance](../README.md#expected-runtime-performance) table.

## The Spec-Defined Implementation
The Wasm Virtual Machine is a stack machine. This means that instructions produce operands, place them on the stack, and then other
instructions consume them by popping them from the stack. WACS uses a pre-allocated linear stack for more register-like performance.
However, even a virtualized stack is costly to manage as the CLR will still need to manage memory and objects at its boundaries.
To optimize further, we'll need to opportunistically use register-machine semantics by swapping out equivalent operations. 

## Link-time optimization
The design of the WASM VM includes block labelling for branch instructions and a heterogeneous operand/control stack.
WACS uses a split stack that separates operands and control. This enables us to make some key optimizations:
- Non-flushing branch jumps. We can leave operands on the stack if intermediate states don't interfere.
- Precomputed block labels. We can ditch the control frame's label stack entirely!
- A per-thread frame pool and ArrayPools minimize unavoidable allocation

## Super-Instruction Threading (interpreter)
Here's where we break WASM semantics and go off-road to claw back some performance.
A linear list of WASM instructions can be inverted into an expression tree. The WAT text format supports both the linear
and the tree structure; they are conceptually equivalent. We'll use this similarity by applying the transform to the binary AST.
Take for example, this sequence:
> i32.const 5   <- Pushes 5 onto the stack
> 
> i32.const 7   <- Pushes 7 onto the stack
> 
> i32.add       <- Pops 7, Pops 5, Pushes 12 onto the stack

For a sequence representing `5+7`, this is performing potentially 8+ function calls, multiple Value.ctors, memory bounds checks, etc.
All this, not even including the actual computation (+). Knowing this, we have an alternative.

**Expression Tree Rewriting**

```
       i32.add
     /         \
i32.const 5  i32.const 7
```
When enabled (`runtime.SuperInstruction = true`), WACS does a linear pass through the instruction sequences and rolls up interdependent instructions into directed acyclic graphs.
Instructions are replaced with functionally equivalent expression trees `InstAggregate`. The new aggregate instructions are *in-memory*
and are implemented with pre-built relational functions. Ultimately, these instructions are compiled by the dotnet build process into bytecode
to be run by the runtime. The rewriter lives in `Wacs.Core.Runtime.SuperInstruction` (`SuperInstructionRewriter.Rewrite`) with
the synthetic instructions in `Wacs.Core.Instructions.SuperInstruction`.

How does this differ from executing the wasm instructions linearly with the WACS VM?
- No OpStack manipulation
- Values are passed directly without casting or boxing
- The CLR's implementation can use hardware more effectively (use registers instead of heap memory)
- Avoids instruction fetching and dispatch

Throughput win is roughly 20–25% on compute-bound microbenchmarks (the README's
[Expected Runtime Performance](../README.md#expected-runtime-performance) table has CoreMark numbers).
Gains are situational: linking instructions into a tree can't always be
determined across block boundaries, so WASM code heavy on function calls
or branches sees less benefit — the rewriter passes those sequences
through unaltered.

## Switch Runtime (source-generated dispatcher)

An alternative interpreter backed by a source-generated monolithic `switch`
over an annotated bytecode stream. Immediates are pre-decoded at instantiation
(no LEB128 at runtime), branch targets are resolved to absolute stream offsets,
and every reachable function is compiled eagerly when `UseSwitchRuntime` is
set before `InstantiateModule`. AOT-safe — no `Reflection.Emit`, no
`DynamicMethod`, build-time source generation only.

**Opt-in at the API level:**

```csharp
var runtime = new WasmRuntime();
runtime.UseSwitchRuntime = true;                                   // route wasm→wasm dispatch through the switch runtime
runtime.ExecContext.Attributes.UseSwitchSuperInstructions = true;  // (optional) run the bytecode-stream super-instruction fuser

var modInst = runtime.InstantiateModule(module);                   // must happen AFTER UseSwitchRuntime is set
```

Architectural details live in
[`Wacs.Core/Wacs.Core/Compilation/SWITCH_RUNTIME.md`](../Wacs.Core/Wacs.Core/Compilation/SWITCH_RUNTIME.md).
The polymorphic runtime remains the canonical path; the switch runtime is
a parallel back-end on top of the same parse/validate/link pipeline.

## Notes for restrictive targets

> The switch runtime
> is AOT-compatible — it uses **no runtime codegen** — but two
> implementation choices are worth flagging in case your environment
> forbids them:
>
> 1. **Build-time source generation (Roslyn).** The dispatcher method
>    is emitted by a Roslyn incremental source generator
>    (`Wacs.Compilation`) during the build of `Wacs.Core`. The shipped
>    `.dll` contains ordinary IL — there's no runtime Roslyn, no
>    dynamic code. If your build system runs Roslyn-based compilation
>    (the standard SDK path does), you're fine. If you consume WACS
>    as a pre-built NuGet package, the generation already happened
>    upstream and the binary is self-contained.
> 2. **`System.Runtime.CompilerServices.Unsafe` intrinsics.** The hot
>    loop uses `Unsafe.Add` / `Unsafe.ReadUnaligned` for inline array
>    indexing and LEB-free immediate reads — not `unsafe` pointer
>    blocks, not `fixed` statements. `System.Runtime.CompilerServices.
>    Unsafe` is part of the BCL on every .NET 8+ target (including
>    IL2CPP, PublishAot, iOS, trimmed assemblies). If your policy
>    reviews flag the keyword name, note that these are JIT/AOT
>    intrinsics, same family as `MemoryMarshal` — no raw pointer math,
>    no unverifiable IL.
>
> Both the polymorphic (default) and the polymorphic-super (`--super`)
> modes are pure managed code with no source-gen and no Unsafe usage —
> pick those if you need the most conservative surface. Expect ~25–40%
> lower throughput vs `--switch --super` on compute-bound workloads.

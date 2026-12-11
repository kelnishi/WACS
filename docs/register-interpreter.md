# Register interpreter

WACS interprets WebAssembly where generating code at run time is not allowed: NativeAOT, Unity IL2CPP, iOS. The
register interpreter is the fastest of its interpreters under that constraint. It runs CoreMark 5× to 7× faster than
the switch runtime with super-instructions, and a call-bound workload about 10× faster.

It is a tier above the switch runtime. Each function is either lowered to register code or left on the switch
runtime, and the two call each other freely.

```csharp
var runtime = new WasmRuntime();
runtime.UseRegisterInterpreter = true;                     // also sets UseSwitchRuntime
runtime.RegisterDispatch = RegisterDispatch.TailThreaded;  // default: RegisterDispatch.Switch
var instance = runtime.InstantiateModule(module);          // set the flags before instantiating
```

```bash
wacs run --register module.wasm
wacs run --register --register-dispatch tail module.wasm
```

## Where a stack interpreter loses time

The switch runtime spends about 3.5 ns per stack instruction on CoreMark, against a 1.25 ns floor for one switch
dispatch on the same machine (`Wacs.Bench/InterpreterProbes/dispatch`). Three costs make up the difference, and the
register interpreter removes each one.

| Cost in the switch runtime | What the register interpreter does |
|---|---|
| `local.get`, constants and `local.set`/`tee` are 55% of the instructions CoreMark executes, and each is a full dispatch that only moves a value. | They become operands. CoreMark executes 2.4× fewer instructions as register code. |
| A `Value` is 24 bytes and holds a GC reference, so every push stores a type tag and every copy runs a write barrier. | Registers are untagged `ulong` slots in unmanaged memory. Validation has already fixed every type. |
| A call rents and clears a locals array, pushes a frame object and copies arguments. | The callee's frame overlays the caller's argument slots. A call writes three words and zeroes the callee's declared locals. |

## Register code

An instruction is three 64-bit words.

| Word | Contents |
|---|---|
| 0 | The op. In switch dispatch it is a `RegOp` number; in tail-threaded dispatch it is the address of the op's handler. |
| 1 | Four 16-bit register operands: `a`, `b`, `c`, `d`. |
| 2 | An immediate: a constant, a memory offset, a function index or a branch distance. |

Branch distances are relative and counted in words. A fused compare-and-branch against a constant keeps the
constant in the low half of word 2 and the distance in the high half. `br_table` is followed by one distance word
per label.

A frame is a run of slots in the register file: the function's parameters and locals first, then one slot for each
operand-stack depth. A value at stack depth `p` lives in slot `locals + p`, so no allocation pass is needed and a
branch target finds its operands where the WebAssembly type system says they are. `i32` and `f32` values occupy the
low 32 bits, and every write zero-extends.

## The compiler

`RegCompiler` makes one pass over a function's linked instructions and tracks, for each operand-stack entry, whether
it is a slot, an alias of a local, or a constant. Four rewrites follow from that record.

- **Operand forwarding.** `local.get` and constants emit nothing. The consumer reads the local's slot directly or
  takes the constant as its immediate (`_ri` and `_ir` forms; commutative ops swap to `_ri`).
- **Destination fusion.** `local.set` or `local.tee` after an op retargets that op's destination to the local, when
  no alias of the local is on the stack.
- **Compare-branch fusion.** An integer comparison or `eqz` followed by `br_if` or `if` becomes one instruction.
- **Dead code.** Instructions after an unconditional branch are skipped up to the enclosing `end`.

Aliases and constants are written to their slots at block boundaries and before a local they alias is overwritten,
so every control-flow join sees plain slots.

A function is compiled only if everything in it is covered. Numeric instructions, locals, numeric globals, `block`,
`loop`, `if`, branches, `br_table`, `select`, `call`, `call_indirect`, `return`, and loads, stores, `memory.size`,
`memory.grow`, `memory.copy` and `memory.fill` on an unshared 32-bit memory 0 are covered. A function with reference
types, GC, exceptions, SIMD, atomics, tail calls, table instructions, `memory.init`, `data.drop` or another memory
stays on the switch runtime, and so does one whose signature, locals or block types are not numeric.

## Dispatch

Each op has one template in `Wacs.Compilation/RegDispatchGenerator.cs`. The generator expands it into both
dispatchers, so the two cannot drift apart. Numeric semantics are copied from the same `[OpSource]` methods the
switch runtime uses.

| `RegisterDispatch` | Shape | Availability |
|---|---|---|
| `Switch` | One `switch` loop, `RegDispatcher.RunSwitch`. Arithmetic and comparisons are cases of the loop; rare conversions go through one out-of-line call. | All targets. |
| `TailThreaded` | One static method per op. Each ends by loading the next instruction's handler address from word 0 and jumping to it with `tail. calli`, so `pc`, `fp` and the memory base stay in argument registers. | `net8.0` and later. The `netstandard2.1` build of `Wacs.Core` runs the switch loop for either setting. |

C# cannot express `tail. calli`, so InlineIL.Fody weaves it when `Wacs.Core` is built. NativeAOT compiles the
woven IL ahead of time like any other method.

## Calls between tiers

Register code calls register code inside one dispatcher activation: the frame stack is an array of
`(function, pc, fp)` records, bounded by `RuntimeAttributes.MaxCallStack`, and the register file is bounded by
`RuntimeAttributes.RegisterFileSlots`. Passing either bound raises the call-stack exhaustion error the other
interpreters raise.

A call from register code to a host function or to a function on the switch runtime copies the arguments to the
operand stack, invokes the target the way the switch runtime would, and copies the results back. A call into
register code from the switch runtime, from `call_indirect`, `call_ref` or the host does the reverse. Exceptions
thrown below register code unwind through it as .NET exceptions, which restores the frame stack on the way.

Linear memory is reached through a cached base reference and length. Both are reloaded after `memory.grow`, after
any call that leaves register code, and when a call returns to a function of another module.

## Measurements

Medians of three runs on one arm64 macOS machine, .NET 8.0 runtime (the CLI runs on .NET 9.0). Every row of a table
ran in the same session. `×` columns are relative to the switch runtime with super-instructions.

**CoreMark, iterations per second** — `coremark-minimal.wasm`, self-timed over about 20 s, hosted by
`Wacs.Bench/Wacs.InterpBench`:

| Interpreter | CoreCLR JIT | × | NativeAOT | × | `netstandard2.1` build on CoreCLR | × |
|---|---:|---:|---:|---:|---:|---:|
| Polymorphic | 207 | 0.55 | 188 | 0.51 | | |
| Polymorphic, super-instructions | 255 | 0.67 | 257 | 0.70 | | |
| Switch runtime | 354 | 0.94 | 346 | 0.94 | | |
| Switch runtime, super-instructions | 378 | 1.00 | 369 | 1.00 | 387 | 1.00 |
| Register, switch dispatch | 1,983 | 5.2 | 1,989 | 5.4 | 1,963 | 5.1 |
| Register, tail-threaded dispatch | 2,357 | 6.2 | 2,629 | 7.1 | 1,962 (switch loop) | 5.1 |

**Recursive `fib(35)`, milliseconds** — `fib-rec` in `Wacs.Bench/Wacs.Bench/fib.wasm`, 29.9 million calls:

| Interpreter | CoreCLR JIT | × | NativeAOT | × | `netstandard2.1` build on CoreCLR | × |
|---|---:|---:|---:|---:|---:|---:|
| Polymorphic | 2,857 | 1.25 | 2,985 | 1.23 | | |
| Polymorphic, super-instructions | 2,344 | 1.53 | 2,301 | 1.59 | | |
| Switch runtime | 3,674 | 0.97 | 3,757 | 0.97 | | |
| Switch runtime, super-instructions | 3,580 | 1.00 | 3,657 | 1.00 | 3,489 | 1.00 |
| Register, switch dispatch | 376 | 9.5 | 352 | 10.4 | 378 | 9.2 |
| Register, tail-threaded dispatch | 357 | 10.0 | 363 | 10.1 | 380 (switch loop) | 9.2 |

**WASI CoreMark through the CLI, iterations per second** — `wacs run <flags> coremark.wasm`, CoreCLR JIT:

| Flags | iter/s | × |
|---|---:|---:|
| *(none)* | 215 | 0.56 |
| `--super` | 293 | 0.76 |
| `--switch` | 360 | 0.93 |
| `--switch --super` | 387 | 1.00 |
| `--register` | 2,081 | 5.4 |
| `--register --register-dispatch tail` | 2,465 | 6.4 |
| `--engine transpiler` | 13,046 | 33.7 |

Three things the numbers show:

- **The switch loop carries most of the gain.** Tail-threading adds 19% on CoreCLR and 32% on NativeAOT for
  CoreMark, and nothing for the call-bound workload.
- **The `netstandard2.1` build matches the `net8.0` switch loop**, so hosts that load that build get the 5× without
  tail-threading.
- **Register compilation adds no measurable instantiation time.** CoreMark instantiates in 10 ms under NativeAOT
  with the register interpreter on or off.

Reproduce with:

```bash
dotnet build Wacs.Bench/Wacs.InterpBench -c Release
dotnet Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll regvm-tail coremark-minimal.wasm
dotnet Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll regvm fib.wasm --export fib-rec --arg 35
dotnet publish Wacs.Bench/Wacs.InterpBench -c Release -r osx-arm64 -o out && out/Wacs.InterpBench regvm-tail coremark-minimal.wasm
dotnet build Wacs.Bench/Wacs.InterpBench -c Release -p:WacsCoreTfm=netstandard2.1 -o out-ns21
```

Modes are `poly`, `super`, `switch`, `switch-super`, `regvm` and `regvm-tail`. `--clock-step MS --hash` replaces the
clock with a scripted one and prints a hash of linear memory, which must match across modes.

## Tests

| Suite | What it checks |
|---|---|
| `Spec.Test`, theories `RunWastOnRegister` and `RunWastOnRegisterTail` | The WebAssembly 3.0 test suite, 255 files, in each dispatch mode. |
| `Wacs.Compilation.Test`, `RegInterpreterTests` | 46 differential tests against the switch runtime: fusion hazards, control flow, calls across tiers and modules, exceptions through register frames, host re-entry, memory edges, numerics. |
| `Wacs.Core.Test`, `AotAcceptanceTests` | A NativeAOT publish reports no IL warnings from `Wacs.Core` sources. |

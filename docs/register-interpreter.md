# Register interpreter

WACS interprets WebAssembly where generating code at run time is not allowed: NativeAOT, Unity IL2CPP, iOS. The
register interpreter is the fastest of its interpreters under that constraint. It runs CoreMark 5× to 7× faster than
the switch runtime with super-instructions and 9× to 11× faster than the default polymorphic interpreter, within 20%
of wasm3. A call-bound workload runs about 10× faster than on the switch runtime.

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
| A `Value` is 32 bytes and holds a GC reference, so every push stores a type tag and every copy runs a write barrier. | Registers are untagged `ulong` slots in unmanaged memory. Validation has already fixed every type. |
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

A function is compiled only if everything in it is covered. Numeric instructions, locals, globals, `block`,
`loop`, `if`, branches, `br_table`, `select`, `call`, `call_indirect`, `return`, and loads, stores, `memory.size`,
`memory.grow`, `memory.copy` and `memory.fill` on an unshared 32-bit memory 0 are covered, and so are the reference
and GC instructions listed under [References](#references). A function with exceptions, SIMD, atomics, tail calls,
table instructions, `memory.init`, `data.drop`, another memory or any other reference instruction stays on the
switch runtime, and so does one whose signature, locals or block types include `v128`.

## References

A reference in WACS is a `Value`: a type tag, a pointer word and an object the collector must see. An untagged
`ulong` in unmanaged memory cannot hold one, so references live in a second file.

- **The reference file** (`RegThread.Refs`) is a `Value[]` indexed by the same slot number as the numeric file. A
  slot has a numeric half and a reference half, and the compiler assigns slots the same way for both. The array is
  allocated when the store's first function that uses references compiles, for every thread over that store; a
  module without such a function never pays for it. With the default `RegisterFileSlots` it is 8 MiB.
- **Classes are fixed at compile time.** The compiler tracks, per stack entry and per local, whether it is a number
  or a reference, and emits `Mov` or `MovRef` accordingly. No instruction tests a class at run time.
- **Reference ops follow the numeric ops** in `RegOp`. In the switch loop they run in one non-inlined function
  reached from the default case, which keeps them out of the loop's frame; in tail-threaded mode each has its own
  handler.
- **A frame clears its reference slots when it returns** (`ClearRefs`), so a dead frame keeps no object alive. A
  function that uses references starts with `EnterRefs`, which raises the thread's high-water mark; a trap that
  unwinds register frames clears the reference file from the entry frame up to that mark.
- **Covered:** `ref.null`, `ref.is_null`, `select` on references, reference globals, parameters, locals and results,
  `struct.new`, `struct.new_default`, `struct.get`, `struct.get_s`, `struct.get_u`, `struct.set`, `array.new`,
  `array.new_default`, `array.new_data`, `array.get`, `array.get_s`, `array.get_u`, `array.set`, `array.len`,
  `array.copy` and `array.init_data`. Casts and tests, `ref.eq`, `ref.func`, `call_ref`, `i31`, `array.fill`,
  `array.new_fixed` and `array.new_elem` are not, and a function using one stays on the switch runtime.

### The verifier

`RegVerifier.Verify` checks every function's register code before it is installed, because a reference read from
the numeric file, or a number read as a reference, corrupts memory the collector owns. It shares no state with the
compiler: it reads the emitted words and the per-op shape table, and runs a forward dataflow over a slot lattice of
undefined, numeric, reference and mixed. It rejects a read of a slot in the wrong class or undefined on some path,
a global of the wrong class, and an operand outside the frame. A rejected function stays on the switch runtime.

The verifier checks slot classes. The form of a `struct.get` or `array.get` comes from the module's validated type
section, which the verifier does not re-derive.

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

Medians of three runs in one session on an arm64 Mac, .NET 8.0.11 runtime (the CLI runs on .NET 9.0). `×` columns are
relative to the switch runtime with super-instructions. The modules come from `Wacs.Bench/coremark`, built from the
EEMBC source with Apple clang 21 at `-O3`.

**CoreMark, iterations per second** — `coremark-minimal.wasm`, self-timed over about 20 s, hosted by
`Wacs.Bench/Wacs.InterpBench`:

| Interpreter | CoreCLR JIT | × | NativeAOT | × | `netstandard2.1` build on CoreCLR | × |
|---|---:|---:|---:|---:|---:|---:|
| Polymorphic | 209 | 0.52 | 197 | 0.51 | | |
| Polymorphic, super-instructions | 265 | 0.66 | 253 | 0.66 | | |
| Switch runtime | 376 | 0.94 | 366 | 0.95 | | |
| Switch runtime, super-instructions | 399 | 1.00 | 385 | 1.00 | 398 | 1.00 |
| Register, switch dispatch | 2,040 | 5.1 | 2,053 | 5.3 | 2,086 | 5.2 |
| Register, tail-threaded dispatch | 2,393 | 6.0 | 2,688 | 7.0 | 2,073 (switch loop) | 5.2 |

**Recursive `fib(35)`, milliseconds** — `fib-rec` in `Wacs.Bench/Wacs.Bench/fib.wasm`, 29.9 million calls:

| Interpreter | CoreCLR JIT | × | NativeAOT | × | `netstandard2.1` build on CoreCLR | × |
|---|---:|---:|---:|---:|---:|---:|
| Polymorphic | 2,796 | 1.23 | 2,908 | 1.28 | | |
| Polymorphic, super-instructions | 2,310 | 1.49 | 2,311 | 1.61 | | |
| Switch runtime | 3,698 | 0.93 | 3,857 | 0.96 | | |
| Switch runtime, super-instructions | 3,436 | 1.00 | 3,715 | 1.00 | 3,392 | 1.00 |
| Register, switch dispatch | 374 | 9.2 | 357 | 10.4 | 368 | 9.2 |
| Register, tail-threaded dispatch | 359 | 9.6 | 340 | 10.9 | 372 (switch loop) | 9.1 |

**WASI CoreMark through the CLI, iterations per second** — `wacs run <flags> coremark-wasi.wasm` on CoreCLR, with
the same module on other runtimes and the same source built natively:

| Runner | iter/s | × | % of native |
|---|---:|---:|---:|
| Native `clang -O3` | 35,377 | 90 | 100% |
| wasmtime 44.0.1 | 31,829 | 81 | 90% |
| `wacs run --engine transpiler` | 22,501 | 57 | 64% |
| wasm3 0.5.0 | 2,908 | 7.4 | 8.2% |
| `wacs run --register --register-dispatch tail` | 2,409 | 6.1 | 6.8% |
| `wacs run --register` | 2,105 | 5.4 | 6.0% |
| `wacs run --switch --super` | 393 | 1.00 | 1.1% |
| `wacs run --switch` | 361 | 0.92 | 1.0% |
| `wacs run --super` | 289 | 0.74 | 0.8% |
| `wacs run` | 224 | 0.57 | 0.6% |

Three things the numbers show:

- **The switch loop carries most of the gain.** Tail-threading adds 17% on CoreCLR and 31% on NativeAOT for
  CoreMark, and at most 5% for the call-bound workload.
- **The `netstandard2.1` build matches the `net8.0` switch loop**, so hosts that load that build get the 5× without
  tail-threading. It was measured on CoreCLR, not under IL2CPP.
- **Register compilation adds no measurable instantiation time.** CoreMark instantiates in 10 ms under NativeAOT
  with the register interpreter on or off.

Reproduce with:

```bash
dotnet build Wacs.Bench/Wacs.InterpBench -c Release
dotnet Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll regvm-tail Wacs.Bench/coremark/coremark-minimal.wasm
dotnet Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll regvm Wacs.Bench/Wacs.Bench/fib.wasm --export fib-rec --arg 35
dotnet publish Wacs.Bench/Wacs.InterpBench -c Release -r osx-arm64 -o out && out/Wacs.InterpBench regvm-tail Wacs.Bench/coremark/coremark-minimal.wasm
dotnet build Wacs.Bench/Wacs.InterpBench -c Release -p:WacsCoreTfm=netstandard2.1 -o out-ns21
```

Modes are `poly`, `super`, `switch`, `switch-super`, `regvm` and `regvm-tail`. `--clock-step MS --hash` replaces the
clock with a scripted one and prints a hash of linear memory, which must match across modes.

## Tests

| Suite | What it checks |
|---|---|
| `Spec.Test`, theories `RunWastOnRegister` and `RunWastOnRegisterTail` | The WebAssembly 3.0 test suite, 255 files, in each dispatch mode. |
| `Wacs.Compilation.Test`, `RegGcTests` | Reference and GC code against the switch runtime: joins, `select`, multi-value results, globals, packed fields, calls across tiers, null and bounds traps; a trap leaves the reference file empty. |
| `Wacs.Compilation.Test`, `RegInterpreterTests` | 46 differential tests against the switch runtime: fusion hazards, control flow, calls across tiers and modules, exceptions through register frames, host re-entry, memory edges, numerics. |
| `Wacs.Core.Test`, `AotAcceptanceTests` | A NativeAOT publish reports no IL warnings from `Wacs.Core` sources. |

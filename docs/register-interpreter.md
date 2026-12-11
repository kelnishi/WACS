# Engineering Brief: Register IR for the Switch Interpreter (RegVM)

**Status:** Proposal, backed by a working prototype
**Target:** `Wacs.Core` + `Wacs.Compilation` (`net8.0` NativeAOT + `netstandard2.1` / Unity IL2CPP)
**Goal:** **≥5× the throughput of `wacs run --switch --super`** on CoreMark (396 → ≥2,000 iter/s) from a register IR
executed in a switch loop, with **zero runtime codegen** (`PublishAot=true`, `IsAotCompatible=true`). Tail-call
threading is an optional later step toward 2,740 iter/s, which is 10× the polymorphic interpreter's README figure.

---

## 1. Where the time goes

The interpreters spend most of each instruction on work around the operation, and dispatch is the smaller share. The
switch runtime takes about 3.5 ns per stack instruction on CoreMark, against a measured 1.25 ns floor for a switch
dispatch.

Published throughput (`README.md`, M3 Max, .NET 8, `coremark.wasm`):

| Mode | CoreMark iter/s | % of native | vs. polymorphic |
|---|---:|---:|---:|
| `wacs run` (polymorphic) | 274 | 0.79% | 1.00× |
| `wacs run --super` | 337 | 0.98% | 1.23× |
| `wacs run --switch` | 358 | 1.04% | 1.31× |
| `wacs run --switch --super` | 385 | 1.12% | 1.40× |
| `wacs run --engine transpiler` | 17,552 | 50.9% | 64× |
| Native `clang -O3` | 34,488 | 100% | 126× |

Four costs in the switch runtime account for the gap, and each is visible in the code:

- **24-byte GC-tracked `Value` slots.** `ValType` (4 B) + `DUnion` (12 B) + `IGcRef?` (8 B) means a tag store on every
  push, a GC write barrier on every copy, and `ArrayPool.Return(..., clearArray: true)` on every return.
- **Stack traffic.** `local.get`, constants and `local.set`/`tee` are 55% of the instructions CoreMark executes. Each
  is a full dispatch that only moves a value.
- **Hot state in memory.** In the 5,500-line `GeneratedDispatcher.Run`, `_pc`, `code`, `_localsSpan` and `_stackCount`
  spill between opcodes, about 8 memory operations before any opcode body runs (`SWITCH_RUNTIME.md`, frame analysis).
  `ctx.SwitchPcBefore = _pc` is stored on every op.
- **Heavy memory access.** `MemoryHandlers.MemSlice` resolves `Store[Module.MemAddrs[memIdx]]`, branches on
  `StorageMode` and builds a `Span<byte>` for every load and store.

Calls are also heavy (`ArrayPool.Rent`, `Array.Copy(DefaultLocalsTemplate)`, frame pooling), but calls and returns are
about 1% of executed ops on CoreMark, so the call path matters for call-heavy workloads and not for this target.

---

## 2. Evidence

Three probes in `Wacs.Bench/InterpreterProbes/` produced the numbers in this section. All ran on one Apple-silicon Mac
in one session, .NET 8, with tiered compilation off.

### 2.1 Dispatch floor

Each cell is ns per dispatch for 64 opcodes that run `fp[slot] += constant`, over a random opcode sequence of length
`L` that repeats (JIT; NativeAOT is within 25% of these, in the same order).

| L | switch, byte | switch, 64-bit word | tail-call threaded | function-pointer call loop | virtual call |
|---|---:|---:|---:|---:|---:|
| 16 | 1.26 | 1.27 | 0.65 | 1.75 | 2.00 |
| 256 | 1.26 | 1.26 | 1.25 | 1.77 | 2.02 |
| 4,096 | 5.80 | 6.12 | 5.21 | 5.97 | 8.38 |
| 65,536 | 6.77 | 6.87 | 6.54 | 6.45 | 8.99 |

- Branch predictability moves the cost 5×; the dispatch technique moves it at most 2×.
- A small switch loop keeps `pc` in a register and costs a flat 5 cycles.
- `tail. calli` compiles to a real tail jump (`ldp fp, lr; br x4`) on both the JIT and NativeAOT. Every handler keeps a
  frame-pointer prologue and epilogue.
- A loop that calls each handler through a function pointer is slower than a switch.

### 2.2 Dispatch reduction

`coremark.wasm` instrumented with a counter per basic block gives exact execution counts per instruction. A
counting-only register lowering replays them.

| Form | Ops per CoreMark iteration | Reduction |
|---|---:|---:|
| Stack instructions, all | 803,845 | — |
| Stack instructions without `block`/`loop`/`end`/`nop` | 743,142 | 1.00× |
| Register IR: copy propagation + destination fusion | 449,620 | 1.65× |
| + integer immediates + compare-branch fusion | 311,401 | 2.39× |
| + constant pool, call argument lists, compare-select fusion | 306,578 | 2.42× |

The ops that remain are 41% arithmetic, 20% branches, 17% loads, 9% moves and 5% stores.

### 2.3 Prototype register VM

A compiler for the second tier above and an executor with real handlers, run on `coremark-minimal.wasm`. `Wacs.Core`
0.16.14 ran the same module in the same session.

| Interpreter | iter/s | vs. `--switch --super` |
|---|---:|---:|
| Polymorphic | 209 | 0.53× |
| `--switch` | 369 | 0.93× |
| `--switch --super` | 396 | 1.00× |
| Register VM, switch loop, JIT | 1,900–2,060 | 4.8–5.2× |
| Register VM, switch loop, NativeAOT | 2,015 | 5.1× |
| Register VM, tail-threaded, JIT | 2,170–2,450 | 5.5–6.2× |
| Register VM, tail-threaded, NativeAOT | 2,638 | 6.7× |

- The VM executes about 312,000 ops per iteration, matching the 311,401 the counting analysis predicts.
- Cost per op is 1.6 ns in the switch loop and 1.2–1.3 ns tail-threaded.
- With a scripted clock, the return value and the SHA-256 of linear memory match V8's.

The prototype covers the 56 opcodes the module uses, one memory and one host import. It has no call-depth check, gas
limit, exception unwinding or reference-typed slots, and its instructions are a uniform 24 bytes.

---

## 3. Target architecture

The gain comes from the IR and the slot format, so the design puts those first and treats the dispatch technique as
replaceable.

### 3.1 Untagged 64-bit register file + parallel reference stack

Validated WebAssembly is statically typed, so numeric execution needs no runtime `ValType` tag.

- One contiguous unmanaged `ulong*` register stack per `ExecContext`, bounds-checked on function entry against the
  callee's compile-time `MaxRegs`.
- `i32`/`f32` use the low 32 bits of a slot and `i64`/`f64` use all 64. `v128` takes two contiguous slots.
- Managed references (`IGcRef?`, `funcref`, `externref`) live in a parallel `object?[]` indexed by the same slot
  offset, allocated on first use. Numeric workloads never touch it.

### 3.2 Stack-to-register compiler (`RegCompiler`)

A single linear pass over the validated function body at instantiation maps locals `[0..L)` and operand-stack positions
`[L..L+MaxStack)` onto one register window.

- **Copy propagation:** `local.get` and constants push an alias and emit nothing. An alias is written to its slot only
  when its local is overwritten first, when it crosses a control-flow boundary, or when it is a call argument.
- **Destination fusion:** an op followed by `local.set`/`local.tee` writes straight to the local.
- **Immediates:** integer binary ops, compares and stores take a constant right-hand operand in the instruction.
- **Compare-branch fusion:** a compare followed by `br_if` or `if` becomes one conditional branch.

Address arithmetic is not folded into load offsets. `i32.add` wraps at 32 bits and the effective-address add does not,
so the fold changes which accesses trap.

Instructions are fixed-width 64-bit words: an opcode, up to four 16-bit register operands, and a 64-bit immediate that
also carries branch deltas. Branch targets are signed instruction deltas, so code needs no relocation.

### 3.3 Switch-loop dispatch

The dispatcher is a `switch` over the opcode word with four hot locals: `pc`, `fp`, `memBase` and a state pointer.

- **The loop stays small.** The prototype's 97-case loop keeps all four in registers. Every cold opcode goes behind
  one out-of-line call, so the hot method does not grow into the register-allocation cliff `GeneratedDispatcher.Run`
  shows.
- **No per-op bookkeeping.** `pc` is written to state only on paths that trap, call out or throw.
- **One implementation for every target.** The same loop runs on `net8.0`, NativeAOT and IL2CPP.

### 3.4 `mem0` fast path

`memBase` is a loop local and the memory length sits in state, refreshed on `memory.grow` and on cross-module calls.
A scalar access is one add, one unsigned compare and the load or store:

```csharp
ulong ea = (ulong)(uint)fp[src] + offset;
if (ea + 4 > state->Mem0Len) Trap();
fp[dst] = *(uint*)(memBase + ea);
```

`MemoryStorageMode.NativePointer` gives a stable base. `ManagedArray` memory is pinned for the duration of a run and
re-pinned when `memory.grow` reallocates it.

### 3.5 Overlapping register windows

Arguments are already in consecutive slots at the top of the caller's window, so a call moves `fp` instead of copying.

1. Push `{ReturnPc, CallerFp}` on a flat call-frame stack and check depth and register-stack space.
2. `fp += argBase`; the arguments are the callee's `fp[0..paramCount)`.
3. Zero the callee's non-parameter locals.
4. Return writes the result to the callee's `fp[0]`, which is the caller's result slot.

Direct call targets resolve to a code pointer at link time. Cross-module calls save and restore `memBase` and the
memory length.

### 3.6 Spec parity through a cold bridge

Scalar numeric, comparison and conversion handlers are generated from the existing `[OpSource]` methods (128 methods in
16 files under `Instructions/Numeric/`) with no edits to those files.

Every other opcode (GC `0xFB`, bulk and table `0xFC`, SIMD `0xFD`, atomics `0xFE`, exceptions, multi-memory, host
calls) compiles to one bridge op. The bridge copies the instruction's operands to `ctx.OpStack` with their static
types, invokes the existing switch-runtime handler, and copies results back. Two requirements follow from how those
handlers work:

- They read immediates from the switch runtime's bytecode stream, so `RegCompiler` emits that encoding for each
  bridged instruction.
- They read `ctx.Frame.Module`, so a `Frame` for the current module stays live while RegVM runs.

### 3.7 Tail-call threading (optional)

On `net8.0`, each handler can be a `static` method with four register arguments that ends in `tail. calli`, woven by
InlineIL.Fody. The prototype measures this at 1.2–1.3× the switch loop. It adds a second dispatcher to maintain and
depends on the JIT and ILC continuing to emit fast tail calls, so it follows the switch loop and ships only if its own
gate passes.

---

## 4. File scope

### New files

| File | Responsibility |
|---|---|
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegOp.cs` | Instruction encoding, opcode enum, operand packers |
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegFunction.cs` | Compiled code buffer, branch tables, register counts |
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegCompiler.cs` | Stack-to-register lowering, copy propagation, fusion |
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegState.cs` | Register stack, reference stack, call frames, `mem0` cache |
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegHandlers.Core.cs` | Hand-written handlers: calls, branches, memory, globals, cold bridge |
| `Wacs.Core/Wacs.Core/Compilation/RegVm/RegDispatcher.cs` | Entry and exit, `WasmException` unwind, the switch loop |
| `Wacs.Core/Wacs.Compilation/RegDispatchGenerator.cs` | Roslyn generator: `[OpSource]` methods → register handlers |
| `Wacs.Core/Wacs.Compilation.Test/RegCompilerTests.cs` | Lowering and fusion unit tests |
| `Wacs.Core/Wacs.Compilation.Test/RegRuntimeTests.cs` | Execution, deep recursion, tail calls, exceptions |

### Existing files to edit

- **Runtime wiring:** `Runtime/Types/FunctionInstance.cs`, `Runtime/ExecContext.cs`, `Runtime/RuntimeAttributes.cs`,
  `Runtime/WasmRuntimeInstantiation.cs`, `Runtime/WasmRuntimeExecution.cs`, `Runtime/WasmRuntimeSwitch.cs`
- **Memory:** `Runtime/Types/MemoryInstance.cs`, to expose a pinned base and length
- **CLI and benches:** `Wacs.Console/Wacs.Console/Verbs/RunHandler.cs`, `Wacs.Bench/Wacs.Bench/Program.cs`,
  `Wacs.Bench/Wacs.Bench/Fib30.cs`, `Wacs.Bench/Wacs.Bench/Coldstart.cs`
- **Tests:** `Spec.Test/WastTests.cs`

### Untouched

- All 40 `[OpSource]`/`[OpHandler]` files under `Wacs.Core/Instructions/`
- The binary and text parsers, the validator, `Store`, and the polymorphic interpreter

---

## 5. Phases and gates

Each gate is a measurement on real workloads. CoreMark figures are for the switch loop under the JIT.

| Phase | Scope | Exit gate |
|---|---|---|
| **1. Core RegVM** | `RegCompiler` in C#, register file, overlapping call windows, `mem0` path, generated numeric handlers, switch loop | `fib-iter`, `fib-rec`, `sum`, `fac` and CoreMark match the polymorphic interpreter's outputs; CoreMark **≥1,800 iter/s** |
| **2. Spec parity** | Cold bridge, `try_table` unwind, `call_indirect`/`call_ref`/tail calls, reference stack, multi-memory | **723/723** `Spec.Test`; `AotAcceptanceTests` green; `netstandard2.1` builds; CoreMark within 5% of phase 1 |
| **3. Tuning** | Super-instructions chosen from an op-pair profile; denser instruction encoding | Each change kept only if CoreMark and one non-CoreMark workload both improve; target **≥2,000 iter/s** |
| **4. Tail-call threading (optional)** | `tail. calli` handlers on `net8.0` | **≥2,500 iter/s** on NativeAOT; flat stack over 10⁹ dispatches; a second thread forcing GCs during a hot loop sees bounded pause times |

---

## 6. Risks

| Risk | Mitigation |
|---|---|
| **The switch loop grows and RyuJIT spills its hot locals.** | Keep cold opcodes behind one out-of-line call. Phase 1's gate fails if the loop regresses toward the existing runtime's per-op cost. |
| **CoreMark is the only workload measured.** Float-heavy and call-heavy code have a different op mix. | Phase 3 requires a second workload (`f64-numeric`, `fac`) before any tuning lands. |
| **Unpredictable opcode streams cost 5–7 ns per dispatch in every technique.** | Fewer, larger ops reduce exposure; no dispatch technique removes it. Targets are stated for CoreMark only. |
| **The cold bridge is slower than a native handler.** | Promote an opcode out of the bridge when a profile shows it hot. |
| **GC liveness of references across the bridge and exceptions.** | Keep the reference stack in lockstep with the register stack and clear dead slots on frame pop. |
| **`memory.grow` moves a managed backing array.** | Unpin, grow, re-pin, refresh `memBase` and the length; prefer `NativePointer` storage. |
| **Async host calls, stack switching and gas limits have no RegVM path.** | Functions that need them run on the polymorphic interpreter. |
| **`tail. calli` depends on the JIT and ILC emitting fast tail calls.** | Phase 4 is optional and gated on NativeAOT measurements; the switch loop is the shipping path on every target. |

# Runtime follow-ups: implementation plan

Four changes to `Wacs.Core` are candidates for the next round of interpreter work: packed storage for GC objects,
gas metering charged per basic block, hardware SIMD in the interpreter, and source lines in trap stack traces. Each
is speculative until measured, so each starts with a probe that has a stated pass condition. A topic whose probe
fails is dropped and its result recorded. Two topics have a different bar. Packed GC storage (topic B) proceeds if
it costs no performance and leaves the code simpler, because its memory effect follows from the layout and may not
show in a benchmark. Source lines (topic D) are a diagnostics feature; its probe sizes the work.

This document is the whole brief for the implementer. It describes techniques in general terms and WACS's own code
in specific terms.

## Starting a topic

A session picks up one topic at a time, in the order of the table under "Order and dependencies".

1. Read this file through the shared probe rules, then the section for the topic. Read nothing on the excluded
   list below.
2. Read the WACS files the topic's "Baseline in WACS" names, and `docs/register-interpreter.md` for topic A.
3. Create the probe branch: `git switch -c probe/<topic-name> --no-track origin/main`.
4. Do the probe steps in order and write the results to `Wacs.Bench/InterpreterProbes/<topic-name>/README.md`,
   ending with the verdict from the topic's outcome table.
5. Open the probe pull request and stop. The maintainer confirms the verdict before any implementation starts.
6. On a confirmed pass, create `feat/<topic-name>` from `origin/main` and follow "Implementation" and "Tests".

A topic is in progress when its probe directory or an open pull request exists; check both before starting one.

## Clean-room rules

The implementer writes every line from the inputs below, so that no other runtime's code or structure enters WACS.

| Allowed inputs | Excluded inputs |
|---|---|
| This plan | Source, documentation, issues and pull requests of any other WebAssembly runtime written in C# |
| The WACS repository | Any brief, summary or review that describes such a runtime's files, types or function names |
| The WebAssembly specification and proposals in `Spec.Test/spec` | Generated code or snippets offered as "how runtime X does it" |
| The DWARF 4 and 5 specifications | |
| .NET API documentation | |
| Output of standard tools (`clang`, `wasm-ld`, `llvm-dwarfdump`, `wasm-objdump`) | |

- An implementer who has read excluded material for a topic hands that topic to someone who has not.
- Each pull request states in its description that the work followed these rules.
- Questions about intent go to the plan's author, who answers in terms of WACS and the specifications.

## Order and dependencies

| Order | Topic | Why here | Depends on |
|---|---|---|---|
| 1 | A. Gas metering by basic block | The register interpreter has no metering, which blocks making it the default | none |
| 2 | B. Packed GC storage | Largest memory effect; confined to six files | A GC workload (see B, probe) |
| 3 | D. Source lines in stack traces | Independent of the others; can run in parallel with A or B | none |
| 4 | C. Hardware SIMD | Its gain depends on an allocation question the probe must answer first | none |

Each topic is one pull request for its probe (benchmark code and a results file, no change to `Wacs.Core`
behaviour) and, if the probe passes, one pull request for the implementation.

## Shared probe rules

- **Workloads are real programs.** A microbenchmark may support a result; it cannot carry a pass on its own.
- **Profile before changing code.** Run `Wacs.Bench/Wacs.OpProfile` on the workload and record where time and
  allocation go. A probe whose profile shows the target is under 5% of the workload stops there as a drop.
- **Measure as the README does.** Medians of three runs in one session, on CoreCLR and NativeAOT, with the machine
  otherwise idle. Never build while a benchmark runs.
- **Probe code lives in `Wacs.Bench/InterpreterProbes/<topic>/`** with a `README.md` holding the commands, the
  table of results and the verdict. `Wacs.Bench/Wacs.InterpBench` is the host for whole-module runs.
- **Modules are built in the repository.** `Wacs.Bench/coremark/build.sh` shows the freestanding `clang
  --target=wasm32` and `wasm-ld` invocation; new workloads follow it and check in both source and `.wasm`.
- **A drop is a result.** The probe pull request merges either way, so the measurement is on record.

---

## A. Gas metering by basic block

Hosts that run untrusted modules need a bound on execution. `InvokerOptions.GasLimit` provides one, but only the
polymorphic interpreter honours it; the switch runtime and the register interpreter run unmetered.

**Baseline in WACS**

- `Runtime/WasmRuntimeExecution.cs` adds `inst.Size` to `ctx.steps` on every instruction and compares against the
  limit after each one. A comment there puts the cost at about 18% of throughput.
- `Compilation/RegVm/RegCompiler.cs` and the dispatchers generated by `Wacs.Compilation/RegDispatchGenerator.cs`
  have no step counter.

**Technique**

The register compiler already knows where basic blocks start: function entry, every branch target, and the
instruction after a branch or call. Sum the cost of each block at compile time and charge it once, on entry to the
block. The dispatch loop then pays one subtraction and one test per block.

**Probe**

1. Add a `gas` variant to the register dispatch template behind a compile-time switch, in the probe directory only.
2. Implement two forms: charge per register instruction, and charge per block.
3. Run CoreMark (`Wacs.Bench/coremark/coremark-minimal.wasm`) and recursive `fib(35)` with a limit high enough
   never to trip, in both dispatch modes.

| Outcome | Condition | Action |
|---|---|---|
| Pass | Per-block metering costs 5% of throughput or less, and at least 5 points less than per-instruction | Implement per-block |
| Simple form wins | Per-instruction metering already costs 5% or less | Drop per-block; implement per-instruction |
| Drop | Neither form stays within 10% | Record; metering stays on the polymorphic interpreter |

**Implementation, if passed**

1. The compiler emits a charge on the first instruction of each block. A block longer than the counter's range is
   split.
2. Metering is selected when the function is compiled, from whether the invocation carries a limit, so unmetered
   runs execute the code they execute today.
3. Exhaustion raises `InsufficientGasException`, with the same message format as the polymorphic interpreter.
4. Decide and document the accounting unit. Per-block charging debits a whole block before a trap inside it, so
   `ctx.steps` can exceed the polymorphic interpreter's count for the same run by up to one block. State this in
   `docs/register-interpreter.md`.
5. Functions that stay on the switch runtime remain unmetered; when a limit is set and such a function exists,
   route the module to the polymorphic interpreter so the limit always holds.

**Tests**

- Differential tests in `Wacs.Compilation.Test/RegInterpreterTests.cs`: the same module and limit must trip, or not
  trip, on all engines; where it trips, the step count may differ by at most the largest block.
- An infinite loop and unbounded recursion must each stop within the limit in both dispatch modes.

**Release:** `Wacs.Core` point bump; `GasLimit` gains coverage, the API is unchanged.

---

## B. Packed GC storage

Languages that compile to WebAssembly GC allocate many byte and 16-bit arrays (strings, buffers) and small structs
of scalars. WACS stores every field and element as a 24-byte `Value` that includes an object reference, so a 1 MiB
`(array (mut i8))` occupies 24 MiB and the .NET collector scans all of it.

**Baseline in WACS**

- `Runtime/GC/StoreStruct.cs` (60 lines) and `Runtime/GC/StoreArray.cs` (173 lines) hold `Value[] _data`.
- Readers and writers: `Instructions/GC/Struct.cs`, `Array.cs`, `StructArrayHandlers.cs`,
  `ArrayExtraHandlers.cs`, `ConvertExtern.cs`, `ExternConvertHandlers.cs`, and `Runtime/Builtins/JsStringBuiltins.cs`.
- The transpiler emits CLR classes with typed fields (`AOT/GcTypeEmitter.cs`) and is out of scope, apart from one
  file that touches the interpreter's types at the interop boundary.

**Technique**

Split each object's storage by what the collector must see. Scalar fields and elements (`i8`, `i16`, `i32`, `i64`,
`f32`, `f64`, `v128`) are packed at their natural width into a pointer-free buffer. Reference fields and elements
go in a separate array of references. A layout computed once per defined type gives each field its buffer offset
or reference index, so access is one indexed read. For arrays, a typed backing array per element width
(`byte[]`, `short[]`, `int[]`, `long[]`) is an alternative to one byte buffer and makes `array.new_data` and
`array.init_data` a block copy.

**Probe**

1. Obtain a GC workload. Preferred: one real module from a GC-targeting toolchain, with its source checked in.
   Installing such a toolchain needs the maintainer's approval first. Fallback and supplement: hand-written WAT
   exercising string building in `(array (mut i8))`, a tree of small structs, and an array of references.
2. Profile it, recording allocation by type and time in `struct.get`, `struct.set`, `array.get`, `array.set`,
   `array.new*` and `array.copy`.
3. Prototype the split storage for arrays first, in the probe directory, as an alternative `StoreArray`.
4. Measure peak managed heap, allocated bytes, Gen0 and Gen2 counts, and throughput.

| Outcome | Condition | Action |
|---|---|---|
| Pass | No measured degradation (throughput, allocated bytes and peak heap each within run-to-run noise of the baseline or better), and the prototype meets the code-quality conditions below | Implement arrays, then structs |
| Drop | Throughput, allocation or peak heap is measurably worse on the workload or on the `struct.get`/`array.get` microbenchmark | Record |
| Drop | Performance holds but the prototype is not simpler than what it replaces | Record |

A measured gain is recorded but not required. The heap reduction for scalar arrays follows from the element width,
so the probe reports it as a computed figure beside whatever the benchmark shows.

**Code-quality conditions**

The prototype is simpler than the current storage when all of these hold:

- Element width and signedness are decided in one place per type, and the instruction bodies no longer mask or
  extend packed values themselves.
- `array.new_data`, `array.init_data`, `array.copy` and `array.fill` on scalar arrays are span operations with no
  per-element loop over `Value`.
- The instruction files that read and write GC objects are no longer than they are today, taken together.
- No new `unsafe` block is needed outside the storage types.

The reviewer of the probe pull request makes the call on these, with the diff as evidence.

**Implementation, if passed**

1. Compute a field layout when a struct type is defined in the store; cache it on the type.
2. Replace `StoreArray` storage, keeping its public members. Then `StoreStruct`.
3. Reads of packed `i8` and `i16` apply the sign or zero extension the instruction names (`*.get_s`, `*.get_u`).
4. Reference fields keep the null and type information they carry today; `ref.test` and `ref.cast` are unchanged.
5. Keep `Value`-returning accessors for host code and the JS string builtins, built on the new storage.

**Tests**

- The GC spec tests in `Spec.Test` on all engines.
- New unit tests for mixed-width structs (for example `i32, i64, i8, ref, i16`) that write and read every field,
  since a layout error reads a neighbouring field without trapping.
- `array.copy` across overlapping ranges, and `array.init_data` at segment bounds.

**Release:** `Wacs.Core` point bump if the public members of `StoreStruct` and `StoreArray` are unchanged; minor
if any change.

---

## C. Hardware SIMD in the interpreter

Vector instructions in `Wacs.Core` compute lane by lane. On `net8.0`, `System.Runtime.Intrinsics.Vector128<T>`
maps most of them to one machine instruction. The transpiler uses it; the interpreters do not.

**Baseline in WACS**

- `Runtime/V128.cs` is a 16-byte struct. A `Value` has 12 bytes of scalar payload, so a vector on the operand
  stack is held through `Runtime/VecRef.cs`, a heap object.
- Instruction bodies are in `Instructions/SIMD/` (`VLaneOp.cs`, `VfBinOp.cs`, `VRelHandlers.cs`, `VMemory.cs`,
  `VShuffleHandlers.cs` and the `Relaxed*` files).
- The register interpreter excludes functions that use SIMD, so they run on the switch runtime.

**The question the probe answers first**

If each vector result allocates a `VecRef`, allocation may dominate and faster arithmetic will not show. The probe
measures that share before writing any intrinsic.

**Probe**

1. Build a SIMD workload with `clang -msimd128`: an image or audio kernel with source in the repository (for
   example, alpha blending and a FIR filter over a fixed buffer), self-timed like CoreMark.
2. Profile on `--switch --super`: time by instruction, allocated bytes per iteration, share of time in allocation
   and collection.
3. If allocation is over half the time, the probe's subject becomes vector storage: prototype a side array of
   `V128` for vector operands and measure that.
4. Otherwise implement `Vector128` bodies under `#if NET8_0_OR_GREATER` for the ten most frequent instructions in
   the profile and measure.

| Outcome | Condition | Action |
|---|---|---|
| Pass | The workload runs 1.5× faster or more on `net8.0` | Implement for the instructions the profile ranks |
| Redirect | Allocation dominates and the side-array prototype gives 1.5× or more | Plan vector storage as its own change; intrinsics follow it |
| Drop | Under 1.5× either way | Record |

**Implementation, if passed**

1. `#if NET8_0_OR_GREATER` bodies beside the scalar ones; the `netstandard2.1` build keeps the scalar code.
2. Convert only instructions whose results are fully specified. For `min`, `max`, `pmin`, `pmax`, float-to-int
   saturation and anything else where NaN sign, NaN payload or out-of-range results are constrained by the
   specification, keep the scalar body unless the intrinsic is shown bit-identical on arm64 and x64.
3. The relaxed-SIMD instructions keep their current behaviour.

**Tests**

- The SIMD spec tests on arm64 locally and x64 in CI; both must pass, since the two processors differ exactly
  where the specification is strict.
- A differential test that runs each converted instruction over edge inputs (NaNs with payloads, signed zeros,
  saturating bounds) on the scalar and intrinsic bodies and compares bits.

**Release:** `Wacs.Core` point bump.

---

## D. Source lines in trap stack traces

A trap in a module compiled from Rust, C or Zig reports function names and byte offsets. With the module's DWARF
line table, the same trace can report `src/lib.rs:42`. This topic is not subject to the drop rule.

**Baseline in WACS**

- `Runtime/Exceptions/WasmStackTrace.cs` and `Runtime/WasmStackFrame.cs` format frames;
  `BinaryFormat/ByteOffsetWalker.cs` supplies each instruction's byte offset; `Text/LineMap.cs` maps lines for
  text-format modules.
- `Modules/Module.cs` parses the custom sections `name`, `metadata.code.branch_hint` and `wacs.trivia`, each
  behind a parse option. Other custom sections are not interpreted.

**Scope**

A reader for the DWARF line-number program, versions 4 and 5, written from the DWARF specification: sections
`.debug_line`, `.debug_line_str` and `.debug_str`. Its output is a sorted table from code-section offset to file,
line and column. A debugger protocol server is out of scope.

**Probe (sizing, no drop)**

1. Build a C module with `clang -g` at `-O0` and `-O2`, and record `llvm-dwarfdump --debug-line` output as the
   expected table.
2. Confirm how DWARF addresses relate to WACS's byte offsets (DWARF addresses in WebAssembly are offsets within
   the code section's contents) and record the conversion.
3. Check that frames from all three interpreters carry a byte offset. Record any engine that does not; fixing it
   is part of the implementation.
4. Measure parse time and retained memory for the line table of a module of at least 1 MiB.

**Implementation**

1. A parse option, off by default, that retains the three sections' bytes. With the option off, parsing cost and
   memory are unchanged.
2. The line table is built on first use, when a trace is formatted.
3. `WasmStackTrace.FormatVerbose` appends `file:line:column` where a frame's offset resolves; frames without a
   match print as they do today.
4. Malformed or unsupported DWARF yields no line information and no exception.
5. `wacs run` gains a flag that turns the option on.

**Tests**

- The table for the `-O0` and `-O2` modules matches `llvm-dwarfdump` row for row.
- A trap at a known source line reports that line on each interpreter.
- Truncated and corrupt sections, DWARF 4 and DWARF 5 inputs, and a module with no debug sections.

**Release:** `Wacs.Core` minor bump (new parse option); `WACS.Cli` point bump (new flag).

---

## Handoff checklist

| Item | Requirement |
|---|---|
| Branches | One per pull request, created with `--no-track` from `origin/main` |
| Probe pull request | Probe code, workload source and `.wasm`, results `README.md`, verdict against the table above |
| Implementation pull request | Tests listed for the topic, csproj version bump, `CHANGELOG.md` entry naming package and version |
| AOT | `WACS_AOT_TEST=1` on `Wacs.Core.Test` passes with no new IL warnings |
| Spec suite | `Spec.Test` passes on the polymorphic interpreter, the switch runtime and both register dispatch modes |
| Clean-room statement | In each pull request description |

```
dotnet build WACS.sln -c Release
dotnet test Spec.Test -c Release
dotnet test Wacs.Core/Wacs.Compilation.Test -c Release
WACS_AOT_TEST=1 dotnet test Wacs.Core/Wacs.Core.Test -c Release
```

# Interpreter probes

Three experiments bound how fast a WACS interpreter can run without runtime code generation, and
`docs/register-interpreter.md` describes the interpreter built on their answers. Five more measure follow-up
proposals against the shipped runtimes. Each answers one question.

No solution includes the probes. The first three do not reference `Wacs.Core`; the other five build patched copies of
its sources outside the checkout.

| Probe | Question | Files |
|---|---|---|
| Dispatch floor | What does one dispatch cost in each dispatch technique? | `dispatch/` |
| Op count | How many dispatches does a register IR remove on CoreMark? | `wasmlib.py`, `instrument.py`, `analyze.py`, `run-wasi.js` |
| Register VM | What throughput does a register IR reach with real handlers? | `regc.py`, `regvm/`, `run-minimal.js` |
| Gas metering | What does a bound on execution cost in the register interpreter? | `gas-by-block/` |
| Packed GC storage | What do typed backing arrays for GC arrays save over `Value[]`? | `packed-gc-storage/` |
| Source lines | How large is a DWARF line reader for trap traces, and what else do traces need? | `source-lines/` |
| Hardware SIMD | Do `Vector128` bodies make vector instructions 1.5× faster? | `hardware-simd/` |
| Register GC | What does it cost to compile reference-typed code to register code? | `regvm-gc/` |

The probes take the path of a CoreMark module. `Wacs.Bench/coremark` holds a WASI build and a minimal build.

## Dispatch floor

`gen.py` writes `Gen.cs`: 64 opcodes that each run `fp[slot] += constant`, in six dispatch styles. `Main.cs` times
400M dispatches per cell over opcode sequences of four lengths, because the indirect-branch predictor decides the
result more than the technique does.

```bash
cd dispatch && python3 gen.py && dotnet build -c Release && dotnet bin/Release/net8.0/probe.dll
```

Tail-call dispatch uses `tail. calli`, which C# cannot express, so InlineIL.Fody weaves it at build time.

## Op count

`instrument.py` adds an `i64` counter global at every basic-block leader and exports it. `run-wasi.js` runs the
instrumented module under Node and writes the counters. `analyze.py` replays them through a counting-only register
lowering and reports executed ops per CoreMark iteration for three fusion tiers.

```bash
python3 instrument.py coremark.wasm coremark.instr.wasm
node run-wasi.js coremark.instr.wasm counts.json
python3 analyze.py coremark.wasm counts.json 511110
```

The last argument is the number of iterations the run executed. CoreMark reports the timed iterations; the calibration
passes add 111,110 more.

## Register VM

`regc.py` compiles `coremark-minimal.wasm` to a register IR (`prog.bin`) and writes the handlers (`Gen.cs`) for a
switch loop and for tail-call threading. `regvm/Main.cs` loads and runs it.

```bash
cd regvm && python3 ../regc.py coremark-minimal.wasm && dotnet build -c Release
dotnet bin/Release/net8.0/regvm.dll switch prog.bin    # or: tail, count
```

A third argument scripts the clock (`20000` advances it 20 s per call), which fixes the iteration count. With it, the
return value and the SHA-256 of linear memory match `node run-minimal.js coremark-minimal.wasm 20000`.

For NativeAOT: `dotnet publish -c Release -r osx-arm64 -p:PublishAot=true -o aot`.

The compiler covers the 56 opcodes this module uses, one memory and one host import. It has no call-depth check, gas
limit, exception unwinding or reference-typed slots.

## Gas metering

`gas-by-block/` measures three ways of charging gas in the register interpreter against topic A of
`docs/runtime-followups-plan.md`. Every form costs more than the 10% limit on at least one workload, so the topic is
dropped and metering stays on the polymorphic interpreter. `gas-by-block/README.md` has the method, the tables and
the reproduction commands.

## Packed GC storage

`packed-gc-storage/` measures typed backing arrays for GC arrays against topic B of
`docs/runtime-followups-plan.md`. The GC workload runs faster and allocates 42% less, so the topic passes on its
measurements. `packed-gc-storage/README.md` has the tables.

## Source lines

`source-lines/` sizes topic D of `docs/runtime-followups-plan.md`: source lines in trap traces. The DWARF line
reader is small; recording frames and byte offsets at a trap is the larger part of the work.
`source-lines/README.md` has the breakdown.

## Hardware SIMD

`hardware-simd/` measures `Vector128` bodies for the eight most frequent vector instructions against topic C of
`docs/runtime-followups-plan.md`. They do not reach 1.5×, so the topic is dropped. The switch runtime's 20 KB
dispatch frame is the larger cost, and `hardware-simd/README.md` shows where the time goes.

## Register GC

`regvm-gc/` compiles reference-typed code to register code, with a parallel reference file and a verifier of the
emitted code. The GC workload runs 5.8× to 6.1× faster than on the switch runtime and CoreMark is within noise.
`regvm-gc/README.md` has the four conditions and the results.

## Results

Measured on one Apple-silicon Mac in one session, .NET 8, tiered compilation off for the probes.

| Measurement | Result |
|---|---|
| Switch dispatch, predictable opcodes | 1.25 ns |
| Tail-call dispatch, predictable opcodes | 0.65–1.25 ns |
| Function-pointer call loop | 1.75–2.4 ns |
| Virtual call | 2.0 ns |
| Any technique, unpredictable opcodes | 5–7 ns |
| CoreMark stack instructions per iteration | 803,845 (743,142 without `block`/`loop`/`end`/`nop`) |
| CoreMark register ops per iteration | 311,401 predicted, about 312,000 executed |
| Register VM, switch loop | 1,900–2,060 iter/s (JIT), 2,015 (NativeAOT) |
| Register VM, tail-threaded | 2,170–2,450 iter/s (JIT), 2,638 (NativeAOT) |
| `Wacs.Core` 0.16.14 on the same module | 209 polymorphic, 369 `--switch`, 396 `--switch --super` |

# Hardware SIMD in the interpreter

Vector instructions in `Wacs.Core` compute lane by lane, and `Vector128<T>` could replace most bodies with one
machine instruction. This probe measures whether that makes a SIMD workload faster, against the pass conditions of
topic C in `docs/runtime-followups-plan.md`.

**Verdict: drop.** `Vector128` bodies for the eight most frequent vector instructions leave the workload's time
unchanged on CoreCLR (0.95× to 1.00×) and reach 1.5× in one NativeAOT cell of the four that run SIMD on the switch
runtime. Arithmetic is not where the time goes, and neither is allocation.

**What the time goes to instead:** on the switch runtime, the generated function that dispatches every `0xFD`
instruction has a 20 KB stack frame and clears it on each call. That is a separate change from this topic, and the
larger one: the same module built without SIMD runs 3.0 to 4.6 times faster on the register interpreter than the SIMD
build does in its fastest configuration.

## Workload

`kernels.c` holds two kernels written as plain loops, which clang vectorizes with `-msimd128`:

| Kernel | Work per iteration |
|---|---|
| `blend` | Alpha-blends one 16,384-pixel RGBA image over another, 8 bits a channel |
| `fir` | A 16-tap FIR filter over 4,096 single-precision samples |

`run(n)` applies both `n` times and returns a checksum. `build-modules.sh` builds the file twice:
`kernels-simd.wasm` with `-msimd128` and `kernels-scalar.wasm` without, so the SIMD module has a scalar reference.
The host times the call, where the plan suggested a self-timed module; the work per run is fixed either way.

## Profile

`Wacs.OpProfile`, 20 iterations: the SIMD module executes 11,978,476 instructions and the scalar module
55,698,088. Vector instructions are 27% of the SIMD module's count:

| Instruction | Count | Share |
|---|---:|---:|
| `v128.load` | 819,200 | 6.84% |
| `v128.store` | 430,084 | 3.59% |
| `i16x8.add` | 327,680 | 2.74% |
| `i16x8.mul` | 327,680 | 2.74% |
| `f32x4.add` | 327,680 | 2.74% |
| `f32x4.mul` | 327,680 | 2.74% |
| `i16x8.extend_low_i8x16_u` | 163,840 | 1.37% |
| `i16x8.extend_high_i8x16_u` | 163,840 | 1.37% |
| `i16x8.shr_u` | 163,840 | 1.37% |
| `v128.const` | 84,484 | 0.71% |
| `i8x16.narrow_i16x8_u` | 81,920 | 0.68% |

The profiler counts instructions and does not time them. Time comes from the whole-run figures below and from
`sample`, the macOS sampling profiler, attached to a running process.

**Allocation is a small share.** Every vector pushed on the operand stack allocates a 32-byte `VecRef`: 85.1 MiB
over 20 iterations, 4.25 MiB and about 139,000 objects an iteration, collected in 10 Gen0 collections. The runtime's
allocation helper is on top of the stack in 28 of 746 main-thread samples on the polymorphic interpreter (3.8%) and
25 of 3,009 on the switch runtime (0.8%). The plan redirects to vector storage when allocation is over half the
time, so that branch does not apply.

**The switch runtime clears a 20 KB frame per vector instruction.** 78% of the switch runtime's main-thread
samples are in one short run of addresses at the start of a jitted function. The JIT's listing of
`GeneratedDispatcher.DispatchFD` (Tier 1) shows what sits there: a prologue that reserves `5 << 12` bytes and
zeroes 20,328 of them in a loop. `DispatchFD` holds the bodies of 115 handlers that the generator copies into it,
with 223 `V128` locals between them, and each gets its own stack slot. A vector instruction on the polymorphic
interpreter is a call to a small method and pays none of this, which is why it is 2.6 times faster than the switch
runtime on this module and 12 times faster under NativeAOT.

Two things were tried against the frame and neither moved it: `[SkipLocalsInit]` on the dispatch function (time
unchanged), and calling the 17 handlers named `Execute*` in place of copying them (the frame stayed at 20 KB).

## The prototype

`intrinsics.patch` and `V128Intrinsics.cs` give `Vector128` bodies, under `#if NET8_0_OR_GREATER`, to the eight
instructions in the table that compute: `i16x8.add`, `i16x8.mul`, `f32x4.add`, `f32x4.mul`, both `extend`
instructions, `i16x8.shr_u` and `i8x16.narrow_i16x8_u`. `v128.load`, `v128.store` and `v128.const` are already
16-byte copies. The checksum is the same on both builds, both modules and every mode.

## Results

Medians of three runs of `run(20)`, the two builds taking turns, on one arm64 Mac with .NET 8. The register
interpreter excludes functions that use SIMD, so `regvm` on the SIMD module is the switch runtime again.

| Module | Runtime | Mode | base ms | intrinsics ms | Speedup |
|---|---|---|---:|---:|---:|
| `simd` | jit | poly | 264 | 264 | 1.00× |
| `simd` | jit | switch | 689 | 701 | 0.98× |
| `simd` | jit | switch-super | 682 | 715 | 0.95× |
| `simd` | jit | regvm | 674 | 710 | 0.95× |
| `simd` | aot | poly | 119 | 115 | 1.03× |
| `simd` | aot | switch | 1,471 | 1,029 | 1.43× |
| `simd` | aot | switch-super | 1,483 | 986 | 1.50× |
| `simd` | aot | regvm | 1,522 | 1,075 | 1.42× |
| `scalar` | jit | poly | 497 | 488 | 1.02× |
| `scalar` | jit | switch | 272 | 275 | 0.99× |
| `scalar` | jit | switch-super | 311 | 309 | 1.01× |
| `scalar` | jit | regvm | 57 | 58 | 0.98× |
| `scalar` | aot | poly | 362 | 378 | 0.96× |
| `scalar` | aot | switch | 201 | 201 | 1.00× |
| `scalar` | aot | switch-super | 168 | 174 | 0.97× |
| `scalar` | aot | regvm | 38 | 38 | 1.00× |

The NativeAOT gain on the switch runtime is not explained by this probe. The likely cause is that eight shorter
bodies shrink the dispatch function's frame there; its frame under NativeAOT was not inspected.

## Check against the outcome table

| Outcome | Condition | Result |
|---|---|---|
| Pass | The workload runs 1.5× faster or more on `net8.0` | No: 0.95× to 1.03× in five of the eight SIMD cells, 1.42× to 1.50× in the three NativeAOT switch cells |
| Redirect | Allocation dominates and a side array gives 1.5× or more | Not applicable: allocation is 1% to 4% of samples, so no side array was prototyped |
| Drop | Under 1.5× either way | Yes |

## What the measurements point to

- **The dispatch function's frame.** Removing the frame clear would take the switch runtime's SIMD time toward the
  polymorphic interpreter's: 689 → about 264 ms on CoreCLR and 1,471 → about 119 ms under NativeAOT, if the two
  then cost the same per instruction. Intrinsics can be measured again after that, with the arithmetic visible.
- **Other prefixed instructions share the design.** GC (`0xFB`) and the `0xFC` group have dispatch functions built
  the same way. Their frames were not measured here.
- **A scalar build is the fast path for SIMD-capable source.** `kernels-scalar.wasm` on the register interpreter
  takes 57 ms on CoreCLR and 38 ms under NativeAOT, against 264 ms and 115 ms for the best SIMD configuration.

## Reproduce

```bash
./build-modules.sh
```

```bash
./build.sh /tmp/hardware-simd
```

```bash
./run.sh /tmp/hardware-simd 3
```

The frame listing comes from the JIT, with `SimdHost` standing for
`dotnet /tmp/hardware-simd/base/Wacs.Bench/SimdHost/bin/Release/net8.0/SimdHost.dll`:

```bash
DOTNET_JitDisasm=DispatchFD DOTNET_JitStdOutFile=/tmp/hardware-simd/fd.txt SimdHost switch kernels-simd.wasm run 20
```

`build.sh` exports the sources of the commit it is run from, so the checkout's `Wacs.Core` is not modified. Nothing
else should be running while `run.sh` runs.

# Packed storage for GC arrays

WebAssembly GC programs keep strings and buffers in `(array (mut i8))` and `(array (mut i16))`. WACS stores every
element as a `Value`, which is 32 bytes on a 64-bit runtime and holds an object reference, so a byte array costs 32
times its length and the .NET collector scans all of it. This probe measures a `StoreArray` that stores scalar
elements at their own width, against the pass conditions of topic B in `docs/runtime-followups-plan.md`.

**Verdict: pass on the measurements; the code-quality conditions are the reviewer's call.** Throughput on the
workload is 8% to 16% better, allocation falls from 1,259 MiB to 727 MiB and the peak heap from 336 MiB to 207 MiB.
No array microbenchmark moves by more than its control does.

## The prototype

`StoreArray.cs` replaces `Wacs.Core/Wacs.Core/Runtime/GC/StoreArray.cs`. It keeps one CLR array per object, typed by
the element's storage type, and a `Kind` byte that names the type:

| Element | Backing array | Bytes per element, base → packed |
|---|---|---:|
| `i8` | `byte[]` | 32 → 1 |
| `i16` | `short[]` | 32 → 2 |
| `i32`, `f32` | `int[]`, `float[]` | 32 → 4 |
| `i64`, `f64` | `long[]`, `double[]` | 32 → 8 |
| `v128` | `V128[]` | 32 plus a boxed vector → 16 |
| any reference | `Value[]` | 32 → 32 |

Reference elements stay as `Value` because a `Value` carries the reference's type and null state, which `ref.test`
and `ref.cast` read. Every public member of the type keeps its signature. Three members are added: `GetInt32(index,
PackedExt)` for `array.get_s` and `array.get_u`, and `ToUtf16String` and `SetUtf16` for the JS string builtins.

`readers.patch` is the whole change outside the storage type: 6 lines added and 47 removed across `Array.cs`,
`ArrayExtraHandlers.cs` and `JsStringBuiltins.cs`. Structs are not prototyped; the plan takes arrays first.

## Workload

No GC toolchain is installed, so the workload is hand-written WAT (`workload.wat`, built with `wasm-tools parse`).
Its `run` export calls four parts:

| Part | What it does | Storage it exercises |
|---|---|---|
| `strings` | Appends 300,000 numbers to one string through a doubling buffer, then widens it | `i8` and `i16` arrays, `array.copy`, `array.new_data`, `array.init_data` |
| `sieve` | Marks composites below 4,000,000 | one 4 MB `i8` array |
| `refs` | Sorts 60,000 short strings held in an array of references | reference array, many small `i8` arrays |
| `tree` | Builds one tree of depth 18 and 40 of depth 14 | structs only, unchanged by the prototype |

`micro.wat` holds the microbenchmarks: 10,000 passes of get and set over 1,024 elements of an `i8`, an `i32` and a
reference array, and the same number of `struct.get`/`struct.set` pairs. `struct_field` touches no code the
prototype changes, so it is the control for what a rebuild alone moves.

The register interpreter does not compile GC instructions, so the measurements cover the polymorphic interpreter
(`poly`) and the switch runtime (`switch`).

## Profile

`Wacs.OpProfile` on `workload.wasm` counts 641,648,061 instructions. Array instructions are 7.6% of them and struct
instructions 1.6%:

| Instruction | Count | Share |
|---|---:|---:|
| `array.get_u` | 21,299,812 | 3.32% |
| `array.set` | 17,154,501 | 2.67% |
| `struct.get` | 8,054,941 | 1.26% |
| `array.len` | 4,926,612 | 0.77% |
| `array.get_s` | 2,663,890 | 0.42% |
| `array.get` | 1,904,069 | 0.30% |
| `struct.new` | 1,834,968 | 0.29% |
| `struct.set` | 637,518 | 0.10% |
| `array.copy` | 637,518 | 0.10% |
| `array.new_default` | 397,521 | 0.06% |
| `array.new_data` | 300,001 | 0.05% |
| `array.init_data` | 37,500 | 0.01% |

The profiler counts instructions and does not time them. Allocation by part is in the second results table: array
storage is 614 MiB of the baseline's 1,259 MiB, and struct storage (the `tree` part) is the other 644 MiB.

## Results

Medians of three runs per cell, the two builds taking turns, on one arm64 Mac with .NET 8. `Spread` is the larger of
the two builds' (max − min) / median for that cell.

| Case | Runtime | Mode | base ms | packed ms | Change | Spread |
|---|---|---|---:|---:|---:|---:|
| `strings` | jit | poly | 1,827 | 1,531 | -16.2% | 5.1% |
| `strings` | jit | switch | 2,052 | 1,862 | -9.3% | 13.2% |
| `strings` | aot | poly | 1,827 | 1,650 | -9.7% | 5.1% |
| `strings` | aot | switch | 1,556 | 1,419 | -8.8% | 2.2% |
| `sieve` | jit | poly | 1,991 | 1,280 | -35.7% | 10.0% |
| `sieve` | jit | switch | 1,832 | 1,355 | -26.0% | 8.0% |
| `sieve` | aot | poly | 2,010 | 1,301 | -35.3% | 4.4% |
| `sieve` | aot | switch | 1,600 | 915 | -42.8% | 5.6% |
| `refs` | jit | poly | 1,163 | 1,132 | -2.7% | 2.6% |
| `refs` | jit | switch | 1,399 | 1,331 | -4.9% | 13.6% |
| `refs` | aot | poly | 1,162 | 1,103 | -5.1% | 8.9% |
| `refs` | aot | switch | 1,087 | 974 | -10.4% | 1.7% |
| `tree` | jit | poly | 1,164 | 1,168 | +0.3% | 11.6% |
| `tree` | jit | switch | 1,650 | 1,644 | -0.4% | 2.2% |
| `tree` | aot | poly | 1,109 | 1,093 | -1.4% | 2.9% |
| `tree` | aot | switch | 1,441 | 1,442 | +0.1% | 1.7% |
| `run` | jit | poly | 5,652 | 4,750 | -16.0% | 8.8% |
| `run` | jit | switch | 7,045 | 6,063 | -13.9% | 4.1% |
| `run` | aot | poly | 6,074 | 5,459 | -10.1% | 4.1% |
| `run` | aot | switch | 5,775 | 5,304 | -8.2% | 1.5% |
| `array_i8` | jit | poly | 1,305 | 1,330 | +1.9% | 1.2% |
| `array_i8` | jit | switch | 1,759 | 1,718 | -2.3% | 15.1% |
| `array_i8` | aot | poly | 1,868 | 1,712 | -8.4% | 9.3% |
| `array_i8` | aot | switch | 1,075 | 1,020 | -5.1% | 1.9% |
| `array_i32` | jit | poly | 1,314 | 1,321 | +0.5% | 1.8% |
| `array_i32` | jit | switch | 1,707 | 1,664 | -2.5% | 20.9% |
| `array_i32` | aot | poly | 1,726 | 1,691 | -2.0% | 10.3% |
| `array_i32` | aot | switch | 1,115 | 1,019 | -8.6% | 1.0% |
| `array_ref` | jit | poly | 947 | 961 | +1.5% | 2.3% |
| `array_ref` | jit | switch | 1,706 | 1,668 | -2.2% | 26.3% |
| `array_ref` | aot | poly | 1,216 | 1,219 | +0.2% | 11.6% |
| `array_ref` | aot | switch | 998 | 942 | -5.6% | 1.5% |
| `struct_field` | jit | poly | 1,719 | 1,763 | +2.6% | 1.6% |
| `struct_field` | jit | switch | 4,566 | 4,744 | +3.9% | 10.4% |
| `struct_field` | aot | poly | 1,742 | 1,822 | +4.6% | 8.9% |
| `struct_field` | aot | switch | 2,048 | 2,004 | -2.1% | 1.0% |

The collector's view is the same on every runtime and mode to within a megabyte, so it is shown once, for CoreCLR on
the polymorphic interpreter (base → packed):

| Case | Allocated MiB | Gen0 | Gen2 | Peak heap MiB | Peak working set MiB |
|---|---:|---:|---:|---:|---:|
| `strings` | 472.1 → 71.7 | 20 → 7 | 3 → 2 | 213.9 → 14.9 | 317 → 72 |
| `sieve` | 122.1 → 3.8 | 0 → 0 | 0 → 0 | 123.1 → 4.8 | 176 → 57 |
| `refs` | 20.3 → 7.3 | 2 → 0 | 1 → 0 | 35.5 → 8.4 | 72 → 60 |
| `tree` | 644.0 → 644.0 | 85 → 84 | 7 → 6 | 204.5 → 202.0 | 160 → 159 |
| `run` | 1,258.5 → 726.9 | 110 → 94 | 12 → 10 | 335.9 → 206.7 | 392 → 162 |
| `array_i8` | 0.0 → 0.0 | 0 → 0 | 0 → 0 | 1.0 → 0.9 | 52 → 52 |
| `array_i32` | 0.0 → 0.0 | 0 → 0 | 0 → 0 | 1.0 → 1.0 | 52 → 52 |
| `array_ref` | 0.3 → 0.3 | 0 → 0 | 0 → 0 | 1.3 → 1.3 | 52 → 52 |
| `struct_field` | 0.0 → 0.0 | 0 → 0 | 0 → 0 | 0.9 → 0.9 | 52 → 52 |

Every case returns the same checksum on both builds, both interpreters and both runtimes.

The computed figures agree with the measured ones. `sieve` allocates one array of 4,000,000 `i8`: 4,000,000 × 32
bytes is 122.1 MiB in the baseline and 3.8 MiB packed, which is what the collector reports.

## Check against the outcome table

| Condition | Result |
|---|---|
| Throughput within noise or better on the workload | Better: `run` is 8.2% to 16.0% faster in the four cells, and `tree`, which the prototype does not touch, is within 1.4% |
| Allocated bytes within noise or better | Better: 1,258.5 → 726.9 MiB on `run` |
| Peak heap within noise or better | Better: 335.9 → 206.7 MiB on `run`; peak working set 392 → 162 MiB |
| `array.get` microbenchmark not measurably worse | The three array cases range from −8.6% to +1.9%. The control, `struct_field`, ranges from −2.1% to +4.6% with no code change, so +1.9% is inside what a rebuild moves |
| `struct.get` microbenchmark not measurably worse | Not applicable to an array-only prototype; it is the control above |

Code-quality conditions, with the evidence for each:

| Condition | Evidence |
|---|---|
| Width and signedness decided in one place per type; instruction bodies do not mask or extend | `StoreArray`'s constructor picks the `Kind`; `GetInt32` is the only sign or zero extension. `readers.patch` removes the three `switch` blocks that masked in `Array.cs` and `ArrayExtraHandlers.cs` |
| `array.new_data`, `array.init_data`, `array.copy` and `array.fill` on scalar arrays are span operations | `Init` is one `CopyTo` onto the backing array's bytes, `Copy` is `Array.Copy`, `Fill` is `Span<T>.Fill` |
| Instruction files no longer than today, taken together | `Array.cs` 1,181 → 1,166 lines, `ArrayExtraHandlers.cs` 220 → 204, `JsStringBuiltins.cs` 336 → 326. `StoreArray.cs` itself goes from 173 lines to 226 |
| No new `unsafe` block outside the storage types | None anywhere. `StoreArray` uses `Unsafe.As` to view its one array field as the type `Kind` names, and `MemoryMarshal` for the byte copies |

## What an implementation has to settle

- **Byte order.** `Init` copies data-segment bytes straight onto the backing array, which is correct on a
  little-endian host. The baseline's `BitConverter` calls make the same assumption.
- **`v128` reads allocate.** A `Value` holds a vector in a heap box, so reading a `v128` element creates one. The
  baseline shares the box that was stored. No workload here has `v128` arrays.
- **Small arrays.** A 7-byte string is two objects, a `StoreArray` and its `byte[]`: about 64 bytes by the object
  layouts, against about 288 in the baseline. One object per array would save a further header and pointer.

## Checks

- `Spec.Test` on a copy of the repository with the prototype applied: 1,280 passed, 0 failed, 2 skipped.
- `readers.patch` and `StoreArray.cs` applied to a fresh export of the sources reproduce the measured build.

## Found while building the workload

`ref.as_non_null` validates as returning its operand's type unchanged, nullable included
(`Instructions/Reference/Reference.cs`, `InstRefAsNonNull.Validate`). A module that passes `wasm-tools validate`
and uses the instruction to produce a `(ref $t)` fails WACS validation, so `workload.wat` declares every reference
type nullable.

## Reproduce

```bash
wasm-tools parse workload.wat -o workload.wasm
```

```bash
wasm-tools parse micro.wat -o micro.wasm
```

```bash
./build.sh /tmp/packed-gc
```

```bash
./run.sh /tmp/packed-gc 3
```

```bash
python3 medians.py /tmp/packed-gc/results.tsv
```

`build.sh` exports the sources of the commit it is run from, so the checkout's `Wacs.Core` is not modified. Nothing
else should be running while `run.sh` runs.

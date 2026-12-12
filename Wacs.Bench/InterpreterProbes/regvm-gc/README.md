# Probe: GC code in the register interpreter

The register interpreter compiles a function only if every value in it is numeric, so a
module that uses WebAssembly GC runs on the switch runtime. This probe asks what it costs
to compile reference-typed code to register code, under four conditions the maintainer
set before it started:

1. an independent verifier checks the emitted register code;
2. the numeric handlers' machine code is identical with and without the change;
3. CoreMark is within noise;
4. the GC workload (`workload.wat`, shared with the packed-storage probe) runs at least
   1.5× faster than on the switch runtime.

`docs/runtime-followups-plan.md` does not list this work as a topic. The probe follows
that plan's probe rules: `Wacs.Core` in the checkout is unchanged, and the prototype is
`regvm-gc.patch`, applied to an export of the sources by `build.sh`.

## Verdict

**Pass on conditions 1, 3 and 4. Condition 2 holds for instruction sequences and fails
byte for byte**; whether that is enough is the maintainer's decision.

| Condition | Result |
|---|---|
| Verifier | Present (`RegVerifier.cs`, 355 lines). It rejected two of three deliberately faulty compilers; the third fault emitted no wrong code on the test inputs. |
| Numeric handlers | Tail-threaded: 20 of 29 jitted handlers identical; 9 differ in one field displacement, same instruction count. `RunSwitch` gains 11 instructions in its default case. `Cold` is identical. |
| CoreMark | 0.995 to 1.011 of the base score across both dispatchers and both runtimes. |
| GC workload | 5.8× (NativeAOT) and 6.1× (CoreCLR) faster than the switch runtime on the whole workload; the slowest case is 3.8×. |

## Design

A reference in WACS is a `Value` (type tag, pointer word, object). Registers are untagged
`ulong`s in unmanaged memory, which cannot hold an object the collector must see.

- **A parallel reference file.** `RegThread.Refs` is a `Value[]` indexed by the same slot
  number as the numeric file, so a slot has a numeric half and a reference half and the
  compiler's slot assignment is unchanged. The array is allocated when the first function
  that uses references compiles; it holds 2^18 slots of 32 bytes, 8 MiB. Bare `object`
  slots would halve that and would need the type tag and pointer word rebuilt at every
  boundary with the switch runtime.
- **Classes are fixed at compile time.** The compiler tracks, per abstract stack entry
  and per local, whether it is a number or a reference, and emits `Mov` or `MovRef`
  accordingly. No instruction tests a class at run time.
- **Reference ops are appended after the numeric ops**, so every existing op keeps its
  number. In the switch loop they run in one separate non-inlined function reached from
  the default case; in tail-threaded mode each has its own handler.
- **A frame clears its reference slots on return** (`ClearRefs` over the range of slots
  that ever held a reference), so a dead frame does not keep objects alive.
- **Covered:** `struct.new`, `struct.new_default`, `struct.get*`, `struct.set`,
  `array.new`, `array.new_default`, `array.new_data`, `array.get*`, `array.set`,
  `array.len`, `array.copy`, `array.init_data`, `ref.null`, `ref.is_null`, `select` on
  references, reference globals, and reference parameters, locals and results.
  A function using anything else stays on the switch runtime.

The patch is 1,101 added and 51 removed lines over ten files, two of them new
(`RegGc.cs`, `RegVerifier.cs`).

## The verifier

`RegVerifier.Verify` runs after a function is lowered and before it is installed. It
shares no state with the compiler: it reads the emitted words and a per-op shape table
(which operands an op reads and writes, in which file, and how control leaves it), and
runs a forward dataflow over a slot lattice of undefined, numeric, reference and mixed.
It rejects a read of a slot in the wrong class or undefined on some path, a global of
the wrong class, and an operand outside the frame. A rejected function stays on the
switch runtime.

Three faults were put into the compiler, one per build:

| Fault | Workload (16 functions) | `edge.wasm` (29 functions) | Results |
|---|---|---|---|
| A reference move emitted as a numeric `Mov` | 9 rejected | 16 rejected | correct |
| The frame cleared before a reference result is moved down | 3 rejected | 4 rejected | correct |
| A reference field read tracked as a number | 0 rejected | 0 rejected | correct |

The third fault produced no incorrect instruction on these inputs, so it shows a limit of
the test and says nothing about the verifier.

The verifier checks slots. It does not check that a `struct.get` form matches the field's
storage type; the compiler chooses the form from the module's validated type section.

## Numeric path

Machine code was compared on arm64 with tiered compilation off, on a module that uses no
reference.

- **Tail-threaded handlers:** of the 29 the JIT compiled, 20 are identical. Nine
  (`H_Load32`, `H_Load8U`, `H_Store8`, `H_Store32`, `H_Store64`, `H_Store64K`, `H_Call`,
  `H_Ret0`, `H_Ret1`) differ in the displacement of one `RegThread` field load, for
  example `ldr x0, [x22, #0x40]` against `[x22, #0x48]`. The instruction count and opcode
  sequence are the same. Declaring `Refs` last does not restore the offsets, because the
  CLR orders a class's fields itself.
- **`RunSwitch`:** 5,445 against 5,456 instructions, same frame size. The eleven are the
  default case's test for a reference op.
- **`Cold`:** identical.

CoreMark score, median of three, higher is better:

| Runtime | Dispatch | base | prototype | Ratio |
|---|---|---:|---:|---:|
| CoreCLR | `regvm` | 2,108 | 2,098 | 0.995 |
| CoreCLR | `regvm-tail` | 2,483 | 2,474 | 0.997 |
| NativeAOT | `regvm` | 2,087 | 2,110 | 1.011 |
| NativeAOT | `regvm-tail` | 2,772 | 2,765 | 0.998 |

## GC workload

Milliseconds, median of three; every build and mode returned the same result in all 264
runs. `regvm base` is the register interpreter without the patch, which runs these
functions on the switch runtime.

| Case | Runtime | poly | switch | regvm base | regvm | regvm-tail | regvm-tail vs switch |
|---|---|---:|---:|---:|---:|---:|---:|
| `run` | CoreCLR | 5,875 | 6,704 | 6,930 | 1,356 | 1,106 | 6.1× |
| `run` | NativeAOT | 6,104 | 5,652 | 5,603 | 1,238 | 969 | 5.8× |
| `refs 60000` | CoreCLR | 1,135 | 1,523 | 1,517 | 295 | 146 | 10.4× |
| `refs 60000` | NativeAOT | 1,241 | 1,076 | 1,078 | 171 | 122 | 8.8× |
| `sieve 4000000` | CoreCLR | 1,966 | 1,906 | 1,791 | 305 | 141 | 13.5× |
| `sieve 4000000` | NativeAOT | 2,033 | 1,576 | 1,573 | 187 | 131 | 12.0× |
| `strings 300000` | CoreCLR | 1,680 | 2,162 | 2,114 | 482 | 362 | 6.0× |
| `strings 300000` | NativeAOT | 1,805 | 1,539 | 1,544 | 378 | 292 | 5.3× |
| `tree 18 40` | CoreCLR | 1,160 | 1,695 | 1,583 | 525 | 434 | 3.9× |
| `tree 18 40` | NativeAOT | 1,083 | 1,454 | 1,362 | 428 | 381 | 3.8× |

On `run` under CoreCLR the prototype allocates 936.5 MiB against the switch runtime's
1,258.5 MiB, because `struct.new` fills the field array directly instead of through a
temporary stack. Peak heap is 347.9 MiB against 336.0 MiB; the difference is the
reference file.

## Correctness checks

- `Spec.Test` on the prototype, which includes the suite on both register dispatchers:
  1,280 passed, 0 failed, 2 skipped.
- `Wacs.Compilation.Test`, filter `Reg`: 46 passed once two tests are adjusted. They use
  `ref.null func` / `ref.is_null` to force a function onto the switch runtime, and the
  prototype compiles that sequence; the marker has to be an op the register compiler
  rejects, such as `ref.eq`.
- `edge.wat`: 16 value cases agree across the four interpreters and 5 trap cases trap on
  all four (reference parameters and results, references across calls to and from the
  switch runtime, early returns, null and bounds traps, references in globals, recursion).

## Limits of the prototype

- **Unwinding leaves reference slots set.** A trap that unwinds register frames skips
  their `ClearRefs`, so the objects stay reachable until the slots are reused.
- **A thread created before any reference code** has no reference file. A second
  `ExecContext` in that state needs the file allocated when it first runs such code.
- **The clear range is one interval per function** and can cover numeric slots, which
  costs time, not correctness.
- **Not covered:** casts and tests, `ref.eq`, `array.fill`, `array.new_fixed`,
  `array.new_elem`, `i31`, `call_ref`, function references, tables.
- **Not measured:** the verifier's share of compile time.

## Reproducing

```sh
./build.sh OUT_DIR             # base and prototype, CoreCLR and NativeAOT
./run.sh OUT_DIR numeric 3     # CoreMark
./run.sh OUT_DIR gc 3          # the GC workload
./medians.py OUT_DIR/results.tsv
```

Run nothing else on the machine while `run.sh` runs. `WACS_REG_TRACE=1` prints each
function's compile result and the verifier's reason for a rejection.

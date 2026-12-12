# Gas metering in the register interpreter

A host that runs untrusted modules needs a bound on execution, and the register interpreter has none. This probe
measures what a bound costs there, in three forms, against the pass conditions of topic A in
`docs/runtime-followups-plan.md`.

**Verdict: drop.** No form stays within 10% of unmetered throughput on both workloads. The cheapest form costs 7% to
11% on CoreMark and 12% to 20% on recursive `fib(35)`.

## The three forms

| Variant | Where the debit happens | Unit |
|---|---|---|
| `insn` | Before every register instruction: at the top of the switch loop, and at the top of each tail-threaded handler. | One per register instruction |
| `block` | In a `Gas` op that the compiler puts first in each basic block. | WebAssembly instructions lowered into the block |
| `fold` | In the instruction that ends the block (a branch, `br_table`, call or return), which carries the cost in its fourth operand field. A block that falls through into a label ends with a `Gas` op. | As `block` |

`insn` and `block` are the two forms the plan names. `fold` is a third: `block` pays a whole dispatch for each debit,
and `fold` shows what per-block metering costs without it.

A block starts at function entry, at every branch target, and after every branch or call. The switch loop keeps the
count in a local and writes it to the thread object around calls that leave register code; tail-threaded handlers
debit a field of the thread object, because a handler's only state is its four arguments.

`gas.patch` holds all three, selected by `-p:RegGas=INSN|BLOCK|FOLD`. `build.sh` applies it to a copy of the sources,
so `Wacs.Core` in the checkout is unchanged.

## Results

Medians of three runs in one session on an arm64 Mac, .NET 8.0.11 runtime, built from commit `972ff071`. The limit
is 10^15, which no run reaches. Percentages are throughput lost against the unpatched build.

**CoreMark, iterations per second** (`Wacs.Bench/coremark/coremark-minimal.wasm`):

| Runtime | Dispatch | Unmetered | `insn` | `block` | `fold` |
|---|---|---:|---:|---:|---:|
| CoreCLR | Switch | 2,093 | 1,777 (15.1%) | 1,671 (20.2%) | 1,950 (6.8%) |
| CoreCLR | Tail-threaded | 2,457 | 1,735 (29.4%) | 2,002 (18.5%) | 2,234 (9.0%) |
| NativeAOT | Switch | 2,092 | 1,786 (14.6%) | 1,659 (20.7%) | 1,945 (7.0%) |
| NativeAOT | Tail-threaded | 2,771 | 1,757 (36.6%) | 2,254 (18.7%) | 2,471 (10.8%) |

**Recursive `fib(35)`, milliseconds** (`fib-rec` in `Wacs.Bench/Wacs.Bench/fib.wasm`):

| Runtime | Dispatch | Unmetered | `insn` | `block` | `fold` |
|---|---|---:|---:|---:|---:|
| CoreCLR | Switch | 372 | 443 (16.0%) | 570 (34.7%) | 457 (18.6%) |
| CoreCLR | Tail-threaded | 347 | 403 (13.9%) | 532 (34.8%) | 403 (13.9%) |
| NativeAOT | Switch | 347 | 421 (17.6%) | 540 (35.7%) | 432 (19.7%) |
| NativeAOT | Tail-threaded | 344 | 388 (11.3%) | 479 (28.2%) | 389 (11.6%) |

The three runs of a cell span under 5% of its median, except tail-threaded `block` on CoreCLR `fib` (10%). Every
difference the verdict rests on is larger.

## Against the plan's outcome table

| Outcome | Condition | Result |
|---|---|---|
| Pass | Per-block costs 5% or less, and at least 5 points less than per-instruction | Not met. The best per-block cell is 6.8%. |
| Simple form wins | Per-instruction costs 5% or less | Not met. The best per-instruction cell is 11.3%. |
| Drop | Neither form stays within 10% | Met. `fib` is over 10% in every cell of every form, and `block` is over 18% in every cell. |

`fold` stays within 10% on CoreMark in three cells of four, which is the nearest any form comes.

## Why blocks buy little

Blocks in register code are short, so a debit per block is not much rarer than a debit per instruction.

- **CoreMark.** `Wacs.OpProfile` on `coremark-wasi.wasm` (501.8 million instructions on the polymorphic interpreter)
  puts `br_if` at 7.26% of executed instructions, `br` at 0.90%, `br_table` at 0.77%, `call` at 0.22% and `return`
  at 0.02%: one block-ending instruction in eleven. Register code executes 2.6× fewer instructions than that
  (12.40 billion register instructions for 32.06 billion WebAssembly instructions in one `coremark-minimal` run), so
  a block is about four register instructions.
- **`fib`.** One run executes 164.2 million register instructions over 29.9 million calls, 5.5 per call, and each
  call passes a compare-and-branch, up to two calls and a return. A block is about two register instructions, and
  `fold` costs what `insn` costs.

A `Gas` op is a full dispatch, and a dispatch is what the register interpreter exists to remove. On `fib`, `block`
adds one dispatch to every two and costs twice what `insn` does.

The profile rule's 5% floor does not apply here: metering is absent from the unmetered profile, and the register
interpreter allocates nothing while it runs.

## What an implementation would have to solve

These were observed while building the variants and bear on any later attempt.

- **The count in the switch loop is stale when an exception leaves it.** The local is written back only around calls
  out and on return, so a trap refunds the gas spent since the last write. A real implementation needs the write on
  the exception path too.
- **`fold` debits on leaving a block, `block` on entering it.** A trap inside a block is undercounted by `fold` and
  overcounted by `block`, each by at most one block. Both forms report the same totals on a run that completes
  (328,467,729 for `fib(35)`).
- **Untested: the count in an argument register for tail-threaded dispatch.** A fifth handler argument would replace
  the load and store of a field with a register subtraction. It changes every handler's signature, it helps
  tail-threaded dispatch only, and Windows x64 passes a fifth argument on the stack.

## Reproduce

```bash
sh build.sh OUT_DIR          # four source copies, CoreCLR build and NativeAOT publish of each
sh run.sh OUT_DIR            # three rounds; appends to OUT_DIR/results.tsv
python3 medians.py OUT_DIR/results.tsv
```

`OUT_DIR` is a new directory outside the repository. `BASE=<commit>` selects the commit `build.sh` exports, and
`RID` the NativeAOT target (default `osx-arm64`).

A patched build reads two environment variables:

| Variable | Effect |
|---|---|
| `WACS_PROBE_GAS=N` | The limit. Unset, the limit is `long.MaxValue`. |
| `WACS_PROBE_GAS_LOG=1` | Prints the gas used when the outermost register frame returns. |

With `WACS_PROBE_GAS=1000000`, `fib(35)` stops with `InsufficientGasException` in all three variants and both
dispatch modes.

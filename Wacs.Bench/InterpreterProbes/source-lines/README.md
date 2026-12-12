# Source lines in trap stack traces

A trap in a module compiled from C or Rust reports a function and a byte offset. With the module's DWARF line table
the same frame can report `trap.c:14`. This probe sizes that work for topic D of `docs/runtime-followups-plan.md`.
The topic has no drop rule, so the result is a list of what exists and what is missing.

**Result: the DWARF reader is the small part.** A 240-line prototype matches `llvm-dwarfdump` row for row and parses
a 1.4 MiB line table in 4 ms. The larger part is in the runtime: only the polymorphic interpreter attaches frames to
a trap, only its top frame has a byte offset, and that offset is wrong for modules a linker has produced.

## What the probe built

| File | Purpose |
|---|---|
| `trap.c` | Divides by zero at line 14, three calls deep |
| `trap-O0.wasm`, `trap-O2.wasm` | `trap.c` with DWARF 4 at `-O0` and `-O2` |
| `trap-O2-v5.wasm` | `trap.c` with DWARF 5 at `-O2` |
| `expected/*.txt` | The dumper's `--debug-line` output for each module |
| `gen-large.py` | Writes the C source of the size measurement's module (12,000 functions) |
| `host/DwarfLines.cs` | Prototype reader for the line-number program, DWARF 2 to 5 |
| `host/Program.cs` | Prints the reader's rows, times it, and runs a module to a trap on each interpreter |
| `compare.py` | Compares the reader's rows with the dumper's |

The large module is 7.1 MB with its debug sections and is built by `build.sh` rather than checked in.

## 1. The expected table

Apple clang 21 writes DWARF 4 by default and DWARF 5 with `-gdwarf-5`. The line `return scaled / divisor;` is line
14 of `trap.c`, and the dumper lists the division at column 19 in both builds:

| Module | Row for the division |
|---|---|
| `trap-O0.wasm` | `0x13c  14  19` |
| `trap-O2.wasm`, `trap-O2-v5.wasm` | `0x76  14  19  is_stmt` |

The prototype reader's output is identical to the dumper's on every module:

| Module | DWARF | Rows | Match |
|---|---:|---:|---|
| `trap-O0.wasm` | 4 | 41 | identical |
| `trap-O2.wasm` | 4 | 25 | identical |
| `trap-O2-v5.wasm` | 5 | 25 | identical |
| `large.wasm` | 4 | 265,870 | identical |

A row is compared on address, line, column, file name, `is_stmt` and `end_sequence`. The DWARF 5 module keeps its
file names inline; no module here uses `.debug_line_str`, so the reader's `DW_FORM_line_strp` path is unexercised.

## 2. Addresses and WACS's byte offsets

A DWARF address in a WebAssembly module is an offset into the code section's payload, which starts at the function
count. In `trap-O0.wasm` the payload starts at file offset `0x47` and the division is at file offset `0x183`, which
is address `0x13c`, the dumper's row.

WACS reports an offset relative to the function's first instruction: `i32.div_s @+0x2c` for that trap. The
conversion is

    address = (file offset of the function's first instruction − file offset of the code payload) + instruction offset

and two of its three terms are missing or wrong:

- **The function's position is not kept.** `CodeSection` reads each body's position to check its size and discards
  it. An implementation records one offset per function.
- **The instruction offset is recomputed, and comes out short.** `ByteOffsetWalker` finds an instruction's offset
  by writing the body again and counting bytes, with the shortest encoding of each immediate. `wasm-ld` writes
  relocated immediates (call targets, `__stack_pointer`, data addresses) as padded five-byte LEB128, so every one of
  them before the instruction makes the recomputed offset four bytes short. In `trap-O0.wasm` the division is
  `0x30` bytes into its function and WACS reports `0x2c`: one padded `global.get` precedes it. `trap-O2.wasm` has no
  padded immediate before the division and reports the correct `0x7`.

The second point means the offset has to come from the parser, which is the only place that sees the bytes as
written. Either each instruction's offset is recorded while a debug option is on, or the body's bytes are kept and
walked again by decoding.

## 3. Which interpreters carry a byte offset

`run(5)` on each interpreter, both optimization levels:

| Interpreter | Frames on the trap | Byte offset |
|---|---|---|
| Polymorphic | 3 | Top frame only; caller frames print `resume@N`, a linker address |
| Switch runtime | none (`WasmFrames` is null) | none |
| Register, switch dispatch | none | none |
| Register, tail-threaded | none | none |

The polymorphic trace for `trap-O2.wasm`:

    at func@2 (i32.div_s @+0x7)
    at func@1 (resume@1)
    at $_.run

So three things are part of the implementation before any line can print outside the polymorphic top frame:

- caller frames resolve their call instruction, so the frame for `accumulate` can report line 23;
- the switch runtime captures frames on a trap;
- the register interpreter captures frames on a trap, and maps a register instruction back to the WebAssembly
  instruction it was compiled from.

## 4. Cost of the table

`large.wasm`: 12,001 functions, a 1.47 MiB code section and a 1.37 MiB `.debug_line`.

| Measure | Value |
|---|---:|
| Rows | 265,870 |
| Parse time, best of 10 on CoreCLR | 4.0 ms |
| Retained by the table | 4.39 MB (16 bytes a row) |
| `.debug_line` bytes kept until first use | 1,438,298 |
| `.debug_str` bytes | 73,132 |

A row holds an address, a line, a column, a file index and two flags. Dropping the column's upper bits and the
padding brings a row to 12 bytes, and keeping only rows where the line changes would shrink the table further.

## What the implementation consists of

| Piece | Size | Notes |
|---|---|---|
| Line-number program reader | Small: the prototype is 240 lines | Needs bounds checks that turn malformed input into "no line information", and a sorted table with a lookup that respects sequence ends |
| Parse option retaining `.debug_line`, `.debug_line_str`, `.debug_str` | Small | `Module.cs` already handles three custom sections behind options |
| Function positions and written instruction offsets | Medium | Section 2; touches the binary parser |
| Call-site resolution for caller frames | Medium | Section 3; the lookup uses the call instruction, not the return address |
| Frames on the switch runtime | Medium | Section 3 |
| Frames on the register interpreter | Medium to large | Section 3; needs a register-to-WebAssembly instruction map |
| `FormatVerbose` and the `wacs run` flag | Small | |

Not examined: how `wasm-ld` marks the line sequences of functions it removed, and Rust or Zig output.

## Reproduce

```bash
./build.sh /tmp/source-lines
```

`build.sh` needs `clang` with the wasm32 target, `wasm-ld` and `llvm-dwarfdump` (Apple's `dwarfdump` is the same
tool). The host is built in an exported copy of the sources, where its project reference resolves:

```bash
git archive HEAD Directory.Build.props global.json Wacs.Core/Wacs.Core Wacs.Core/Wacs.Compilation | tar -x -C /tmp/source-lines
```

```bash
mkdir -p /tmp/source-lines/Wacs.Bench/LineHost && cp host/* /tmp/source-lines/Wacs.Bench/LineHost/
```

```bash
dotnet build /tmp/source-lines/Wacs.Bench/LineHost -c Release
```

With `LineHost` standing for `dotnet /tmp/source-lines/Wacs.Bench/LineHost/bin/Release/net8.0/LineHost.dll`:

```bash
LineHost lines trap-O2.wasm > /tmp/source-lines/trap-O2.tsv && python3 compare.py expected/trap-O2.txt /tmp/source-lines/trap-O2.tsv
```

```bash
LineHost bench /tmp/source-lines/large.wasm
```

```bash
LineHost trap poly trap-O0.wasm run 5
```

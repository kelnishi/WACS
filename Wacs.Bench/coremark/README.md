# CoreMark benchmark modules

Every throughput figure in this repository's documentation comes from these builds of
[EEMBC CoreMark](https://github.com/eembc/coremark), so a native run, another WebAssembly runtime and each WACS mode
execute the same source built by the same compiler.

| File | What it is |
|---|---|
| `coremark-wasi.wasm` | WASI preview 1 command. Imports `clock_time_get` and `fd_write`, prints the CoreMark report. Runs under `wacs run`, wasmtime and wasm3. |
| `coremark-minimal.wasm` | Imports `env.clock_ms () -> i32`, exports `run () -> f32` (iterations per second). `Wacs.Bench/Wacs.InterpBench` hosts it, and can answer the clock from a counter so that every run does the same work. |
| `coremark-native` | Host executable from CoreMark's `posix` port. Built by `build.sh`, not tracked. |
| `port/` | The WebAssembly port: `core_portme.h` and `core_portme.c`, derived from CoreMark's `barebones` port. |
| `build.sh` | Builds all three. |

Both modules calibrate their own iteration count and run for at least ten seconds, as CoreMark's run rules require.

## Build

```bash
git clone https://github.com/eembc/coremark
Wacs.Bench/coremark/build.sh coremark
```

The script needs a clang that targets `wasm32` and a `wasm-ld`; it finds the `wasm-ld` that rustup installs if none is
on `PATH`. The modules are freestanding: the port supplies time, output, `memset` and `memcpy`, so no WASI sysroot is
involved, and CoreMark's five source files are compiled as published.

The tracked modules were built from CoreMark commit `1f483d5b8316753a742cbf5590caf5bd0a4e4777` with Apple clang
21.0.0 and LLD 22.1.2, at `-O3`.

## Run

```bash
./coremark-native
wacs run --register --register-dispatch tail coremark-wasi.wasm
wasmtime run coremark-wasi.wasm
wasm3 coremark-wasi.wasm
dotnet Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll regvm-tail coremark-minimal.wasm
```

A valid run ends with `Correct operation validated.`

## License

CoreMark is licensed under the Apache License 2.0 with EEMBC's acceptable-use terms; see `LICENSE.md` in the CoreMark
repository. The files in `port/` keep EEMBC's copyright notice and state how they differ from the originals. CoreMark
is a trademark of EEMBC, and a reported score must follow the run rules in CoreMark's `README.md`.

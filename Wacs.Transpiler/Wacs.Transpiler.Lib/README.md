# WACS.Transpiler.Lib

Programmatic API for WACS's ahead-of-time WebAssembly → .NET IL transpiler. Reference this
package when you want to drive transpilation, loading, and dispatch of saved
`.dll`s **from inside a host process** — Unity / Godot embedders, ASP.NET workers, custom
toolchains, build pipelines.

For one-shot CLI use (`wacs build app.wasm -o app.dll`), install
[`WACS.Cli`](https://www.nuget.org/packages/WACS.Cli) instead. This package is the
library API behind that CLI.

## Install

```bash
dotnet add package WACS.Transpiler.Lib
```

## Quick start — in-process transpile + run

JIT-capable hosts (desktop, server, `dotnet run`, Godot Mono) can transpile and execute
in one step using `Reflection.Emit`. Roughly **64×** the WACS interpreter on
compute-bound workloads (~17 500 vs ~270 iter/s on CoreMark, M3 Max).

```csharp
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Transpiler.AOT;

var runtime = new WasmRuntime();
runtime.BindHostFunction<Action<int>>(("env", "log"), v => Console.WriteLine(v));

using var fs = File.OpenRead("app.wasm");
var module = BinaryModuleParser.ParseWasm(fs);
var moduleInst = runtime.InstantiateModule(module);

var transpiler = new ModuleTranspiler("MyApp.Wasm", new TranspilerOptions
{
    Simd = SimdStrategy.HardwareIntrinsics,
});
var result = transpiler.Transpile(moduleInst, runtime, "WasmModule");

// result.ModuleClass is a fresh CLR Type. Construct + invoke through
// the generated IExports / IImports interfaces.
```

## Quick start — pre-compile + load (AOT-safe runtime)

For AOT-only targets that can't run `Reflection.Emit` (Unity IL2CPP, NativeAOT, iOS, Mono
AOT), pre-compile on a JIT host and ship the `.dll`:

```bash
# On the build machine:
wacs build app.wasm -o app.dll
```

Then load it at runtime via `TranspiledModuleLoader` — same throughput, no
`Reflection.Emit` dependency:

```csharp
using Wacs.Core.Runtime;
using Wacs.Transpiler.Hosting;

var runtime = new WasmRuntime();
runtime.BindHostFunction<Action<int>>(("env", "log"), v => Console.WriteLine(v));

var loader = new TranspiledModuleLoader();
var loaded = loader.Load("app.dll", runtime);
// loaded.Invoke / loaded.Exports give you the typed surface
```

## Component model

For component-mode wasm (the wasi-p2 / `.component.wasm` shape), pair this package with
[`WACS.ComponentModel`](https://www.nuget.org/packages/WACS.ComponentModel) and use
`ComponentTranspiler.TranspileSingleModule`:

```csharp
using Wacs.Transpiler.AOT.Component;

using var fs = File.OpenRead("app.component.wasm");
var result = ComponentTranspiler.TranspileSingleModule(
    fs,
    assemblyNamespace: "MyApp.Wasm",
    moduleName: "Module",
    options: new TranspilerOptions
    {
        // HostPackageResolver auto-built when null — walks HostPackages
        HostPackages = new[]
        {
            typeof(Wacs.WASI.Preview2.Cli.CliBindings).Assembly,
            typeof(Wacs.WASI.Preview2.DependencyInjection.WasiPreview2Bundle).Assembly,
        },
    },
    configureImports: rt =>
    {
        // Wire WASI Preview 2 + custom IBindable host packages
    });
```

For WASI Preview 2 host wiring, the natural pairing is
[`WACS.WASI.Preview2.DependencyInjection`](https://www.nuget.org/packages/WACS.WASI.Preview2.DependencyInjection)'s
`WasiPreview2RuntimeScope` — the same scope `wacs run --wasip2` uses internally.

## What's inside

- **`ModuleTranspiler`** — core wasm → CIL emitter. Walks parsed instruction stream,
  emits CIL into a `TypeBuilder`, runs `CilValidator` at emit time
- **`ComponentTranspiler`** — component-model variant; lifts/lowers canonical-ABI
  aggregates, integrates with `HostPackageResolver` for direct-link host imports
- **`TranspiledModuleLoader`** — load saved `.dll`s without `Reflection.Emit`. Suitable
  for AOT targets
- **`BindingLoader`** — `--bind` assembly resolution + `IBindable` activation
- **`HostPackageResolver`** — typed `[WitSource]` interface discovery + AppDomain
  fallback for impl-class lookups
- **Engine knobs** — `--simd {scalar | intrinsics | interpreter}`, `--no-tail-calls`,
  `--max-fn-size`, `--data-storage {compressed | raw | static}`,
  `EmissionTarget.{Auto | Standard | AotLinked}`

## Stack guards

Each transpiled function checks the remaining stack at entry and throws
`WasmRuntimeException` ("call stack exhausted") before the CLR's unrecoverable
`StackOverflowException` can fire. Small leaf functions carry no check: a body
of numeric, local, global, control and scalar memory instructions, with at most
64 parameters and locals, calls nothing, so it cannot extend a recursion, and
each of its callers checks the stack at its own entry. Set
`TranspilerOptions.ElideLeafStackGuards` to `false` to guard every function.

## Reusing scalar memory views

Hot loops that read or write several fields of each C struct in linear memory
spend most of their time finding the memory. The per-access scalar helpers look
up the memory instance and select its managed or native backing for every load
and store. The cache lets those accesses share one lookup while the backing is valid.

`TranspilerOptions.MemoryViews` defaults to `MemoryViewMode.Cached`
(`--memory-views cached`). The cache applies to scalar loads and stores in
modules with one defined, unshared wasm32 memory; every other module uses the
per-access helpers. With either setting, an access that crosses the end of
linear memory traps before reading or writing any bytes.

A cached view is valid only while nothing outside the guest changes the memory
during guest execution, so the host must serialize external memory growth,
rebinding and disposal with guest execution. Synchronous, reentrant host
callbacks can grow or replace the memory, because the guest reacquires its view
after every call that leaves transpiled code. A host that changes the memory
from another thread while the guest runs sets `MemoryViewMode.Off`
(`--memory-views off`). Saved assemblies generated with cached views require
`WACS.Transpiler.Lib` 0.14.0 or later.

The emitter captures the backing at the first access that needs it. Direct local
calls can reuse it when their transitive callees preserve memory. Imports,
indirect calls, possible growth and unknown instructions invalidate it. Groups
of accesses use the existing helpers when the module falls outside this scope.

On Windows x64 with .NET 11 and managed memory, caching increased CoreMark
throughput by a factor of 2.93 with the JIT and 3.63 with NativeAOT
(medians of three runs per configuration).

### Custom address lowering

An embedder that trusts its guest code can replace the bounds check of each
cached access, or wrap it with tracing or watchpoints, without forking the
transpiler. Set `TranspilerOptions.MemoryViewStrategy` to an `IMemoryViewStrategy`.
It applies under `MemoryViewMode.Cached`, the default, so setting the strategy
alone is enough to put it in force on an eligible module. The option has no CLI flag.

| Member | Role |
|---|---|
| `EmitAddress(MemoryViewAccess)` | Emits CIL that turns the wasm32 address on the stack into a `ref byte`. `MemoryViewAccess` carries the offset, width and direction, and loads the context, owner, base and length. |
| `ShouldEmit(accessCount, captureCount)` | Selects the functions that use cached views. The default requires at least one reused capture. |
| `AnnotateAssembly(AssemblyBuilder)` | Adds assembly metadata when at least one function uses the strategy. |

`CheckedMemoryViewStrategy.Instance` is the default lowering, and a strategy can
delegate to it. The transpiler keeps the invalidation analysis, the capture, the
width-specific load or store and the `GC.KeepAlive` on the owning memory.

A strategy reaches only cached accesses. Functions that `ShouldEmit` declines,
functions that fall back to the interpreter, and every access in an ineligible
module keep the checked helpers. `TranspilationResult.Diagnostics` carries a
warning when the strategy is ignored, and an info line with its coverage.

An attribute type from the strategy's own assembly becomes a load-time
dependency of the saved DLL. Annotate with a BCL type such as
`AssemblyMetadataAttribute` instead.

Removing the bounds check gives up WebAssembly trap semantics, so it suits
trusted code only. With `ManagedArray` storage, an out-of-range reference
points into other objects and can corrupt the GC heap. With `NativePointer`
storage, it is an access violation, which .NET does not surface as a catchable
exception, so the process ends. For the same reason, guard pages cannot replace
the bounds check with a trap. An unchecked lowering also depends on the
invalidation analysis being exact. The checked strategy would turn a stale view
into a trap, while an unchecked one reads or writes freed memory.

## Mixed-mode + cold-start

Transpilation is opportunistic: any function the transpiler declines (e.g., very large
bodies under `--max-fn-size`) falls back to the WACS interpreter for that function only,
so the module still runs.

Cold-start ranges from ~30–55 ms on a default `dotnet publish` to ~1 ms with
`PublishReadyToRun` + saved-`.dll` flow, and 501 µs cold for a fully-NativeAOT-published
consumer. Full breakdown in
[`docs/COLDSTART.md`](https://github.com/kelnishi/WACS/blob/main/docs/COLDSTART.md).

## Spec compliance

Spec-equivalent to the WACS interpreter on the WebAssembly 3.0 test suite (473/473),
verified continuously on macOS ARM64 and Linux x64.

## Documentation

- Top-level WACS [README — AOT Transpiler](https://github.com/kelnishi/WACS#aot-transpiler-wacstranspiler)
- [`docs/COMPONENT_CHAINING.md`](https://github.com/kelnishi/WACS/blob/main/docs/COMPONENT_CHAINING.md)
  — component-mode runtime requirements + host-package composition
- [`docs/COLDSTART.md`](https://github.com/kelnishi/WACS/blob/main/docs/COLDSTART.md) —
  startup cost across runtime / publish-flag combinations
- [`Wacs.Transpiler.Lib/ARCHITECTURE.md`](https://github.com/kelnishi/WACS/blob/main/Wacs.Transpiler/Wacs.Transpiler.Lib/ARCHITECTURE.md)
  — internal pipeline / design deep-dive

## License

Apache-2.0

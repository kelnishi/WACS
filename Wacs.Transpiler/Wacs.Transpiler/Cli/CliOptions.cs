// Copyright 2025 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System.Collections.Generic;
using CommandLine;

namespace Wacs.Transpiler.Cli
{
    /// <summary>
    /// Command-line options for the `wasm-transpile` tool.
    /// Flags fall into three groups: I/O plumbing, TranspilerOptions mapping,
    /// and --emit-main boilerplate.
    /// </summary>
    public class CliOptions
    {
        // ---- I/O ----

        [Option('i', "input", Required = true, Min = 1, Separator = ',',
            HelpText = "Input .wasm file(s). Repeat or comma-separate to "
                + "transpile / interpret multiple modules. When more than one "
                + "is supplied, the ModuleLinker composes them — module name "
                + "for cross-module imports defaults to the file basename.")]
        public IEnumerable<string> Inputs { get; set; } = System.Array.Empty<string>();

        [Option('o', "output", Required = true,
            HelpText = "Output .dll path. With multiple inputs, this is the path "
                + "for the LAST input; siblings land at <basename>.dll alongside.")]
        public string Output { get; set; } = "";

        [Option("engine", Default = "transpiler",
            HelpText = "Execution engine: transpiler (compile to .NET assembly, "
                + "default) or interpreter (parse + run in-process via the WACS "
                + "interpreter, no .dll emitted).")]
        public string Engine { get; set; } = "transpiler";

        [Option('n', "namespace", Default = "CompiledWasm",
            HelpText = "Root namespace for generated types.")]
        public string Namespace { get; set; } = "CompiledWasm";

        [Option('m', "module", Default = "WasmModule",
            HelpText = "Name of the generated Module class.")]
        public string ModuleName { get; set; } = "WasmModule";

        [Option('v', "verbose", HelpText = "Print transpilation diagnostics and a summary.")]
        public bool Verbose { get; set; }

        // ---- TranspilerOptions mapping ----

        [Option("simd", Default = "scalar",
            HelpText = "SIMD strategy: interpreter | scalar | intrinsics.")]
        public string Simd { get; set; } = "scalar";

        [Option("no-tail-calls", HelpText = "Disable emission of the CIL `tail.` prefix for return_call* ops.")]
        public bool NoTailCalls { get; set; }

        [Option("memory-views", Default = "cached", HelpText =
            "Scalar memory access: off | cached. For cached views, serialize external growth, "
            + "rebinding and disposal with guest execution.")]
        public string MemoryViews { get; set; } = "cached";

        [Option("max-fn-size", Default = 0,
            HelpText = "Maximum function body size (in instructions) to attempt transpilation. 0 = unlimited.")]
        public int MaxFunctionSize { get; set; }

        [Option("data-storage", Default = "compressed",
            HelpText = "Data segment storage: compressed | raw | static.")]
        public string DataStorage { get; set; } = "compressed";

        [Option("gc-checking", Default = "",
            HelpText = "Comma-separated TranspilerCapabilities flags enabling additional GC type-check layers.")]
        public string GcChecking { get; set; } = "";

        // ---- --emit-main boilerplate ----

        [Option("emit-main",
            HelpText = "Emit a Program.Main(string[]) inside the output assembly so it runs as an executable host for the transpiled module. v0.1 only supports modules with no imports.")]
        public bool EmitMain { get; set; }

        [Option("entry-point", Default = "_start",
            HelpText = "When --emit-main is set, the WASM export Main invokes. Scalar args only (i32/i64/f32/f64).")]
        public string EntryPoint { get; set; } = "_start";

        [Option("main-class", Default = "Program",
            HelpText = "When --emit-main is set, the name of the emitted Program class.")]
        public string MainClass { get; set; } = "Program";

        [Option("run",
            HelpText = "After transpile, invoke in-process. With --emit-main, runs the emitted Program.Main and forwards trailing positional args. With --wasi, instead invokes the module's entry export (default _start) with WASI bound — trailing args become WASI argv.")]
        public bool Run { get; set; }

        [Option("wasi",
            HelpText = "Shortcut for `--bind <path-to-Wacs.WASI.Preview1.dll>`. Binds WASI preview1 imports before running. Trailing positional args populate argv.")]
        public bool Wasi { get; set; }

        [Option("bind", Separator = ',',
            HelpText = "Path(s) to assemblies containing IBindable host libraries. The transpiler reflects each assembly, activates every concrete IBindable type with a parameterless ctor, and wires them into the runtime before transpilation. Repeat or comma-separate for multiple assemblies. Works with any library following the IBindable pattern (WASI, custom game hosts, etc.).")]
        public IEnumerable<string> Bind { get; set; } = System.Array.Empty<string>();

        // ---- Component-mode host-package linking ----

        [Option("host-package", Separator = ',',
            HelpText = "Path(s) or assembly name(s) of host packages whose [WitSource]-tagged interfaces resolve a component's WASI/host imports at transpile time. Each guest call $import lowers to inline IL (typed callvirt) instead of routing through a runtime delegate table. Repeat or comma-separate for multiple packages. Component-mode only.")]
        public IEnumerable<string> HostPackage { get; set; } = System.Array.Empty<string>();

        [Option("wasip2",
            HelpText = "Shorthand for `--host-package Wacs.WASI.Preview2`. Resolves a component's WASI Preview 2 imports against the typed interfaces shipped by the WACS host package. Component-mode only.")]
        public bool Wasip2 { get; set; }

        [Value(0, MetaName = "args",
            HelpText = "Positional arguments forwarded to Program.Main when --run is set.")]
        public System.Collections.Generic.IEnumerable<string> Args { get; set; } = System.Array.Empty<string>();
    }
}

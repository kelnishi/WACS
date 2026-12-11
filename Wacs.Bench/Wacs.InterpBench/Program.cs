// Copyright 2025 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Diagnostics;
using System.IO;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Types;

namespace Wacs.InterpBench
{
    /// <summary>
    /// Runs one export of a module on one interpreter configuration and prints the
    /// result, the wall time and (optionally) a hash of memory 0, so configurations
    /// can be compared for both speed and identical behaviour.
    ///
    /// Usage: Wacs.InterpBench MODE MODULE [--export NAME] [--clock-step MS] [--hash] [--arg N]...
    ///   MODE         poly | super | switch | switch-super | regvm | regvm-tail
    ///   --clock-step answer the env.clock_ms import from a counter that advances by
    ///                MS per call instead of from the wall clock, which fixes the
    ///                amount of work a self-timing benchmark performs
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("usage: Wacs.InterpBench MODE MODULE [--export NAME] [--clock-step MS] [--hash] [--arg N]...");
                return 2;
            }

            string mode = args[0];
            string path = args[1];
            string export = "run";
            int clockStep = 0;
            bool hash = false;
            var callArgs = new System.Collections.Generic.List<Value>();
            for (int i = 2; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--export": export = args[++i]; break;
                    case "--clock-step": clockStep = int.Parse(args[++i]); break;
                    case "--hash": hash = true; break;
                    case "--arg": callArgs.Add(new Value(int.Parse(args[++i]))); break;
                    default:
                        Console.Error.WriteLine($"unknown option {args[i]}");
                        return 2;
                }
            }

            var runtime = new WasmRuntime();
            switch (mode)
            {
                case "poly": break;
                case "super": runtime.SuperInstruction = true; break;
                case "switch": runtime.UseSwitchRuntime = true; break;
                case "switch-super":
                    runtime.UseSwitchRuntime = true;
                    runtime.ExecContext.Attributes.UseSwitchSuperInstructions = true;
                    break;
                case "regvm":
                    runtime.UseRegisterInterpreter = true;
                    break;
                case "regvm-tail":
                    runtime.UseRegisterInterpreter = true;
                    runtime.RegisterDispatch = RegisterDispatch.TailThreaded;
                    break;
                default:
                    Console.Error.WriteLine($"unknown mode {mode}");
                    return 2;
            }

            var wall = Stopwatch.StartNew();
            int clockCalls = 0;
            if (clockStep > 0)
                runtime.BindHostFunction<Func<int>>(("env", "clock_ms"), () => clockStep * clockCalls++);
            else
                runtime.BindHostFunction<Func<int>>(("env", "clock_ms"), () => (int)wall.ElapsedMilliseconds);

            Module module;
            using (var fs = File.OpenRead(path))
                module = BinaryModuleParser.ParseWasm(fs);

            var load = Stopwatch.StartNew();
            var inst = runtime.InstantiateModule(module, new RuntimeOptions());
            runtime.RegisterModule("m", inst);
            load.Stop();

            if (!runtime.TryGetExportedFunction(("m", export), out var addr))
            {
                Console.Error.WriteLine($"module has no export '{export}'");
                return 1;
            }
            var invoke = runtime.CreateStackInvoker(addr, new InvokerOptions { SynchronousExecution = true });

            var run = Stopwatch.StartNew();
            var results = invoke(callArgs.ToArray());
            run.Stop();

            string result = results.Length > 0 ? results[0].ToString() : "";
            string line = $"mode={mode} result={result} run_ms={run.ElapsedMilliseconds} instantiate_ms={load.Elapsed.TotalMilliseconds:0.0}";
            if (hash && inst.MemAddrs.Count > 0)
            {
                var mem = runtime.RuntimeStore[inst.MemAddrs[(MemIdx)0]];
                ulong h = 14695981039346656037UL;
                var bytes = mem.AsSpan(0, (int)mem.ByteLength);
                for (int i = 0; i < bytes.Length; i++)
                    h = (h ^ bytes[i]) * 1099511628211UL;
                line += $" memhash={h:X16}";
            }
            Console.WriteLine(line);
            return 0;
        }
    }
}

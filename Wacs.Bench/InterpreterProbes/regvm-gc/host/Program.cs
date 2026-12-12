using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Wacs.Core;
using Wacs.Core.Runtime;

namespace RegGcHost
{
    /// <summary>
    /// Runs one export of a module once and prints its result, its wall time and
    /// what the run cost the .NET collector.
    ///
    /// Usage: RegGcHost MODE MODULE EXPORT [ARG]...
    ///   MODE is poly, switch, switch-super, regvm or regvm-tail
    ///
    ///   alloc_mb   bytes allocated during the run
    ///   gen0 gen2  collections during the run
    ///   heap_mb    largest managed heap seen during the run, sampled every millisecond
    ///   rss_mb     largest working set of the process, sampled with it
    /// </summary>
    public static class Program
    {
        private static long _peak, _rss;
        private static volatile bool _stop;

        public static int Main(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: RegGcHost MODE MODULE EXPORT [ARG]...");
                return 2;
            }
            var runtime = new WasmRuntime();
            switch (args[0])
            {
                case "poly": break;
                case "switch": runtime.UseSwitchRuntime = true; break;
                case "switch-super":
                    runtime.UseSwitchRuntime = true;
                    runtime.ExecContext.Attributes.UseSwitchSuperInstructions = true;
                    break;
                case "regvm": runtime.UseRegisterInterpreter = true; break;
                case "regvm-tail":
                    runtime.UseRegisterInterpreter = true;
                    runtime.ExecContext.Attributes.RegisterDispatch = RegisterDispatch.TailThreaded;
                    break;
                default: Console.Error.WriteLine($"unknown mode {args[0]}"); return 2;
            }

            // CoreMark's only import. The module times itself with it.
            var wall = Stopwatch.StartNew();
            runtime.BindHostFunction<Func<int>>(("env", "clock_ms"), () => (int)wall.ElapsedMilliseconds);

            Module module;
            using (var fs = File.OpenRead(args[1]))
                module = BinaryModuleParser.ParseWasm(fs);
            var inst = runtime.InstantiateModule(module, new RuntimeOptions());
            runtime.RegisterModule("m", inst);
            if (!runtime.TryGetExportedFunction(("m", args[2]), out var addr))
            {
                Console.Error.WriteLine($"module has no export '{args[2]}'");
                return 1;
            }
            var callArgs = new List<Value>();
            for (int i = 3; i < args.Length; i++) callArgs.Add(new Value(int.Parse(args[i])));
            var invoke = runtime.CreateStackInvoker(addr, new InvokerOptions { SynchronousExecution = true });

            GC.Collect();
            var sampler = new Thread(() =>
            {
                while (!_stop)
                {
                    long now = GC.GetTotalMemory(false);
                    if (now > _peak) _peak = now;
                    now = Environment.WorkingSet;
                    if (now > _rss) _rss = now;
                    Thread.Sleep(1);
                }
            }) { IsBackground = true };
            sampler.Start();

            long alloc0 = GC.GetTotalAllocatedBytes(true);
            int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
            var run = Stopwatch.StartNew();
            var results = invoke(callArgs.ToArray());
            run.Stop();
            long alloc = GC.GetTotalAllocatedBytes(true) - alloc0;
            gen0 = GC.CollectionCount(0) - gen0;
            gen2 = GC.CollectionCount(2) - gen2;
            _stop = true;
            sampler.Join();

            const double Mb = 1024 * 1024;
            Console.WriteLine(
                $"result={(results.Length > 0 ? results[0].ToString() : "")} run_ms={run.ElapsedMilliseconds}" +
                $" alloc_mb={alloc / Mb:0.0} gen0={gen0} gen2={gen2} heap_mb={_peak / Mb:0.0}" +
                $" rss_mb={_rss / Mb:0.0}");
            return 0;
        }
    }
}

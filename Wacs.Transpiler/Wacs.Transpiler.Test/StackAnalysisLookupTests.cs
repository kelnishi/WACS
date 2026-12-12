// Copyright 2026 Kelvin Nishikawa
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Wacs.Core.Instructions;
using Wacs.Core.Text;
using Wacs.Core.Types;
using Wacs.Transpiler.AOT;
using Xunit;

namespace Wacs.Transpiler.Test
{
    /// <summary>
    /// <see cref="StackAnalysis.Get"/> hands out, for an instruction reference, the
    /// oldest site analysis recorded for it that has not been handed out. Shared
    /// instances (<c>i32.add</c> is one object at every site) make the order of
    /// requests matter, and emission does not always ask in analysis order.
    /// </summary>
    public class StackAnalysisLookupTests
    {
        private const int Groups = 60;

        // Three pushes and a shared i32.add per group: every i32.add site has a
        // different stack height, so a site handed to the wrong request shows.
        private static InstructionBase[] Body()
        {
            var wat = new StringBuilder("(module (func (local i32)\n");
            for (int g = 0; g < Groups; g++)
                wat.Append("  local.get 0 local.get 0 local.get 0 i32.add\n");
            for (int g = 0; g < 2 * Groups; g++)
                wat.Append("  drop\n");
            wat.Append("))");
            var module = TextModuleParser.ParseWat(wat.ToString());
            return module.Funcs[0].Body.Instructions.ToArray();
        }

        private static int[] HeightsInOrder(StackAnalysis analysis, InstructionBase[] body)
        {
            analysis.Analyze(FunctionType.Empty, body);
            var heights = new int[body.Length];
            for (int i = 0; i < body.Length; i++)
                heights[i] = analysis.Get(body[i])!.StackHeightBefore;
            return heights;
        }

        private static void AssertFirstInFirstOut(IReadOnlyList<int> requests)
        {
            var body = Body();
            var analysis = new StackAnalysis();
            int[] heights = HeightsInOrder(analysis, body);

            analysis.Analyze(FunctionType.Empty, body);
            var taken = new bool[body.Length];
            foreach (int p in requests)
            {
                int oldest = -1;
                for (int j = 0; j < body.Length && oldest < 0; j++)
                    if (!taken[j] && ReferenceEquals(body[j], body[p]))
                        oldest = j;
                taken[oldest] = true;

                var info = analysis.Get(body[p]);
                Assert.NotNull(info);
                Assert.True(heights[oldest] == info!.StackHeightBefore,
                    $"request for site {p}: expected site {oldest} (height {heights[oldest]}), got height {info.StackHeightBefore}");
            }
            Assert.Null(analysis.Get(body[0]));
        }

        [Fact]
        public void Shared_instruction_is_one_reference_at_every_site()
        {
            var body = Body();
            Assert.Same(body[3], body[7]);
        }

        [Fact]
        public void Requests_in_analysis_order()
            => AssertFirstInFirstOut(Enumerable.Range(0, Body().Length).ToArray());

        [Fact]
        public void A_region_deferred_to_the_end()
        {
            int n = Body().Length;
            var deferred = Enumerable.Range(8, 40).ToArray();
            AssertFirstInFirstOut(Enumerable.Range(0, n).Except(deferred).Concat(deferred).ToArray());
        }

        [Fact]
        public void Two_deferred_regions_emitted_out_of_order()
        {
            int n = Body().Length;
            var first = Enumerable.Range(4, 24).ToArray();
            var second = Enumerable.Range(100, 30).ToArray();
            AssertFirstInFirstOut(Enumerable.Range(0, n).Except(first).Except(second)
                .Concat(second).Concat(first).ToArray());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Requests_in_shuffled_order(int seed)
        {
            var order = Enumerable.Range(0, Body().Length).ToArray();
            var random = new Random(seed);
            for (int i = order.Length - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            AssertFirstInFirstOut(order);
        }
    }
}

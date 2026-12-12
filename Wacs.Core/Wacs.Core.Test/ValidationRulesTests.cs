// Copyright 2024 Kelvin Nishikawa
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
using System.Collections.Generic;
using System.Linq;
using Wacs.Core.Validation;
using Xunit;

namespace Wacs.Core.Test
{
    public class ValidationRulesTests
    {
        private enum Color { Red, Green }

        private abstract class Shape { }
        private sealed class Circle : Shape { public int Radius; }
        private sealed class Square : Shape { public int Side; }

        private sealed class Leaf
        {
            public int TypeIndex;
            public Color Tint;
        }

        private sealed class Tree
        {
            public int Height;
            public Leaf? Crown;
            public List<Leaf>? Leaves;
            public Shape? Outline;
        }

        private sealed class LeafValidator : AbstractValidator<Leaf>
        {
            public LeafValidator()
            {
                RuleFor("TypeIndex", leaf => leaf.TypeIndex).Must(index => index >= 0);
                RuleFor("Tint", leaf => leaf.Tint).IsInEnum();
            }
        }

        private sealed class CircleValidator : AbstractValidator<Circle>
        {
            public CircleValidator() =>
                RuleFor("Radius", c => c.Radius).Must(r => r > 0).WithMessage(c => $"radius {c.Radius}");
        }

        private sealed class SquareValidator : AbstractValidator<Square>
        {
            public SquareValidator() =>
                RuleFor("Side", s => s.Side).Must(side => side > 0).WithMessage("side");
        }

        private static List<ValidationFailure> Run(AbstractValidator<Tree> validator, Tree tree) =>
            validator.Validate(tree).Errors;

        private sealed class Rules : AbstractValidator<Tree>
        {
            public Rules(Action<Rules> declare) => declare(this);

            public RuleBuilder<Tree, TProperty> For<TProperty>(string name, Func<Tree, TProperty> property) =>
                RuleFor(name, property);

            public RuleBuilder<Tree, Tree> Self() => RuleForSelf();

            public RuleBuilder<Tree, TElement> Each<TElement>(string name, Func<Tree, IEnumerable<TElement>?> collection) =>
                RuleForEach(name, collection);

            public void Block(Func<Tree, bool> condition, Action rules) => When(condition, rules);
        }

        [Fact]
        public void Must_reports_the_property_and_a_default_message()
        {
            var failures = Run(new Rules(r => r.For("Height", t => t.Height).Must(h => h > 0)), new Tree());

            var failure = Assert.Single(failures);
            Assert.Equal("Height", failure.PropertyName);
            Assert.Equal("The specified condition was not met for 'Height'.", failure.ErrorMessage);
            Assert.Equal(Severity.Error, failure.Severity);
        }

        [Fact]
        public void A_default_message_spells_the_property_name_as_words()
        {
            var failure = Assert.Single(new LeafValidator().Validate(new Leaf { TypeIndex = -1 }).Errors);

            Assert.Equal("TypeIndex", failure.PropertyName);
            Assert.Equal("The specified condition was not met for 'Type Index'.", failure.ErrorMessage);
        }

        [Fact]
        public void IsInEnum_rejects_an_undefined_value()
        {
            var failure = Assert.Single(new LeafValidator().Validate(new Leaf { Tint = (Color)7 }).Errors);

            Assert.Equal("Tint", failure.PropertyName);
            Assert.Equal("'Tint' has a range of values which does not include '7'.", failure.ErrorMessage);
        }

        [Fact]
        public void Every_check_in_a_rule_runs_after_a_failure()
        {
            var failures = Run(new Rules(r => r.For("Height", t => t.Height)
                .Must(h => h > 0).WithMessage("first")
                .Must(h => h > 1).WithMessage("second")), new Tree());

            Assert.Equal(new[] { "first", "second" }, failures.Select(f => f.ErrorMessage));
        }

        [Fact]
        public void When_covers_the_checks_declared_before_it()
        {
            var rules = new Rules(r => r.For("Height", t => t.Height)
                .Must(h => h > 5).WithMessage("small")
                .When(t => t.Crown != null)
                .Must(h => h != 3).WithMessage("three"));

            Assert.Equal(new[] { "three" }, Run(rules, new Tree { Height = 3 }).Select(f => f.ErrorMessage));
            Assert.Equal(new[] { "small", "three" },
                Run(rules, new Tree { Height = 3, Crown = new Leaf() }).Select(f => f.ErrorMessage));
        }

        [Fact]
        public void A_When_block_covers_every_rule_inside_it()
        {
            var rules = new Rules(r => r.Block(t => t.Height > 0, () =>
            {
                r.For("Height", t => t.Height).Must(h => h > 5).WithMessage("small");
                r.For("Height", t => t.Height).Must(h => h > 6).WithMessage("smaller");
            }));

            Assert.Empty(Run(rules, new Tree { Height = 0 }));
            Assert.Equal(2, Run(rules, new Tree { Height = 1 }).Count);
        }

        [Fact]
        public void A_set_validator_prefixes_its_failures_with_the_property()
        {
            var rules = new Rules(r => r.For("Crown", t => t.Crown!).SetValidator(new LeafValidator()));

            Assert.Empty(Run(rules, new Tree()));
            var failure = Assert.Single(Run(rules, new Tree { Crown = new Leaf { TypeIndex = -1 } }));
            Assert.Equal("Crown.TypeIndex", failure.PropertyName);
        }

        [Fact]
        public void RuleForEach_indexes_each_element()
        {
            var rules = new Rules(r => r.Each("Leaves", t => t.Leaves).SetValidator(new LeafValidator()));
            var tree = new Tree { Leaves = new List<Leaf> { new(), new() { TypeIndex = -1 }, new() { Tint = (Color)9 } } };

            Assert.Empty(Run(rules, new Tree()));
            Assert.Equal(new[] { "Leaves[1].TypeIndex", "Leaves[2].Tint" }, Run(rules, tree).Select(f => f.PropertyName));
        }

        [Fact]
        public void RuleForEach_shows_the_element_path_on_the_validator_context()
        {
            var seen = new List<string>();
            ValidationContext<Tree>? held = null;
            var rules = new Rules(r =>
            {
                r.Self().Custom((_, ctx) => held = ctx);
                r.Each("Leaves", t => t.Leaves).Custom((_, ctx) =>
                {
                    Assert.Same(held, ctx);
                    seen.Add(ctx.PropertyChain.ToString());
                    ctx.AddFailure("leaf");
                    ctx.AddFailure("Vein", "vein");
                });
            });

            var failures = Run(rules, new Tree { Leaves = new List<Leaf> { new(), new() } });

            Assert.Equal(new[] { "Leaves[0]", "Leaves[1]" }, seen);
            Assert.Equal(new[] { "Leaves[0]", "Leaves[0].Vein", "Leaves[1]", "Leaves[1].Vein" },
                failures.Select(f => f.PropertyName));
            Assert.Equal("", held!.PropertyChain.ToString());
        }

        [Fact]
        public void OverridePropertyName_replaces_the_reported_segment()
        {
            var rules = new Rules(r => r.Each("Leaves", t => t.Leaves)
                .SetValidator(new LeafValidator()).OverridePropertyName("Leaf"));

            var failure = Assert.Single(Run(rules, new Tree { Leaves = new List<Leaf> { new() { TypeIndex = -1 } } }));
            Assert.Equal("Leaf[0].TypeIndex", failure.PropertyName);
        }

        [Fact]
        public void An_inheritance_validator_picks_by_runtime_type()
        {
            var rules = new Rules(r => r.For("Outline", t => t.Outline!).SetInheritanceValidator(v =>
            {
                v.Add(new CircleValidator());
                v.Add(new SquareValidator());
            }));

            Assert.Empty(Run(rules, new Tree()));
            var circle = Assert.Single(Run(rules, new Tree { Outline = new Circle() }));
            Assert.Equal("Outline.Radius", circle.PropertyName);
            Assert.Equal("radius 0", circle.ErrorMessage);
            var square = Assert.Single(Run(rules, new Tree { Outline = new Square() }));
            Assert.Equal("side", square.ErrorMessage);
        }

        [Fact]
        public void A_child_validator_shares_its_parents_context_data()
        {
            object? seen = null;
            var leafRules = new ProbeLeaf(ctx => seen = ctx.RootContextData["key"]);
            var rules = new Rules(r =>
            {
                r.Self().Custom((_, ctx) => ctx.RootContextData["key"] = 42);
                r.For("Crown", t => t.Crown!).SetValidator(leafRules);
            });

            Run(rules, new Tree { Crown = new Leaf() });

            Assert.Equal(42, seen);
        }

        private sealed class ProbeLeaf : AbstractValidator<Leaf>
        {
            public ProbeLeaf(Action<ValidationContext<Leaf>> probe) =>
                RuleForSelf().Custom((_, ctx) => probe(ctx));
        }

        [Fact]
        public void ValidateAndThrow_lists_every_failure()
        {
            var rules = new Rules(r => r.For("Height", t => t.Height).Must(h => h > 0).WithMessage("too short"));

            rules.ValidateAndThrow(new Tree { Height = 1 });
            var thrown = Assert.Throws<ValidationException>(() => rules.ValidateAndThrow(new Tree()));

            Assert.Equal($"Validation failed: {Environment.NewLine} -- Height: too short Severity: Error", thrown.Message);
            Assert.Single(thrown.Errors);
        }

        [Fact]
        public void A_property_chain_joins_members_and_indexes_the_last()
        {
            var chain = new PropertyChain();
            Assert.Equal("Name", chain.BuildPropertyPath("Name"));
            Assert.Throws<InvalidOperationException>(() => chain.AddIndexer(0));

            chain.Add("Types");
            chain.AddIndexer(3);
            chain.Add("");
            chain.Add("SubType");

            Assert.Equal("Types[3].SubType", chain.ToString());
            Assert.Equal("Types[3].SubType", chain.BuildPropertyPath(""));
            Assert.Equal("Types[3].SubType.Body", chain.BuildPropertyPath("Body"));
            Assert.Equal("Types[3].SubType", new PropertyChain(chain).ToString());
        }
    }
}

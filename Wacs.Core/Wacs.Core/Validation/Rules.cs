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
using System.Text;

namespace Wacs.Core.Validation
{
    public enum Severity
    {
        Error,
        Warning,
        Info
    }

    /// <summary>
    /// One failed check: the path of the property it was raised on, and the message.
    /// </summary>
    public class ValidationFailure
    {
        public ValidationFailure(string propertyName, string errorMessage)
        {
            PropertyName = propertyName;
            ErrorMessage = errorMessage;
        }

        public string PropertyName { get; set; }
        public string ErrorMessage { get; set; }
        public Severity Severity { get; set; } = Severity.Error;

        public override string ToString() => ErrorMessage;
    }

    public class ValidationResult
    {
        public ValidationResult(List<ValidationFailure> errors) => Errors = errors;

        public List<ValidationFailure> Errors { get; }
        public bool IsValid => Errors.Count == 0;

        public override string ToString() =>
            string.Join(Environment.NewLine, Errors.Select(failure => failure.ErrorMessage));
    }

    public class ValidationException : Exception
    {
        public ValidationException(string message) : base(message)
        {
            Errors = Enumerable.Empty<ValidationFailure>();
        }

        public ValidationException(IEnumerable<ValidationFailure> errors) : base(BuildErrorMessage(errors))
        {
            Errors = errors;
        }

        public IEnumerable<ValidationFailure> Errors { get; }

        private static string BuildErrorMessage(IEnumerable<ValidationFailure> errors)
        {
            var lines = errors.Select(failure =>
                $"{Environment.NewLine} -- {failure.PropertyName}: {failure.ErrorMessage} Severity: {failure.Severity}");
            return "Validation failed: " + string.Join(string.Empty, lines);
        }
    }

    /// <summary>
    /// The member names from the validated root to a property, joined with '.' to
    /// make a failure's PropertyName.
    /// </summary>
    public class PropertyChain
    {
        private readonly List<string> _memberNames;

        public PropertyChain() => _memberNames = new List<string>(2);

        public PropertyChain(PropertyChain? parent)
        {
            _memberNames = parent == null
                ? new List<string>(2)
                : new List<string>(parent._memberNames);
        }

        public int Count => _memberNames.Count;

        public void Add(string? memberName)
        {
            if (!string.IsNullOrEmpty(memberName))
                _memberNames.Add(memberName!);
        }

        public void AddIndexer(object indexer, bool surroundWithBrackets = true)
        {
            if (_memberNames.Count == 0)
                throw new InvalidOperationException("Could not apply an Indexer because the property chain is empty.");

            int last = _memberNames.Count - 1;
            _memberNames[last] += surroundWithBrackets ? "[" + indexer + "]" : indexer.ToString();
        }

        /// <summary>Makes <paramref name="path"/> the chain's only segment.</summary>
        internal void Reset(string path)
        {
            _memberNames.Clear();
            _memberNames.Add(path);
        }

        public string BuildPropertyPath(string? propertyName)
        {
            if (_memberNames.Count == 0) return propertyName ?? "";
            if (string.IsNullOrEmpty(propertyName)) return ToString();
            return ToString() + "." + propertyName;
        }

        public override string ToString() => _memberNames.Count switch
        {
            0 => "",
            1 => _memberNames[0],
            _ => string.Join(".", _memberNames)
        };
    }

    public interface IValidationContext
    {
        PropertyChain PropertyChain { get; }
        IDictionary<string, object> RootContextData { get; }
        string PropertyPath { get; }
    }

    /// <summary>
    /// The state of one validator run over one instance: where the instance sits
    /// in the validated tree, and the failures collected so far.
    /// </summary>
    public class ValidationContext<T> : IValidationContext
    {
        public ValidationContext(T instanceToValidate)
            : this(instanceToValidate, null, new List<ValidationFailure>()) { }

        public ValidationContext(T instanceToValidate, PropertyChain? propertyChain)
            : this(instanceToValidate, propertyChain, new List<ValidationFailure>()) { }

        internal ValidationContext(T instanceToValidate, PropertyChain? propertyChain, List<ValidationFailure> failures)
        {
            InstanceToValidate = instanceToValidate;
            PropertyChain = new PropertyChain(propertyChain);
            Failures = failures;
        }

        public T InstanceToValidate { get; }
        public PropertyChain PropertyChain { get; internal set; }

        // A validator set on a property or collection element shares its parent's
        // data and failure list.
        public IDictionary<string, object> RootContextData { get; internal set; } = new Dictionary<string, object>();
        internal List<ValidationFailure> Failures { get; }

        /// <summary>The path of the property the running rule is for.</summary>
        public string PropertyPath { get; internal set; } = "";

        // The running rule's own property name, and whether this context stands
        // for one element of a collection rule (its chain already ends in the element).
        internal string? RawPropertyName { get; set; }
        internal bool IsCollectionElement { get; set; }

        public void AddFailure(string errorMessage) =>
            Failures.Add(new ValidationFailure(PropertyPath, errorMessage));

        public void AddFailure(string propertyName, string errorMessage) =>
            Failures.Add(new ValidationFailure(PropertyChain.BuildPropertyPath(propertyName ?? ""), errorMessage));

        public void AddFailure(ValidationFailure failure) => Failures.Add(failure);
    }

    /// <summary>
    /// Base class for a type's nested Validator. A constructor declares rules with
    /// RuleFor, RuleForEach and RuleForSelf; Validate runs them in declaration order.
    /// </summary>
    public abstract class AbstractValidator<T>
    {
        private readonly List<IRule> _rules = new();

        internal interface IRule
        {
            void Validate(ValidationContext<T> context);
        }

        /// <summary>
        /// Declares a rule for one property. <paramref name="propertyName"/> is the
        /// segment that failures report in their PropertyName path.
        /// </summary>
        protected RuleBuilder<T, TProperty> RuleFor<TProperty>(string propertyName, Func<T, TProperty> property)
        {
            var rule = new RuleBuilder<T, TProperty>(propertyName, property, null);
            _rules.Add(rule);
            return rule;
        }

        /// <summary>Declares a rule for the validated instance as a whole.</summary>
        protected RuleBuilder<T, T> RuleForSelf()
        {
            var rule = new RuleBuilder<T, T>(null, instance => instance, null);
            _rules.Add(rule);
            return rule;
        }

        /// <summary>
        /// Declares a rule that runs once per element. Failures report
        /// <paramref name="propertyName"/> with the element's index.
        /// </summary>
        protected RuleBuilder<T, TElement> RuleForEach<TElement>(string propertyName,
            Func<T, IEnumerable<TElement>?> collection)
        {
            var rule = new RuleBuilder<T, TElement>(propertyName, null, collection);
            _rules.Add(rule);
            return rule;
        }

        /// <summary>Declares rules that run only when the condition holds.</summary>
        protected void When(Func<T, bool> condition, Action rules)
        {
            int first = _rules.Count;
            rules();
            for (int i = first; i < _rules.Count; i++)
                _rules[i] = new ConditionalRule(condition, _rules[i]);
        }

        private sealed class ConditionalRule : IRule
        {
            private readonly Func<T, bool> _condition;
            private readonly IRule _rule;

            public ConditionalRule(Func<T, bool> condition, IRule rule)
            {
                _condition = condition;
                _rule = rule;
            }

            public void Validate(ValidationContext<T> context)
            {
                if (_condition(context.InstanceToValidate))
                    _rule.Validate(context);
            }
        }

        public ValidationResult Validate(T instance) => Validate(new ValidationContext<T>(instance));

        public ValidationResult Validate(ValidationContext<T> context)
        {
            foreach (var rule in _rules)
                rule.Validate(context);
            return new ValidationResult(context.Failures);
        }

        public void ValidateAndThrow(T instance)
        {
            var result = Validate(instance);
            if (!result.IsValid)
                throw new ValidationException(result.Errors);
        }
    }

    /// <summary>
    /// One rule: a property or collection, and the checks that run on it. Every
    /// check runs, whether or not an earlier one failed.
    /// </summary>
    public sealed class RuleBuilder<T, TProperty> : AbstractValidator<T>.IRule
    {
        private readonly Func<T, IEnumerable<TProperty>?>? _collection;
        private readonly List<Check> _checks = new();
        private readonly Func<T, TProperty>? _property;
        private string? _propertyName;

        internal RuleBuilder(string? propertyName, Func<T, TProperty>? property,
            Func<T, IEnumerable<TProperty>?>? collection)
        {
            _propertyName = propertyName;
            _property = property;
            _collection = collection;
        }

        private sealed class Check
        {
            public Func<T, bool>? Condition;
            public Func<T, string>? Message;
            public Func<string, TProperty, string>? DefaultMessage;
            public Func<ValidationContext<T>, TProperty, bool> Run = null!;
        }

        /// <summary>Fails when the predicate returns false.</summary>
        public RuleBuilder<T, TProperty> Must(Func<TProperty, bool> predicate) =>
            AddPredicate((_, value) => predicate(value));

        public RuleBuilder<T, TProperty> Must(Func<T, TProperty, bool> predicate) =>
            AddPredicate((context, value) => predicate(context.InstanceToValidate, value));

        public RuleBuilder<T, TProperty> Must(Func<T, TProperty, ValidationContext<T>, bool> predicate) =>
            AddPredicate((context, value) => predicate(context.InstanceToValidate, value, context));

        private RuleBuilder<T, TProperty> AddPredicate(Func<ValidationContext<T>, TProperty, bool> predicate)
        {
            _checks.Add(new Check
            {
                Run = predicate,
                DefaultMessage = (name, _) => $"The specified condition was not met for '{name}'."
            });
            return this;
        }

        /// <summary>Fails when the value is not a member of its enum type.</summary>
        public RuleBuilder<T, TProperty> IsInEnum()
        {
            _checks.Add(new Check
            {
                Run = (_, value) => value == null || Enum.IsDefined(typeof(TProperty), value),
                DefaultMessage = (name, value) =>
                    $"'{name}' has a range of values which does not include '{value}'."
            });
            return this;
        }

        /// <summary>Runs a check that reports its own failures through the context.</summary>
        public RuleBuilder<T, TProperty> Custom(Action<TProperty, ValidationContext<T>> action)
        {
            _checks.Add(new Check
            {
                Run = (context, value) =>
                {
                    action(value, context);
                    return true;
                }
            });
            return this;
        }

        /// <summary>Validates the value with its type's validator. A null value is skipped.</summary>
        public RuleBuilder<T, TProperty> SetValidator(AbstractValidator<TProperty> validator)
        {
            _checks.Add(new Check
            {
                Run = (context, value) =>
                {
                    if (value != null)
                        validator.Validate(ChildContext(context, value));
                    return true;
                }
            });
            return this;
        }

        /// <summary>
        /// Validates the value with the validator registered for its runtime type.
        /// A null value, or a type with no validator, is skipped.
        /// </summary>
        public RuleBuilder<T, TProperty> SetInheritanceValidator(Action<InheritanceValidators<T, TProperty>> register)
        {
            var validators = new InheritanceValidators<T, TProperty>();
            register(validators);
            _checks.Add(new Check
            {
                Run = (context, value) =>
                {
                    if (value != null)
                        validators.Validate(context, value);
                    return true;
                }
            });
            return this;
        }

        internal static ValidationContext<TChild> ChildContext<TChild>(ValidationContext<T> context, TChild value)
        {
            var child = new ValidationContext<TChild>(value, context.PropertyChain, context.Failures)
            {
                RootContextData = context.RootContextData
            };
            if (!context.IsCollectionElement)
                child.PropertyChain.Add(context.RawPropertyName);
            return child;
        }

        /// <summary>Runs the checks declared so far only when the condition holds.</summary>
        public RuleBuilder<T, TProperty> When(Func<T, bool> condition)
        {
            foreach (var check in _checks)
            {
                var previous = check.Condition;
                check.Condition = previous == null
                    ? condition
                    : instance => previous(instance) && condition(instance);
            }
            return this;
        }

        /// <summary>Sets the message of the check declared last.</summary>
        public RuleBuilder<T, TProperty> WithMessage(string message)
        {
            _checks[_checks.Count - 1].Message = _ => message;
            return this;
        }

        public RuleBuilder<T, TProperty> WithMessage(Func<T, string> message)
        {
            _checks[_checks.Count - 1].Message = message;
            return this;
        }

        /// <summary>Replaces the segment this rule's failures report.</summary>
        public RuleBuilder<T, TProperty> OverridePropertyName(string propertyName)
        {
            _propertyName = propertyName;
            return this;
        }

        void AbstractValidator<T>.IRule.Validate(ValidationContext<T> context)
        {
            if (_collection != null)
                ValidateEach(context);
            else
                ValidateProperty(context);
        }

        private void ValidateProperty(ValidationContext<T> context)
        {
            context.PropertyPath = context.PropertyChain.BuildPropertyPath(_propertyName);
            context.RawPropertyName = _propertyName;

            bool read = false;
            TProperty value = default!;
            foreach (var check in _checks)
            {
                if (check.Condition != null && !check.Condition(context.InstanceToValidate)) continue;
                if (!read)
                {
                    value = _property!(context.InstanceToValidate);
                    read = true;
                }
                RunCheck(check, context, value);
            }
        }

        private void ValidateEach(ValidationContext<T> context)
        {
            string propertyPath = context.PropertyChain.BuildPropertyPath(_propertyName);

            // The rule's own list serves unless a condition switches a check off.
            var active = _checks;
            for (int i = 0; i < _checks.Count; i++)
            {
                var check = _checks[i];
                bool on = check.Condition == null || check.Condition(context.InstanceToValidate);
                if (ReferenceEquals(active, _checks))
                {
                    if (on) continue;
                    active = new List<Check>(_checks.Count);
                    for (int j = 0; j < i; j++) active.Add(_checks[j]);
                }
                else if (on)
                {
                    active.Add(check);
                }
            }
            if (active.Count == 0) return;

            var collection = _collection!(context.InstanceToValidate);
            if (collection == null) return;

            // Each element runs on this same context with its chain swapped for
            // the element's path, so code holding the context sees where it is.
            // One chain serves every element: a sub-context copies the chain it
            // is given, so none keeps a reference to this one.
            var chain = context.PropertyChain;
            bool wasElement = context.IsCollectionElement;
            var elementChain = new PropertyChain();
            int index = 0;
            foreach (var element in collection)
            {
                string elementPath = string.Concat(propertyPath, "[", (index++).ToString(), "]");
                elementChain.Reset(elementPath);
                context.PropertyChain = elementChain;
                context.IsCollectionElement = true;
                context.PropertyPath = elementPath;
                context.RawPropertyName = _propertyName;
                try
                {
                    foreach (var check in active)
                        RunCheck(check, context, element);
                }
                finally
                {
                    context.PropertyChain = chain;
                    context.IsCollectionElement = wasElement;
                }
            }
        }

        private void RunCheck(Check check, ValidationContext<T> context, TProperty value)
        {
            if (check.Run(context, value)) return;

            string message = check.Message != null
                ? check.Message(context.InstanceToValidate)
                : check.DefaultMessage!(DisplayName(), value);
            context.Failures.Add(new ValidationFailure(context.PropertyPath, message));
        }

        // "TypeIndex" reads as "Type Index" in a default message.
        private string DisplayName()
        {
            if (string.IsNullOrEmpty(_propertyName)) return "";
            string name = _propertyName!.Substring(_propertyName.LastIndexOf('.') + 1);

            var words = new StringBuilder(name.Length + 5);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsUpper(c)
                    && ((i > 1 && !char.IsUpper(name[i - 1])) || (i + 1 < name.Length && !char.IsUpper(name[i + 1]))))
                    words.Append(' ');
                words.Append(c);
            }
            return words.ToString().Trim();
        }
    }

    /// <summary>The validators a SetInheritanceValidator rule chooses between.</summary>
    public sealed class InheritanceValidators<T, TProperty>
    {
        private readonly Dictionary<Type, Action<ValidationContext<T>, TProperty>> _byType = new();

        public InheritanceValidators<T, TProperty> Add<TDerived>(AbstractValidator<TDerived> validator)
            where TDerived : TProperty
        {
            _byType[typeof(TDerived)] = (context, value) =>
                validator.Validate(RuleBuilder<T, TProperty>.ChildContext(context, (TDerived)value!));
            return this;
        }

        internal void Validate(ValidationContext<T> context, TProperty value)
        {
            if (_byType.TryGetValue(value!.GetType(), out var validate))
                validate(context, value);
        }
    }
}

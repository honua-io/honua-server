// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.AttributeRules;

public enum AttributeRuleEditEvent
{
    Insert,

    Update,

    Delete
}

public enum AttributeRulePass
{
    Immediate,

    Batch
}

public readonly record struct AttributeRuleViolation(string RuleName, string Message);

public readonly record struct AttributeRuleApplicationResult(
    IReadOnlyDictionary<string, object?> Attributes,
    IReadOnlyList<AttributeRuleViolation> Violations)
{
    public bool IsValid => Violations.Count == 0;

    public IReadOnlyList<string> CalculatedFields { get; init; } = [];
}

public static class AttributeRuleEngine
{
    public static AttributeRuleApplicationResult Apply(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes,
        AttributeRuleEditEvent editEvent,
        IUnsupportedExpressionSink? unsupported = null,
        AttributeRulePass pass = AttributeRulePass.Immediate)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(attributes);

        var rules = resource.AttributeRules;
        if (rules.Count == 0)
        {
            return new AttributeRuleApplicationResult(attributes, Array.Empty<AttributeRuleViolation>());
        }

        var state = new RuleEvaluationState(resource, attributes, unsupported);
        foreach (var rule in rules)
        {
            if (!ShouldApply(rule, pass, editEvent))
            {
                continue;
            }

            switch (rule.Type)
            {
                case MetadataV2AttributeRuleType.Calculation:
                    state.ApplyCalculation(rule);
                    break;
                case MetadataV2AttributeRuleType.Constraint:
                case MetadataV2AttributeRuleType.Validation:
                    state.ApplyConstraint(rule);
                    break;
                case MetadataV2AttributeRuleType.Exclusion:
                    state.ApplyExclusion(rule);
                    break;
                default:
                    break;
            }
        }

        return state.ToResult();
    }

    internal static IReadOnlyDictionary<string, object?> EnsureCaseInsensitive(
        IReadOnlyDictionary<string, object?> attributes)
    {
        if (attributes is Dictionary<string, object?> dict && ReferenceEquals(dict.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return dict;
        }

        if (attributes is System.Collections.Immutable.ImmutableDictionary<string, object?> imm &&
            ReferenceEquals(imm.KeyComparer, StringComparer.OrdinalIgnoreCase))
        {
            return imm;
        }

        var normalized = new Dictionary<string, object?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in attributes)
        {
            normalized[pair.Key] = pair.Value;
        }

        return normalized;
    }

    private sealed class RuleEvaluationState(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> original,
        IUnsupportedExpressionSink? unsupported)
    {
        private readonly IReadOnlyDictionary<string, object?> _normalized = EnsureCaseInsensitive(original);
        private Dictionary<string, object?>? _working;
        private List<AttributeRuleViolation>? _violations;
        private List<string>? _calculatedFields;

        private IReadOnlyDictionary<string, object?> Current => _working ?? _normalized;

        public void ApplyCalculation(MetadataV2AttributeRule rule)
        {
            if (string.IsNullOrWhiteSpace(rule.FieldName))
            {
                return;
            }

            if (IdentityCalculationViolation(resource, rule) is { } identityViolation)
            {
                (_violations ??= []).Add(identityViolation);
                return;
            }

            var result = TargetsDecimalField(rule.FieldName)
                ? AttributeRuleExpression.EvaluateDecimal(rule.ScriptExpression, Current)
                : AttributeRuleExpression.Evaluate(rule.ScriptExpression, Current, expectBoolean: false);
            if (result.Status == AttributeRuleExpressionStatus.Unsupported)
            {
                unsupported?.OnUnsupported(resource, rule);
                return;
            }

            if (result.Status == AttributeRuleExpressionStatus.EvaluationError)
            {
                AddViolation(_violations ??= [], rule);
                return;
            }

            _working ??= new Dictionary<string, object?>(_normalized, StringComparer.OrdinalIgnoreCase);
            _working[rule.FieldName] = result.Value;
            (_calculatedFields ??= []).Add(rule.FieldName);
        }

        private bool TargetsDecimalField(string fieldName)
            => CompiledResourceFieldIndex.For(resource).FieldsByName.TryGetValue(fieldName, out var field)
               && field.Type == MetadataV2FieldType.Decimal;

        public void ApplyConstraint(MetadataV2AttributeRule rule)
        {
            var result = AttributeRuleExpression.Evaluate(rule.ScriptExpression, Current, expectBoolean: true);
            if (result.Status == AttributeRuleExpressionStatus.Unsupported)
            {
                unsupported?.OnUnsupported(resource, rule);
            }
            else if (result.Status is AttributeRuleExpressionStatus.Violated or AttributeRuleExpressionStatus.EvaluationError)
            {
                AddViolation(_violations ??= [], rule);
            }
        }

        public void ApplyExclusion(MetadataV2AttributeRule rule)
        {
            var result = AttributeRuleExpression.Evaluate(rule.ScriptExpression, Current, expectBoolean: true);
            if (result.Status == AttributeRuleExpressionStatus.Unsupported)
            {
                unsupported?.OnUnsupported(resource, rule);
            }
            else if (result.Status is AttributeRuleExpressionStatus.Satisfied or AttributeRuleExpressionStatus.EvaluationError)
            {
                AddViolation(_violations ??= [], rule);
            }
        }

        public AttributeRuleApplicationResult ToResult()
            => new(_working ?? original, (IReadOnlyList<AttributeRuleViolation>?)_violations ?? Array.Empty<AttributeRuleViolation>())
            {
                CalculatedFields = (IReadOnlyList<string>?)_calculatedFields ?? [],
            };
    }

    internal static bool ShouldApply(
        MetadataV2AttributeRule rule, AttributeRulePass pass, AttributeRuleEditEvent editEvent)
        => rule.IsEnabled && rule.Batch == (pass == AttributeRulePass.Batch) && AppliesTo(rule, editEvent);

    private static AttributeRuleViolation? IdentityCalculationViolation(
        MetadataV2Object resource, MetadataV2AttributeRule rule)
        // Identity must match the response and durable replay receipt on every edit event.
        => rule.FieldName!.Equals(resource.Editing?.GlobalIdField, StringComparison.OrdinalIgnoreCase)
            ? new(rule.Name, "Calculation rules cannot write the global ID field.")
            : null;

    private static void AddViolation(List<AttributeRuleViolation> violations, MetadataV2AttributeRule rule)
        => violations.Add(new AttributeRuleViolation(
            rule.Name,
            string.IsNullOrWhiteSpace(rule.ErrorMessage)
                ? $"Attribute rule '{rule.Name}' was violated."
                : rule.ErrorMessage!));

    private static bool AppliesTo(MetadataV2AttributeRule rule, AttributeRuleEditEvent editEvent)
    {
        // An empty triggering-events set fires on every editing event (GSR default).
        if (rule.TriggeringEvents.Count == 0)
        {
            return editEvent != AttributeRuleEditEvent.Delete || rule.Type != MetadataV2AttributeRuleType.Calculation;
        }

        var token = editEvent switch
        {
            AttributeRuleEditEvent.Insert => "insert",
            AttributeRuleEditEvent.Update => "update",
            AttributeRuleEditEvent.Delete => "delete",
            _ => string.Empty
        };

        return rule.TriggeringEvents.Any(configured => string.Equals(configured, token, StringComparison.OrdinalIgnoreCase));
    }
}

public interface IUnsupportedExpressionSink
{
    void OnUnsupported(MetadataV2Object resource, MetadataV2AttributeRule rule);
}

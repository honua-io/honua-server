// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.Forms.Packages;

public sealed partial class FormPackageValidator
{
    private const string FieldSettingsMetadataKey = "honua.formBuilder.fieldUi";
    private static readonly TimeSpan _patternTimeLimit = TimeSpan.FromMilliseconds(250);

    private enum RuleOutcome
    {
        Passed,
        Violated,
        Unevaluable
    }

    private static void ValidatePublishedRule(
        FormFieldDefinition field, FormValidationRule rule, List<FormValidationIssue> issues)
    {
        if (!IsEnforceable(field, rule))
        {
            AddWarning(
                issues,
                "validationRuleNotEnforced",
                $"Validation rule '{rule.Type}' on field '{field.FieldId}' has an unsupported type or no usable parameter, so submissions are not checked against it.",
                field.FieldId);
        }
        else if (IsPatternRule(rule) && ReadPattern(rule) is { } pattern && !IsValidPattern(pattern))
        {
            AddError(issues, "validationPatternInvalid", $"The validation pattern on field '{field.FieldId}' is not a valid regular expression.", field.FieldId);
        }
    }

    private static void ValidateSubmittedRules(
        FormFieldDefinition field, JsonElement value, SubmissionRuleContext context)
    {
        var mayBeEmpty = !field.Required || !context.Answers.IsVisible(field);
        if (mayBeEmpty && JsonElementToString(value).Length == 0)
        {
            return;
        }

        foreach (var rule in field.Validation)
        {
            var outcome = EvaluateRule(field, rule, value);
            if (outcome == RuleOutcome.Passed)
            {
                continue;
            }

            context.Issues.Add(new FormValidationIssue
            {
                Code = outcome == RuleOutcome.Violated ? "fieldValidationRuleFailed" : "fieldValidationPatternUnevaluable",
                Severity = context.SoftFieldIds.Contains(field.FieldId!) ? "warning" : "error",
                FieldId = field.FieldId,
                Message = DescribeFailure(field, rule, outcome)
            });
        }
    }

    private sealed record SubmissionRuleContext(
        SubmittedAnswers Answers, HashSet<string> SoftFieldIds, List<FormValidationIssue> Issues);

    private static string DescribeFailure(FormFieldDefinition field, FormValidationRule rule, RuleOutcome outcome)
    {
        if (outcome == RuleOutcome.Unevaluable)
        {
            return $"Submitted value for '{field.FieldId}' could not be checked against its pattern.";
        }

        return string.IsNullOrWhiteSpace(rule.Message)
            ? $"Submitted value for '{field.FieldId}' does not meet its '{rule.Type}' rule."
            : rule.Message;
    }

    private static RuleOutcome EvaluateRule(FormFieldDefinition field, FormValidationRule rule, JsonElement value)
    {
        if (!IsEnforceable(field, rule))
        {
            return RuleOutcome.Passed;
        }

        if (IsPatternRule(rule))
        {
            return EvaluatePattern(ReadPattern(rule)!, JsonElementToString(value));
        }

        var bound = ReadBound(rule)!.Value;
        _ = TryReadFiniteDouble(bound, out var limit);
        var violated = rule.Type!.ToUpperInvariant() switch
        {
            "MINLENGTH" => JsonElementToString(value).Length < limit,
            "MAXLENGTH" => JsonElementToString(value).Length > limit,
            "MIN" => CompareToBound(field, value, bound) is not >= 0,
            _ => CompareToBound(field, value, bound) is not <= 0
        };
        return violated ? RuleOutcome.Violated : RuleOutcome.Passed;
    }

    private static bool IsEnforceable(FormFieldDefinition field, FormValidationRule rule)
        => rule.Type?.ToUpperInvariant() switch
        {
            "REGEX" or "PATTERN" => ReadPattern(rule) is not null,
            "MINLENGTH" or "MAXLENGTH" => ReadBound(rule) is { } length && TryReadFiniteDouble(length, out _),
            "MIN" or "MAX" => ReadBound(rule) is { } bound && CompareToBound(field, bound, bound) is not null,
            _ => false
        };

    private static int? CompareToBound(FormFieldDefinition field, JsonElement value, JsonElement bound)
        => field.Type?.ToUpperInvariant() switch
        {
            "DATE" => CompareDays(value, bound),
            "DATETIME" => CompareDates(value, bound),
            _ => CompareNumbers(value, bound)
        };

    private static int? CompareDays(JsonElement left, JsonElement right)
        => ReadDate(left) is { } leftDate && ReadDate(right) is { } rightDate ? leftDate.Date.CompareTo(rightDate.Date) : null;

    private static bool IsPatternRule(FormValidationRule rule)
        => string.Equals(rule.Type, "regex", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(rule.Type, "pattern", StringComparison.OrdinalIgnoreCase);

    private static string? ReadPattern(FormValidationRule rule)
        => ReadParameter(rule, "pattern") is { ValueKind: JsonValueKind.String } pattern &&
           !string.IsNullOrWhiteSpace(pattern.GetString())
            ? pattern.GetString()
            : null;

    private static JsonElement? ReadBound(FormValidationRule rule) => ReadParameter(rule, "value");

    private static JsonElement? ReadParameter(FormValidationRule rule, string name)
        => rule.Parameters is { ValueKind: JsonValueKind.Object } parameters && parameters.TryGetProperty(name, out var parameter)
            ? parameter
            : null;

    private static bool IsValidPattern(string pattern)
        => EvaluatePattern(pattern, string.Empty) != RuleOutcome.Unevaluable;

    private static RuleOutcome EvaluatePattern(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, _patternTimeLimit)
                ? RuleOutcome.Passed
                : RuleOutcome.Violated;
        }
        catch (Exception exception) when (exception is ArgumentException or RegexMatchTimeoutException)
        {
            return RuleOutcome.Unevaluable;
        }
    }

    // The form builder keeps "warn only" beside its other field settings; a field without that setting blocks.
    private static HashSet<string> ReadSoftFieldIds(FormPackageDocument package)
    {
        if (package.Metadata?.GetValueOrDefault(FieldSettingsMetadataKey) is not { } settings)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(settings, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject()
                    .Where(static entry => IsSoft(entry.Value))
                    .Select(static entry => entry.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsSoft(JsonElement fieldSettings)
        => fieldSettings.ValueKind == JsonValueKind.Object &&
           fieldSettings.TryGetProperty("constraintEnforcement", out var enforcement) &&
           enforcement.ValueKind == JsonValueKind.String &&
           string.Equals(enforcement.GetString(), "soft", StringComparison.OrdinalIgnoreCase);
}

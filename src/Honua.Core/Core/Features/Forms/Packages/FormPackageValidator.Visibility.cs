// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Forms.Packages;

public sealed partial class FormPackageValidator
{
    private static readonly char[] _listSeparators = [',', ';'];
    private static readonly char[] _listDecoration = ['[', ']', '"', '\'', ' '];
    private static readonly JsonElement _trueValue = CreateJsonTrue();

    private static JsonElement CreateJsonTrue()
    {
        using var document = JsonDocument.Parse("true");
        return document.RootElement.Clone();
    }

    private sealed record SubmittedAnswers(FormPackageDocument Package, FormSubmissionRequest Request)
    {
        private readonly Dictionary<string, FormFieldDefinition> _fields = Package.Fields
            .Where(static field => !string.IsNullOrWhiteSpace(field.FieldId))
            .ToDictionary(static field => field.FieldId!, StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<(string FieldId, string? RepeatRowId), bool> _relevantAttachments = [];

        private readonly HashSet<string> _repeatSectionIds = Package.Sections
            .Where(static section => section.Repeatable && !string.IsNullOrWhiteSpace(section.SectionId))
            .Select(static section => section.SectionId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        public void MarkAttachmentRelevant(FormFieldDefinition field, string? repeatRowId)
        {
            var key = (field.FieldId!, repeatRowId);
            _relevantAttachments[key] = true;
        }

        public void MarkAttachmentHidden(FormFieldDefinition field, string? repeatRowId)
        {
            var key = (field.FieldId!, repeatRowId);
            _relevantAttachments.TryAdd(key, false);
        }

        public bool IsVisible(FormFieldDefinition field, string? repeatRowId = null)
            => FormXlsFormExpressions.IsEnabled(Package)
                ? IsRelevant(field, repeatRowId)
                : MatchesVisibilityRules(field, repeatRowId);

        private bool IsRelevant(FormFieldDefinition field, string? repeatRowId)
        {
            var evaluated = _relevantAttachments
                .Where(entry => string.Equals(entry.Key.FieldId, field.FieldId, StringComparison.OrdinalIgnoreCase) &&
                    (repeatRowId is null || entry.Key.RepeatRowId == repeatRowId))
                .Select(static entry => entry.Value)
                .ToArray();
            return evaluated.Length == 0 || evaluated.Contains(true);
        }

        // A field that depends on a hidden field is hidden too. A rule that cannot be evaluated leaves
        // the field visible, so its other checks still apply.
        private bool MatchesVisibilityRules(FormFieldDefinition field, string? repeatRowId)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var current = field;
                 current.Visibility is { DependsOnFieldId: { } dependencyId } rule &&
                 _fields.TryGetValue(dependencyId, out var dependency) && visited.Add(dependencyId);
                 current = dependency)
            {
                if (AnswerOf(dependency, repeatRowId) is { } answer && !MatchesVisibilityRule(rule, answer))
                {
                    return false;
                }
            }

            return true;
        }

        // Null when the answer is not known: an update leaves out what it does not change, and a row
        // answer needs its row.
        private JsonElement? AnswerOf(FormFieldDefinition field, string? repeatRowId)
        {
            if (IsAttachmentField(field))
            {
                return HasAttachment(field, repeatRowId) ? _trueValue : MissingAnswer();
            }

            if (field.SectionId is { } sectionId && _repeatSectionIds.Contains(sectionId) &&
                (repeatRowId is not null || HasRows(sectionId)))
            {
                return RowAnswerOf(field, sectionId, repeatRowId);
            }

            return Request.Values.TryGetValue(field.FieldId!, out var answer) ? answer : MissingAnswer();
        }

        private JsonElement? MissingAnswer()
            => OperationEquals(Request.Operation, FormSubmissionOperations.Update) ? null : default(JsonElement);

        private bool HasRows(string sectionId)
            => Request.Values.TryGetValue(sectionId, out var rows) && rows.ValueKind == JsonValueKind.Array;

        private JsonElement? RowAnswerOf(FormFieldDefinition field, string sectionId, string? repeatRowId)
        {
            var rowIndex = Array.IndexOf(ResolveRepeatRowIds(Request, sectionId) ?? [], repeatRowId);
            if (rowIndex < 0 || !HasRows(sectionId) || rowIndex >= Request.Values[sectionId].GetArrayLength())
            {
                return Request.Values.TryGetValue(field.FieldId!, out var shared) ? shared : null;
            }

            var row = Request.Values[sectionId][rowIndex];
            return row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field.FieldId!, out var answer)
                ? answer
                : default(JsonElement);
        }

        private bool HasAttachment(FormFieldDefinition field, string? repeatRowId)
            => Request.Attachments.Any(attachment =>
                string.Equals(attachment.FieldId, field.FieldId, StringComparison.OrdinalIgnoreCase) &&
                (repeatRowId is null || string.IsNullOrWhiteSpace(attachment.RepeatRowId) ||
                 string.Equals(attachment.RepeatRowId, repeatRowId, StringComparison.Ordinal)));
    }

    private static bool MatchesVisibilityRule(FormConditionalRule rule, JsonElement answer)
    {
        var expected = rule.Value ?? default;
        return rule.Operator?.ToUpperInvariant() switch
        {
            "EQUALS" => AnswersEqual(answer, expected),
            "NOTEQUALS" => !AnswersEqual(answer, expected),
            "GT" => CompareAnswers(answer, expected) > 0,
            "GTE" => CompareAnswers(answer, expected) >= 0,
            "LT" => CompareAnswers(answer, expected) < 0,
            "LTE" => CompareAnswers(answer, expected) <= 0,
            "ISEMPTY" => IsEmptyAnswer(answer),
            "ISNOTEMPTY" => !IsEmptyAnswer(answer),
            "IN" => IsListed(answer, expected),
            _ => true
        };
    }

    private static bool IsEmptyAnswer(JsonElement answer)
        => string.IsNullOrWhiteSpace(JsonElementToString(answer));

    private static bool AnswersEqual(JsonElement answer, JsonElement expected)
        => CompareNumbers(answer, expected) is { } order
            ? order == 0
            : CompareDates(answer, expected) == 0 || TextEquals(JsonElementToString(answer), JsonElementToString(expected));

    private static bool TextEquals(string left, string right)
        => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static int? CompareAnswers(JsonElement left, JsonElement right)
        => CompareNumbers(left, right) ?? CompareDates(left, right);

    private static int? CompareDates(JsonElement left, JsonElement right)
        => ReadDate(left) is { } leftDate && ReadDate(right) is { } rightDate ? leftDate.CompareTo(rightDate) : null;

    // Reads the same date text as the feature writer.
    private static DateTimeOffset? ReadDate(JsonElement value)
        => value.ValueKind == JsonValueKind.String &&
           DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date
            : null;

    private static bool IsListed(JsonElement answer, JsonElement expected)
        => expected.ValueKind == JsonValueKind.Array
            ? expected.EnumerateArray().Any(item => AnswersEqual(answer, item))
            : JsonElementToString(expected)
                .Split(_listSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(item => TextEquals(JsonElementToString(answer), item.Trim(_listDecoration)));
}

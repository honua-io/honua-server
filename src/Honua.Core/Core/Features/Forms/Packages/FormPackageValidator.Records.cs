// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Forms.Packages;

public sealed partial class FormPackageValidator
{
    public async Task<FormPackageValidationResult> ValidateRecordAsync(
        FormPackageVersion packageVersion,
        (Dictionary<string, JsonElement> Values, FormSubmissionAttachmentDescriptor[] Attachments) record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packageVersion);
        var (values, attachments) = record;
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(attachments);

        var issues = new List<FormValidationIssue>();
        // Archived published versions remain valid pins; drafts have never been published.
        if (!string.Equals(packageVersion.Status, FormPackageStatus.Published, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(packageVersion.Status, FormPackageStatus.Archived, StringComparison.OrdinalIgnoreCase))
        {
            AddError(issues, "packageNotPublished", "A published form version is required for evidence.");
        }

        var package = packageVersion.Package;
        ValidateExpressionLanguage(package, issues);
        var target = await ResolveTargetAsync(package, issues, cancellationToken).ConfigureAwait(false);
        if (target.Resource is not null)
        {
            var request = new FormSubmissionRequest
            {
                Values = new(values, values.Comparer),
                Attachments = attachments
            };
            var answers = new SubmittedAnswers(package, request);
            if (FormXlsFormExpressions.IsEnabled(package) && issues.Count == 0)
            {
                // Record validation accepts answers and descriptors without the full submission geometry channel.
                NormalizeXlsSubmission(new(answers, target.Resource) { RequireVirtualAnswers = false }, issues);
            }
            ValidateSubmittedValues(answers, target.Resource, issues);
            ValidateSubmittedAttachments(answers, target.Resource, issues);
        }

        return CreateResult(issues);
    }

    private static bool IsOutsideRange(FormFieldDomainDefinition domain, JsonElement value)
    {
        if (domain.Min is not JsonElement minimum || domain.Max is not JsonElement maximum)
        {
            return true;
        }

        return CompareNumbers(minimum, value) is not <= 0 || CompareNumbers(value, maximum) is not <= 0;
    }

    private static int? CompareNumbers(JsonElement left, JsonElement right)
    {
        if (ReadRangeDecimal(left) is { } leftDecimal && ReadRangeDecimal(right) is { } rightDecimal)
        {
            return leftDecimal.CompareTo(rightDecimal);
        }

        return TryReadFiniteDouble(left, out var leftNumber) && TryReadFiniteDouble(right, out var rightNumber)
            ? leftNumber.CompareTo(rightNumber)
            : null;
    }

    private static decimal? ReadRangeDecimal(JsonElement value)
    {
        decimal number = default;
        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetDecimal(out number),
            JsonValueKind.String => decimal.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out number),
            _ => false
        };
        // Use decimal only when conversion preserves the original double representation.
        return parsed && TryReadFiniteDouble(value, out var original) &&
            BitConverter.DoubleToInt64Bits((double)number) == BitConverter.DoubleToInt64Bits(original) ? number : null;
    }
}

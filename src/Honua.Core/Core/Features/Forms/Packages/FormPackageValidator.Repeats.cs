// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.Forms.Packages;

public sealed partial class FormPackageValidator
{
    private static string[]? ResolveRepeatRowIds(FormSubmissionRequest request, string sectionId)
    {
        if (request.RepeatRowIds is null)
        {
            return null;
        }

        if (request.RepeatRowIds.TryGetValue(sectionId, out var rowIds))
        {
            return rowIds;
        }

        foreach (var (key, value) in request.RepeatRowIds)
        {
            if (string.Equals(key, sectionId, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static bool MatchesAttachmentRepeatScope(
        FormSubmissionAttachmentDescriptor attachment,
        string? fieldId,
        (string? RepeatFieldId, string? RepeatRowId) repeatScope)
    {
        if (!string.Equals(attachment.FieldId, fieldId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (repeatScope.RepeatFieldId is null)
        {
            return string.IsNullOrWhiteSpace(attachment.RepeatFieldId) &&
                   string.IsNullOrWhiteSpace(attachment.RepeatRowId);
        }

        if (repeatScope.RepeatRowId is not null)
        {
            return string.Equals(attachment.RepeatFieldId, repeatScope.RepeatFieldId, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(attachment.RepeatRowId, repeatScope.RepeatRowId, StringComparison.Ordinal);
        }

        return string.IsNullOrWhiteSpace(attachment.RepeatFieldId) ||
               string.Equals(attachment.RepeatFieldId, repeatScope.RepeatFieldId, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateSubmittedRepeatRowIds(
        FormPackageDocument package,
        FormSubmissionRequest request,
        List<FormValidationIssue> issues)
    {
        if (request.RepeatRowIds is not { Count: > 0 } repeatRowIds)
        {
            return;
        }

        var repeatableSections = package.Sections
            .Where(static section => section.Repeatable && !string.IsNullOrWhiteSpace(section.SectionId))
            .Select(static section => section.SectionId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (sectionId, rowIds) in repeatRowIds)
        {
            if (!repeatableSections.Contains(sectionId))
            {
                AddError(issues, "repeatSectionNotFound", $"Repeat section '{sectionId}' is not a repeatable section in this package.", sectionId, "repeatRowIds");
                continue;
            }

            ValidateRepeatRowIdList((sectionId, rowIds), request.Values, issues);
        }
    }

    private static void ValidateRepeatRowIdList(
        (string SectionId, string[]? RowIds) entry,
        Dictionary<string, JsonElement> values,
        List<FormValidationIssue> issues)
    {
        var (sectionId, rowIds) = entry;
        if (rowIds is null)
        {
            AddError(issues, "repeatRowIdInvalid", $"Repeat section '{sectionId}' must provide a list of row identifiers.", sectionId, "repeatRowIds");
            return;
        }

        ValidateRepeatRowIdEntries(sectionId, rowIds, issues);

        if (values.TryGetValue(sectionId, out var sectionValue) &&
            sectionValue.ValueKind == JsonValueKind.Array &&
            sectionValue.GetArrayLength() != rowIds.Length)
        {
            AddError(
                issues,
                "repeatRowIdCountMismatch",
                $"Repeat section '{sectionId}' supplied {rowIds.Length} row identifiers for {sectionValue.GetArrayLength()} repeat rows.",
                sectionId,
                "repeatRowIds");
        }
    }

    private static void ValidateRepeatRowIdEntries(string sectionId, string[] rowIds, List<FormValidationIssue> issues)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rowId in rowIds)
        {
            if (string.IsNullOrWhiteSpace(rowId))
            {
                AddError(issues, "repeatRowIdInvalid", $"Repeat section '{sectionId}' contains an empty row identifier.", sectionId, "repeatRowIds");
                return;
            }

            if (!seen.Add(rowId))
            {
                AddError(issues, "repeatRowIdDuplicate", $"Repeat section '{sectionId}' contains duplicate row identifier '{rowId}'.", sectionId, "repeatRowIds");
                return;
            }
        }
    }

    private static void ValidateAttachmentRepeatIdentity(
        FormPackageDocument package,
        (FormSubmissionRequest Request, FormSubmissionAttachmentDescriptor Attachment) context,
        List<FormValidationIssue> issues)
    {
        var (request, attachment) = context;
        var hasRepeatField = !string.IsNullOrWhiteSpace(attachment.RepeatFieldId);
        var hasRepeatRow = !string.IsNullOrWhiteSpace(attachment.RepeatRowId);
        if (!hasRepeatField && !hasRepeatRow)
        {
            return;
        }

        if (hasRepeatField != hasRepeatRow)
        {
            AddError(
                issues,
                "attachmentRepeatIdentityIncomplete",
                "Attachment repeatFieldId and repeatRowId must either both be provided or both be omitted.",
                attachment.FieldId,
                "attachments");
            return;
        }

        var section = package.Sections.FirstOrDefault(candidate =>
            candidate.Repeatable &&
            string.Equals(candidate.SectionId, attachment.RepeatFieldId, StringComparison.OrdinalIgnoreCase));
        if (section is null)
        {
            AddError(
                issues,
                "attachmentRepeatSectionNotFound",
                $"Attachment repeat section '{attachment.RepeatFieldId}' is not a repeatable section in this package.",
                attachment.FieldId,
                "attachments");
            return;
        }

        ValidateAttachmentBelongsToRepeatSection((package, section), attachment, issues);
        ValidateAttachmentRepeatRowExists(request, attachment, issues);
    }

    private static void ValidateAttachmentBelongsToRepeatSection(
        (FormPackageDocument Package, FormSectionDefinition Section) target,
        FormSubmissionAttachmentDescriptor attachment,
        List<FormValidationIssue> issues)
    {
        var (package, section) = target;
        if (string.IsNullOrWhiteSpace(attachment.FieldId))
        {
            return;
        }

        var field = package.Fields.FirstOrDefault(candidate =>
            string.Equals(candidate.FieldId, attachment.FieldId, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            return;
        }

        var inSectionByField = string.Equals(field.SectionId, section.SectionId, StringComparison.OrdinalIgnoreCase);
        var inSectionByList = section.FieldIds.Any(id =>
            string.Equals(id, attachment.FieldId, StringComparison.OrdinalIgnoreCase));
        if (!inSectionByField && !inSectionByList)
        {
            AddError(
                issues,
                "attachmentRepeatFieldMismatch",
                $"Attachment field '{attachment.FieldId}' does not belong to repeatable section '{section.SectionId}'.",
                attachment.FieldId,
                "attachments");
        }
    }

    private static void ValidateAttachmentRepeatRowExists(
        FormSubmissionRequest request,
        FormSubmissionAttachmentDescriptor attachment,
        List<FormValidationIssue> issues)
    {
        if (request.RepeatRowIds is null || string.IsNullOrWhiteSpace(attachment.RepeatFieldId))
        {
            return;
        }

        var matchingSection = request.RepeatRowIds.FirstOrDefault(pair =>
            string.Equals(pair.Key, attachment.RepeatFieldId, StringComparison.OrdinalIgnoreCase));
        if (matchingSection.Value is null ||
            !matchingSection.Value.Contains(attachment.RepeatRowId, StringComparer.Ordinal))
        {
            AddError(
                issues,
                "attachmentRepeatRowNotFound",
                $"Attachment repeatRowId '{attachment.RepeatRowId}' was not declared in repeatRowIds for section '{attachment.RepeatFieldId}'.",
                attachment.FieldId,
                "attachments");
        }
    }
}
